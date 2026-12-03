using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal enum FigKeyPhase { Setup, Main, SleepSetup, Sleep, OnFailure, Cleanup }

internal sealed class FigKeySequence(string path, JsonObject variables, JsonArray bindings, int fixtureId)
{
    private readonly Dictionary<FigKeyPhase, List<TestItemDefinition>> _phases =
        Enum.GetValues<FigKeyPhase>().ToDictionary(phase => phase, _ => new List<TestItemDefinition>());

    public string Path { get; } = path;
    public JsonObject Variables { get; } = variables;
    public JsonArray Bindings { get; } = bindings;
    public int FixtureId { get; } = fixtureId;

    public List<TestItemDefinition> Phase(FigKeyPhase phase) => _phases[phase];

    public IEnumerable<TestItemDefinition> AllItems => _phases.Values.SelectMany(items => items);
}

internal static class FigKeySequenceLoader
{
    private static readonly (string Key, FigKeyPhase Phase)[] Phases =
    [
        ("setupSteps", FigKeyPhase.Setup), ("steps", FigKeyPhase.Main),
        ("onFailureSteps", FigKeyPhase.OnFailure), ("cleanupSteps", FigKeyPhase.Cleanup),
        ("sleepSetupSteps", FigKeyPhase.SleepSetup), ("sleepSteps", FigKeyPhase.Sleep)
    ];

