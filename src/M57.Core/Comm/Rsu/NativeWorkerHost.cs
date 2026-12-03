using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using M57.Core.Bench;
using M57.Core.Comm.Fengke;

namespace M57.Core.Comm.Rsu;

/// <summary>
/// Out-of-process stdio JSON worker for Fengke native DLLs (LXI_AI / LVDS) whose bundled
/// common_api.dll / Qt5Core.dll conflict with fkvci.dll in the main process.
/// </summary>
public static class NativeWorkerHost
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string lpPathName);

    /// <summary>
    /// 应答行的前缀。原生库和 worker 共用 stdout，库自己打印的内容也会出现在这里；
    /// 主进程只把带这个前缀的行当作应答，其余的当作日志。
    /// </summary>
    internal const string ResponseMarker = "@@M57-NATIVE-WORKER@@";

    /// <summary>请求与应答的编码（两端一致，路径里有中文时也不会乱码）。</summary>
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static Task<int> RunAsync(string kind) => Task.FromResult(Run(kind));

    /// <summary>关闭主进程启动的所有原生隔离子进程（应用退出时调用）。</summary>
    public static void ShutdownAllWorkers() => NativeWorkerProxy.DisposeAllWorkers();

    /// <summary>
    /// 逐行处理请求直到 stdin 关闭。读写都是同步的：和原来 Console.In / Console.Out 的行为一样，
    /// 所有原生调用都在同一个线程上执行（原生库内部的 Qt 对象有线程归属）。
    /// </summary>
    private static int Run(string kind)
    {
        var libName = kind.ToLowerInvariant() switch
        {
            "lxi" => FkNative.LxiAliasLib,
            "lvds" => FkNative.LvdsAliasLib,
            "nwswitch" => FkNative.SwitchLib,
            "doip" => FkNative.DoIpLib,
            _ => ""
        };
        if (libName.Length == 0) return 2;

        var dllPath = FkNative.LibraryPath(libName);
        var dir = Path.GetDirectoryName(dllPath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            SetDllDirectory(dir);

        using var input = new StreamReader(Console.OpenStandardInput(), Utf8);
        using var output = Console.OpenStandardOutput();
        // 托管代码里的 Console 输出改到 stderr，stdout 只写应答
        Console.SetOut(Console.Error);

        while (input.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            JsonObject resp;
            JsonNode? seq = null;
            try
            {
                var req = JsonNode.Parse(line)?.AsObject()
                    ?? throw new InvalidDataException("Invalid JSON request.");
                seq = req["seq"]?.DeepClone();
                resp = kind.ToLowerInvariant() switch
                {
                    "lxi" => HandleLxi(req),
                    "lvds" => HandleLvds(req),
                    "nwswitch" => HandleNwSwitch(req),
                    "doip" => HandleDoIp(req),
                    _ => throw new InvalidOperationException($"Unsupported worker kind '{kind}'.")
                };
            }
            catch (Exception ex)
            {
                resp = new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = $"{ex.GetType().Name}: {ex.Message}"
                };
            }
            if (seq is not null) resp["seq"] = seq;
            // 整行一次写出，减少与原生库输出交错的机会
            output.Write(Utf8.GetBytes(ResponseMarker + resp.ToJsonString() + "\n"));
            output.Flush();
        }
        return 0;
    }

    private static JsonObject HandleLxi(JsonObject req)
    {
        var op = req["op"]?.GetValue<string>() ?? "acquire";
        var profile = req["profile"].Deserialize<LegacyLxiAiProfile>()
            ?? throw new InvalidDataException("Missing LXI_AI profile.");
        var channels = LxiAiNativeClient.AcquireChannelsDirect(profile);
        if (op.Equals("acquire_pps", StringComparison.OrdinalIgnoreCase))
        {
            var ch = channels.Length > 0 ? channels[0] : Array.Empty<float>();
            var (periodUs, dutyPct) = LxiAiNativeClient.AnalyzePps(ch, profile.RateHz);
            return new JsonObject
            {
                ["ok"] = true,
                ["period_us"] = periodUs,
                ["duty_pct"] = dutyPct
            };
        }
        var arr = new JsonArray();
        foreach (var ch in channels)
        {
            var chArr = new JsonArray();
            foreach (var v in ch) chArr.Add(v);
            arr.Add(chArr);
        }
        return new JsonObject { ["ok"] = true, ["channels"] = arr };
    }

    private static JsonObject HandleLvds(JsonObject req)
    {
        var op = req["op"]?.GetValue<string>() ?? "";
        switch (op)
        {
            case "connect":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsConnect(req["params"]?.GetValue<string>() ?? "") };
            case "disconnect":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsDisconnect(req["id"]?.GetValue<int>() ?? -1) };
            case "is_connected":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsIsConnected(req["id"]?.GetValue<int>() ?? -1) };
            case "set_statistics_pixel":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsSetStatisticsPixel(req["id"]?.GetValue<int>() ?? -1, req["channel"]?.GetValue<int>() ?? 0, req["rgb"]?.GetValue<uint>() ?? 0) };
            case "set_ignored_pixel":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsSetIgnoredPixel(req["id"]?.GetValue<int>() ?? -1, req["channel"]?.GetValue<int>() ?? 0, req["rgb"]?.GetValue<uint>() ?? 0) };
            case "set_compare_area":
                return new JsonObject
                {
                    ["ok"] = true,
                    ["value"] = LvdsNativeClient.LvdsSetCompareArea(
                        req["id"]?.GetValue<int>() ?? -1,
                        req["channel"]?.GetValue<int>() ?? 0,
                        req["start_x"]?.GetValue<uint>() ?? 0,
                        req["end_x"]?.GetValue<uint>() ?? 0,
                        req["start_y"]?.GetValue<uint>() ?? 0,
                        req["end_y"]?.GetValue<uint>() ?? 0)
                };
            case "set_error_pixel_threshold":
            {
                var supported = LvdsNativeClient.TrySetErrorPixelCountThreshold(
                    req["id"]?.GetValue<int>() ?? -1,
                    req["channel"]?.GetValue<int>() ?? 0,
                    req["threshold"]?.GetValue<uint>() ?? 0,
                    out var rc);
                return new JsonObject { ["ok"] = true, ["supported"] = supported, ["value"] = rc };
            }
            case "get_poc_voltages":
            {
                var count = Math.Clamp(req["count"]?.GetValue<int>() ?? 4, 1, 16);
                var supported = LvdsNativeClient.TryGetPocVoltages(req["id"]?.GetValue<int>() ?? -1, count, out var volts, out var rc);
                var arr = new JsonArray();
                foreach (var v in volts) arr.Add(v);
                return new JsonObject { ["ok"] = true, ["supported"] = supported, ["value"] = rc, ["voltages"] = arr };
            }
            case "get_error_count":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsGetChannelErrorRecordCount(req["id"]?.GetValue<int>() ?? -1, req["channel"]?.GetValue<int>() ?? 0) };
            case "start_comp":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsStartComparison(req["id"]?.GetValue<int>() ?? -1, req["params"]?.GetValue<string>() ?? "") };
            case "stop_comp":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsStopComparison(req["id"]?.GetValue<int>() ?? -1) };
            case "stop_channel_comp":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsStopChannelComparison(req["id"]?.GetValue<int>() ?? -1, req["channel"]?.GetValue<int>() ?? 0) };
            case "capture_image":
                return new JsonObject { ["ok"] = true, ["value"] = LvdsNativeClient.LvdsCaptureImage(req["id"]?.GetValue<int>() ?? -1, req["params"]?.GetValue<string>() ?? "") };
            case "get_status":
            {
                var rc = LvdsNativeClient.LvdsGetImageCompareStatus(req["id"]?.GetValue<int>() ?? -1, req["channel"]?.GetValue<int>() ?? 0, out var status);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["value"] = rc,
                    ["status_code"] = status.StatusCode,
                    ["width"] = status.Width,
                    ["height"] = status.Height,
                    ["fps"] = status.Fps,
                    ["total_frames"] = status.TotalFrames,
                    ["err_pixel"] = status.ErrPixel,
                    ["statistics_pixel_count"] = status.StatisticsPixelCount,
                };
            }
            default:
                throw new InvalidOperationException($"Unsupported LVDS op '{op}'.");
        }
    }

    /// <summary>TSNS：在交换机实例上发出打流命令（命令在交换机后台运行，实例保留给 TSNR 和在线探测）。</summary>
    internal static int SwitchSend(FkSwitchInstanceCache switches, string endpoint, string command) =>
        switches.Use(endpoint, id =>
        {
            var rc = FkNative.SwitchSendCmd(id, command);
            if (rc != FkNative.SwitchSuccess)
                throw new IOException($"NWSwitchSendCmd failed: {FkNative.SwitchDescribe(rc)} ({rc}).");
            return id;
        });

    /// <summary>TSNR：停止后台命令并把交换机上的日志下载到本地（下载后删除远端文件）。</summary>
    internal static int SwitchDownload(FkSwitchInstanceCache switches, string endpoint, string remoteFile, string localFile) =>
        switches.Use(endpoint, id =>
        {
            FkNative.SwitchStopAndClear(id);
            var rc = FkNative.SwitchDownloadFile(id, remoteFile, localFile, 1);
            if (rc != FkNative.SwitchSuccess)
                throw new IOException($"NWSwitchDownloadFile('{remoteFile}') failed: {FkNative.SwitchDescribe(rc)} ({rc}).");
            return id;
        });

    internal static bool SwitchPing(FkSwitchInstanceCache switches, string endpoint, string targetIp) =>
        !string.IsNullOrWhiteSpace(targetIp) && switches.Use(endpoint, id => FkSwitchClient.PingOnline(id, targetIp));

    private static JsonObject HandleNwSwitch(JsonObject req)
    {
        var op = req["op"]?.GetValue<string>() ?? "";
        var endpoint = req["endpoint"]?.GetValue<string>() ?? "";
        var switches = FkSwitchInstanceCache.Shared;
        switch (op)
        {
            case "send":
                return new JsonObject { ["ok"] = true, ["id"] = SwitchSend(switches, endpoint, req["cmd"]?.GetValue<string>() ?? "") };
            case "download":
                return new JsonObject
                {
                    ["ok"] = true,
                    ["id"] = SwitchDownload(switches, endpoint, req["remote_file"]?.GetValue<string>() ?? "", req["local_file"]?.GetValue<string>() ?? ""),
                };
            case "ping":
                return new JsonObject { ["ok"] = true, ["online"] = SwitchPing(switches, endpoint, req["target_ip"]?.GetValue<string>() ?? "") };
            case "close":
                switches.Close(endpoint);
                return new JsonObject { ["ok"] = true };
            default:
                throw new InvalidOperationException($"Unsupported NWSwitch op '{op}'.");
        }
    }

    /// <summary>DoIP 子进程分发：隔离 doip_api.dll 及其自带 common_api.dll / Qt5Core.dll，避免与主进程 fkvci.dll 冲突。</summary>
    internal static JsonObject HandleDoIp(JsonObject req)
    {
        var op = req["op"]?.GetValue<string>() ?? "";
        switch (op)
        {
            case "connect":
            {
                var commands = req["commands"]?.GetValue<string>() ?? "";
                var status = FkNative.DoIpConnect(commands, out var id);
                return new JsonObject
                {
                    ["ok"] = true,
                    ["status"] = status,
                    ["id"] = id,
                    ["desc"] = status == FkNative.DoIpOk ? "" : FkNative.DoIpDescribe(status),
                };
            }
            case "disconnect":
            {
                var id = req["id"]?.GetValue<int>() ?? -1;
                var status = id >= 0 ? FkNative.DoIpDisconnect(id) : FkNative.DoIpOk;
                return new JsonObject { ["ok"] = true, ["status"] = status };
            }
            case "is_connected":
            {
                var id = req["id"]?.GetValue<int>() ?? -1;
                var connected = id >= 0 ? FkNative.DoIpIsConnected(id) : 0;
                return new JsonObject { ["ok"] = true, ["connected"] = connected };
            }
            case "request_sync":
            {
                var id = req["id"]?.GetValue<int>() ?? -1;
                var requestB64 = req["data"]?.GetValue<string>() ?? "";
                var request = requestB64.Length > 0 ? Convert.FromBase64String(requestB64) : Array.Empty<byte>();
                var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(256 * 1024);
                try
                {
                    var length = (uint)buffer.Length;
                    var status = FkNative.DoIpRequestSync(id, request, (uint)request.Length, buffer, ref length);
                    var payload = (status is FkNative.DoIpOk or FkNative.DoIpUdsNegativeResponse) && length > 0
                        ? Convert.ToBase64String(buffer, 0, (int)Math.Min(length, (uint)buffer.Length))
                        : "";
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["status"] = status,
                        ["length"] = length,
                        ["data"] = payload,
                        ["desc"] = status is FkNative.DoIpOk or FkNative.DoIpUdsNegativeResponse ? "" : FkNative.DoIpDescribe(status),
                    };
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            default:
                throw new InvalidOperationException($"Unsupported DoIP op '{op}'.");
        }
    }
}

