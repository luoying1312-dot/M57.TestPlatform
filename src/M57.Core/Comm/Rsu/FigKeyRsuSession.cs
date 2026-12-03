using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Comm.Rsu;

/// <summary>FigKey 的 UDP 板卡语义，与原 M57 命名继电器驱动共用帧构造和校验。</summary>
internal sealed class FigKeyRsuSession(FigKeyResource resource)
{
    private static readonly SemaphoreSlim SocketGate = new(1, 1);
    private static readonly object OutputLock = new();
    // A null owner means that the last run could not switch this output off.
    private static readonly Dictionary<(string Subnet, int Port, byte Position, byte Group, byte Pin), FigKeyRsuSession?> OutputOwners = new();
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private readonly JsonObject _cfg = resource.Connection;
    private readonly Dictionary<(byte Position, byte Group), byte[]> _dio = new();
    private readonly Dictionary<(byte Type, byte Position, byte Kind, byte Channel), byte[]> _safe = new();
    private readonly Dictionary<(byte Position, byte Group), HashSet<int>> _drivenPins = new();

    private string Subnet => _cfg.GetString("subnetPrefix", "192.168.201");
    private int Port => FigKeyValues.Integer(_cfg, "port", 8080, 1, 65535);

    // The run holds the rack I/O gate through the command and any ownership changes.
    private void ClaimOutputs(byte position, byte group, IReadOnlyList<(byte Pin, bool Energize)> pins)
    {
        if (resource.Simulated) return;
        var subnet = Subnet;
        var port = Port;
        lock (OutputLock)
        {
            foreach (var (pin, energize) in pins)
            {
                if (!OutputOwners.TryGetValue((subnet, port, position, group, pin), out var owner)) continue;
                if (owner is null && energize)
                    throw new TestSetupException($"RSU {subnet}.{position} output 0x{group:X2}/{pin} requires OFF after a failed cleanup.");
                if (owner is not null && owner != this)
                    throw new TestSetupException($"RSU {subnet}.{position} output 0x{group:X2}/{pin} is already driven by another RSU session.");
            }
            foreach (var (pin, _) in pins) OutputOwners[(subnet, port, position, group, pin)] = this;
        }
    }

    private void CompleteOutput(byte position, byte group, byte pin, bool released = true)
    {
        if (resource.Simulated) return;
        var key = (Subnet, Port, position, group, pin);
        lock (OutputLock)
        {
            if (!OutputOwners.TryGetValue(key, out var owner) || owner != this) return;
            if (released) OutputOwners.Remove(key);
            else OutputOwners[key] = null;
        }
    }

    private void CheckBoardOwnership(byte position)
    {
        if (resource.Simulated) return;
        lock (OutputLock)
            if (OutputOwners.Any(entry => entry.Key.Subnet == Subnet && entry.Key.Port == Port &&
                entry.Key.Position == position && entry.Value is not null && entry.Value != this))
                throw new TestSetupException($"RSU {Subnet}.{position} has outputs driven by another RSU session.");
    }

