using System.Text.Json;
using M57.Core.Comm.Fengke;
using M57.Core.Models;

namespace M57.Core.Bench;

internal static class LegacyCcuHardware
{
    /// <summary>丰柯 FKVCI UDS 服务的功能请求 CAN ID 默认值（fkvciapi.h FkVciSetUdsConfig：--funcId，默认 7DF）。</summary>
    internal const int DefaultFunctionalId = 0x7DF;

    public static void ApplyMappings(BenchConfig bench, string path)
    {
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var rows = file.RootElement.GetProperty("DutConfig_Array").EnumerateArray().ToDictionary(
            row => row.GetProperty("Dut Selection").GetInt32());
        if (rows.Count != TestProject.StationCount ||
            Enumerable.Range(0, TestProject.StationCount).Any(index => !rows.ContainsKey(index)))
            throw new InvalidDataException("Legacy CCU hardware configuration must contain DUT indexes 0 through 5.");

        while (bench.Stations.Count < TestProject.StationCount)
            bench.Stations.Add(new StationBenchConfig());

        int? bitrate = null, dataBitrate = null;
        var usedChannels = new HashSet<(int Device, int Channel, int BindLocal)>();
        foreach (var index in Enumerable.Range(0, TestProject.StationCount))
        {
            var source = rows[index].GetProperty("CANConfig").EnumerateArray().ToArray();
            var binding = bench.Stations[index] ??= new StationBenchConfig();
            string[] names = ["CANFD1", "CANFD2", "DCAN"];
            var routes = new List<string>(names.Length);
            foreach (var name in names)
            {
                var matches = source.Where(row => row.GetProperty("CAN_Name").GetString() == name).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException($"Module {index + 1} must have exactly one {name} route.");
                var row = matches[0];
                var channel = row.GetProperty("Channel").GetInt32();
                var endpoint = row.GetProperty("DeviceIP").GetString()!.Split('/', StringSplitOptions.TrimEntries);
                if (endpoint.Length is < 1 or > 2 || !System.Net.IPAddress.TryParse(endpoint[0], out var ip) ||
                    ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || endpoint.Length == 2 && endpoint[1].Length == 0)
                    throw new InvalidDataException($"Invalid FKVCI endpoint for {name} on Module {index + 1}.");
                var route = $"FKVCI:{endpoint[0]}:{channel}{(endpoint.Length == 2 ? ":" + endpoint[1] : "")}";
                if (!usedChannels.Add(FkVciCanAdapter.ParseChannel(route)))
                    throw new InvalidDataException($"Duplicate FKVCI channel for {name} on Module {index + 1}.");
                routes.Add(route);

                var rates = row.GetProperty("CAN_ChannelConfig");
                var rowBitrate = rates.GetProperty("baudRate").GetInt32();
                var rowDataBitrate = rates.GetProperty("dataBaudRate").GetInt32();
                bitrate ??= rowBitrate;
                dataBitrate ??= rowDataBitrate;
                if (rowBitrate <= 0 || rowDataBitrate <= 0 || rowBitrate != bitrate || rowDataBitrate != dataBitrate)
                    throw new InvalidDataException("The legacy configuration uses incompatible CAN bitrates.");
                if (name != "DCAN") continue;
                var diag = row.GetProperty("UDS Parameter");
                var uds = diag.GetProperty("UDS Config").GetProperty("UDS");
                var node = new UdsNodeConfig
                {
                    Confirmed = diag.GetProperty("UDS Open?").GetBoolean(),
                    Description = "LabVIEW DCAN(U)",
                    CanChannel = routes.Count,
                    RequestId = uds.GetProperty("reqId").GetInt32(),
                    ResponseId = uds.GetProperty("resId").GetInt32(),
                    // "udsId out" 是 FkVciCreateUdsService 返回的服务实例句柄（1～100），不是 CAN ID。
                    // LabVIEW 配置里没有功能寻址 ID 时沿用丰柯库的默认值 --funcId 7DF
                    FunctionalId = uds.TryGetProperty("funcId", out var funcId) ? funcId.GetInt32() : DefaultFunctionalId,
                    TxDataLength = uds.GetProperty("FillSize").GetInt32(),
                    CanType = uds.GetProperty("type").GetInt32(),
                    Padding = uds.GetProperty("FillByte").GetInt32(),
                    StMinMs = uds.GetProperty("STmin").GetInt32(),
                    P2ClientMs = uds.GetProperty("TimeoutDiagCom").GetInt32(),
                    P2StarClientMs = uds.GetProperty("TimeoutPending").GetInt32(),
                    NBsMs = uds.GetProperty("TimeoutFC(Bs)").GetInt32(),
                    NCrMs = uds.GetProperty("TimeoutCF(Cr)").GetInt32()
                };
                if (!node.IsUsable || node.Padding is < 0 or > 255 || node.StMinMs is < 0 or > 127 ||
                    node.RequestId > 0x1FFFFFFF || node.ResponseId > 0x1FFFFFFF ||
                    node.FunctionalId is < 0 or > 0x1FFFFFFF || node.P2ClientMs <= 0 || node.P2StarClientMs <= 0 ||
                    node.NBsMs <= 0 || node.NCrMs <= 0)
                    throw new InvalidDataException($"Invalid legacy DCAN(U) configuration for Module {index + 1}.");
                binding.LegacyDcan = node;
            }
            binding.CanChannels = routes.Concat(binding.CanChannels.Skip(routes.Count)).ToList();
            var linRoutes = new Dictionary<int, LegacyLinChannelConfig>();
            foreach (var row in source)
            {
                var lin = row.GetProperty("LINConfig");
                var name = lin.GetProperty("LINName").GetString();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!name.StartsWith("LIN", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(3), out var channel) ||
                    channel is < 1 or > 4 || lin.GetProperty("LINIndex").GetInt32() is not (0 or 1))
                    throw new InvalidDataException($"Invalid LIN route '{name}' for Module {index + 1}.");
                var endpoint = row.GetProperty("DeviceIP").GetString()!.Split('/', StringSplitOptions.TrimEntries);
                var line = lin.GetProperty("LINIndex").GetInt32();
                var address = $"FKVCI:{endpoint[0]}:{line}{(endpoint.Length == 2 ? ":" + endpoint[1] : "")}";
                _ = FkVciCanAdapter.ParseChannel(address);
                var baud = lin.GetProperty("BaudRate").GetUInt32();
                var mode = lin.GetProperty("Mode").GetInt32();
                if (baud == 0 || mode is not (0 or 1) || !linRoutes.TryAdd(channel, new(address, baud, mode == 0)))
                    throw new InvalidDataException($"Invalid or duplicate LIN configuration '{name}' for Module {index + 1}.");
            }
            if (linRoutes.Values.Select(route => route.Address).Distinct().Count() != linRoutes.Count)
                throw new InvalidDataException($"Module {index + 1} has overlapping LIN routes.");
            binding.LegacyLinChannels = linRoutes;
            if (binding.DmcManual is { } dmc)
            {
                dmc.CanRelays = ReadCanRelays(rows[index], dmc);
                dmc.NamedRelays = ReadNamedRelays(rows[index], dmc);
                dmc.PwmOutputs = ReadPwmOutputs(rows[index]);
                dmc.RfSwitchLines = ReadRfSwitchLines(rows[index]);
            }
            binding.LegacyLvdsCards = ReadLvdsCards(rows[index], index);
            binding.LegacyLxiAi = ReadLxiAiProfiles(rows[index]);
            binding.LegacyA2bProfiles = ReadA2bProfiles(rows[index]);
            binding.LegacySwitchEndpoints = ReadSwitchEndpoints(rows[index]);
        }
        bench.CanBitrate = bitrate!.Value;
        bench.CanDataBitrate = dataBitrate!.Value;
    }

    private static Dictionary<string, DmcCanRelay> ReadCanRelays(JsonElement dut, DmcManualConfig dmc)
    {
        var result = new Dictionary<string, DmcCanRelay>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("DMCConfig", out var groups)) return result;
        foreach (var row in groups.EnumerateArray().SelectMany(group => group.GetProperty("Resource Mapping").EnumerateArray()))
        {
            const string can1 = "CAN1-Suspended_";
            const string can2 = "CAN2-Suspended_";
            var name = row[0].GetString() ?? "";
            var bus = name.StartsWith(can1, StringComparison.Ordinal) ? 1 :
                name.StartsWith(can2, StringComparison.Ordinal) ? 2 : 0;
            if (bus == 0) continue;
            var route = row[1].GetString()?.Split('/', StringSplitOptions.TrimEntries);
            if (route is not { Length: 3 } || !route[0].Equals(dmc.Port, StringComparison.OrdinalIgnoreCase) ||
                !route[1].StartsWith("ID", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[1].AsSpan(2), out var board) || board != dmc.ModuleId ||
                !route[2].StartsWith("Line", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[2].AsSpan(4), out var line) || line is < 0 or >= 48)
                continue;
            var key = name[can1.Length..];
            if (!result.TryAdd(key, new DmcCanRelay(bus, line + 1)))
                throw new InvalidDataException($"Duplicate legacy CAN relay '{key}' on DMC module {board}.");
        }
        return result;
    }

    private static Dictionary<string, int> ReadNamedRelays(JsonElement dut, DmcManualConfig dmc)
    {
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("DMCConfig", out var groups)) return result;
        foreach (var row in groups.EnumerateArray().SelectMany(group => group.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = row[0].GetString() ?? "";
            if (name.Length == 0 ||
                name.StartsWith("CAN1-Suspended_", StringComparison.Ordinal) ||
                name.StartsWith("CAN2-Suspended_", StringComparison.Ordinal))
                continue;
            var route = row[1].GetString()?.Split('/', StringSplitOptions.TrimEntries);
            if (route is not { Length: 3 } || !route[0].Equals(dmc.Port, StringComparison.OrdinalIgnoreCase) ||
                !route[1].StartsWith("ID", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[1].AsSpan(2), out var board) || board != dmc.ModuleId ||
                !route[2].StartsWith("Line", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[2].AsSpan(4), out var line) || line is < 0 or >= 48)
                continue;
            result.TryAdd(name, line + 1);
        }
        return result;
    }

    private static Dictionary<string, DmcPwmOutput> ReadPwmOutputs(JsonElement dut)
    {
        var result = new Dictionary<string, DmcPwmOutput>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("DMCConfig", out var groups)) return result;
        foreach (var row in groups.EnumerateArray().SelectMany(group => group.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = (row[0].GetString() ?? "").Trim();
            if (name.Length == 0 || !name.Contains("PWM", StringComparison.OrdinalIgnoreCase))
                continue;
            var route = row[1].GetString()?.Split('/', StringSplitOptions.TrimEntries);
            if (route is not { Length: 3 } ||
                !route[0].StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                !route[1].StartsWith("ID", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[1].AsSpan(2), out var board) || board is < 0 or > 15 ||
                !route[2].StartsWith("Line", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[2].AsSpan(4), out var line) || line is < 0 or >= 48)
                continue;
            result.TryAdd(name, new DmcPwmOutput(route[0].ToUpperInvariant(), board, line + 1));
        }
        return result;
    }

    private static List<DmcRemoteRelayOp> ReadRfSwitchLines(JsonElement dut)
    {
        var result = new List<DmcRemoteRelayOp>();
        if (!dut.TryGetProperty("DMCConfig", out var groups)) return result;
        foreach (var row in groups.EnumerateArray().SelectMany(group => group.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = (row[0].GetString() ?? "").Trim();
            var raw = (row[1].GetString() ?? "").Trim();
            if (!name.StartsWith("SP6T", StringComparison.OrdinalIgnoreCase) || !raw.Contains("::", StringComparison.Ordinal))
                continue;
            var sep = raw.IndexOf("::", StringComparison.Ordinal);
            var route = raw[..sep].Split('/', StringSplitOptions.TrimEntries);
            var stateText = raw[(sep + 2)..].Trim();
            if (route is not { Length: 3 } ||
                !route[0].StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                !route[1].StartsWith("ID", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[1].AsSpan(2), out var board) || board is < 0 or > 15 ||
                !route[2].StartsWith("Line", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(route[2].AsSpan(4), out var line) || line is < 0 or >= 48 ||
                stateText is not ("0" or "1"))
                continue;
            result.Add(new DmcRemoteRelayOp(name, route[0].ToUpperInvariant(), board, line + 1, stateText == "1"));
        }
        return result;
    }

    private static Dictionary<string, string> ReadSwitchEndpoints(JsonElement dut)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("SwitchConfig", out var groups)) return result;
        var list = groups.ValueKind == JsonValueKind.Array
            ? groups.EnumerateArray().ToArray()
            : [groups];
        foreach (var row in list.SelectMany(g => g.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = (row[0].GetString() ?? "").Trim();
            var value = (row[1].GetString() ?? "").Trim();
            if (name.Length > 0 && value.Length > 0)
                result[name] = value;
        }
        return result;
    }

    private static List<LegacyLvdsCardConfig> ReadLvdsCards(JsonElement dut, int index)
    {
        var cards = new SortedDictionary<int, LegacyLvdsCardConfig>();
        var rows = dut.GetProperty("LVDSConfig").EnumerateArray()
            .SelectMany(config => config.GetProperty("Resource Mapping").EnumerateArray());
        foreach (var row in rows)
        {
            var address = row[1].GetString()!.Split('/', StringSplitOptions.TrimEntries);
            if (address.Length != 3 || !TryIpv4(address[0], out var local) || !TryIpv4(address[1], out var server) ||
                !int.TryParse(address[2], out var channel) || channel is < 1 or > 3 ||
                !int.TryParse(row[2].GetString(), out var card) || card < 0)
                throw new InvalidDataException($"Invalid LVDS route on Module {index + 1}.");
            var value = new LegacyLvdsCardConfig(local, server);
            if (cards.TryGetValue(card, out var existing) && existing != value)
                throw new InvalidDataException($"Conflicting LVDS route for card {card} on Module {index + 1}.");
            cards[card] = value;
        }
        if (cards.Count != 3 || cards.Values.Select(card => card.ServerIp).Distinct().Count() != 3)
            throw new InvalidDataException($"Module {index + 1} must have three distinct LVDS cards.");
        return cards.Values.ToList();
    }

    private static Dictionary<string, LegacyLxiAiProfile> ReadLxiAiProfiles(JsonElement dut)
    {
        var result = new Dictionary<string, LegacyLxiAiProfile>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("LXI_AIConfig", out var groups)) return result;
        var list = groups.ValueKind == JsonValueKind.Array
            ? groups.EnumerateArray().ToArray()
            : [groups];
        foreach (var row in list.SelectMany(g => g.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = (row[0].GetString() ?? "").Trim();
            var spec = (row[1].GetString() ?? "").Trim();
            if (name.Length == 0 || spec.Length == 0) continue;

            var serverIp = "";
            var localIp = "";
            var rate = 1000;
            var range = 3;
            var samples = 100;
            var mode = 0;
            var sampleCh = "";
            var tests = Array.Empty<string>();
            var aliases = Array.Empty<string>();

            foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = part.IndexOf(':');
                if (colon <= 0) continue;
                var key = part[..colon].Trim();
                var val = part[(colon + 1)..].Trim();
                switch (key.ToUpperInvariant())
                {
                    case "IP":
                        var tokens = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length > 0) serverIp = tokens[0];
                        for (var i = 1; i < tokens.Length - 1; i++)
                        {
                            if (tokens[i].Equals("--localIp", StringComparison.OrdinalIgnoreCase))
                                localIp = tokens[i + 1];
                        }
                        break;
                    case "RATE": int.TryParse(val, out rate); break;
                    case "RANGE": int.TryParse(val, out range); break;
                    case "SAMPLES": int.TryParse(val, out samples); break;
                    case "MODE": int.TryParse(val, out mode); break;
                    case "SAMPLE_CH": sampleCh = val; break;
                    case "TEST": tests = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                    case "ALIAS": aliases = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                }
            }
            if (serverIp.Length > 0 && sampleCh.Length > 0)
                result[name] = new LegacyLxiAiProfile(name, serverIp, localIp, rate, range, samples, mode, sampleCh, tests, aliases);
        }
        return result;
    }

    private static Dictionary<string, LegacyA2bProfile> ReadA2bProfiles(JsonElement dut)
    {
        var result = new Dictionary<string, LegacyA2bProfile>(StringComparer.OrdinalIgnoreCase);
        if (!dut.TryGetProperty("A2BConfig", out var groups)) return result;
        var list = groups.ValueKind == JsonValueKind.Array
            ? groups.EnumerateArray().ToArray()
            : [groups];
        foreach (var row in list.SelectMany(g => g.GetProperty("Resource Mapping").EnumerateArray()))
        {
            var name = (row[0].GetString() ?? "").Trim();
            var spec = (row[1].GetString() ?? "").Trim();
            if (name.Length == 0 || spec.Length == 0) continue;

            var serverIp = "";
            var localIp = "";
            var sw = "";
            var ch = "1";
            var timeMs = 10;
            var tests = Array.Empty<string>();
            var alias = name;

            foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var colon = part.IndexOf(':');
                if (colon <= 0) continue;
                var key = part[..colon].Trim();
                var val = part[(colon + 1)..].Trim();
                switch (key.ToUpperInvariant())
                {
                    case "IP":
                        var tokens = val.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length > 0) serverIp = tokens[0];
                        for (var i = 1; i < tokens.Length - 1; i++)
                        {
                            if (tokens[i].Equals("--localIp", StringComparison.OrdinalIgnoreCase))
                                localIp = tokens[i + 1];
                        }
                        break;
                    case "SWITCH": sw = val; break;
                    case "CH": ch = val; break;
                    case "TIMEMS": int.TryParse(val, out timeMs); break;
                    case "TEST": tests = val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                    case "ALIAS": if (val.Length > 0) alias = val; break;
                }
            }
            if (serverIp.Length > 0)
                result[name] = new LegacyA2bProfile(name, serverIp, localIp, sw, ch, Math.Max(10, timeMs), tests, alias);
        }
        return result;
    }

    private static bool TryIpv4(string text, out string value)
    {
        if (System.Net.IPAddress.TryParse(text, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            value = ip.ToString();
            return true;
        }
        value = "";
        return false;
    }
}
