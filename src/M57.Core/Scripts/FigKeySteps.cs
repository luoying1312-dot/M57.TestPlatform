using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Instruments;
using M57.Core.Comm.Uds;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal sealed class FigKeyExecutor : ITestExecutor
{
    public const string ExecutorKey = "script.figkey";
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "Rsu.Scan", "Rsu.Query", "Rsu.Control", "Rsu.ReleaseAll", "Rsu.SetReplyMode", "Rsu.Reset", "Rsu.DioRead", "Rsu.DioWrite", "Rsu.PwmRead", "Rsu.PwmOutput",
        "Can.Open", "Can.Close", "Can.Send", "Can.Receive", "Can.Request", "Can.ClearReceive", "Can.StartCyclic", "Can.UpdateCyclic", "Can.StopCyclic", "Can.Wake", "Can.Sleep", "CanSignal.Read",
        "NetworkSwitch.Connect", "NetworkSwitch.Disconnect", "NetworkSwitch.Execute", "NetworkSwitch.Send", "NetworkSwitch.Receive", "NetworkSwitch.Stop", "NetworkSwitch.StopAndClear",
        "NetworkSwitch.DownloadFile", "NetworkSwitch.ConfigureNetwork", "NetworkSwitch.SyncNetwork", "NetworkSwitch.SetupAutostart", "NetworkSwitch.ConfigureSystem", "NetworkSwitch.Ping", "NetworkSwitch.Iperf",
        "Visa.Connect", "Visa.Disconnect", "Visa.Query", "Visa.Write", "PowerSupply.SetVoltage", "PowerSupply.SetCurrentLimit", "PowerSupply.OutputOn", "PowerSupply.OutputOff",
        "PowerSupply.MeasureVoltage", "PowerSupply.MeasureCurrent", "Dmm.MeasureVoltage", "Dmm.MeasureCurrent", "Dmm.MeasureResistance", "Dmm.MeasureVoltageAc", "Dmm.MeasureCurrentAc",
        "Dmm.MeasureResistance4W", "Dmm.MeasureFrequency", "Dmm.MeasureCapacitance", "Dmm.MeasureTemperature", "Dmm.MeasureDiode", "Dmm.MeasureContinuity",
        "Uds.Open", "Uds.Request", "Uds.Close", "Lin.Open", "Lin.Close", "Lin.Send", "Lin.Request", "Lin.Receive",
        "Flow.Delay", "Flow.Log", "Flow.Comment", "Flow.SetVariable", "Flow.WaitUntil", "Flow.ResourceScope", "Check.Equal", "Check.Contains", "Check.Limit", "Exe.Run"
    };

    public string Key => ExecutorKey;
    public static bool Supports(string type) => Supported.Contains(type);
    public Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct) =>
        (ctx.FigKeyRun ?? throw new TestSetupException("FigKey step must execute within a sequence run context.")).ExecuteAsync(item, result, ct);
}

internal sealed partial class FigKeyRun
{
    private async Task<JsonObject> CanAsync(string type, FigKeyResource resource, string key, JsonObject p, TestResult result, CancellationToken ct)
    {
        if (type == "Can.Open") await OpenCanAsync(resource, key, ct).ConfigureAwait(false);
        else if (type == "Can.Close")
        {
            if (!_uds.Values.Any(session => session.CanKey == key) && _can.Remove(key, out var open))
                await open.DisposeAsync().ConfigureAwait(false);
        }
        else return await RequireCan(key).ExecuteAsync(type, p, result, ct).ConfigureAwait(false);
        return new JsonObject { ["resourceId"] = resource.Id };
    }

    private async Task<FigKeyCanChannel> OpenCanAsync(FigKeyResource resource, string key, CancellationToken ct)
    {
        if (_can.TryGetValue(key, out var existing)) return existing;
        // Run 的设备操作串行执行。等待本次原生打开退出后，由 Run 统一收尾。
        var session = await Task.Run(() => new FigKeyCanChannel(resource), ct).ConfigureAwait(false);
        _can.Add(key, session);
        return session;
    }

    private FigKeyCanChannel RequireCan(string key) => _can.TryGetValue(key, out var channel) ? channel
        : throw new TestSetupException($"CAN channel {key} is not open; check Can.Open.");

