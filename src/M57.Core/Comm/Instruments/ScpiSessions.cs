using System.IO.Ports;
using System.Net;
using M57.Core.Comm.Fengke;
using M57.Core.Models;

namespace M57.Core.Comm.Instruments;

internal interface IScpiSession : IDisposable
{
    Task WriteAsync(string command, CancellationToken ct = default);
    Task<string> QueryAsync(string command, CancellationToken ct = default);
}

public static class ScpiSessions
{
    private static readonly object AliasLock = new();
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase);

    public static void RegisterNiMaxAliases(IEnumerable<NiMaxInstrumentConfig>? instruments)
    {
        lock (AliasLock)
        {
            Aliases.Clear();
            if (instruments is not null) AddAliases(Aliases, instruments);
        }
    }

    private static void AddAliases(Dictionary<string, string> aliases, IEnumerable<NiMaxInstrumentConfig> instruments)
    {
        foreach (var item in instruments)
        {
            if (item is null || !item.Enabled) continue;
            var alias = item.Alias?.Trim() ?? "";
            var resource = item.VisaResource?.Trim() ?? "";
            if (alias.Length == 0 || resource.Length == 0) continue;
            if (!string.Equals(alias, resource, StringComparison.OrdinalIgnoreCase)) aliases[alias] = resource;
        }
    }

    public static void ClearNiMaxAliases()
    {
        lock (AliasLock)
            Aliases.Clear();
    }

    public static void CloseAllVisaSessions() => VisaScpiSession.CloseAllNativeSessions();

    public static string ResolveConfiguredAddress(string? address)
    {
        lock (AliasLock)
            return ResolveAddress(address, Aliases);
    }

    internal static string ResolveDraftAddress(string? address, IEnumerable<NiMaxInstrumentConfig> instruments)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddAliases(aliases, instruments);
        return ResolveAddress(address, aliases);
    }

    private static string ResolveAddress(string? address, Dictionary<string, string> aliases)
    {
        var current = address?.Trim() ?? "";
        // 最多解析 2 跳别名映射，防止循环引用
        for (var depth = 0; depth < 2; depth++)
        {
            if (aliases.TryGetValue(current, out var mapped) ||
                (current.StartsWith("VISA:", StringComparison.OrdinalIgnoreCase) &&
                 aliases.TryGetValue(current["VISA:".Length..].Trim(), out mapped)))
                current = mapped;
            else
                break;
        }
        return current;
    }

    internal static IScpiSession Create(string? address) => CreateResolved(ResolveConfiguredAddress(address));

    internal static IScpiSession CreateResolved(string address) =>
        GetVisaResourceName(address) is { } resource ? new VisaScpiSession(resource) : new ScpiTcpClient(address);

    public static bool IsSameResource(string? first, string? second)
    {
        var resolvedFirst = ResolveConfiguredAddress(first);
        var resolvedSecond = ResolveConfiguredAddress(second);
        var firstVisa = GetVisaResourceName(resolvedFirst);
        var secondVisa = GetVisaResourceName(resolvedSecond);
        if (firstVisa is not null || secondVisa is not null)
            return string.Equals(firstVisa, secondVisa, StringComparison.OrdinalIgnoreCase);
        return string.Equals(resolvedFirst, resolvedSecond, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetVisaResourceName(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.StartsWith("VISA:", StringComparison.OrdinalIgnoreCase))
            return value["VISA:".Length..].Trim();

        // 裸 IP 地址仍由原来的 TCP 驱动处理。含双冒号的 VISA 资源保持完整交给 VISA 运行库。
        return value.Contains("::", StringComparison.Ordinal) &&
               !value.StartsWith('[') && !IPAddress.TryParse(value, out _)
            ? value
            : null;
    }
}