    public static TestScript LoadJson(string path, IReadOnlyList<ProductProfile> profiles, ProductProfile? current, TestKind? kind)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var root = JsonNode.Parse(stream, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return Load(path, root as JsonObject ?? throw new ScriptFormatException("FigKey sequence must be a JSON object."), profiles, current, kind);
        }
        catch (JsonException e)
        {
            throw new ScriptFormatException($"FigKey JSON format error (line {e.LineNumber + 1}): {e.Message}");
        }
    }

    public static TestScript Load(string path, JsonObject root, IReadOnlyList<ProductProfile> profiles, ProductProfile? current, TestKind? kind)
    {
        if (root["steps"] is not JsonArray)
            throw new ScriptFormatException("FigKey sequence is missing steps array.");
        var schema = FigKeyValues.Integer(root, "schemaVersion", 0, 0, int.MaxValue);
        if (schema > 1) throw new ScriptFormatException($"Only FigKey schemaVersion 0 or 1 is supported; file version is {schema}.");
        var model = root.GetString("productModel").Trim();
        var isSgm8397 = string.Concat(model.Where(char.IsLetterOrDigit)).Equals("SGM8397", StringComparison.OrdinalIgnoreCase);
        var profile = profiles.FirstOrDefault(p => p.Id.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                                                   p.DisplayName.Equals(model, StringComparison.OrdinalIgnoreCase))
                      ?? (isSgm8397 ? profiles.FirstOrDefault(p => p.Id == ProfileFactory.L243) ?? ProfileFactory.CreateL243() : null)
                      ?? current ?? profiles.FirstOrDefault()
                      ?? throw new ScriptFormatException("Please select an M57 engineering product before loading a FigKey sequence.");
        var kindText = root.GetString("testKind").Trim();
        TestKind testKind;
        if (kindText.Length > 0)
        {
            if (int.TryParse(kindText, out _) || !Enum.TryParse(kindText, true, out testKind))
                throw new ScriptFormatException($"Invalid FigKey sequence testKind '{kindText}'; valid values: EE / EMC / DV.");
        }
        else
        {
            testKind = isSgm8397 || Array(root, "sleepSetupSteps").Count > 0 || Array(root, "sleepSteps").Count > 0
                ? TestKind.DV : kind ?? TestKind.DV;
        }
        var plan = new FigKeySequence(System.IO.Path.GetFullPath(path), Object(root, "variables"), Array(root, "resources"),
            FigKeyValues.Integer(root, "fixtureHardwareId", 0, 0, 15));
        var sources = new Dictionary<string, (string Sheet, int Row)>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        foreach (var (key, phase) in Phases)
        {
            var steps = Array(root, key);
            for (var index = 0; index < steps.Count; index++)
            {
                var location = $"{key}[{index + 1}]";
                if (steps[index] is not JsonObject step)
                {
                    errors.Add($"{location} must be a step object.");
                    continue;
                }
                if (!ValidateStep(step, location, ids, errors)) continue;
                var id = step.GetString("id", $"{key}-{index + 1}").Trim();
                var name = step.GetString("name", step.GetString("stepType"));
                var item = new TestItemDefinition
                {
                    Id = id, Name = name, Group = phase.ToString(), Description = step.GetString("description"),
                    Category = testKind == TestKind.DV ? TestCategory.DV : TestCategory.EE,
                    Executor = FigKeyExecutor.ExecutorKey, TimeoutMs = 0,
                    Params = Object(step, "parameters"), Command = step.GetString("stepType"),
                    FigKeyStep = (JsonObject)step.DeepClone(), FigKeySequence = plan, FigKeyPhase = phase
                };
                plan.Phase(phase).Add(item);
                sources.Add(id, (key, index + 1));
            }
        }
        if (errors.Count > 0)
            throw new ScriptFormatException($"Failed to load FigKey sequence '{System.IO.Path.GetFileName(path)}'.\n{string.Join("\n", errors)}");
        if (plan.Phase(FigKeyPhase.Main).Count == 0)
            throw new ScriptFormatException("FigKey sequence has no enabled main test steps.");
        var warnings = new List<string>();
        if (model.Length > 0 && !model.Equals(profile.Id, StringComparison.OrdinalIgnoreCase) &&
            !model.Equals(profile.DisplayName, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"FigKey product model is {model}; currently using M57 engineering product {profile.DisplayName}.");
        var auxiliary = new Dictionary<string, List<TestItemDefinition>>(StringComparer.OrdinalIgnoreCase);
        foreach (var phase in new[] { FigKeyPhase.Setup, FigKeyPhase.SleepSetup, FigKeyPhase.Sleep })
            if (plan.Phase(phase).Count > 0) auxiliary.Add(phase == FigKeyPhase.Setup ? "Initial" : phase.ToString(), plan.Phase(phase));
        return new TestScript
        {
            Path = plan.Path, Name = root.GetString("name", System.IO.Path.GetFileNameWithoutExtension(path)),
            ProductId = profile.Id, TestKind = testKind, Items = plan.Phase(FigKeyPhase.Main), Groups = ["Main"],
            Sources = sources, Warnings = warnings, AuxSheets = auxiliary, IsFigKeySequence = true
        };
    }

    private static bool ValidateStep(JsonObject step, string location, HashSet<string> ids, List<string> errors)
    {
        if (!step.GetBool("enabled", true) || step.GetBool("skip", false)) return false;
        var id = step.GetString("id", location).Trim();
        var type = step.GetString("stepType");
        if (id.Length == 0 || !ids.Add(id)) errors.Add($"{location} step ID is empty or duplicated ({id}).");
        if (!FigKeyExecutor.Supports(type)) errors.Add($"{location} ({id}) unsupported step type {type}.");
        foreach (var key in new[] { "onFailureAction", "onErrorAction" })
        {
            var action = step.GetString(key, "StopSequence");
            if (action is not ("Continue" or "StopSequence")) errors.Add($"{location} ({id}) unsupported action {action}.");
        }
        var children = Array(step, "children");
        if (children.Count > 0 && type != "Flow.ResourceScope")
            errors.Add($"{location} ({id}) child steps require Flow.ResourceScope.");
        if (step.GetBool("breakpointEnabled", false))
            errors.Add($"{location} ({id}) contains a FigKey debug breakpoint; clear breakpoints in the sequence before running.");
        for (var i = 0; i < children.Count; i++)
        {
            if (children[i] is JsonObject child) ValidateStep(child, $"{location}.children[{i + 1}]", ids, errors);
            else errors.Add($"{location}.children[{i + 1}] must be a step object.");
        }
        return true;
    }

    internal static JsonObject Object(JsonObject parent, string key) =>
        parent[key] is null ? new JsonObject()
        : parent[key] is JsonObject obj ? (JsonObject)obj.DeepClone()
        : throw new ScriptFormatException($"FigKey field {key} must be a JSON object.");

    internal static JsonArray Array(JsonObject parent, string key) =>
        parent[key] is null ? new JsonArray()
        : parent[key] is JsonArray arr ? arr
        : throw new ScriptFormatException($"FigKey field {key} must be a JSON array.");
}

internal static class FigKeyValues
{
    public static int Integer(JsonObject p, string key, int? fallback = null, int min = int.MinValue, int max = int.MaxValue)
    {
        if (p[key] is null && fallback is int defaultValue) return defaultValue;
        var text = p.GetString(key).Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) &&
                hex >= min && hex <= max) return hex;
        }
        else if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                 value >= min && value <= max && value == decimal.Truncate(value))
        {
            return (int)value;
        }
        throw new TestSetupException($"FigKey parameter {key} requires an integer from {min} to {max}, got '{text}'.");
    }

    public static double Number(JsonObject p, string key, double? fallback = null)
    {
        if (p[key] is null && fallback is double defaultValue) return defaultValue;
        var text = p.GetString(key);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value : throw new TestSetupException($"FigKey parameter {key} requires a finite number, got '{text}'.");
    }

    public static string Required(JsonObject p, string key) => p.GetString(key).Trim() is { Length: > 0 } value ? value
        : throw new TestSetupException($"FigKey parameter {key} cannot be empty.");
}