    private async Task<JsonObject> SignalAsync(string key, JsonObject p, TestResult result, CancellationToken ct)
    {
        var dbcPath = ResolveLocalPath(FigKeyValues.Required(p, "dbc"));
        if (!_dbcs.TryGetValue(dbcPath, out var dbc)) _dbcs.Add(dbcPath, dbc = DbcFile.Load(dbcPath));
        var messageName = FigKeyValues.Required(p, "message");
        var message = dbc.Messages.Values.FirstOrDefault(item => item.Name.Equals(messageName, StringComparison.OrdinalIgnoreCase)) ??
                      dbc.Messages.Values.FirstOrDefault(item => messageName.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                          uint.TryParse(messageName.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var id) && item.Id == id);
        var signalName = FigKeyValues.Required(p, "signal");
        if (message is null || !message.Signals.TryGetValue(signalName, out var signal))
            throw new TestSetupException($"Could not find {messageName}.{signalName} in DBC.");
        var frame = await RequireCan(key).WaitForFrameAsync(message.Id, message.Extended,
            FigKeyValues.Integer(p, "timeoutMs", 3000, 1, 3_600_000), ct).ConfigureAwait(false);
        if (!message.TryDecodeSignal(signalName, frame.Data, out var value) || !double.IsFinite(value))
            throw new InvalidDataException($"Could not decode valid signal {signalName} from CAN 0x{frame.Id:X}.");
        return Measure(result, p, signalName, value, signal.Unit);
    }

    private async Task<JsonObject> ScpiAsync(string type, FigKeyResource resource, string key, JsonObject p, TestResult result, CancellationToken ct)
    {
        IScpiSession Session() => GetOrCreate(_scpi, key, () => ScpiSessions.Create(resource.ScpiAddress()));
        async Task<string> Query(string command, string simulated)
        {
            var reply = resource.Simulated ? simulated : await Session().QueryAsync(command, ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "VISA", Request = command, Response = reply });
            return reply;
        }