public static class NiMaxInstrumentManager
{
    public static IReadOnlyList<string> DiscoverResources(UtsBenchConfig? uts = null)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? res)
        {
            var trimmed = res?.Trim() ?? "";
            if (trimmed.Length > 0 && seen.Add(trimmed))
                results.Add(trimmed);
        }

        foreach (var visa in NativeVisaMessageSession.FindVisaResources("?*INSTR"))
            AddIfValid(visa);

        try
        {
            foreach (var port in SerialPort.GetPortNames().OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                AddIfValid(port);
        }
        catch
        {
            // 部分精简环境串口枚举失败时不阻塞 VISA / 配置扫描
        }

        if (uts is not null)
        {
            AddIfValid(uts.RfVisaResource);
            foreach (var inst in uts.NiMaxInstruments ?? Enumerable.Empty<NiMaxInstrumentConfig>())
            {
                var r = inst.VisaResource?.Trim() ?? "";
                if (r.Contains("::", StringComparison.Ordinal) ||
                    r.Contains(':', StringComparison.Ordinal) ||
                    r.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    r.StartsWith("Dev", StringComparison.OrdinalIgnoreCase) ||
                    r.StartsWith("VISA:", StringComparison.OrdinalIgnoreCase))
                {
                    AddIfValid(r);
                }
            }
        }

        return results;
    }

    public static async Task<string> ProbeInstrumentAsync(NiMaxInstrumentConfig item, bool simulated, CancellationToken ct = default,
        IEnumerable<NiMaxInstrumentConfig>? draftAliases = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var target = ResolveTarget(item, draftAliases);

        if (string.IsNullOrWhiteSpace(target))
        {
            item.StatusText = "Address Not Configured";
            return item.StatusText;
        }

        if (simulated)
        {
            var modelLabel = string.IsNullOrWhiteSpace(item.Model)
                ? (string.IsNullOrWhiteSpace(item.Alias) ? target : item.Alias)
                : item.Model.Trim();
            item.StatusText = $"Sim Online: {modelLabel} ({target})";
            return item.StatusText;
        }

        if (TryCheckLocalPortOrCard(target, out var nonScpiStatus))
        {
            item.StatusText = nonScpiStatus;
            return item.StatusText;
        }

        try
        {
            using var session = draftAliases is null ? ScpiSessions.Create(target) : ScpiSessions.CreateResolved(target);
            var idn = (await session.QueryAsync("*IDN?", ct).ConfigureAwait(false)).Trim();
            ApplyIdnMetadata(item, idn);
        }
        catch (Exception ex)
        {
            item.StatusText = $"Offline / Failed: {ex.Message}";
        }
        return item.StatusText;
    }

    public static async Task<string> ExecuteTestCommandAsync(
        NiMaxInstrumentConfig item,
        string command,
        bool isQuery,
        bool simulated,
        CancellationToken ct = default,
        IEnumerable<NiMaxInstrumentConfig>? draftAliases = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var cmd = command?.Trim() ?? "";
        if (cmd.Length == 0)
            throw new ArgumentException("Command cannot be empty.", nameof(command));

        var target = ResolveTarget(item, draftAliases);
        if (target.Length == 0)
            throw new InvalidOperationException("VISA / resource address is not configured.");

        if (simulated)
        {
            if (!isQuery)
            {
                item.StatusText = $"Sim Write: {cmd}";
                return $"[SIM WRITE] {cmd} -> OK";
            }

            var model = string.IsNullOrWhiteSpace(item.Model)
                ? (string.IsNullOrWhiteSpace(item.Alias) ? "SIM-INST" : item.Alias.Trim())
                : item.Model.Trim();
            var reply = cmd.ToUpperInvariant() switch
            {
                "*IDN?" => $"M57-SIM,{model},SN0001,1.0.0",
                "SYST:ERR?" or "SYST:ERR:NEXT?" => "+0,\"No error\"",
                "*OPC?" => "1",
                "OUTP?" or "OUTP:STAT?" => "1",
                "MEAS:VOLT:DC?" or "MEAS:VOLT?" => "13.8002",
                "MEAS:CURR:DC?" or "MEAS:CURR?" => "0.2450",
                "MEAS:RES?" or "MEAS:FRES?" => "99.985",
                "MEAS:TEMP?" => "25.00",
                "MEAS:FREQ?" => "1000.00",
                _ => cmd.EndsWith('?') ? $"[SIM QUERY] {cmd} -> 0" : $"[SIM] {cmd} -> OK",
            };
            item.StatusText = cmd.Equals("*IDN?", StringComparison.OrdinalIgnoreCase)
                ? $"Sim Online: {reply}"
                : $"Sim Query: {cmd}";
            return reply;
        }

        if (TryCheckLocalPortOrCard(target, out var cardStatus))
        {
            item.StatusText = cardStatus;
            return $"[Interface Check] {cardStatus}";
        }

        using var session = draftAliases is null ? ScpiSessions.Create(target) : ScpiSessions.CreateResolved(target);
        if (isQuery)
        {
            var resp = (await session.QueryAsync(cmd, ct).ConfigureAwait(false)).Trim();
            if (cmd.Equals("*IDN?", StringComparison.OrdinalIgnoreCase))
                ApplyIdnMetadata(item, resp);
            else
                item.StatusText = $"Query OK: {cmd}";
            return resp;
        }

        await session.WriteAsync(cmd, ct).ConfigureAwait(false);
        item.StatusText = $"Write OK: {cmd}";
        return "OK";
    }

    private static string ResolveTarget(NiMaxInstrumentConfig item, IEnumerable<NiMaxInstrumentConfig>? draftAliases)
    {
        var raw = string.IsNullOrWhiteSpace(item.VisaResource) ? item.Alias : item.VisaResource;
        return draftAliases is null ? ScpiSessions.ResolveConfiguredAddress(raw) : ScpiSessions.ResolveDraftAddress(raw, draftAliases);
    }

    private static bool TryCheckLocalPortOrCard(string target, out string status)
    {
        if (target.StartsWith("COM", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var ports = SerialPort.GetPortNames();
                status = ports.Contains(target, StringComparer.OrdinalIgnoreCase)
                    ? $"Serial Ready: {target}"
                    : $"Serial Disconnected: {target}";
            }
            catch (Exception ex)
            {
                status = $"Serial Probe Error: {ex.Message}";
            }
            return true;
        }

        if (target.StartsWith("FKVCI", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var parsed = FkVciCanAdapter.ParseChannel(target);
                status = $"FKVCI Valid: Dev{parsed.Device}/Ch{parsed.Channel}";
            }
            catch (Exception ex)
            {
                status = $"FKVCI Invalid: {ex.Message}";
            }
            return true;
        }

        if (target.StartsWith("Dev", StringComparison.OrdinalIgnoreCase) && !target.Contains("::", StringComparison.Ordinal))
        {
            status = $"DAQ Bound: {target}";
            return true;
        }

        status = "";
        return false;
    }

    private static void ApplyIdnMetadata(NiMaxInstrumentConfig item, string idn)
    {
        if (idn.Length == 0)
        {
            item.StatusText = "Online (*IDN? empty response)";
            return;
        }

        var parts = idn.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (string.IsNullOrWhiteSpace(item.Model))
            item.Model = parts.Length >= 2 ? $"{parts[0]} {parts[1]}".Trim() : idn;
        item.StatusText = $"Online: {idn}";
    }
}
