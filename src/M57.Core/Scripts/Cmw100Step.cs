using System.Diagnostics;
using System.Globalization;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal sealed record Cmw100Step(string Kind, string Label, string Command, int Field, double? Min, double? Max, string Unit)
{
    private const string WifiRf1OnSheet = "WIFI_TEST";
    private const int WifiRf1OnRow = 8;
    private const string WifiRf1OnLabel = "SOUCE_RF1_ON";
    private const string WifiRf1OnCommand = "CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON";
    private const string WifiGeneratorOnCommand = "SOURce:GPRF:GEN1:STATe ON";

    internal static bool IsType(string type) =>
        type.Equals("VS_W", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("VS_D", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("VS_R", StringComparison.OrdinalIgnoreCase);

    internal static bool IsItem(TestItemDefinition item) =>
        item.Executor == ScriptFormat.LabViewExecutor && IsType(item.Params.GetString("lv_type"));

    internal static void ValidateHardwareRun(int stationCount, IEnumerable<TestItemDefinition> items, UtsBenchConfig config)
    {
        if (stationCount <= 0 || !items.Any(IsItem)) return;
        _ = Cmw100Session.ResolveAddress(config);
    }

    internal static Cmw100Step Parse(string type, string command, string min, string max, string unit)
    {
        var kind = type.ToUpperInvariant();
        var parts = command.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts.Length > (kind == "VS_R" ? 3 : 2) ||
            parts[0].Length == 0 || parts[1].Length == 0)
            throw new FormatException($"{kind} expects a label, a SCPI command and an optional VS_R result index separated by '|'.");

        var scpi = parts[1];
        if (scpi.Any(c => !char.IsAscii(c) || char.IsControl(c)) || scpi.Contains(';') ||
            scpi.Count(c => c == '"') % 2 != 0 || scpi.Count(c => c == '\'') % 2 != 0)
            throw new FormatException($"{kind} requires one ASCII SCPI command with balanced quotes.");

        var queryCount = scpi.Count(c => c == '?');
        if (queryCount != (kind == "VS_W" ? 0 : 1))
            throw new FormatException($"{kind} expects {(kind == "VS_W" ? "a SCPI write" : "one SCPI query")}.");

        // CMW replies begin with reliability at index 0. The legacy result index is zero-based.
        var field = 1;
        if (parts.Length == 3 &&
            (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out field) || field < 0))
            throw new FormatException("VS_R result index must be a nonnegative zero-based integer.");

        var low = kind == "VS_R" ? ParseLimit(min, "lower") : null;
        var high = kind == "VS_R" ? ParseLimit(max, "upper") : null;
        if (low > high)
            throw new FormatException("VS_R lower limit exceeds the upper limit.");
        return new(kind, parts[0], scpi, field, low, high, unit);
    }

    internal async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.Simulated)
        {
            var value = Min is { } min && Max is { } max ? min / 2 + max / 2 : Min ?? Max ?? 0;
            if (ctx.Hub.SimulateFailure?.Invoke(item) == true)
            {
                result.Measurements.Add(Measurement.Text(Label, "Simulated instrument failure", null, false));
                result.JudgeFromMeasurements();
                return;
            }
            if (Kind == "VS_R") result.Measurements.Add(Measurement.Number(Label, value, Unit, Min, Max));
            else result.Measurements.Add(Measurement.Text(Label, Kind == "VS_D" ? "RDY (simulated)" : "Write accepted (simulated)", null, true));
            result.JudgeFromMeasurements("CMW100 simulation");
            return;
        }

        var instrument = ctx.Hub.RequireCmw100(ctx.Project.Uts);
        var clock = Stopwatch.StartNew();
        if (Kind == "VS_W")
        {
            if (IsWifiCh155Frequency(item))
            {
                var (reply, readback) = await instrument.RetuneWifiCh155Async(ct).ConfigureAwait(false);
                AddExchange(result, Command, reply, clock);
                result.Measurements.Add(Measurement.Text(Label, readback, null, true));
            }
            else
            {
                var response = await instrument.WriteCheckedAsync(Command, ct).ConfigureAwait(false);
                AddExchange(result, Command, response, clock);
                if (ShouldEnableWifiGenerator(item))
                {
                    var genOnResponse = await instrument.WriteCheckedAsync(WifiGeneratorOnCommand, ct).ConfigureAwait(false);
                    AddExchange(result, WifiGeneratorOnCommand, genOnResponse, clock);
                }
                result.Measurements.Add(Measurement.Text(Label, "SCPI write accepted", null, true));
            }
        }
        else if (Kind == "VS_D")
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                while (true)
                {
                    var response = await instrument.QueryAsync(Command, deadline.Token).ConfigureAwait(false);
                    AddExchange(result, Command, response, clock);
                    var state = response.Split(',', 2, StringSplitOptions.TrimEntries)[0].Trim('"', '\'');
                    if (state.Equals("RDY", StringComparison.OrdinalIgnoreCase)) break;
                    if (!state.Equals("RUN", StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"CMW100 did not have a running or ready measurement. State: '{response}'.");
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("CMW100 did not reach RDY within 12 seconds.");
            }
            result.Measurements.Add(Measurement.Text(Label, "RDY", "RDY", true));
        }
        else
        {
            var response = await instrument.QueryAsync(Command, ct).ConfigureAwait(false);
            AddExchange(result, Command, response, clock);
            var fields = response.Split(',', StringSplitOptions.TrimEntries);
            if (!int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var reliability) ||
                (reliability != 0 && reliability != 8))
                throw new IOException($"CMW100 returned an invalid measurement reliability value '{fields[0]}'.");
            if (Field >= fields.Length || !double.TryParse(fields[Field], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                || !double.IsFinite(value) || Math.Abs(value) >= 9.9e37)
                throw new IOException($"CMW100 result field {Field} is missing or does not contain a valid measurement.");
            result.Measurements.Add(Measurement.Number(Label, value, Unit, Min, Max));
        }
        result.JudgeFromMeasurements();
    }

    internal bool ShouldEnableWifiGenerator(TestItemDefinition item) =>
        Kind == "VS_W" &&
        Label.Equals(WifiRf1OnLabel, StringComparison.OrdinalIgnoreCase) &&
        Command.Equals(WifiRf1OnCommand, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetString("src_sheet").Equals(WifiRf1OnSheet, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetInt("src_row", 0) == WifiRf1OnRow;

    private bool IsWifiCh155Frequency(TestItemDefinition item) =>
        Label.Equals("WLAN_RX_Cfg_CH155", StringComparison.OrdinalIgnoreCase) &&
        Command.Equals(Cmw100Session.WifiCh155FrequencyCommand, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetString("src_sheet").Equals(WifiRf1OnSheet, StringComparison.OrdinalIgnoreCase) &&
        item.Params.GetInt("src_row", 0) == 18;

    private static double? ParseLimit(string text, string name)
    {
        if (string.IsNullOrWhiteSpace(text) || text == "/") return null;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            return value;
        throw new FormatException($"VS_R {name} limit must be a finite number. Found '{text}'.");
    }

    private static void AddExchange(TestResult result, string command, string response, Stopwatch clock)
    {
        result.Raw.Add(new RawExchange { Channel = "CMW100", Request = command, Response = response, ElapsedMs = clock.Elapsed.TotalMilliseconds });
        clock.Restart();
    }
}