        async Task Write(string command)
        {
            if (!resource.Simulated) await Session().WriteAsync(command, ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "VISA", Request = command });
        }

        if (type == "Visa.Disconnect")
        {
            if (!_outputsOn.ContainsKey(key) && _scpi.Remove(key, out var opened)) opened.Dispose();
            return [];
        }
        if (type == "Visa.Connect")
        {
            var idn = await Query("*IDN?", $"FigKey,Simulated-{resource.Type},{resource.Id},1.0").ConfigureAwait(false);
            return new JsonObject { ["resourceId"] = resource.Id, ["idn"] = idn, ["value"] = idn };
        }
        if (type == "Visa.Write")
        {
            await Write(FigKeyValues.Required(p, "command")).ConfigureAwait(false);
            return [];
        }
        if (type == "Visa.Query")
        {
            var command = FigKeyValues.Required(p, "command");
            var fixture = resource.Connection["simReplies"] is JsonObject replies ? replies.GetString(command) : "";
            if (resource.Simulated && fixture.Length == 0 && command.Equals("*IDN?", StringComparison.OrdinalIgnoreCase))
                fixture = $"FigKey,Simulated-{resource.Type},{resource.Id},1.0";
            if (resource.Simulated && fixture.Length == 0)
                throw new TestSetupException($"VISA simulation resource {resource.Id} is missing simReplies entry for command {command}.");
            var reply = await Query(command, fixture).ConfigureAwait(false);
            return new JsonObject { ["value"] = reply, ["response"] = reply };
        }

        if (type is "PowerSupply.SetVoltage" or "PowerSupply.SetCurrentLimit" or "PowerSupply.OutputOn" or "PowerSupply.OutputOff")
        {
            var off = resource.Connection.GetString("outputOffCommand", "OUTP OFF");
            if (type == "PowerSupply.OutputOn")
            {
                _outputsOn[key] = off;
                await Write(resource.Connection.GetString("outputOnCommand", "OUTP ON")).ConfigureAwait(false);
                return new JsonObject { ["value"] = true };
            }
            if (type == "PowerSupply.OutputOff")
            {
                await Write(off).ConfigureAwait(false);
                _outputsOn.Remove(key);
                return new JsonObject { ["value"] = false };
            }
            var voltage = type == "PowerSupply.SetVoltage";
            var setting = voltage ? FigKeyValues.Number(p, "voltage") :
                p["currentLimit"] is null ? FigKeyValues.Number(p, "current", 5) : FigKeyValues.Number(p, "currentLimit");
            var command = voltage ? resource.Connection.GetString("setVoltageCommand", "VOLT {0}")
                : resource.Connection.GetString("setCurrentLimitCommand", "CURR {0}");
            await Write(string.Format(CultureInfo.InvariantCulture, command, setting)).ConfigureAwait(false);
            return new JsonObject { ["value"] = setting, ["unit"] = voltage ? "V" : "A" };
        }

        var (request, unit, sample) = type switch
        {
            "PowerSupply.MeasureVoltage" => ("MEAS:VOLT?", "V", 12.0),
            "PowerSupply.MeasureCurrent" => ("MEAS:CURR?", "A", 0.2),
            "Dmm.MeasureVoltage" => ("MEAS:VOLT:DC?", "V", 12.0),
            "Dmm.MeasureCurrent" => ("MEAS:CURR:DC?", "A", 1.25),
            "Dmm.MeasureResistance" => ("MEAS:RES?", "Ω", 100.0),
            "Dmm.MeasureVoltageAc" => ("MEAS:VOLT:AC?", "V", 220.0),
            "Dmm.MeasureCurrentAc" => ("MEAS:CURR:AC?", "A", 0.8),
            "Dmm.MeasureResistance4W" => ("MEAS:FRES?", "Ω", 0.05),
            "Dmm.MeasureFrequency" => ("MEAS:FREQ?", "Hz", 1000.0),
            "Dmm.MeasureCapacitance" => ("MEAS:CAP?", "F", 0.000001),
            "Dmm.MeasureTemperature" => ("MEAS:TEMP?", "°C", 25.0),
            "Dmm.MeasureDiode" => ("MEAS:DIOD?", "V", 0.6),
            "Dmm.MeasureContinuity" => ("MEAS:CONT?", "Ω", 0.25),
            _ => throw new TestSetupException($"Unknown SCPI step {type}.")
        };
        var shunt = type == "Dmm.MeasureVoltage" && p["shuntOhms"] is not null ? FigKeyValues.Number(p, "shuntOhms") : (double?)null;
        if (shunt is <= 0) throw new TestSetupException("DMM shuntOhms must be greater than zero.");
        var fixtureKey = type switch
        {
            "Dmm.MeasureVoltage" or "PowerSupply.MeasureVoltage" => "simVoltage",
            "Dmm.MeasureCurrent" or "PowerSupply.MeasureCurrent" => "simCurrentMean",
            "Dmm.MeasureResistance" => "simResistance",
            "Dmm.MeasureVoltageAc" => "simVoltageAc",
            "Dmm.MeasureCurrentAc" => "simCurrentAc",
            "Dmm.MeasureResistance4W" => "simResistance4W",
            _ => ""
        };
        var fixtureNumber = resource.Connection["simMeasurements"] is JsonObject fixtures
            ? FigKeyValues.Number(fixtures, type, sample)
            : fixtureKey.Length == 0 ? sample : FigKeyValues.Number(resource.Connection, fixtureKey, sample);
        var response = await Query(p.GetString("command", request), fixtureNumber.ToString("R", CultureInfo.InvariantCulture)).ConfigureAwait(false);
        if (!double.TryParse(response.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var measured) || !double.IsFinite(measured))
            throw new InvalidDataException($"VISA instrument response '{response}' cannot be parsed as a finite number.");
        var values = Measure(result, p, type, shunt is double resistance ? measured / resistance : measured, shunt is null ? unit : "A");
        if (shunt is not null) values["voltage"] = measured;
        return values;
    }

    private async Task<JsonObject> LinAsync(string type, FigKeyResource resource, string key, JsonObject p, TestResult result, CancellationToken ct)
    {
        if (type == "Lin.Open")
        {
            if (!_lin.ContainsKey(key))
            {
                var adapter = new FkVciLinAdapter { Simulated = resource.Simulated };
                var (device, channel, bind) = resource.Simulated ? (0, 0, 0) : FkVciCanAdapter.ParseChannel(resource.FkVciChannel());
                var rate = FigKeyValues.Integer(resource.Connection, "bitrate", 19200, 1, 20000);
                var mode = resource.Connection.GetString("mode", "master");
                if (!mode.Equals("master", StringComparison.OrdinalIgnoreCase) && !mode.Equals("slave", StringComparison.OrdinalIgnoreCase))
                    throw new TestSetupException("LIN mode must be master or slave.");
                try { await Task.Run(() => adapter.Open(device, channel, (uint)rate, mode.Equals("master", StringComparison.OrdinalIgnoreCase), bindLocal: bind), ct).ConfigureAwait(false); }
                catch { adapter.Dispose(); throw; }
                _lin.Add(key, adapter);
            }
            return new JsonObject { ["resourceId"] = resource.Id };
        }
        if (type == "Lin.Close")
        {
            if (_lin.Remove(key, out var closed)) await Task.Run(closed.Dispose).ConfigureAwait(false);
            return [];
        }
        if (!_lin.TryGetValue(key, out var lin)) throw new TestSetupException($"LIN resource {resource.Id} is not open.");
        var len = FigKeyValues.Integer(p, "length", 8, 1, 8);
        var timeout = FigKeyValues.Integer(p, "timeoutMs", 1000, 1, 3_600_000);
        var id = p["id"] is null ? (byte?)null : (byte)FigKeyValues.Integer(p, "id", min: 0, max: 63);
        var enhanced = !p.GetString("checksum", resource.Connection.GetString("checksum", "enhanced")).Equals("classic", StringComparison.OrdinalIgnoreCase);
        if (type is "Lin.Send" or "Lin.Request")
        {
            if (id is null) throw new TestSetupException("LIN transmit or request requires an ID.");
            var data = type == "Lin.Send" ? ScriptFormat.ParseHex(p.GetString("data")) : new byte[len];
            if (data.Length > 8) throw new TestSetupException("LIN data length can be at most 8 bytes.");
            var tx = new LinFrame(id.Value, data, enhanced, type == "Lin.Request" ? FkNative.LinMsgTypeMasterRead : FkNative.LinMsgTypeMasterWrite);
            await Task.Run(() => lin.Transmit(tx), ct).ConfigureAwait(false);
            result.Raw.Add(new RawExchange { Channel = "LIN", Request = $"0x{id:X2}:{ScriptFormat.Hex(data)}" });
            if (type == "Lin.Send") return new JsonObject { ["id"] = id.Value, ["dataHex"] = Convert.ToHexString(data) };
        }
        LinFrame response;
        if (resource.Simulated && id is byte simId && resource.Connection["simResponses"] is JsonObject replies &&
            replies.GetString($"0x{simId:X2}") is { Length: > 0 } reply)
            response = new LinFrame(simId, ScriptFormat.ParseHex(reply), enhanced, FkNative.LinMsgTypeData);
        else
        {
            var clock = Stopwatch.StartNew();
            LinFrame? matched = null;
            while (clock.ElapsedMilliseconds < timeout && matched is null)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = await Task.Run(() => lin.Receive(timeoutMs: (int)Math.Clamp(timeout - clock.ElapsedMilliseconds, 1, 50)), ct).ConfigureAwait(false);
                matched = chunk.Where(frame => frame.MsgType == FkNative.LinMsgTypeData && (id is null || frame.LinId == id))
                    .Select(frame => (LinFrame?)frame).FirstOrDefault();
                if (chunk.Count == 0) await Task.Delay(2, ct).ConfigureAwait(false);
            }
            response = matched ?? throw new TimeoutException($"LIN receive timed out ({timeout} ms).");
        }
        result.Raw.Add(new RawExchange { Channel = "LIN", Response = $"0x{response.LinId:X2}:{ScriptFormat.Hex(response.Data)}" });
        if (response.Data.Length != len)
        {
            result.Status = TestStatus.Fail;
            result.Message = $"LIN response length {response.Data.Length}, expected {len}.";
        }
        return new JsonObject { ["id"] = response.LinId, ["dataHex"] = Convert.ToHexString(response.Data), ["value"] = Convert.ToHexString(response.Data) };
    }

    private async Task<JsonObject> UdsAsync(string type, FigKeyResource? resource, string key, JsonObject p, TestResult result, CancellationToken ct)
    {
        var name = p.GetString("session", "default");
        if (type == "Uds.Open")
        {
            var txId = FigKeyCanChannel.Id(p, "txId");
            var rxId = FigKeyCanChannel.Id(p, "rxId");
            var fd = p.GetBool("canFd", false);
            var extended = p.GetBool("extended", false);
            if (!extended && (txId > 0x7FF || rxId > 0x7FF))
                throw new TestSetupException("Extended UDS address requires extended=true.");
            if (_uds.Remove(name, out var old) && old.Client is not null) await old.Client.DisposeAsync().ConfigureAwait(false);
            var channel = await OpenCanAsync(resource!, key, ct).ConfigureAwait(false);
            var transport = _ctx.Simulated ? null : new IsoTpTransport(channel.Adapter, txId, rxId)
            {
                TxDataLength = fd ? 64 : 8,
                ExtendedAddressId = extended,
                FunctionalId = p["functionalId"] is null ? 0x7DF : FigKeyCanChannel.Id(p, "functionalId")
            };
            _uds.Add(name, (transport is null ? null : new UdsClient(transport), key));
            return new JsonObject { ["session"] = name };
        }
        if (type == "Uds.Close")
        {
            if (_uds.Remove(name, out var item) && item.Client is not null) await item.Client.DisposeAsync().ConfigureAwait(false);
            return [];
        }
        if (!_uds.TryGetValue(name, out var session)) throw new TestSetupException($"UDS session {name} is not open.");
        var request = ScriptFormat.ParseHex(FigKeyValues.Required(p, "request"));
        byte[] rsp;
        if (session.Client is not null) rsp = await session.Client.RequestAsync(request, ct, result.Raw).ConfigureAwait(false);
        else
        {
            rsp = _ctx.Hub.SimEcu?.Handle(request) ?? throw new TimeoutException("Simulated ECU did not respond.");
            result.Raw.Add(new RawExchange { Channel = "UDS", Request = ScriptFormat.Hex(request), Response = ScriptFormat.Hex(rsp) });
        }
        var expectation = p.GetString("expectedResponse");
        if ((rsp.Length > 0 && rsp[0] == 0x7F) || (expectation.Length > 0 && !BytePattern.Parse(expectation).Matches(rsp)))
        {
            result.Status = TestStatus.Fail;
            result.Message = $"UDS response {ScriptFormat.Hex(rsp)} does not match expected {expectation}.";
        }
        return new JsonObject { ["response"] = ScriptFormat.Hex(rsp), ["responseHex"] = Convert.ToHexString(rsp), ["value"] = ScriptFormat.Hex(rsp) };
    }

    private async Task<JsonObject> FlowAsync(string type, JsonObject step, JsonObject original, JsonObject p, TestResult result, CancellationToken ct)
    {
        switch (type)
        {
            case "Flow.Delay":
                await Task.Delay(FigKeyValues.Integer(p, p["delayMs"] is null ? "ms" : "delayMs", 0, 0, 86_400_000), ct).ConfigureAwait(false);
                break;
            case "Flow.Log":
                _ctx.Info(result.ItemId, p.GetString("message"));
                break;
            case "Flow.Comment":
                break;
            case "Flow.SetVariable":
                var name = FigKeyValues.Required(p, "name");
                var expression = original.GetString("expression");
                _variables[VariableKey(name)] = expression.Length > 0 ? _expression.Evaluate(expression) : p["value"]?.DeepClone();
                return new JsonObject { ["value"] = _variables[VariableKey(name)]?.DeepClone() };
            case "Flow.WaitUntil":
                var condition = FigKeyValues.Required(original, "expression");
                var maxWait = FigKeyValues.Integer(p, "maxWaitMs", 30000, 1, 86_400_000);
                var interval = FigKeyValues.Integer(p, "intervalMs", 50, 1, 3_600_000);
                var watch = Stopwatch.StartNew();
                while (!_expression.IsTrue(condition))
                {
                    var remaining = maxWait - watch.ElapsedMilliseconds;
                    if (remaining <= 0) throw new TimeoutException("FigKey wait condition timed out.");
                    await Task.Delay((int)Math.Min(remaining, interval), ct).ConfigureAwait(false);
                }
                break;
            case "Flow.ResourceScope":
                foreach (var sub in FigKeySequenceLoader.Array(step, "children").OfType<JsonObject>())
                {
                    var itemId = sub.GetString("id", result.ItemId);
                    var subResult = new TestResult { ItemId = itemId, Name = sub.GetString("name", itemId), Status = TestStatus.Running, StartTime = DateTime.Now };
                    await ExecuteStepAsync(sub, FigKeySequenceLoader.Object(sub, "parameters"), subResult, ct).ConfigureAwait(false);
                    result.Raw.AddRange(subResult.Raw);
                    result.Measurements.AddRange(subResult.Measurements);
                    if (subResult.Status is TestStatus.Fail or TestStatus.Error)
                    {
                        result.Status = subResult.Status == TestStatus.Error ? TestStatus.Error : result.Status == TestStatus.Error ? TestStatus.Error : TestStatus.Fail;
                        result.Message += $"{subResult.Name}：{subResult.Message}\n";
                        if (ShouldStop(sub, subResult.Status)) break;
                    }
                }
                break;
        }
        return [];
    }

    private static JsonObject Check(string type, JsonObject p, TestResult result)
    {
        if (p["value"] is null) throw new TestSetupException("Check step did not obtain a value.");
        if (type == "Check.Limit") return Measure(result, p, "Limit Check", FigKeyValues.Number(p, "value"), p.GetString("unit"));
        var measured = p.GetString("value");
        var expected = type == "Check.Equal" ? p.GetString("expected") : FigKeyValues.Required(p, "substring");
        var pass = type == "Check.Equal" ? FigKeyExpressions.Equal(p["value"], p["expected"]) : measured.Contains(expected, StringComparison.Ordinal);
        result.Measurements.Add(Measurement.Text(type, measured, expected, pass));
        return new JsonObject { ["value"] = p["value"]!.DeepClone(), ["passed"] = pass };
    }

    private static JsonObject Measure(TestResult result, JsonObject p, string label, double value, string unit)
    {
        if (!double.IsFinite(value)) throw new InvalidDataException($"{label} measured value is invalid.");
        var min = p["lowerLimit"] is null ? null : (double?)FigKeyValues.Number(p, "lowerLimit");
        var max = p["upperLimit"] is null ? null : (double?)FigKeyValues.Number(p, "upperLimit");
        if (min > max) throw new TestSetupException("FigKey lower limit is greater than upper limit.");
        result.Measurements.Add(Measurement.Number(label, value, unit, min, max));
        return new JsonObject { ["value"] = value, ["unit"] = unit };
    }

    private async Task<JsonObject> ExeAsync(JsonObject p, TestResult result, CancellationToken ct)
    {
        var path = FigKeyValues.Required(p, "exePath");
        var args = p.GetString("arguments");
        if (_ctx.Simulated)
        {
            result.Status = TestStatus.Skipped;
            result.Message = $"[SIM] External executable {Path.GetFileName(path)}.";
            return [];
        }
        var executable = ResolveLocalPath(path);
        if (!Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            throw new TestSetupException($"Sequence-specified executable not found: {executable}.");
        var psi = new ProcessStartInfo(executable, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = ScriptDirectory
        };
        using var process = Process.Start(psi) ?? throw new IOException($"Unable to start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        result.Raw.Add(new RawExchange { Channel = "EXE", Request = Path.GetFileName(path), Response = output + error });
        if (process.ExitCode != FigKeyValues.Integer(p, "successExitCode", 0))
        {
            result.Status = TestStatus.Fail;
            result.Message = $"{Path.GetFileName(path)} exited with code {process.ExitCode}.";
        }
        return new JsonObject { ["exitCode"] = process.ExitCode, ["stdout"] = output, ["stderr"] = error };
    }

    private string ResolveLocalPath(string path)
    {
        var candidate = Path.GetFullPath(path, ScriptDirectory);
        if (File.Exists(candidate) || Path.IsPathRooted(path)) return candidate;
        if (_ctx.Hub.Bench?.FilePath is { Length: > 0 } bench)
        {
            var benchPath = Path.GetFullPath(path, Path.GetDirectoryName(Path.GetFullPath(bench))!);
            if (File.Exists(benchPath)) return benchPath;
        }
        return candidate;
    }
}
