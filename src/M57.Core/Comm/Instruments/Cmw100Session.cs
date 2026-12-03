using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Comm.Instruments;

internal sealed partial class Cmw100Session(string address)
{
    internal const string WifiCh155FrequencyCommand = "SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000";
    private const string Generator1State = "SOURce:GPRF:GEN1:STATe";
    private const string Generator1FrequencyQuery = "SOURce:GPRF:GEN1:RFSettings:FREQuency?";
    private const string Generator1ArbStatusQuery = "SOURce:GPRF:GEN1:ARB:STATus?";

    private readonly IScpiSession _session = ScpiSessions.CreateResolved(address);
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly HashSet<string> _enabledGenerators = new(StringComparer.OrdinalIgnoreCase);

    internal string Address { get; } = address;

    [GeneratedRegex(@"^:?SOUR(?:CE)?:GPRF:GEN(?:ERATOR)?(?<instance>\d*):STAT(?:E)?\s+(?<state>ON|OFF|1|0)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneratorState();

    internal static string ResolveAddress(UtsBenchConfig config)
    {
        var configured = config.Cmw100Name?.Trim() ?? "";
        var instruments = config.NiMaxInstruments ?? [];
        var instrument = instruments.FirstOrDefault(item => string.Equals(item.Alias, "CMW100", StringComparison.OrdinalIgnoreCase));
        if (instrument is { Enabled: false })
            throw new TestSetupException("Enable CMW100 in NI-MAX instrument settings before executing a CMW100 step.");
        if (instrument?.VisaResource?.Trim() is { Length: > 0 } resource &&
            (!resource.Equals("CMW100", StringComparison.OrdinalIgnoreCase) || configured.Length == 0))
            configured = resource;
        if (configured.Length == 0 || configured.Equals("VISA:", StringComparison.OrdinalIgnoreCase))
            throw new TestSetupException("Set a CMW100 VISA resource or NI-MAX alias in the project.");

        var resolved = ScpiSessions.ResolveDraftAddress(configured, instruments);
        return resolved.Contains(':') || IPAddress.TryParse(resolved, out _) ? resolved : "VISA:" + resolved;
    }

    internal async Task<string> WriteCheckedAsync(string command, CancellationToken ct)
    {
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = GeneratorState().Match(command);
            var instance = state.Groups["instance"].Value;
            var generator = state.Success
                ? $"SOURce:GPRF:GEN{(instance.Length == 0 ? "1" : instance)}:STATe"
                : null;
            var enabling = state.Groups["state"].Value.ToUpperInvariant() is "ON" or "1";
            // Track ON before sending: a timed-out write can still have reached the instrument.
            if (generator is not null && enabling) _enabledGenerators.Add(generator);

            if (RequiresOpcSync(command))
            {
                // Synchronize ARB waveform loading with *OPC? while keeping GPRF:GEN1 state untouched
                // (matches LabVIEW sequence; toggling GEN1 OFF/ON around 80 MHz 11ac VHT causes 100% PER).
                await _session.WriteAsync(command, ct).ConfigureAwait(false);
                await RequireOperationCompletedAsync(command, ct).ConfigureAwait(false);
                await Task.Delay(150, ct).ConfigureAwait(false);
            }
            else
            {
                await _session.WriteAsync(command, ct).ConfigureAwait(false);
            }
            var reply = await _session.QueryAsync("SYST:ERR?", ct).ConfigureAwait(false);
            RequireNoError(reply, command);
            if (generator is not null && !enabling) _enabledGenerators.Remove(generator);
            return reply;
        }
        finally { _operations.Release(); }
    }

    internal static bool RequiresOpcSync(string command) =>
        command.Contains("ARB:FILE", StringComparison.OrdinalIgnoreCase);

    internal async Task<(string Reply, string Readback)> RetuneWifiCh155Async(CancellationToken ct)
    {
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var resume = _enabledGenerators.Contains(Generator1State);
            var reply = await WriteSynchronizedAsync(WifiCh155FrequencyCommand, ct).ConfigureAwait(false);
            var frequency = (await _session.QueryAsync(Generator1FrequencyQuery, ct).ConfigureAwait(false)).Trim();
            if (!double.TryParse(frequency, NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) ||
                !double.IsFinite(hz) || Math.Abs(hz - 5_775_000_000) > 1)
                throw new IOException($"CMW100 CH155 expected 5775000000 Hz, got '{frequency}'.");
            if (!resume)
                return (reply, "5775 MHz confirmed");

            await RequireGeneratorStateAsync(Generator1State, true, ct).ConfigureAwait(false);
            var segment = (await _session.QueryAsync(Generator1ArbStatusQuery, ct).ConfigureAwait(false)).Trim();
            if (segment.Equals("NAV", StringComparison.OrdinalIgnoreCase))
            {
                // Single-waveform ARB files (non-multi-segment .wv) legitimately return "NAV" for ARB:STATus?.
                var err = await _session.QueryAsync("SYST:ERR?", ct).ConfigureAwait(false);
                RequireNoError(err, Generator1ArbStatusQuery);
                return (reply, "5775 MHz, GEN1 ON, ARB single-waveform");
            }
            if (!int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) || index < 0)
                throw new IOException($"CMW100 CH155 ARB playback could not be confirmed. Segment status: '{segment}'.");
            return (reply, $"5775 MHz, GEN1 ON, ARB segment {index}");
        }
        finally { _operations.Release(); }
    }

    private async Task<string> WriteSynchronizedAsync(string command, CancellationToken ct)
    {
        await _session.WriteAsync(command, ct).ConfigureAwait(false);
        await RequireOperationCompletedAsync(command, ct).ConfigureAwait(false);
        var reply = await _session.QueryAsync("SYST:ERR?", ct).ConfigureAwait(false);
        RequireNoError(reply, command);
        return reply;
    }

    private async Task RequireOperationCompletedAsync(string command, CancellationToken ct)
    {
        var completed = (await _session.QueryAsync("*OPC?", ct).ConfigureAwait(false)).Trim();
        if (completed != "1")
            throw new IOException($"CMW100 did not confirm completion of '{command}'. *OPC? returned '{completed}'.");
    }

    private async Task RequireGeneratorStateAsync(string generator, bool enabled, CancellationToken ct = default)
    {
        var state = (await _session.QueryAsync(generator + "?", ct).ConfigureAwait(false)).Trim();
        var expected = enabled ? "ON" : "OFF";
        if (!state.Equals(expected, StringComparison.OrdinalIgnoreCase) && state != (enabled ? "1" : "0"))
            throw new IOException($"Expected {expected}, got '{state}'.");
    }

    internal async Task<string> QueryAsync(string command, CancellationToken ct)
    {
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try { return await _session.QueryAsync(command, ct).ConfigureAwait(false); }
        finally { _operations.Release(); }
    }

    internal async Task CloseAsync()
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            var errors = new List<string>();
            foreach (var generator in _enabledGenerators.ToArray())
            {
                var off = generator + " OFF";
                try
                {
                    await _session.WriteAsync(off).ConfigureAwait(false);
                    await RequireGeneratorStateAsync(generator, false).ConfigureAwait(false);
                    _enabledGenerators.Remove(generator);
                }
                catch (Exception error) { errors.Add($"{off}: {error.Message}"); }
            }
            if (errors.Count > 0)
                throw new IOException("CMW100 generator shutdown could not be confirmed. " + string.Join(" | ", errors));
        }
        finally
        {
            try { _session.Dispose(); } catch { }
            _operations.Release();
        }
    }

    private static void RequireNoError(string reply, string command)
    {
        var errorCode = reply.Split(',', 2, StringSplitOptions.TrimEntries)[0];
        if (!int.TryParse(errorCode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) || code != 0)
            throw new IOException($"CMW100 rejected '{command}'. SYST:ERR? returned '{reply}'.");
    }
}