    public async Task<JsonObject> ExecuteAsync(string type, JsonObject p, TestResult result, CancellationToken ct)
    {
        var outputs = new JsonObject { ["resourceId"] = resource.Id };
        if (type == "Rsu.Scan")
        {
            var found = await ScanAsync(ct).ConfigureAwait(false);
            outputs["value"] = found.Count;
            outputs["boardCount"] = found.Count;
            outputs["models"] = string.Join(",", found.Select(row => Model(row.Type)));
            outputs["positions"] = new JsonArray(found.Select(row => (JsonNode?)JsonValue.Create(row.Position)).ToArray());
            outputs["ipAddresses"] = string.Join(",", found.Select(row => row.Ip));
            if (found.Count == 0) { result.Status = TestStatus.Fail; result.Message = "RSU scan completed; no boards found."; }
            return outputs;
        }

        var position = BoardByte(p, "position", resource.Simulated ? 0 : null, 31);
        var query = type == "Rsu.Query";
        var autoType = type switch { "Rsu.DioRead" or "Rsu.DioWrite" => 0xD3, "Rsu.PwmRead" => 0xD5, "Rsu.PwmOutput" => 0xD6, _ => 0xC2 };
        var board = BoardByte(p, "deviceType", resource.Simulated || query ? autoType : null);
        var wait = p.GetBool("waitForReply", _cfg.GetBool("waitForReply", true));
        byte[] request;
        switch (type)
        {
            case "Rsu.Query":
                request = LxiRsuClient.BuildBroadcastQueryFrame();
                break;
            case "Rsu.Control":
                var channel = (byte)FigKeyValues.Integer(p, "channel", min: 1, max: Channels(board));
                var value = (byte)FigKeyValues.Integer(p, "value", min: 0, max: 255);
                if (!ValidControl(board, value))
                    throw new TestSetupException($"RSU 0x{board:X2} does not support control value 0x{value:X2}.");
                request = Frame(board, position, 0xA0, 1, channel, value);
                ClaimOutputs(position, 0xA0, [(channel, value != 0)]);
                _safe[(board, position, 0xA0, channel)] = Frame(board, position, 0xA0, 1, channel, 0);
                outputs["channel"] = channel;
                outputs["controlValue"] = value;
                outputs["controlValueHex"] = $"0x{value:X2}";
                break;
            case "Rsu.ReleaseAll":
                CheckBoardOwnership(position);
                request = LxiRsuClient.BuildReleaseAllFrame((LxiCardType)board, position);
                break;
            case "Rsu.SetReplyMode":
                CheckBoardOwnership(position);
                var enabled = p.GetBool("enabled", true);
                request = LxiRsuClient.BuildReplyControlFrame((LxiCardType)board, position, enabled);
                outputs["enabled"] = enabled;
                break;
            case "Rsu.Reset":
                CheckBoardOwnership(position);
                request = LxiRsuClient.BuildHardwareResetFrame((LxiCardType)board, position);
                break;
            case "Rsu.DioRead":
            case "Rsu.DioWrite":
                if (board != 0xD3) throw new TestSetupException("DIO step requires a DIO45 (0xD3) board.");
                return await DioAsync(type == "Rsu.DioWrite", position, p, outputs, result, wait, ct).ConfigureAwait(false);
            case "Rsu.PwmRead":
                if (board != 0xD5) throw new TestSetupException("PWM input step requires a PWMI45 (0xD5) board.");
                var input = (byte)FigKeyValues.Integer(p, "channel", min: 1, max: 45);
                request = LxiRsuClient.BuildPwmiReadFrame(position, input);
                outputs["channel"] = input;
                wait = true;
                break;
            case "Rsu.PwmOutput":
                if (board != 0xD6) throw new TestSetupException("PWM output step requires a PWMO45 (0xD6) board.");
                var pwm = (byte)FigKeyValues.Integer(p, "channel", min: 1, max: 45);
                var duty = FigKeyValues.Number(p, "dutyPercent", 50);
                if (duty is < 0 or > 100) throw new TestSetupException("PWM duty cycle must be between 0 and 100.");
                var period = p["periodNs"] is null ? Math.Round(1e9 / FigKeyValues.Number(p, "frequencyHz")) : FigKeyValues.Number(p, "periodNs");
                var periodNs = UInt32(period, "periodNs", 1);
                var highNs = UInt32(FigKeyValues.Number(p, "highNs", Math.Round(periodNs * duty / 100)), "highNs", 0, periodNs);
                var phaseNs = UInt32(FigKeyValues.Number(p, "phaseNs", 0), "phaseNs");
                request = PwmFrame(position, pwm, periodNs, highNs, phaseNs, p.GetBool("phaseSync", false));
                ClaimOutputs(position, 0xA0, [(pwm, highNs != 0)]);
                _safe[(board, position, 0xA0, pwm)] = PwmFrame(position, pwm, periodNs, 0, 0, false);
                outputs["channel"] = pwm;
                outputs["highNs"] = highNs;
                outputs["phaseNs"] = phaseNs;
                outputs["periodNs"] = periodNs;
                outputs["frequencyHz"] = 1e9 / periodNs;
                outputs["dutyPercent"] = highNs * 100.0 / periodNs;
                break;
            default:
                throw new TestSetupException($"Unknown RSU step {type}.");
        }
        if (!query && Channels(board) == 0) throw new TestSetupException($"Unknown RSU board 0x{board:X2}.");
        var response = await ExchangeAsync(position, request, wait, result, ct, query ? board : null).ConfigureAwait(false);
        AddExchange(outputs, request, response);
        if (type == "Rsu.PwmRead" && response is not null)
        {
            var measurement = LxiRsuClient.ParsePwmiResponse(response);
            outputs["value"] = measurement.FrequencyHz;
            outputs["frequencyHz"] = measurement.FrequencyHz;
            outputs["dutyPercent"] = measurement.DutyPercent;
            outputs["highNs"] = measurement.HighTimeNs;
            outputs["lowNs"] = measurement.LowTimeNs;
            outputs["periodNs"] = (double)measurement.HighTimeNs + measurement.LowTimeNs;
        }
        if (type is "Rsu.ReleaseAll" or "Rsu.Reset")
        {
            foreach (var key in _safe.Keys.Where(key => key.Type == board && key.Position == position).ToArray())
                _safe.Remove(key);
            if (board == 0xD3)
                foreach (var key in _drivenPins.Keys.Where(key => key.Position == position).ToArray())
                    _drivenPins.Remove(key);
            if (!resource.Simulated)
            {
                lock (OutputLock)
                    foreach (var key in OutputOwners.Keys.Where(key => key.Subnet == Subnet && key.Port == Port && key.Position == position).ToArray())
                        OutputOwners.Remove(key);
            }
        }
        if ((type == "Rsu.Control" && request[9] == 0) ||
            (type == "Rsu.PwmOutput" && BinaryPrimitives.ReadUInt32BigEndian(request.AsSpan(13, 4)) == 0))
        {
            _safe.Remove((board, position, 0xA0, request[8]));
            CompleteOutput(position, 0xA0, request[8]);
        }
        return outputs;
    }

