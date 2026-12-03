using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Rsu;
using M57.Core.Comm.Uds;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal sealed partial class FigKeyRun
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SemaphoreSlim> _held = [];
    private readonly HashSet<string> _claimedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _ownedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _activeIoKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FigKeyRsuSession> _rsu = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FigKeyCanChannel> _can = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (UdsClient? Client, string CanKey)> _uds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FkVciLinAdapter> _lin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FigKeySwitchSession> _switches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IScpiSession> _scpi = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _outputsOn = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DbcFile> _dbcs = new(StringComparer.OrdinalIgnoreCase);
    private readonly TestContext _ctx;
    private readonly JsonObject _variables;
    private readonly FigKeyExpressions _expression;
    private FigKeyResources? _resources;
    private bool _prepared;
    private bool _started;
    private bool _finished;

    private FigKeyRun(FigKeySequence sequence, TestContext ctx)
    {
        Sequence = sequence;
        _ctx = ctx;
        _variables = (JsonObject)sequence.Variables.DeepClone();
        _variables["System.StationId"] = $"ST{ctx.StationIndex + 1:D2}";
        _variables["System.Simulated"] = ctx.Simulated;
        _expression = new FigKeyExpressions(name => FindVariable(_variables, name));
    }

    public FigKeySequence Sequence { get; }
    private string ScriptDirectory => Path.GetDirectoryName(Sequence.Path)!;
    private FigKeyResources Resources => _resources ?? throw new TestSetupException("FigKey resources are not prepared yet.");

    public static FigKeyRun? Attach(IReadOnlyList<TestItemDefinition> items, TestContext ctx)
    {
        var first = items.FirstOrDefault(item => item.FigKeySequence is not null)?.FigKeySequence;
        if (first is null) return null;
        if (items.Any(item => !ReferenceEquals(item.FigKeySequence, first)))
            throw new TestSetupException("A single execution must use the same FigKey sequence.");
        return ctx.FigKeyRun = new FigKeyRun(first, ctx);
    }

    public async Task PrepareAsync(CancellationToken ct, HashSet<string>? activeCycleKeys = null)
    {
        if (_prepared) return;
        if (!_ctx.Simulated && Sequence.FixtureId > 0)
            throw new TestSetupException($"FigKey sequence requires Fixture ID {Sequence.FixtureId}; current bench lacks matching fixture ID readback.");
        _resources = new FigKeyResources(Sequence, _ctx);
        foreach (var (role, id) in _resources.RoleBindings)
        {
            _variables[$"Resource.{role}"] = id.Length == 0 ? role : id;
        }
        if (!_ctx.Simulated)
        {
            var dryVariables = (JsonObject)_variables.DeepClone();
            var expressions = new FigKeyExpressions(name => FindVariable(dryVariables, name));
            var ownedKeys = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Sequence.AllItems)
            {
                try { CollectResources(item.FigKeyStep!, item.Params, dryVariables, expressions, ownedKeys); }
                catch (Exception error) when (error is TestSetupException or FormatException)
                {
                    throw new TestSetupException($"FigKey resource check failed ({item.Id} · {item.Name}): {error.Message}");
                }
            }
            if (activeCycleKeys is not null && ownedKeys.FirstOrDefault(activeCycleKeys.Contains) is { } shared)
                throw new TestSetupException($"Multiple stations in FigKey cycle are bound to the same exclusive device {shared}. Please check instrument resource mappings per station.");
            try
            {
                foreach (var key in ownedKeys)
                {
                    var gate = Gates.GetOrAdd("SESSION:" + key, _ => new SemaphoreSlim(1, 1));
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    _held.Add(gate);
                    _ownedKeys.Add(key);
                }
                activeCycleKeys?.UnionWith(ownedKeys);
            }
            catch
            {
                ReleaseGates();
                throw;
            }
        }
        _prepared = true;
    }

    private void CollectResources(JsonObject step, JsonObject p, JsonObject dryVariables,
        FigKeyExpressions expressions, SortedSet<string> ownedKeys, bool inScope = false)
    {
        if (!step.GetBool("enabled", true) || step.GetBool("skip", false)) return;
        var type = step.GetString("stepType");
        if (type == "Flow.SetVariable")
        {
            var name = VariableKey(FigKeyValues.Required(p, "name"));
            var expression = p.GetString("expression");
            try { dryVariables[name] = expression.Length == 0 ? expressions.Expand(p["value"]) : expressions.Evaluate(expression); }
            catch (TestSetupException)
            {
                // 测量后才得到的数值运行时才计算。若它被用作设备标识，下方资源检查会报未解析。
                dryVariables[name] = null;
            }
        }
        var resolved = (JsonObject)expressions.Expand(p)!;
        if (Resolve(type, resolved) is { } resource)
        {
            var key = FigKeyResources.ResourceKey(resource);
            _claimedKeys.Add(key);
            if (SessionKey(key, type, resource, resolved, inScope) is { } ownedKey) ownedKeys.Add(ownedKey);
        }
        foreach (var id in FigKeySequenceLoader.Array(step, "requiredResources"))
        {
            var resourceId = expressions.Expand(id)?.ToString().Trim();
            if (string.IsNullOrWhiteSpace(resourceId)) throw new TestSetupException("FigKey sequence contains an unresolvable required resource.");
            var key = FigKeyResources.ResourceKey(Resources.GetAny(resourceId));
            _claimedKeys.Add(key);
            if (!UsesSharedIo(key)) ownedKeys.Add(key);
        }
        foreach (var child in FigKeySequenceLoader.Array(step, "children").OfType<JsonObject>())
            CollectResources(child, FigKeySequenceLoader.Object(child, "parameters"), dryVariables, expressions, ownedKeys,
                inScope || type == "Flow.ResourceScope");
    }

    private static string? SessionKey(string key, string type, FigKeyResource resource, JsonObject p, bool inScope)
    {
        if (!UsesSharedIo(key) || type is "Visa.Write" or "PowerSupply.SetVoltage" or "PowerSupply.SetCurrentLimit"
            or "PowerSupply.OutputOn" or "PowerSupply.OutputOff" or "Rsu.ReleaseAll" or "Rsu.Reset" or "Rsu.SetReplyMode")
            return key;
        if (type is "Rsu.Control" or "Rsu.DioWrite" or "Rsu.PwmOutput")
            if (!inScope || p["levels"] is not null) return RsuOutputKey(key, type, resource, p);
        return null;
    }

    private static string RsuOutputKey(string key, string type, FigKeyResource resource, JsonObject p)
    {
        if (type == "Rsu.DioWrite" && p["levels"] is not null) return key;
        var slot = FigKeyValues.Integer(p, "position", FigKeyValues.Integer(resource.Connection, "position", 0, 0, 31), 0, 31);
        if (type == "Rsu.DioWrite")
        {
            var group = FigKeyValues.Integer(p, "group", 1, 1, 3);
            var pin = FigKeyValues.Integer(p, "pin", min: 1, max: 15);
            return $"{key}/slot{slot}/DIO{group}.{pin}";
        }
        return $"{key}/slot{slot}/{type}/{FigKeyValues.Integer(p, "channel", min: 1, max: 48)}";
    }

    private static bool UsesSharedIo(string key) => key.StartsWith("RSU:", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("SCPI:", StringComparison.OrdinalIgnoreCase);

    private FigKeyResource? Resolve(string type, JsonObject p)
    {
        var group = type.Split('.', 2)[0];
        string Id(string fallback) => p.ContainsKey("resourceId") ? FigKeyValues.Required(p, "resourceId") : fallback;
        return group switch
        {
            "Rsu" => Resources.Get(FigKeyValues.Required(p, "resourceId"), "Rsu"),
            "Can" or "CanSignal" => Resources.Get(Id("CAN_01"), "CanAdapter"),
            "Uds" when type == "Uds.Open" => Resources.Get(Id("CAN_01"), "CanAdapter"),
            "Lin" => Resources.Get(Id("LIN_01"), "LinAdapter"),
            "NetworkSwitch" => Resources.Switch(p),
            "Dmm" => Resources.Get(FigKeyValues.Required(p, "resourceId"), "Dmm"),
            "PowerSupply" => Resources.Get(FigKeyValues.Required(p, "resourceId"), "PowerSupply"),
            "Visa" => Resources.Get(FigKeyValues.Required(p, "resourceId"), "Visa"),
            _ => null
        };
    }

    private static JsonNode? FindVariable(JsonObject variables, string name) =>
        variables.TryGetPropertyValue(name, out var explicitName) ? explicitName : variables[VariableKey(name)];

    private static string VariableKey(string name) =>
        name.StartsWith("Sequence.", StringComparison.OrdinalIgnoreCase) ? name["Sequence.".Length..] : name;

    public Task ExecuteAsync(TestItemDefinition item, TestResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _started = true;
        return ExecuteStepAsync(item.FigKeyStep ?? throw new TestSetupException("Missing FigKey step definition."), item.Params, result, ct);
    }

    private async Task ExecuteStepAsync(JsonObject step, JsonObject p, TestResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var condition = step.GetString("conditionExpression");
        if (!step.GetBool("enabled", true) || step.GetBool("skip", false) ||
            (condition.Length > 0 && !_expression.IsTrue(condition)))
        {
            result.Status = TestStatus.Skipped;
            result.Message = "FigKey step skipped.";
            return;
        }
        var attempts = FigKeyValues.Integer(step, "retryCount", 0, 0, 100) + 1;
        var delay = FigKeyValues.Integer(step, "retryDelayMs", 1000, 0, 3_600_000);
        var timeout = FigKeyValues.Integer(step, "timeoutMs", 30000, 0, 86_400_000);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (attempt > 0)
            {
                _ctx.Warn(result.ItemId, $"FigKey step retry {attempt}/{attempts - 1}, last result: {result.Message}");
                await Task.Delay(delay, ct).ConfigureAwait(false);
                result.Measurements.Clear();
                result.Message = "";
            }
            result.Status = TestStatus.Running;
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout > 0) attemptTimeout.CancelAfter(timeout);
            JsonObject outputs;
            try
            {
                outputs = await DispatchAsync(step, p, result, attemptTimeout.Token).ConfigureAwait(false);
                attemptTimeout.Token.ThrowIfCancellationRequested();
                if (result.Status == TestStatus.Running)
                    result.JudgeFromMeasurements(_ctx.Simulated ? "[SIM] FigKey step completed" : "FigKey step completed");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (attemptTimeout.IsCancellationRequested)
            {
                result.Status = TestStatus.Fail;
                result.Message = $"FigKey step timed out ({timeout} ms).";
                outputs = new JsonObject();
            }
            catch (Exception e)
            {
                result.Status = e is TimeoutException or UdsNegativeResponseException ? TestStatus.Fail : TestStatus.Error;
                result.Message = e.Message;
                outputs = new JsonObject();
            }
            if (result.Status is TestStatus.Pass or TestStatus.Skipped || attempt + 1 == attempts)
            {
                MapOutputs(step, outputs, result);
                return;
            }
        }
    }

    private void MapOutputs(JsonObject step, JsonObject outputs, TestResult result)
    {
        if (step["outputMappings"] is not JsonObject mappings) return;
        foreach (var (key, target) in mappings)
        {
            if (target is not JsonValue node || !node.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name))
                throw new TestSetupException($"FigKey output mapping {key} is missing variable name.");
            var value = key == "status" ? JsonValue.Create(result.Status.ToString()) : outputs[key];
            _variables[VariableKey(name)] = value?.DeepClone();
        }
    }

    private async Task<JsonObject> DispatchAsync(JsonObject step, JsonObject p, TestResult result, CancellationToken ct)
    {
        var type = step.GetString("stepType");
        var args = (JsonObject)_expression.Expand(p)!;
        var resource = Resolve(type, args);
        var key = resource is null ? "" : Key(resource);
        if (resource is not null && !_ctx.Simulated && !_claimedKeys.Contains(key))
            throw new TestSetupException($"Step selected device {resource.Id} which is not reserved at runtime.");
        if (resource is not null && !_ctx.Simulated &&
            SessionKey(key, type, resource, args, _activeIoKeys.Contains(key)) is { } owned && !_ownedKeys.Contains(owned))
            throw new TestSetupException($"Step selected output or session {owned} which is not reserved at runtime.");
        var sharedKeys = type == "Flow.ResourceScope" ? _claimedKeys.Where(UsesSharedIo)
            : UsesSharedIo(key) ? new[] { key } : Enumerable.Empty<string>();
        using var io = await EnterIoAsync(sharedKeys, ct).ConfigureAwait(false);
        switch (type.Split('.', 2)[0])
        {
            case "Rsu":
                return await GetOrCreate(_rsu, resource!.Id, () => new FigKeyRsuSession(resource))
                    .ExecuteAsync(type, args, result, ct).ConfigureAwait(false);
            case "Can":
                return await CanAsync(type, resource!, key, args, result, ct).ConfigureAwait(false);
            case "CanSignal":
                return await SignalAsync(key, args, result, ct).ConfigureAwait(false);
            case "NetworkSwitch":
                return await GetOrCreate(_switches, key, () => new FigKeySwitchSession(resource!, ScriptDirectory))
                    .RunAsync(type, args, result, ct).ConfigureAwait(false);
            case "Visa":
            case "Dmm":
            case "PowerSupply":
                return await ScpiAsync(type, resource!, key, args, result, ct).ConfigureAwait(false);
            case "Lin":
                return await LinAsync(type, resource!, key, args, result, ct).ConfigureAwait(false);
            case "Uds":
                return await UdsAsync(type, resource, key, args, result, ct).ConfigureAwait(false);
            case "Flow":
                return await FlowAsync(type, step, p, args, result, ct).ConfigureAwait(false);
            case "Check":
                return Check(type, args, result);
            case "Exe":
                return await ExeAsync(args, result, ct).ConfigureAwait(false);
            default:
                throw new TestSetupException($"Unknown FigKey step {type}.");
        }
    }

    private string Key(FigKeyResource resource) =>
        _ctx.Simulated ? $"{resource.Type}:{resource.Id}" : FigKeyResources.ResourceKey(resource);

    private static T GetOrCreate<T>(Dictionary<string, T> items, string key, Func<T> create)
    {
        if (!items.TryGetValue(key, out var value)) items.Add(key, value = create());
        return value;
    }

    public static bool ShouldStop(JsonObject step, TestStatus status) =>
        (status is TestStatus.Fail or TestStatus.Error) &&
        (step.GetBool("isCritical", false) || step.GetString(status == TestStatus.Error ? "onErrorAction" : "onFailureAction", "StopSequence") != "Continue");

    public static bool ShouldStop(TestItemDefinition item, TestResult result) =>
        item.FigKeyPhase == FigKeyPhase.Setup || ShouldStop(item.FigKeyStep!, result.Status);

    public async Task FinishAsync(bool failed, Func<TestItemDefinition, Task<TestResult>> execute, Action<TestItemDefinition, TestResult> onFinished)
    {
        if (_finished) return;
        _finished = true;
        try
        {
            if (!_started) return;
            if (failed) await RunPhaseAsync(FigKeyPhase.OnFailure, execute, onFinished).ConfigureAwait(false);
            await RunPhaseAsync(FigKeyPhase.Cleanup, execute, onFinished).ConfigureAwait(false);
        }
        finally
        {
            try { await ReleaseDevicesAsync().ConfigureAwait(false); }
            finally { ReleaseGates(); }
        }
    }

    private async Task RunPhaseAsync(FigKeyPhase phase, Func<TestItemDefinition, Task<TestResult>> execute,
        Action<TestItemDefinition, TestResult> onFinished)
    {
        foreach (var item in Sequence.Phase(phase))
        {
            TestResult result;
            try { result = await execute(item).ConfigureAwait(false); }
            catch (Exception e)
            {
                result = new TestResult { ItemId = item.Id, Name = item.Name, Group = item.Group,
                    Category = item.Category, StartTime = DateTime.Now, Status = TestStatus.Error, Message = e.Message };
            }
            try { onFinished(item, result); }
            catch (Exception e) { _ctx.Warn(item.Id, $"Unable to record FigKey {phase} result: {e.Message}"); }
        }
    }

    private async Task ReleaseDevicesAsync()
    {
        using var io = await EnterIoAsync(_rsu.Count + _scpi.Count > 0 ? _claimedKeys.Where(UsesSharedIo) : [],
            CancellationToken.None).ConfigureAwait(false);
        var errors = new List<string>();
        async Task Attempt(Func<Task> close)
        {
            try { await close().ConfigureAwait(false); }
            catch (Exception e) { errors.Add(e.Message); }
        }
        foreach (var session in _uds.Values)
            if (session.Client is not null) await Attempt(() => session.Client.DisposeAsync().AsTask()).ConfigureAwait(false);
        foreach (var channel in _can.Values) await Attempt(() => channel.DisposeAsync().AsTask()).ConfigureAwait(false);
        foreach (var lin in _lin.Values) await Attempt(() => Task.Run(lin.Dispose)).ConfigureAwait(false);
        foreach (var client in _switches.Values) await Attempt(() => Task.Run(client.Dispose)).ConfigureAwait(false);
        foreach (var rsu in _rsu.Values) await Attempt(rsu.ReleaseAsync).ConfigureAwait(false);
        // 关电必须送达：第一次失败时会话已经断开（例如连接在未确认的写命令之后被复位，命令被拒发），重试一次会走新连接
        foreach (var pair in _outputsOn)
            if (_scpi.TryGetValue(pair.Key, out var session))
                await Attempt(async () =>
                {
                    if (await InstrumentCommands.RetryOnceAsync(() => session.WriteAsync(pair.Value)).ConfigureAwait(false) is { } first)
                        _ctx.Warn("figkey.resource-cleanup", $"\"{pair.Value}\" succeeded on the second attempt. First attempt failed: {first.Message}");
                }).ConfigureAwait(false);
        foreach (var session in _scpi.Values) await Attempt(() => Task.Run(session.Dispose)).ConfigureAwait(false);
        if (errors.Count > 0)
        {
            var message = "FigKey instrument cleanup failed: " + string.Join(" | ", errors);
            _ctx.Run.Results.Add(new TestResult
            {
                ItemId = "figkey.resource-cleanup", Name = "Instrument Cleanup", Group = "Cleanup", StartTime = DateTime.Now,
                Status = TestStatus.Error, Message = message
            });
            _ctx.Warn("figkey.resource-cleanup", message);
        }
    }

    private async Task<IoLease> EnterIoAsync(IEnumerable<string> keys, CancellationToken ct)
    {
        var lease = new IoLease(_activeIoKeys);
        if (_ctx.Simulated) return lease;
        try
        {
            foreach (var key in keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase))
            {
                if (_activeIoKeys.Contains(key)) continue;
                var gate = Gates.GetOrAdd("IO:" + key, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
                _activeIoKeys.Add(key);
                lease.Acquired.Add((key, gate));
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class IoLease(HashSet<string> active) : IDisposable
    {
        public List<(string Key, SemaphoreSlim Gate)> Acquired { get; } = [];
        public void Dispose()
        {
            for (var i = Acquired.Count - 1; i >= 0; i--)
            {
                active.Remove(Acquired[i].Key);
                Acquired[i].Gate.Release();
            }
        }
    }

    private void ReleaseGates()
    {
        for (var i = _held.Count - 1; i >= 0; i--) _held[i].Release();
        _held.Clear();
        _claimedKeys.Clear();
        _ownedKeys.Clear();
    }
}