/// <summary>
/// 主进程一侧：按需启动 native-worker 子进程，一问一答地转发请求。
/// 子进程的 stdout / stderr 由后台持续读取（不读的话管道写满后子进程会卡在写日志上）；
/// 应答超时或协议出错时结束子进程，下一次请求重新启动，不会让后续所有调用都卡在锁上。
/// </summary>
internal sealed class NativeWorkerProxy
{
    private static readonly ConcurrentBag<NativeWorkerProxy> AllProxies = new();

    static NativeWorkerProxy()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAllWorkers();
    }

    // LXI 一次采集含连接、采样（读数最长 10 s）和大数组回传，给得宽一些
    public static NativeWorkerProxy Lxi { get; } = new("lxi", TimeSpan.FromSeconds(120));
    public static NativeWorkerProxy Lvds { get; } = new("lvds", TimeSpan.FromSeconds(60));
    public static NativeWorkerProxy NwSwitch { get; } = new("nwswitch", TimeSpan.FromSeconds(60));
    /// <summary>主界面 T1 以太网在线状态后台轮询专用子进程，与 TSNS/TSNR 测速隔离，互不阻塞或互相重启。</summary>
    public static NativeWorkerProxy NwSwitchProbe { get; } = new("nwswitch", TimeSpan.FromSeconds(4));
    /// <summary>DoIP 专用隔离子进程，避免 doip_api.dll 的 common_api.dll 与主进程 fkvci.dll 冲突。</summary>
    public static NativeWorkerProxy DoIp { get; } = new("doip", TimeSpan.FromSeconds(30));

    public static void DisposeAllWorkers()
    {
        foreach (var proxy in AllProxies)
        {
            try { proxy.DisposeCurrentWorker(); } catch { }
        }
    }

    /// <summary>界面轮询的 T1 在线探测本身约 1~2 s，缩短超时避免阻塞轮询。</summary>
    private static readonly TimeSpan SwitchPingTimeout = TimeSpan.FromSeconds(4);

    public static bool IsSupported
    {
        get
        {
            var exe = Environment.ProcessPath;
            return !string.IsNullOrEmpty(exe) &&
                   File.Exists(exe) &&
                   !Path.GetFileName(exe).Equals("testhost.exe", StringComparison.OrdinalIgnoreCase) &&
                   !Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase);
        }
    }

    private readonly string _kind;
    private readonly Func<ProcessStartInfo> _startInfo;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Worker? _worker;
    private long _seq;

    private NativeWorkerProxy(string kind, TimeSpan timeout) : this(kind, () => DefaultStartInfo(kind), timeout) { }

    /// <summary>指定子进程的启动方式和默认应答时限（测试用假 worker 时也走这里）。</summary>
    internal NativeWorkerProxy(string kind, Func<ProcessStartInfo> startInfo, TimeSpan timeout)
    {
        _kind = kind;
        _startInfo = startInfo;
        _timeout = timeout;
        AllProxies.Add(this);
    }

    internal void DisposeCurrentWorker()
    {
        _gate.Wait();
        try
        {
            if (_worker is not null) Discard(_worker);
            _lvdsHandles.Clear();
            _doIpHandles.Clear();
            _doIpHandleOwners.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    private static ProcessStartInfo DefaultStartInfo(string kind) => new()
    {
        FileName = Environment.ProcessPath ?? throw new InvalidOperationException("ProcessPath is unavailable."),
        Arguments = $"--native-worker {kind}",
    };

    public float[][] AcquireLxiChannels(LegacyLxiAiProfile profile)
    {
        var req = new JsonObject
        {
            ["op"] = "acquire",
            ["profile"] = JsonSerializer.SerializeToNode(profile)
        };
        var resp = Send(req);
        var channelsNode = resp["channels"]?.AsArray()
            ?? throw new IOException("LXI_AI worker returned no channels.");
        var result = new float[channelsNode.Count][];
        for (var c = 0; c < channelsNode.Count; c++)
        {
            var pts = channelsNode[c]!.AsArray();
            var arr = new float[pts.Count];
            for (var i = 0; i < pts.Count; i++) arr[i] = pts[i]!.GetValue<float>();
            result[c] = arr;
        }
        return result;
    }

    public (double PeriodUs, double DutyPercent) AcquireLxiPps(LegacyLxiAiProfile profile)
    {
        var req = new JsonObject
        {
            ["op"] = "acquire_pps",
            ["profile"] = JsonSerializer.SerializeToNode(profile)
        };
        var resp = Send(req);
        return (resp["period_us"]!.GetValue<double>(), resp["duty_pct"]!.GetValue<double>());
    }

    // ---- LVDS 实例 ----
    // 实例 ID 只在创建它的子进程里有效。子进程超时或崩溃后重启，新进程会从头分配 ID，旧 ID 可能正好撞上
    // 另一张卡或另一个工位的新连接。所以交给调用方的是这里分配的句柄，并记下它属于哪个子进程；
    // 子进程换过之后旧句柄不再发给新进程：查连接状态当作未连接（调用方会重连），断开当作已断开，其他操作报错。
    private readonly Dictionary<int, (Worker Owner, int Raw)> _lvdsHandles = new();
    private int _nextLvdsHandle;

    public int LvdsConnect(string parameters)
    {
        _gate.Wait();
        try
        {
            var worker = CurrentWorker();
            var raw = Exchange(worker, new JsonObject { ["op"] = "connect", ["params"] = parameters }, _timeout)["value"]!.GetValue<int>();
            if (raw <= 0) return raw;       // 错误码和 0 原样交给调用方判断
            do _nextLvdsHandle = _nextLvdsHandle == int.MaxValue ? 1 : _nextLvdsHandle + 1;
            while (_lvdsHandles.ContainsKey(_nextLvdsHandle));
            _lvdsHandles[_nextLvdsHandle] = (worker, raw);
            return _nextLvdsHandle;
        }
        finally { _gate.Release(); }
    }

    public int LvdsDisconnect(int id)
    {
        _gate.Wait();
        try
        {
            if (id > 0 && !TryResolveLvds(id, out _, out _))
            {
                _lvdsHandles.Remove(id);
                return 0;                   // 连接已随原来的子进程一起关闭
            }
            var value = SendLvdsLocked(id, new JsonObject { ["op"] = "disconnect" })["value"]!.GetValue<int>();
            _lvdsHandles.Remove(id);
            return value;
        }
        finally { _gate.Release(); }
    }

    public int LvdsIsConnected(int id)
    {
        _gate.Wait();
        try
        {
            if (id > 0 && !TryResolveLvds(id, out _, out _)) return 0;
            return SendLvdsLocked(id, new JsonObject { ["op"] = "is_connected" })["value"]!.GetValue<int>();
        }
        finally { _gate.Release(); }
    }

    public int LvdsSetStatisticsPixel(int id, int channel, uint rgb) => SendLvds(id, new JsonObject { ["op"] = "set_statistics_pixel", ["channel"] = channel, ["rgb"] = rgb })["value"]!.GetValue<int>();
    public int LvdsSetIgnoredPixel(int id, int channel, uint rgb) => SendLvds(id, new JsonObject { ["op"] = "set_ignored_pixel", ["channel"] = channel, ["rgb"] = rgb })["value"]!.GetValue<int>();
    public int LvdsSetCompareArea(int id, int channel, uint startX, uint endX, uint startY, uint endY) => SendLvds(id, new JsonObject
    {
        ["op"] = "set_compare_area", ["channel"] = channel,
        ["start_x"] = startX, ["end_x"] = endX, ["start_y"] = startY, ["end_y"] = endY
    })["value"]!.GetValue<int>();
    public (bool Supported, int Value) LvdsSetErrorPixelCountThreshold(int id, int channel, uint threshold)
    {
        var resp = SendLvds(id, new JsonObject { ["op"] = "set_error_pixel_threshold", ["channel"] = channel, ["threshold"] = threshold });
        return (resp["supported"]?.GetValue<bool>() == true, resp["value"]!.GetValue<int>());
    }
    public (bool Supported, int Value, ushort[] Voltages) LvdsGetPocVoltages(int id, int count)
    {
        var resp = SendLvds(id, new JsonObject { ["op"] = "get_poc_voltages", ["count"] = count });
        var arr = resp["voltages"]?.AsArray();
        var volts = new ushort[arr?.Count ?? 0];
        for (var i = 0; i < volts.Length; i++) volts[i] = arr![i]!.GetValue<ushort>();
        return (resp["supported"]?.GetValue<bool>() == true, resp["value"]!.GetValue<int>(), volts);
    }
    public int LvdsGetChannelErrorRecordCount(int id, int channel) => SendLvds(id, new JsonObject { ["op"] = "get_error_count", ["channel"] = channel })["value"]!.GetValue<int>();
    public int LvdsStartComparison(int id, string parameters) => SendLvds(id, new JsonObject { ["op"] = "start_comp", ["params"] = parameters })["value"]!.GetValue<int>();
    public int LvdsStopComparison(int id) => SendLvds(id, new JsonObject { ["op"] = "stop_comp" })["value"]!.GetValue<int>();
    public int LvdsStopChannelComparison(int id, int channel) => SendLvds(id, new JsonObject { ["op"] = "stop_channel_comp", ["channel"] = channel })["value"]!.GetValue<int>();
    public int LvdsCaptureImage(int id, string parameters) => SendLvds(id, new JsonObject { ["op"] = "capture_image", ["params"] = parameters })["value"]!.GetValue<int>();

    /// <summary>把句柄换成原生实例 ID，发给创建它的那个子进程；句柄来自已经换掉的子进程时报错。</summary>
    private JsonObject SendLvds(int id, JsonObject request)
    {
        _gate.Wait();
        try { return SendLvdsLocked(id, request); }
        finally { _gate.Release(); }
    }

    private JsonObject SendLvdsLocked(int id, JsonObject request)
    {
        if (id <= 0)
        {
            request["id"] = id;
            return Exchange(CurrentWorker(), request, _timeout);
        }
        if (!TryResolveLvds(id, out var owner, out var raw))
            throw new IOException($"LVDS instance {id} was opened by a native worker that has since been restarted. Connect the card again.");
        request["id"] = raw;
        return Exchange(owner, request, _timeout);
    }

    private bool TryResolveLvds(int handle, out Worker owner, out int raw)
    {
        if (_lvdsHandles.TryGetValue(handle, out var entry) && ReferenceEquals(entry.Owner, _worker) && !entry.Owner.HasExited)
        {
            (owner, raw) = entry;
            return true;
        }
        owner = null!;
        raw = 0;
        return false;
    }

    public int LvdsGetImageCompareStatus(int id, int channel, out LvdsNativeClient.LvdsImageStatus status)
    {
        var resp = SendLvds(id, new JsonObject { ["op"] = "get_status", ["channel"] = channel });
        status = new LvdsNativeClient.LvdsImageStatus
        {
            StatusCode = resp["status_code"]?.GetValue<uint>() ?? 0,
            Width = resp["width"]!.GetValue<uint>(),
            Height = resp["height"]!.GetValue<uint>(),
            Fps = resp["fps"]!.GetValue<uint>(),
            TotalFrames = resp["total_frames"]?.GetValue<uint>() ?? 0,
            ErrPixel = resp["err_pixel"]?.GetValue<uint>() ?? 0,
            StatisticsPixelCount = resp["statistics_pixel_count"]?.GetValue<uint>() ?? 0,
        };
        return resp["value"]!.GetValue<int>();
    }

    private readonly Dictionary<int, (Worker Owner, int Raw)> _doIpHandles = new();
    // 供 IsDoIpHandleAlive 无锁、零 IPC 检查句柄所属子进程是否依然存活，避免 UI 轮询与在途请求争抢 _gate
    private readonly ConcurrentDictionary<int, Worker> _doIpHandleOwners = new();
    private int _nextDoIpHandle;

    /// <summary>无锁、零 IPC 检查 DoIP 句柄对应的子进程是否仍然存活且未被替换。</summary>
    public bool IsDoIpHandleAlive(int handle) =>
        handle > 0 &&
        _doIpHandleOwners.TryGetValue(handle, out var owner) &&
        ReferenceEquals(owner, Volatile.Read(ref _worker)) &&
        !owner.HasExited;

    public (int Status, int Handle, string Description) DoIpConnect(string commands, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? _timeout;
        var deadline = Environment.TickCount64 + Math.Max(1, (long)limit.TotalMilliseconds);
        AcquireGate(deadline, "connect", ct);
        try
        {
            var worker = CurrentWorker();
            var resp = ExchangeUntil(worker, new JsonObject { ["op"] = "connect", ["commands"] = commands }, deadline, limit, ct);
            var status = resp["status"]?.GetValue<int>() ?? -1;
            var rawId = resp["id"]?.GetValue<int>() ?? -1;
            var desc = resp["desc"]?.GetValue<string>() ?? "";
            if (status != FkNative.DoIpOk || rawId < 0)
                return (status, -1, desc);
            var handle = ++_nextDoIpHandle;
            _doIpHandles[handle] = (worker, rawId);
            _doIpHandleOwners[handle] = worker;
            return (status, handle, desc);
        }
        finally { _gate.Release(); }
    }

    public int DoIpDisconnect(int handle)
    {
        var limit = TimeSpan.FromSeconds(5);
        var deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        AcquireGate(deadline, "disconnect", CancellationToken.None);
        try
        {
            if (!TryResolveDoIp(handle, out var owner, out var raw))
            {
                _doIpHandles.Remove(handle);
                _doIpHandleOwners.TryRemove(handle, out _);
                return FkNative.DoIpOk;
            }
            var resp = ExchangeUntil(owner, new JsonObject { ["op"] = "disconnect", ["id"] = raw }, deadline, limit, CancellationToken.None);
            _doIpHandles.Remove(handle);
            _doIpHandleOwners.TryRemove(handle, out _);
            return resp["status"]?.GetValue<int>() ?? FkNative.DoIpOk;
        }
        finally { _gate.Release(); }
    }

    public int DoIpIsConnected(int handle)
    {
        if (!IsDoIpHandleAlive(handle)) return 0;
        var limit = TimeSpan.FromSeconds(3);
        var deadline = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        AcquireGate(deadline, "is_connected", CancellationToken.None);
        try
        {
            if (!TryResolveDoIp(handle, out var owner, out var raw)) return 0;
            var resp = ExchangeUntil(owner, new JsonObject { ["op"] = "is_connected", ["id"] = raw }, deadline, limit, CancellationToken.None);
            return resp["connected"]?.GetValue<int>() ?? 0;
        }
        finally { _gate.Release(); }
    }

    public (int Status, uint Length, byte[] Data, string Description) DoIpRequestSync(int handle, byte[] request, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? _timeout;
        // 排队等锁时间与子进程交互时间共用同一截止时间；超时或取消时绝不向子进程写入请求
        var deadline = Environment.TickCount64 + Math.Max(1, (long)limit.TotalMilliseconds);
        AcquireGate(deadline, "request_sync", ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (deadline - Environment.TickCount64 <= 0)
                throw new TimeoutException($"Native worker '{_kind}' request 'request_sync' expired while queued ({limit.TotalMilliseconds:0} ms).");
            if (!TryResolveDoIp(handle, out var owner, out var raw))
                throw new IOException($"DoIP instance {handle} was opened by a native worker that has since been restarted.");
            var req = new JsonObject
            {
                ["op"] = "request_sync",
                ["id"] = raw,
                ["data"] = Convert.ToBase64String(request),
            };
            var resp = ExchangeUntil(owner, req, deadline, limit, ct);
            var status = resp["status"]?.GetValue<int>() ?? -1;
            var length = resp["length"]?.GetValue<uint>() ?? 0;
            var b64 = resp["data"]?.GetValue<string>() ?? "";
            var data = b64.Length > 0 ? Convert.FromBase64String(b64) : Array.Empty<byte>();
            var desc = resp["desc"]?.GetValue<string>() ?? "";
            return (status, length, data, desc);
        }
        finally { _gate.Release(); }
    }

    private void AcquireGate(long deadlineTick, string opName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var waitMs = deadlineTick - Environment.TickCount64;
        if (waitMs <= 0)
            throw new TimeoutException($"Native worker '{_kind}' request '{opName}' timed out before acquiring worker queue.");
        if (!_gate.Wait((int)Math.Min(waitMs, int.MaxValue), ct))
            throw new TimeoutException($"Native worker '{_kind}' request '{opName}' timed out while waiting in worker queue.");
        if (ct.IsCancellationRequested)
        {
            _gate.Release();
            ct.ThrowIfCancellationRequested();
        }
        if (deadlineTick - Environment.TickCount64 <= 0)
        {
            _gate.Release();
            throw new TimeoutException($"Native worker '{_kind}' request '{opName}' expired while waiting in worker queue.");
        }
    }

    private bool TryResolveDoIp(int handle, out Worker owner, out int raw)
    {
        if (_doIpHandles.TryGetValue(handle, out var entry) && ReferenceEquals(entry.Owner, _worker) && !entry.Owner.HasExited)
        {
            (owner, raw) = entry;
            return true;
        }
        owner = null!;
        raw = -1;
        return false;
    }

    public int SwitchSend(string endpoint, string command) =>
        Send(new JsonObject { ["op"] = "send", ["endpoint"] = endpoint, ["cmd"] = command })["id"]!.GetValue<int>();

    public int SwitchDownload(string endpoint, string remoteFile, string localFile) =>
        Send(new JsonObject { ["op"] = "download", ["endpoint"] = endpoint, ["remote_file"] = remoteFile, ["local_file"] = localFile })["id"]!.GetValue<int>();

    public bool SwitchPing(string endpoint, string targetIp) =>
        Send(new JsonObject { ["op"] = "ping", ["endpoint"] = endpoint, ["target_ip"] = targetIp }, SwitchPingTimeout)["online"]?.GetValue<bool>() == true;

    /// <summary>发一条请求给当前子进程（没有或已退出时先启动），等它的应答。</summary>
    internal JsonObject Send(JsonObject request, TimeSpan? timeout = null)
    {
        _gate.Wait();
        try { return Exchange(CurrentWorker(), request, timeout ?? _timeout); }
        finally { _gate.Release(); }
    }

    // 以下方法由持有 _gate 的调用方使用
    private Worker CurrentWorker() => _worker is { HasExited: false } running ? running : StartWorker();

    /// <summary>向指定子进程发一条请求并等应答；不会自己启动新进程，子进程出错时把它结束掉。</summary>
    private JsonObject Exchange(Worker worker, JsonObject request, TimeSpan limit)
    {
        var deadline = Environment.TickCount64 + Math.Max(1, (long)limit.TotalMilliseconds);
        return ExchangeUntil(worker, request, deadline, limit, CancellationToken.None);
    }

    private JsonObject ExchangeUntil(Worker worker, JsonObject request, long deadline, TimeSpan limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (deadline - Environment.TickCount64 <= 0)
            throw new TimeoutException($"Native worker '{_kind}' request '{request["op"]}' timed out before dispatch.");

        var seq = ++_seq;
        request["seq"] = seq;
        try
        {
            worker.Process.StandardInput.WriteLine(request.ToJsonString());
            worker.Process.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Discard(worker);
            throw new IOException($"Native worker '{_kind}' is not accepting requests: {e.Message}.{worker.Describe()}", e);
        }

        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            string? line = null;
            bool took;
            try
            {
                took = remaining > 0 && worker.Responses.TryTake(out line, (int)Math.Min(remaining, int.MaxValue), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 已发给子进程的请求被取消：结束子进程以避免迟到响应或孤立状态污染后续请求
                Discard(worker);
                throw;
            }
            if (!took || line is null)
            {
                if (worker.Responses.IsCompleted)
                {
                    var exitCode = worker.ExitCode;
                    Discard(worker);
                    throw new IOException($"Native worker '{_kind}' exited unexpectedly{(exitCode is int code ? $" (exit code {code})" : "")}.{worker.Describe()}");
                }
                // 原生调用卡住了：结束子进程（连同它占着的原生连接），下一次请求重新启动
                Discard(worker);
                throw new TimeoutException($"Native worker '{_kind}' did not answer '{request["op"]}' within {limit.TotalSeconds:0.#} s and was restarted.{worker.Describe()}");
            }
            JsonObject resp;
            try
            {
                resp = JsonNode.Parse(line)?.AsObject() ?? throw new JsonException("Empty response.");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                Discard(worker);
                throw new IOException($"Native worker '{_kind}' returned invalid JSON and was restarted: {e.Message}.{worker.Describe()}", e);
            }
            if (resp["seq"] is JsonValue echoed && echoed.TryGetValue<long>(out var respSeq) && respSeq != seq)
                continue;       // 早先请求的迟到应答
            if (resp["ok"]?.GetValue<bool>() != true)
                throw new IOException(resp["error"]?.GetValue<string>() ?? $"Native worker '{_kind}' failed.");
            return resp;
        }
    }

    private Worker StartWorker()
    {
        if (_worker is not null) Discard(_worker);
        _lvdsHandles.Clear();      // 旧进程里的实例都已作废
        _doIpHandles.Clear();
        _doIpHandleOwners.Clear();
        var info = _startInfo();
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardInputEncoding = NativeWorkerHost.Utf8;
        info.StandardOutputEncoding = NativeWorkerHost.Utf8;
        var started = new Worker(info, _kind);
        Volatile.Write(ref _worker, started);
        return started;
    }

    private void Discard(Worker worker)
    {
        if (ReferenceEquals(_worker, worker))
        {
            Volatile.Write(ref _worker, null);
            _doIpHandles.Clear();
            _doIpHandleOwners.Clear();
        }
        worker.Dispose();
    }

    /// <summary>一个 worker 子进程。stdout 里带前缀的行是应答，其余行和 stderr 一起留最后几行用于报错。</summary>
    private sealed class Worker : IDisposable
    {
        private const int TailLines = 20;
        private readonly ConcurrentQueue<string> _tail = new();

        public Process Process { get; }
        /// <summary>应答（已去掉前缀）。子进程的 stdout 关闭后结束添加。</summary>
        public BlockingCollection<string> Responses { get; } = new();

        public Worker(ProcessStartInfo info, string kind)
        {
            Process = new Process { StartInfo = info };
            // 回调在线程池上执行，里面的异常没人接，所以一律吞掉
            Process.OutputDataReceived += (_, e) =>
            {
                try
                {
                    if (e.Data is null)
                    {
                        Responses.CompleteAdding();
                        return;
                    }
                    var at = e.Data.IndexOf(NativeWorkerHost.ResponseMarker, StringComparison.Ordinal);
                    if (at < 0)
                    {
                        Note(e.Data);
                        return;
                    }
                    if (at > 0) Note(e.Data[..at]);
                    Responses.Add(e.Data[(at + NativeWorkerHost.ResponseMarker.Length)..]);
                }
                catch (Exception) { }
            };
            Process.ErrorDataReceived += (_, e) =>
            {
                try { if (e.Data is not null) Note(e.Data); }
                catch (Exception) { }
            };
            try
            {
                if (!Process.Start()) throw new IOException($"Failed to start native worker '{kind}'.");
            }
            catch
            {
                Process.Dispose();
                throw;
            }
            Process.BeginOutputReadLine();
            Process.BeginErrorReadLine();
        }

        public bool HasExited
        {
            get
            {
                try { return Process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public int? ExitCode
        {
            get
            {
                try { return Process.WaitForExit(500) ? Process.ExitCode : null; }
                catch (InvalidOperationException) { return null; }
            }
        }

        public string Describe()
        {
            var lines = _tail.ToArray();
            return lines.Length == 0 ? "" : " Worker output: " + string.Join(" | ", lines);
        }

        private void Note(string line)
        {
            if (line.Trim().Length == 0) return;
            _tail.Enqueue(line.Length > 300 ? line[..300] + "…" : line);
            while (_tail.Count > TailLines && _tail.TryDequeue(out _)) { }
        }

        public void Dispose()
        {
            try
            {
                if (!Process.HasExited) Process.Kill(entireProcessTree: true);
                Process.WaitForExit(2000);
            }
            catch (Exception) { }
            Responses.CompleteAdding();
            Responses.Dispose();
            Process.Dispose();
        }
    }
}