    private async Task<JsonObject> DioAsync(bool write, byte position, JsonObject p, JsonObject outputs, TestResult result,
        bool wait, CancellationToken ct)
    {
        var group = FigKeyValues.Integer(p, "group", 1, 1, 3);
        var code = (byte)(0xB0 + group);
        var pin = p["pin"] is null ? 0 : FigKeyValues.Integer(p, "pin", min: 1, max: 15);
        var source = p.GetString("source", "input").ToLowerInvariant();
        if (source is not ("input" or "output") && !write) throw new TestSetupException("DIO source must be input or output.");
        var output = source == "output";
        var read = output || write ? LxiRsuClient.BuildDioReadDoFrame(position, code) : LxiRsuClient.BuildDioReadDiFrame(position, code);
        var previous = (write && p["levels"] is not null) ? null
            : await ExchangeAsync(position, read, true, result, ct).ConfigureAwait(false);
        var levels = previous is null ? ParseLevels(p.GetString("levels")) : DioPayload(previous);
        if (write)
        {
            var pinKey = (position, code);
            int[] changedPins;
            if (p["levels"] is not null)
            {
                changedPins = Enumerable.Range(0, 15).ToArray();
            }
            else
            {
                if (pin == 0) throw new TestSetupException("DIO write requires levels or pin and level.");
                levels[pin - 1] = ParseLevel(FigKeyValues.Required(p, "level"));
                changedPins = [pin - 1];
            }
            var request = LxiRsuClient.BuildDioWriteDoFrame(position, code, levels);
            ClaimOutputs(position, code, changedPins.Select(index => ((byte)(index + 1), levels[index] != 0)).ToArray());
            if (!_drivenPins.TryGetValue(pinKey, out var pins)) _drivenPins[pinKey] = pins = [];
            pins.UnionWith(changedPins);
            var response = await ExchangeAsync(position, request, wait, result, ct).ConfigureAwait(false);
            AddExchange(outputs, request, response);
            foreach (var index in changedPins)
            {
                if (levels[index] != 0) continue;
                pins.Remove(index);
                CompleteOutput(position, code, (byte)(index + 1));
            }
            if (pins.Count == 0) _drivenPins.Remove(pinKey);
        }
        else AddExchange(outputs, read, previous);
        var mask = levels.Select((level, bit) => level << bit).Sum();
        outputs["group"] = group;
        outputs["source"] = write ? "output" : source;
        outputs["levels"] = new JsonArray(levels.Select(level => (JsonNode?)JsonValue.Create(level)).ToArray());
        outputs["levelsText"] = string.Concat(levels.Select(level => (char)('0' + level)));
        outputs["mask"] = mask;
        outputs["maskHex"] = $"0x{mask:X4}";
        outputs["firstPin"] = (group - 1) * 15 + 1;
        outputs["value"] = mask;
        if (pin > 0)
        {
            outputs["pin"] = pin;
            outputs["value"] = levels[pin - 1];
            outputs["level"] = levels[pin - 1];
            outputs["state"] = levels[pin - 1] != 0;
        }
        return outputs;
    }

