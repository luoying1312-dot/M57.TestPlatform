using System.Globalization;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal static class RigolDsg815LfStep
{
    private static readonly SemaphoreSlim SharedGate = new(1, 1);

    internal static async Task ExecuteAsync(TestContext ctx, TestItemDefinition item, TestResult result, CancellationToken ct)
    {
        const string preset = "SINE, 1000 Hz, 1 V, ON";
        if (ctx.Simulated)
        {
            result.Measurements.Add(Measurement.Text("DSG815 LF", $"{preset} (simulated)", preset,
                ctx.Hub.SimulateFailure?.Invoke(item) != true));
            result.JudgeFromMeasurements();
            return;
        }

        var config = ctx.Project.Uts;
        var instruments = config.NiMaxInstruments ?? [];
        var entry = instruments.FirstOrDefault(value => string.Equals(value.Alias, "DSG815", StringComparison.OrdinalIgnoreCase));
        if (entry is { Enabled: false })
            throw new TestSetupException("Enable DSG815 in NI-MAX instrument settings.");
        var configured = config.Dsg815Name?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
            throw new TestSetupException("Configure the DSG815 VISA resource for LF output.");
        var address = ScpiSessions.ResolveDraftAddress(configured, instruments);
        if (!address.Contains(':') && !System.Net.IPAddress.TryParse(address, out _))
            address = "VISA:" + address;

        await SharedGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var instrument = ScpiSessions.CreateResolved(address);
            async Task<string> ReadAsync(string command)
            {
                var response = await instrument.QueryAsync(command, ct).ConfigureAwait(false);
                result.Raw.Add(new RawExchange { Time = DateTime.Now, Channel = "DSG815 LF", Request = command, Response = response });
                return response.Trim();
            }

            var identity = (await ReadAsync("*IDN?").ConfigureAwait(false)).Split(',');
            if (identity.Length < 2 || !identity[0].StartsWith("Rigol", StringComparison.OrdinalIgnoreCase) ||
                !identity[1].Trim().Equals("DSG815", StringComparison.OrdinalIgnoreCase))
                throw new TestSetupException("LF requires the verified RIGOL DSG815 instrument.");

            async Task<bool> ConfirmAsync() =>
                (await ReadAsync(":LFO:SHAP?").ConfigureAwait(false)).Equals("SINE", StringComparison.OrdinalIgnoreCase) &&
                Math.Abs(ParseFrequency(await ReadAsync(":LFO:FREQ?").ConfigureAwait(false)) - 1000) <= 0.1 &&
                double.TryParse(await ReadAsync(":LFO:LEV?").ConfigureAwait(false), NumberStyles.Float, CultureInfo.InvariantCulture, out var volts) &&
                Math.Abs(volts - 1) <= 0.01 &&
                (await ReadAsync(":LFO:STAT?").ConfigureAwait(false)) is "1" or "ON";

            if (!await ConfirmAsync().ConfigureAwait(false))
            {
                foreach (var command in new[] { ":LFO:SHAP SINE", ":LFO:FREQ 1000Hz", ":LFO:LEV 1", ":LFO:STAT ON" })
                {
                    await instrument.WriteAsync(command, ct).ConfigureAwait(false);
                    result.Raw.Add(new RawExchange { Time = DateTime.Now, Channel = "DSG815 LF", Request = command });
                }
                if (!await ConfirmAsync().ConfigureAwait(false))
                    throw new IOException("DSG815 LF did not confirm sine, 1 kHz, 1 V and output ON.");
            }
        }
        finally { SharedGate.Release(); }

        result.Measurements.Add(Measurement.Text("DSG815 LF", preset, preset, true));
        result.JudgeFromMeasurements();
    }

    internal static async Task ExecuteRfModeAsync(string lvType, string command, TestContext ctx, TestItemDefinition item, TestResult result, CancellationToken ct)
    {
        var mode = lvType.Trim().ToUpperInvariant();
        if (ctx.Simulated)
        {
            var simVal = mode == "FM_F" ? $"{command} MHz (simulated)" : $"{mode} (simulated)";
            result.Measurements.Add(Measurement.Text($"DSG815 {mode}", simVal, null, ctx.Hub.SimulateFailure?.Invoke(item) != true));
            result.JudgeFromMeasurements();
            return;
        }

        var config = ctx.Project.Uts;
        var instruments = config.NiMaxInstruments ?? [];
        var entry = instruments.FirstOrDefault(value => string.Equals(value.Alias, "DSG815", StringComparison.OrdinalIgnoreCase));
        if (entry is { Enabled: false })
            throw new TestSetupException("Enable DSG815 in NI-MAX instrument settings.");
        var configured = config.Dsg815Name?.Trim();
        if (string.IsNullOrWhiteSpace(configured))
            throw new TestSetupException($"Configure the DSG815 VISA resource for {mode}.");
        var address = ScpiSessions.ResolveDraftAddress(configured, instruments);
        if (!address.Contains(':') && !System.Net.IPAddress.TryParse(address, out _))
            address = "VISA:" + address;

        string summary;
        await SharedGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var instrument = ScpiSessions.CreateResolved(address);
            async Task WriteAsync(string scpi)
            {
                await instrument.WriteAsync(scpi, ct).ConfigureAwait(false);
                result.Raw.Add(new RawExchange { Time = DateTime.Now, Channel = $"DSG815 {mode}", Request = scpi });
            }
            async Task<string> ReadAsync(string scpi)
            {
                var resp = (await instrument.QueryAsync(scpi, ct).ConfigureAwait(false)).Trim();
                result.Raw.Add(new RawExchange { Time = DateTime.Now, Channel = $"DSG815 {mode}", Request = scpi, Response = resp });
                return resp;
            }

            var idn = (await ReadAsync("*IDN?").ConfigureAwait(false)).Split(',');
            if (idn.Length < 2 || !idn[0].StartsWith("Rigol", StringComparison.OrdinalIgnoreCase) ||
                !idn[1].Trim().Equals("DSG815", StringComparison.OrdinalIgnoreCase))
                throw new TestSetupException($"{mode} requires the verified RIGOL DSG815 instrument.");

            switch (mode)
            {
                case "RF_OFF":
                    foreach (var scpi in new[] { ":OUTP OFF", ":MOD:STAT OFF", ":AM:STAT OFF", ":FM:STAT OFF" })
                        await WriteAsync(scpi).ConfigureAwait(false);
                    summary = "RF OFF";
                    break;
                case "AM":
                    foreach (var scpi in new[] { ":FM:STAT OFF", ":FREQ 990kHz", ":LEV -55", ":AM:SOUR INT", ":AM:FREQ 1900Hz", ":AM:DEPT 80", ":AM:STAT ON", ":MOD:STAT ON", ":OUTP ON" })
                        await WriteAsync(scpi).ConfigureAwait(false);
                    summary = "AM 990kHz, -55dBm, 1900Hz 80%, ON";
                    break;
                case "FM":
                    foreach (var scpi in new[] { ":AM:STAT OFF", ":LEV -55", ":FM:SOUR INT", ":FM:FREQ 900Hz", ":FM:DEV 75kHz", ":FM:STAT ON", ":MOD:STAT ON", ":OUTP ON" })
                        await WriteAsync(scpi).ConfigureAwait(false);
                    summary = "FM -55dBm, 900Hz 75kHz, ON";
                    break;
                case "FM_F":
                    if (!double.TryParse(command.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) || !double.IsFinite(mhz) || mhz <= 0)
                        throw new TestSetupException($"Invalid FM_F frequency '{command}'.");
                    await WriteAsync(FormattableString.Invariant($":FREQ {mhz:0.###}MHz")).ConfigureAwait(false);
                    await WriteAsync(":OUTP ON").ConfigureAwait(false);
                    summary = FormattableString.Invariant($"FM {mhz:0.###} MHz");
                    break;
                default:
                    throw new TestSetupException($"Unsupported DSG815 RF step type '{lvType}'.");
            }
        }
        finally { SharedGate.Release(); }

        result.Measurements.Add(Measurement.Text($"DSG815 {mode}", summary, null, true));
        result.JudgeFromMeasurements();
    }

    internal static double ParseFrequency(string response)
    {
        var text = string.Concat(response.Where(c => !char.IsWhiteSpace(c)));
        var scale = 1.0;
        if (text.EndsWith("kHz", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^3];
            scale = 1000;
        }
        else if (text.EndsWith("Hz", StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^2];
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value * scale : double.NaN;
    }
}
