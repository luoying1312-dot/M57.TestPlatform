using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

public sealed partial class ScriptLabViewExecutor
{
    private static async Task ExecuteA2bAsync(string command, string minText, string maxText, string unitText, bool violate, TestResult result, TestContext ctx, CancellationToken ct)
    {
        const double sampleRateHz = 48_000.0;
        var minParts = minText.Split('|', StringSplitOptions.TrimEntries);
        var maxParts = maxText.Split('|', StringSplitOptions.TrimEntries);
        var unitParts = unitText.Split('|', StringSplitOptions.TrimEntries);
        string[] metricNames = ["F", "RMS", "SINAD", "THD"];
        var baseName = command.Length > 0 ? command : "A2B1";

        float[] samples;
        if (!ctx.Simulated)
        {
            var profiles = ctx.Hub.Bench?.Station(ctx.StationIndex)?.LegacyA2bProfiles;
            if (profiles is null || !profiles.TryGetValue(baseName, out var profile))
                throw new TestSetupException($"A2B '{baseName}' has no A2BConfig entry in the station hardware configuration.");
            samples = await AcquireA2bSamplesAsync(profile, ct).ConfigureAwait(false);
        }
        else
        {
            samples = LxiAiNativeClient.GenerateSineWave(violate ? 0.1 : 0.7071, frequencyHz: 1000.0, sampleRateHz: sampleRateHz, sampleCount: 4096);
        }

        var (freqHz, rms, sinadDb, thdPct) = LxiAiNativeClient.AnalyzeAudio(samples, sampleRateHz);
        double[] values = [freqHz, rms, sinadDb, thdPct];
        string[] defaultUnits = ["Hz", "Vrms", "dB", "%"];
        for (var i = 0; i < metricNames.Length; i++)
        {
            double? lo = i < minParts.Length && double.TryParse(minParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : null;
            double? hi = i < maxParts.Length && double.TryParse(maxParts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : null;
            var u = i < unitParts.Length && unitParts[i].Length > 0 ? unitParts[i] : defaultUnits[i];
            result.Measurements.Add(Measurement.Number($"{baseName}_{metricNames[i]}", values[i], u, lo, hi, format: "0.###"));
        }
        result.JudgeFromMeasurements();
    }

    /// <summary>同一本地端点上同一块板卡一次只做一次采集；不同板卡经共用套接字并行采集，见 <see cref="A2bUdpHub"/>。</summary>
    private static readonly ConcurrentDictionary<(System.Net.IPEndPoint Local, System.Net.IPAddress Board), SemaphoreSlim> A2bBoardGates = new();

    internal static async Task<float[]> AcquireA2bSamplesAsync(Bench.LegacyA2bProfile profile, CancellationToken ct, int port = 8080, int? localPort = null, int switchSettleMs = 2500)
    {
        if (!System.Net.IPAddress.TryParse(profile.ServerIp, out var serverIp))
            throw new TestSetupException($"Invalid A2B server IP '{profile.ServerIp}'.");
        var bindPort = localPort ?? port;
        var localEp = !string.IsNullOrWhiteSpace(profile.LocalIp) && System.Net.IPAddress.TryParse(profile.LocalIp, out var localIp)
            ? new System.Net.IPEndPoint(localIp, bindPort)
            : new System.Net.IPEndPoint(System.Net.IPAddress.Any, bindPort);
        var remoteEp = new System.Net.IPEndPoint(serverIp, port);
        if (bindPort == 0)
        {
            // 系统分配的临时端口只给这一次采集用，不会和其他工位共用
            using var own = A2bUdpHub.Open(localEp, serverIp);
            return await AcquireA2bSamplesCoreAsync(profile, own, remoteEp, switchSettleMs, ct).ConfigureAwait(false);
        }
        var gate = A2bBoardGates.GetOrAdd((localEp, serverIp), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var shared = A2bUdpHub.Open(localEp, serverIp);
            return await AcquireA2bSamplesCoreAsync(profile, shared, remoteEp, switchSettleMs, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<float[]> AcquireA2bSamplesCoreAsync(Bench.LegacyA2bProfile profile, A2bUdpHub.Lease udp, System.Net.IPEndPoint remoteEp, int switchSettleMs, CancellationToken ct)
    {
        // 1. Handshake: "link?" -> "linkpass"
        var linked = false;
        var linkReq = System.Text.Encoding.ASCII.GetBytes("link?");
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await udp.SendAsync(linkReq, remoteEp, ct).ConfigureAwait(false);
            var resp = await udp.ReceiveAsync(300, ct).ConfigureAwait(false);
            if (resp is not null && System.Text.Encoding.ASCII.GetString(resp).Contains("linkpass", StringComparison.OrdinalIgnoreCase))
            {
                linked = true;
                break;
            }
        }
        if (!linked) throw new IOException($"A2B board {remoteEp} did not reply 'linkpass' to 'link?'.");

        try
        {
            // 2. Optional switch command: per A2B_Test.vi ch38 vertical stack at X=473 ("switch" + Switch + "#" -> "Ok").
            var swToken = profile.Switch?.Trim() ?? "";
            if (swToken.Length > 0)
            {
                var swCommands = BuildA2bSwitchCandidates(swToken);
                var swAcked = false;
                var lastSwCmd = swCommands[0];
                var lastSwReply = "<timeout>";
                foreach (var swCmd in swCommands)
                {
                    lastSwCmd = swCmd;
                    await udp.SendAsync(System.Text.Encoding.ASCII.GetBytes(swCmd), remoteEp, ct).ConfigureAwait(false);
                    var swResp = await udp.ReceiveAsync(1200, ct).ConfigureAwait(false);
                    lastSwReply = swResp is null ? "<timeout>" : System.Text.Encoding.ASCII.GetString(swResp).Trim('\0', '\r', '\n', ' ');
                    if (swResp is not null && lastSwReply.Contains("Ok", StringComparison.OrdinalIgnoreCase))
                    {
                        swAcked = true;
                        break;
                    }
                }
                if (!swAcked)
                    throw new IOException($"A2B board {remoteEp} did not acknowledge '{lastSwCmd}' (tried: {string.Join(", ", swCommands)}; last reply: '{lastSwReply}').");
                // Per LabVIEW A2B_Test.vi subTimeDelay.vi (2.5 s) after "switchX#" -> "Ok", wait for AD2428 PLL/bus discovery lock.
                if (switchSettleMs > 0)
                    await Task.Delay(switchSettleMs, ct).ConfigureAwait(false);
            }

            // 3. Start capture and collect 48 kHz stereo-interleaved [CH1, CH2, ...] signed 32-bit PCM
            //    normalized by Int32.MaxValue. Real A2B hardware boards stream 1024-byte little-endian
            //    24-in-32 PCM packets (LSB byte == 0x00), while legacy LabVIEW captures may use big-endian
            //    with an optional 4-byte array length prefix; auto-detect endianness per stream.
            await udp.SendAsync(System.Text.Encoding.ASCII.GetBytes("start"), remoteEp, ct).ConfigureAwait(false);
            var targetSamples = Math.Max(4096, (int)Math.Ceiling(48_000.0 * Math.Max(10, profile.TimeMs) / 1000.0));
            var ch1 = new List<float>(targetSamples + 512);
            var ch2 = new List<float>(targetSamples + 512);
            var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(1500, profile.TimeMs + 1000));
            var sampleIndex = 0;
            bool? useLittleEndian = null;
            while (ch1.Count < targetSamples && DateTime.UtcNow < deadline)
            {
                var pkt = await udp.ReceiveAsync(300, ct).ConfigureAwait(false);
                if (pkt is null || pkt.Length < 4) break;
                var offset = 0;
                var sampleCount = pkt.Length / 4;
                // LabVIEW Unflatten From String (includes array size = TRUE): e.g. 548-byte packets start with 4-byte BE I32 count (136).
                if (pkt.Length >= 8)
                {
                    var declaredBe = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(pkt.AsSpan(0, 4));
                    var declaredLe = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(pkt.AsSpan(0, 4));
                    if (declaredBe > 0 && 4 + declaredBe * 4 == pkt.Length)
                    {
                        offset = 4;
                        sampleCount = declaredBe;
                    }
                    else if (declaredLe > 0 && 4 + declaredLe * 4 == pkt.Length)
                    {
                        offset = 4;
                        sampleCount = declaredLe;
                    }
                }
                useLittleEndian ??= DetectA2bLittleEndian(pkt.AsSpan(offset, sampleCount * 4));
                var le = useLittleEndian.Value;
                for (var i = 0; i < sampleCount; i++)
                {
                    var span = pkt.AsSpan(offset + i * 4, 4);
                    var raw = le
                        ? System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(span)
                        : System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(span);
                    var norm = (float)(raw / (double)int.MaxValue);
                    if ((sampleIndex++ & 1) == 0) ch1.Add(norm);
                    else ch2.Add(norm);
                }
            }
            var useCh2 = string.Equals(profile.Channel?.Trim(), "2", StringComparison.Ordinal);
            var selected = useCh2 ? ch2 : ch1;
            if (selected.Count < 16)
                throw new IOException($"A2B board {remoteEp} returned insufficient audio samples (CH1={ch1.Count}, CH2={ch2.Count}).");
            return selected.ToArray();
        }
        finally
        {
            try { await udp.SendAsync(System.Text.Encoding.ASCII.GetBytes("reset"), remoteEp, CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
    }

    internal static bool DetectA2bLittleEndian(ReadOnlySpan<byte> pcmBytes)
    {
        var count = pcmBytes.Length / 4;
        if (count < 8) return true;
        // Compute per-channel normalized first-difference roughness for LE vs BE.
        // Wrong endianness puts LSB noise into MSB, inflating step roughness by orders of magnitude.
        double leDiff = 0, leMag = 0, beDiff = 0, beMag = 0;
        double prevLe0 = 0, prevLe1 = 0, prevBe0 = 0, prevBe1 = 0;
        for (var i = 0; i < count; i++)
        {
            var s = pcmBytes.Slice(i * 4, 4);
            var vLe = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(s) / (double)int.MaxValue;
            var vBe = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(s) / (double)int.MaxValue;
            leMag += Math.Abs(vLe);
            beMag += Math.Abs(vBe);
            if (i >= 2)
            {
                if ((i & 1) == 0)
                {
                    leDiff += Math.Abs(vLe - prevLe0);
                    beDiff += Math.Abs(vBe - prevBe0);
                }
                else
                {
                    leDiff += Math.Abs(vLe - prevLe1);
                    beDiff += Math.Abs(vBe - prevBe1);
                }
            }
            if ((i & 1) == 0) { prevLe0 = vLe; prevBe0 = vBe; }
            else { prevLe1 = vLe; prevBe1 = vBe; }
        }
        var leRoughness = leDiff / (leMag + 1e-9);
        var beRoughness = beDiff / (beMag + 1e-9);
        return leRoughness <= beRoughness;
    }

    internal static string[] BuildA2bSwitchCandidates(string switchToken)
    {
        var t = switchToken.Trim();
        if (t.StartsWith("switch", StringComparison.OrdinalIgnoreCase))
            return t.EndsWith('#') ? [t] : [t + "#", t];
        // Primary: A2B_Test.vi ch38 vertical stack at X=473 ("switch" + Switch + "#")
        // Secondary: "switch#{Switch}" in case "#" is used as separator instead of terminator
        return [$"switch{t}#", $"switch#{t}"];
    }
}