    public async Task ReleaseAsync()
    {
        var errors = new List<Exception>();
        foreach (var entry in _safe.Reverse())
        {
            var released = false;
            try
            {
                await ExchangeAsync(entry.Key.Position, entry.Value, false, null, CancellationToken.None).ConfigureAwait(false);
                released = true;
            }
            catch (Exception error) { errors.Add(error); }
            finally { CompleteOutput(entry.Key.Position, entry.Key.Kind, entry.Key.Channel, released); }
        }
        foreach (var ((position, group), pins) in _drivenPins)
        {
            var released = false;
            try
            {
                var levels = new byte[15];
                if (pins.Count < levels.Length)
                {
                    var request = LxiRsuClient.BuildDioReadDoFrame(position, group);
                    var response = await ExchangeAsync(position, request, true, null, CancellationToken.None).ConfigureAwait(false);
                    levels = DioPayload(response!);
                }
                foreach (var pin in pins) levels[pin] = 0;
                await ExchangeAsync(position, LxiRsuClient.BuildDioWriteDoFrame(position, group, levels), false, null,
                    CancellationToken.None).ConfigureAwait(false);
                released = true;
            }
            catch (Exception error) { errors.Add(error); }
            finally { foreach (var pin in pins) CompleteOutput(position, group, (byte)(pin + 1), released); }
        }
        _drivenPins.Clear();
        _safe.Clear();
        if (errors.Count > 0) throw new AggregateException($"RSU {resource.Id} cleanup failed.", errors);
    }

