using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal sealed class FigKeyCanChannel : IAsyncDisposable
{
    private readonly FigKeyResource _resource;
    private readonly Channel<CanFrame> _received = CreateQueue();
    private readonly Dictionary<uint, Cyclic> _cyclic = new();
    private Action<CanFrame>? _replyListener;
    private Exception? _cyclicError;

    public ICanAdapter Adapter { get; }

    public FigKeyCanChannel(FigKeyResource resource)
    {
        _resource = resource;
        var config = resource.Simulated
            ? new CanBusConfig()
            : resource.CanConfig();
        Adapter = resource.Simulated ? new SimulatedCanAdapter() : resource.Protocol == "FKVCI" ? new FkVciCanAdapter() : new PcanAdapter();
        try { Adapter.Open(config); }
        catch { Adapter.Dispose(); throw; }
        Adapter.FrameReceived += OnFrame;
    }

    private static Channel<CanFrame> CreateQueue() => Channel.CreateBounded<CanFrame>(new BoundedChannelOptions(4096)
    {
        FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
    });

    private void OnFrame(CanFrame frame)
    {
        _received.Writer.TryWrite(frame);
        Volatile.Read(ref _replyListener)?.Invoke(frame);
    }

    public async Task<JsonObject> ExecuteAsync(string type, JsonObject p, TestResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (type is not ("Can.StopCyclic" or "Can.Sleep") && Volatile.Read(ref _cyclicError) is { } error)
            throw new IOException("CAN cyclic transmission aborted.", error);
        var outputs = new JsonObject { ["resourceId"] = _resource.Id };
        switch (type)
        {
            case "Can.Send":
                return FrameOutputs(Send(ParseFrame(p), result));
            case "Can.Receive":
                return Judge(await ReceiveAsync(_received, OptionalId(p, "filterId"), p, ct).ConfigureAwait(false), p, result);
            case "Can.Request":
                var tx = ParseFrame(p);
                var responseId = Id(p, "responseId");
                var response = CreateQueue();
                Volatile.Write(ref _replyListener, frame =>
                {
                    if (frame.Id == responseId) response.Writer.TryWrite(frame);
                });
                try
                {
                    Send(tx, result);
                    return Judge(await ReceiveAsync(response, responseId, p, ct).ConfigureAwait(false), p, result);
                }
                finally { Volatile.Write(ref _replyListener, null); }
            case "Can.ClearReceive":
                ClearReceive();
                break;
            case "Can.StartCyclic":
                var cyclicFrame = ParseFrame(p);
                await StartAsync(cyclicFrame, p, ct).ConfigureAwait(false);
                return FrameOutputs(cyclicFrame);
            case "Can.UpdateCyclic":
                var updatedId = Id(p, "id");
                if (!_cyclic.TryGetValue(updatedId, out var running) || running.Task.IsCompleted)
                    throw new TestSetupException($"CAN cyclic frame 0x{updatedId:X} is not running.");
                var data = Bytes(p.GetString("data"));
                if (data.Length != running.Data.Length) throw new TestSetupException("Data length must remain consistent when updating a cyclic frame.");
                Volatile.Write(ref running.Data, data);
                outputs["dataHex"] = Convert.ToHexString(data);
                outputs["value"] = Convert.ToHexString(data);
                break;
            case "Can.StopCyclic":
                var stopped = await StopAsync(OptionalId(p, "id")).ConfigureAwait(false);
                outputs["sentCount"] = stopped;
                outputs["value"] = stopped;
                break;
            case "Can.Wake":
                return await WakeAsync(p, result, ct).ConfigureAwait(false);
            case "Can.Sleep":
                return await SleepAsync(p, result, ct).ConfigureAwait(false);
            default:
                throw new TestSetupException($"Unknown CAN step {type}.");
        }
        return outputs;
    }

    public async Task<CanFrame> WaitForFrameAsync(uint id, bool extended, int timeoutMs, CancellationToken ct) =>
        await ReceiveAsync(_received, id, new JsonObject { ["timeoutMs"] = timeoutMs, ["filterExtended"] = extended }, ct).ConfigureAwait(false);

    private CanFrame Send(CanFrame frame, TestResult? result)
    {
        if (_resource.Connection.GetBool("listenOnly", false)) throw new TestSetupException("Listen-only CAN resource cannot transmit.");
        Adapter.Send(frame);
        if (result is not null)
            result.Raw.Add(new RawExchange { Channel = "CAN", Request = $"{frame.Id:X}:{ScriptFormat.Hex(frame.Data)}", TxCanId = frame.Id });
        if (_resource.Simulated && _resource.Connection["simResponses"] is JsonObject replies)
        {
            var pair = replies.FirstOrDefault(pair => ParseId(pair.Key) == frame.Id);
            if (pair.Value is JsonObject reply)
            {
                var configured = (JsonObject)reply.DeepClone();
                configured["canFd"] ??= frame.Fd;
                configured["brs"] ??= frame.Fd && frame.Brs && configured.GetBool("canFd", false);
                OnFrame(ParseFrame(configured));
            }
        }
        return frame;
    }

    private void ClearReceive() { while (_received.Reader.TryRead(out _)) { } }

    private static async Task<CanFrame> ReceiveAsync(Channel<CanFrame> queue, uint? id, JsonObject p, CancellationToken ct)
    {
        var duration = FigKeyValues.Integer(p, "timeoutMs", 3000, 1, 3_600_000);
        var extended = Flag(p, "filterExtended");
        var remote = Flag(p, "filterRemote");
        var fd = Flag(p, "filterCanFd");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(duration);
        try
        {
            while (true)
            {
                var frame = await queue.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                if ((id is null || frame.Id == id) && (extended is null || frame.Extended == extended) &&
                    (remote is null || frame.Remote == remote) && (fd is null || frame.Fd == fd))
                    return frame;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"CAN timed out waiting for matching frame ({duration} ms).");
        }
    }

    private static JsonObject Judge(CanFrame frame, JsonObject p, TestResult result)
    {
        var expected = Bytes(p.GetString("expectedData"));
        var mask = Bytes(p.GetString("expectedMask"));
        if (mask.Length != 0 && mask.Length != expected.Length)
            throw new TestSetupException("CAN expectedMask length must match expectedData.");
        var length = FigKeyValues.Integer(p, "length", 0, 0, 64);
        var match = (length == 0 || frame.Data.Length == length) &&
                    (expected.Length == 0 || (frame.Data.Length == expected.Length &&
                     expected.Select((value, i) => (value ^ frame.Data[i]) & (mask.Length > 0 ? mask[i] : 255)).All(diff => diff == 0)));
        result.Raw.Add(new RawExchange { Channel = "CAN", Response = $"{frame.Id:X}:{ScriptFormat.Hex(frame.Data)}", RxCanId = frame.Id });
        if (!match)
        {
            result.Status = TestStatus.Fail;
            result.Message = $"CAN response does not match length, data, or mask criteria (0x{frame.Id:X} {ScriptFormat.Hex(frame.Data)}).";
        }
        return FrameOutputs(frame);
    }

    private static JsonObject FrameOutputs(CanFrame frame) => new()
    {
        ["id"] = frame.Id, ["idHex"] = $"0x{frame.Id:X}", ["extended"] = frame.Extended, ["canFd"] = frame.Fd,
        ["brs"] = frame.Brs, ["remote"] = frame.Remote, ["length"] = frame.Data.Length,
        ["dlc"] = frame.Remote ? frame.RemoteDlc : CanFd.LengthToDlc(frame.Data.Length),
        ["dataHex"] = Convert.ToHexString(frame.Data), ["value"] = Convert.ToHexString(frame.Data)
    };

    private static CanFrame ParseFrame(JsonObject p)
    {
        var id = Id(p, "id");
        var data = Bytes(p.GetString("data"));
        var extended = p.GetBool("extended", false);
        var fd = p.GetBool("canFd", false);
        var brs = p.GetBool("brs", false);
        var remote = p.GetBool("remote", false);
        var remoteDlc = FigKeyValues.Integer(p, "remoteDlc", 0, 0, 8);
        if ((!extended && id > 0x7FF) || (brs && !fd) || (remote && (fd || data.Length != 0)) ||
            data.Length > (fd ? 64 : 8) || (fd && CanFd.RoundUp(data.Length) != data.Length))
            throw new TestSetupException($"CAN 0x{id:X} ID, frame flags, or data length does not conform to Classic CAN / CAN FD format.");
        return new CanFrame(id, data, extended, fd, brs, remote, remoteDlc);
    }

    public static uint Id(JsonObject p, string key)
    {
        if (p[key].TryGetNumber(out var number))
        {
            if (number is >= 0 and <= 0x1FFFFFFF && number == Math.Truncate(number)) return (uint)number;
            throw new TestSetupException($"CAN parameter {key} must be a 29-bit non-negative integer.");
        }
        return ParseId(FigKeyValues.Required(p, key));
    }
    private static byte[] Bytes(string value) => string.IsNullOrWhiteSpace(value) ? [] : ScriptFormat.ParseHex(value);
    private static uint? OptionalId(JsonObject p, string key) => string.IsNullOrWhiteSpace(p.GetString(key)) ? null : Id(p, key);
    private static uint ParseId(string text)
    {
        text = text.Trim();
        var parsed = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            : uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
              uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
        return parsed && value <= 0x1FFFFFFF
            ? value : throw new TestSetupException($"CAN ID '{text}' exceeds 29 bits or is invalid.");
    }

    private static bool? Flag(JsonObject p, string key) => p[key] is null ? null
        : bool.TryParse(p.GetString(key), out var value) ? value : throw new TestSetupException($"{key} must be true or false.");

    private async Task StartAsync(CanFrame frame, JsonObject p, CancellationToken ct, int afterBurst = 0)
    {
        if (frame.Remote) throw new TestSetupException("CAN cyclic send requires a data frame.");
        var period = FigKeyValues.Integer(p, "periodMs", 100, 1, 60000);
        var count = FigKeyValues.Integer(p, "count", 0, 0);
        var payload = CyclicPayload.Create(frame.Data.Length, p);
        await StopAsync(frame.Id).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var state = new Cyclic(frame.Data);
        state.Task = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(period));
                do
                {
                    state.Cancel.Token.ThrowIfCancellationRequested();
                    Send(frame with { Data = payload.Next(Volatile.Read(ref state.Data), state.Sent + afterBurst) }, null);
                    state.Sent++;
                } while ((count == 0 || state.Sent < count) && await timer.WaitForNextTickAsync(state.Cancel.Token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (state.Cancel.IsCancellationRequested) { }
            catch (Exception error) { Volatile.Write(ref _cyclicError, error); }
        });
        _cyclic.Add(frame.Id, state);
    }

    private sealed record CyclicPayload(int Counter, int CounterBits, int ChecksumByte, string ChecksumType, int DataId)
    {
        public static CyclicPayload Create(int length, JsonObject p)
        {
            var counter = FigKeyValues.Integer(p, "counterByte", -1, -1, length - 1);
            var bits = FigKeyValues.Integer(p, "counterBits", 8, 1, 8);
            var checksum = FigKeyValues.Integer(p, "checksumByte", -1, -1, length - 1);
            var type = p.GetString("checksumType", "CRC8_SAEJ1850").Trim().ToUpperInvariant();
            if (checksum >= 0 && (checksum == counter || type is not ("CRC8_SAEJ1850" or "CRC8" or "J1850" or "CRC8_8H2F" or "8H2F" or "SUM" or "SUM8" or "XOR" or "XOR8")))
                throw new TestSetupException("CAN cyclic frame checksum position or checksumType is unsupported.");
            return new CyclicPayload(counter, bits, checksum, type, FigKeyValues.Integer(p, "dataId", -1, -1, ushort.MaxValue));
        }

        public byte[] Next(byte[] source, int sent)
        {
            var payload = (byte[])source.Clone();
            if (Counter >= 0)
            {
                var mask = (1 << CounterBits) - 1;
                payload[Counter] = (byte)((payload[Counter] & ~mask) | (sent & mask));
            }
            if (ChecksumByte >= 0) payload[ChecksumByte] = Checksum(payload, ChecksumByte, ChecksumType, DataId);
            return payload;
        }
    }

    private static byte Checksum(byte[] payload, int skip, string type, int dataId)
    {
        var data = payload.Where((_, index) => index != skip);
        if (dataId >= 0) data = new byte[] { (byte)dataId, (byte)(dataId >> 8) }.Concat(data);
        if (type is "SUM" or "SUM8") return (byte)data.Sum(value => (int)value);
        if (type is "XOR" or "XOR8") return data.Aggregate((byte)0, (crc, value) => (byte)(crc ^ value));
        var polynomial = type is "CRC8_8H2F" or "8H2F" ? 0x2F : 0x1D;
        var result = 0xFF;
        foreach (var value in data)
        {
            result ^= value;
            for (var bit = 0; bit < 8; bit++) result = ((result << 1) ^ ((result & 0x80) == 0 ? 0 : polynomial)) & 0xFF;
        }
        return (byte)(result ^ 0xFF);
    }

    private async Task<JsonObject> WakeAsync(JsonObject p, TestResult result, CancellationToken ct)
    {
        if (p["data"] is null) p["data"] = "0000000000000000";
        var frame = ParseFrame(p);
        if (frame.Remote) throw new TestSetupException("CAN wakeup requires a data frame.");
        var burst = FigKeyValues.Integer(p, "burstCount", 1, 1, 10000);
        var interval = FigKeyValues.Integer(p, "burstIntervalMs", 10, 0, 60000);
        var period = FigKeyValues.Integer(p, "periodMs", 100, 0, 60000);
        var payload = CyclicPayload.Create(frame.Data.Length, p);
        var replyId = OptionalId(p, "responseId");
        var reply = new TaskCompletionSource<(CanFrame Frame, long Time)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _replyListener, received =>
        {
            if (received.Id == replyId) reply.TrySetResult((received, Stopwatch.GetTimestamp()));
        });
        var start = Stopwatch.GetTimestamp();
        try
        {
            for (var i = 0; i < burst; i++)
            {
                ct.ThrowIfCancellationRequested();
                Send(frame with { Data = payload.Next(frame.Data, i) }, result);
                if (i + 1 < burst) await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            if (period > 0) await StartAsync(frame, p, ct, afterBurst: burst).ConfigureAwait(false);
            var outputs = new JsonObject { ["sentCount"] = burst };
            if (replyId is not null)
            {
                var timeout = FigKeyValues.Integer(p, "responseTimeoutMs", 2000, 1, 3_600_000);
                var found = await reply.Task.WaitAsync(TimeSpan.FromMilliseconds(timeout), ct).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start, found.Time).TotalMilliseconds;
                var limit = FigKeyValues.Integer(p, "maxWakeTimeMs", 0, 0);
                outputs["wakeTimeMs"] = elapsed;
                outputs["value"] = elapsed;
                outputs["dataHex"] = Convert.ToHexString(found.Frame.Data);
                result.Measurements.Add(Measurement.Number("CAN Wake Time", elapsed, "ms", 0, limit > 0 ? limit : null));
            }
            return outputs;
        }
        finally { Volatile.Write(ref _replyListener, null); }
    }

    private async Task<JsonObject> SleepAsync(JsonObject p, TestResult result, CancellationToken ct)
    {
        var sent = await StopAsync(null).ConfigureAwait(false);
        var silent = FigKeyValues.Integer(p, "silentMs", 500, 0, 3_600_000);
        var timeout = FigKeyValues.Integer(p, "sleepTimeoutMs", 5000, 1, 3_600_000);
        var monitor = OptionalId(p, "monitorId");
        var limit = FigKeyValues.Integer(p, "maxSleepTimeMs", 0, 0);
        ClearReceive();
        var elapsed = Stopwatch.StartNew();
        var last = 0L;
        var frames = 0;
        while (silent > 0 && elapsed.ElapsedMilliseconds - last < silent)
        {
            var remaining = Math.Min(timeout - elapsed.ElapsedMilliseconds, silent - (elapsed.ElapsedMilliseconds - last));
            if (remaining < 1) break;
            try
            {
                await ReceiveAsync(_received, monitor, new JsonObject { ["timeoutMs"] = remaining }, ct).ConfigureAwait(false);
                last = elapsed.ElapsedMilliseconds;
                frames++;
            }
            catch (TimeoutException) { break; }
        }
        if (elapsed.ElapsedMilliseconds - last + 1 < silent || (limit > 0 && last > limit))
        {
            result.Status = TestStatus.Fail;
            result.Message = "Bus silence was not confirmed within timeout after stopping cyclic CAN transmission.";
        }
        return new JsonObject { ["sleepTimeMs"] = last, ["value"] = last, ["framesAfterStop"] = frames, ["sentCount"] = sent };
    }

    private async Task<int> StopAsync(uint? id)
    {
        var sent = 0;
        var entries = _cyclic.Where(pair => id is null || pair.Key == id).ToArray();
        foreach (var pair in entries) pair.Value.Cancel.Cancel();
        foreach (var pair in entries)
        {
            await pair.Value.Task.ConfigureAwait(false);
            sent += pair.Value.Sent;
            pair.Value.Cancel.Dispose();
            _cyclic.Remove(pair.Key);
        }
        if (Interlocked.Exchange(ref _cyclicError, null) is { } error)
            throw new IOException("CAN cyclic send failed.", error);
        return sent;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(null).ConfigureAwait(false); }
        finally
        {
            Adapter.FrameReceived -= OnFrame;
            Adapter.Dispose();
        }
    }

    private sealed class Cyclic(byte[] data)
    {
        public readonly CancellationTokenSource Cancel = new();
        public byte[] Data = data;
        public Task Task = Task.CompletedTask;
        public int Sent;
    }

    private sealed class SimulatedCanAdapter : ICanAdapter
    {
        public string Name => "FigKey simulation";
        public bool IsOpen { get; private set; }
        // 应答由配置好的 simResponses 投递到当前序列接收队列。
        public event Action<CanFrame>? FrameReceived { add { } remove { } }
        public void Open(CanBusConfig config) => IsOpen = true;
        public void Close() => IsOpen = false;
        public void Send(CanFrame frame)
        {
            if (!IsOpen) throw new InvalidOperationException("Simulated CAN channel is closed.");
        }
        public void Dispose() => Close();
    }
}