    private async Task<byte[]?> ExchangeAsync(byte position, byte[] request, bool wait, TestResult? result, CancellationToken ct, byte? queriedType = null)
    {
        ct.ThrowIfCancellationRequested();
        byte[]? response;
        if (resource.Simulated)
        {
            response = Simulate(position, request, queriedType ?? 0xC2);
            if (!wait) response = null;
        }
        else
        {
            await SocketGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var udp = OpenSocket(false);
                var target = new IPEndPoint(FigKeyResource.Ipv4($"{Subnet}.{position}", "RSU board IP"), Port);
                await udp.SendAsync(request, target, ct).ConfigureAwait(false);
                response = wait ? await ReadReplyAsync(udp, target, request, position, ct).ConfigureAwait(false) : null;
            }
            finally { SocketGate.Release(); }
        }
        result?.Raw.Add(new RawExchange { Channel = "RSU", Request = Hex(request), Response = response is null ? "" : Hex(response) });
        if (request[2] != 0xFF && response is not null && LxiRsuClient.IsBoardErrorReply(response))
            throw new IOException($"RSU position {position} returned board error 0x{LxiRsuClient.BoardErrorStatus:X2}.");
        return response;
    }

    private async Task<byte[]> ReadReplyAsync(UdpClient udp, IPEndPoint target, byte[] request, byte position, CancellationToken ct)
    {
        using var responseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        responseTimeout.CancelAfter(FigKeyValues.Integer(_cfg, "commandTimeoutMs", 500, 10, 60000));
        try
        {
            while (true)
            {
                var received = await udp.ReceiveAsync(responseTimeout.Token).ConfigureAwait(false);
                if (!received.RemoteEndPoint.Equals(target)) continue;
                // 错误应答的命令字节可能被状态 0xEE 替换，不按命令 / 通道匹配，交给 ExchangeAsync 报板卡错误
                var reply = ExtractReplies(received.Buffer).FirstOrDefault(frame => frame[3] == position &&
                    (request[2] == 0xFF || (frame[2] == request[2] &&
                        ((frame[4] == request[4] && frame[8] == request[8]) || LxiRsuClient.IsBoardErrorReply(frame)))));
                if (reply is not null) return reply;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for matching response from RSU {target}.");
        }
    }

    private async Task<List<(byte Type, byte Position, string Ip)>> ScanAsync(CancellationToken ct)
    {
        if (resource.Simulated)
        {
            ct.ThrowIfCancellationRequested();
            if (_cfg["simBoards"] is JsonArray fixture)
            {
                var boards = new Dictionary<byte, byte>();
                foreach (var node in fixture)
                {
                    var entry = node as JsonObject ?? throw new TestSetupException("RSU simBoards must contain board objects.");
                    var fixturePosition = (byte)FigKeyValues.Integer(entry, "position", min: 0, max: 31);
                    var fixtureType = (byte)FigKeyValues.Integer(entry, "deviceType", min: 0, max: 255);
                    if (!boards.TryAdd(fixturePosition, fixtureType) || Channels(fixtureType) == 0)
                        throw new TestSetupException("RSU simBoards contains duplicate slots or unknown boards.");
                }
                return boards.OrderBy(pair => pair.Key).Select(pair => (pair.Value, pair.Key, $"{Subnet}.{pair.Key}")).ToList();
            }
            var position = BoardByte(_cfg, "position", 0, 31);
            return [(BoardByte(_cfg, "deviceType", 0xC2), position, $"{Subnet}.{position}")];
        }
        await SocketGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var udp = OpenSocket(true);
            var target = new IPEndPoint(FigKeyResource.Ipv4(_cfg.GetString("broadcastIp", $"{Subnet}.255"), "RSU broadcast IP"), Port);
            await udp.SendAsync(LxiRsuClient.BuildBroadcastQueryFrame(), target, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(FigKeyValues.Integer(_cfg, "scanTimeoutMs", 700, 10, 60000));
            var found = new HashSet<(byte Type, byte Position, string Ip)>();
            try
            {
                while (true)
                {
                    var received = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (received.RemoteEndPoint.Port != Port) continue;
                    foreach (var reply in ExtractReplies(received.Buffer))
                    {
                        if (reply[3] > 31 || !received.RemoteEndPoint.Address.ToString().Equals($"{Subnet}.{reply[3]}")) continue;
                        found.Add((reply[2], reply[3], received.RemoteEndPoint.Address.ToString()));
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return found.OrderBy(board => board.Position).ToList();
        }
        finally { SocketGate.Release(); }
    }

    private UdpClient OpenSocket(bool broadcast)
    {
        var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = broadcast };
        try
        {
            if (OperatingSystem.IsWindows()) udp.Client.IOControl(SioUdpConnReset, new byte[sizeof(int)], null);
            var local = FigKeyResource.Ipv4(_cfg.GetString("localIp", "0.0.0.0"), "RSU local IP");
            udp.Client.Bind(new IPEndPoint(local, FigKeyValues.Integer(_cfg, "localPort", 8080, 0, 65535)));
            return udp;
        }
        catch { udp.Dispose(); throw; }
    }

    private static IEnumerable<byte[]> ExtractReplies(byte[] datagram)
    {
        for (var offset = 0; offset + 11 <= datagram.Length; offset++)
        {
            if (datagram[offset] != 0x55 || datagram[offset + 1] != 0xAA) continue;
            var length = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(offset + 6, 2));
            if (length is < 11 or > 64 || offset + length > datagram.Length) continue;
            if (LxiRsuClient.ComputeChecksum(datagram.AsSpan(offset, length - 1)) != datagram[offset + length - 1]) continue;
            yield return datagram.AsSpan(offset, length).ToArray();
            offset += length - 1;
        }
    }

    private byte[] Simulate(byte position, byte[] request, byte queriedType)
    {
        var frame = request[2] == 0xFF ? Frame(queriedType, position, 0xFF, 1, 0, 1) : request.ToArray();
        if (request[2] == 0xD3 && request.Length == 25)
        {
            var key = (position, request[8]);
            if (request[4] == 0xA1 && request[5] == 1) _dio[key] = request[9..^1];
            else if (request[4] == 0xA1 && _dio.TryGetValue(key, out var bits)) bits.CopyTo(frame, 9);
        }
        frame[0] = 0x55;
        frame[1] = 0xAA;
        frame[^1] = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    private byte BoardByte(JsonObject p, string key, int? fallback, int max = 255) =>
        (byte)FigKeyValues.Integer(p, key, p[key] is null && _cfg[key] is not null
            ? FigKeyValues.Integer(_cfg, key, min: 0, max: max) : fallback, 0, max);

    private static byte[] Frame(byte type, byte slot, byte command, byte value, byte channel, byte data) =>
        LxiRsuClient.BuildRsuFrame((LxiCardType)type, slot, command, value, channel, data);

    private static byte[] PwmFrame(byte position, byte channel, uint period, uint high, uint phase, bool sync)
    {
        var frame = new byte[] { 0xAA, 0x55, 0xD6, position, 0xA0, sync ? (byte)2 : (byte)1, 0, 22, channel, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9, 4), period);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(13, 4), high);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(17, 4), phase);
        frame[^1] = LxiRsuClient.ComputeChecksum(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    private static void AddExchange(JsonObject p, byte[] request, byte[]? response)
    {
        p["requestHex"] = Hex(request);
        var responseHex = response is null ? "" : Hex(response);
        p["responseHex"] = responseHex;
        p["value"] = responseHex;
        if (response is null) return;
        p["deviceType"] = response[2];
        p["deviceTypeHex"] = $"0x{response[2]:X2}";
        p["position"] = response[3];
        p["command"] = response[4];
        p["data"] = response[9];
    }

    private static uint UInt32(double value, string field, uint min = 0, uint max = uint.MaxValue) =>
        value >= min && value <= max && value == Math.Floor(value) ? (uint)value
        : throw new TestSetupException($"RSU {field} must be an integer between {min} and {max}.");

    private static string Hex(byte[] data) => ScriptFormat.Hex(data);
    private static int Channels(byte type) => type switch { 0xC2 => 48, 0xC3 => 32, 0xC5 => 24, 0xC6 => 16, 0xC7 => 8, 0xC8 => 4, 0xD3 or 0xD5 or 0xD6 or 0xD7 => 45, 0xD8 => 15, _ => 0 };
    private static string Model(byte type) => type == 0xC2 ? "M48X2" : Enum.IsDefined((LxiCardType)type) ? ((LxiCardType)type).ToString() : $"0x{type:X2}";
    private static bool ValidControl(byte type, byte value) => type switch
    {
        0xC2 => value <= 2, 0xC3 => value <= 4, 0xC5 => value is 0 or 0x10 or 0x11 or 0x20 or 0x21,
        0xC6 or 0xC7 => value is 0 or 0x10 or 0x11, 0xC8 => value is 0 or 0x10, _ => false
    };
    private static byte[] DioPayload(byte[] frame) =>
        frame.Length == 25 && frame[9..^1].All(level => level <= 1) ? frame[9..^1] : throw new InvalidDataException("DIO response must contain 15 valid levels.");

    private static byte[] ParseLevels(string text)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var mask = FigKeyValues.Integer(new JsonObject { ["levels"] = text }, "levels", min: 0, max: 32767);
            return Enumerable.Range(0, 15).Select(bit => (byte)((mask >> bit) & 1)).ToArray();
        }
        var bits = text.Where(c => !char.IsWhiteSpace(c) && c is not (',' or ';' or '_')).ToArray();
        return bits.Length == 15 && bits.All(c => c is '0' or '1') ? bits.Select(c => (byte)(c - '0')).ToArray()
            : throw new TestSetupException("DIO levels must be 15 0/1 bits or a 0x bitmask.");
    }

    private static byte ParseLevel(string text) => text.ToLowerInvariant() switch
    {
        "1" or "true" or "high" or "h" => 1, "0" or "false" or "low" or "l" => 0,
        _ => (byte)FigKeyValues.Integer(new JsonObject { ["level"] = text }, "level", min: 0, max: 1)
    };
}
