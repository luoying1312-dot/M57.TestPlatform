using System.Globalization;
using System.Text.Json.Nodes;
using M57.Core.Comm.Agent;
using M57.Core.Comm.Uds;
using M57.Core.Diagnostics;
using M57.Core.Models;

namespace M57.Core.Engine;

/// <summary>一次执行的上下文：设备连接、配置、跨测试项共享状态。</summary>
public sealed class TestContext
{
    public required DeviceHub Hub { get; init; }
    public required ProductProfile Profile { get; init; }
    public required TestProject Project { get; init; }
    public required RunRecord Run { get; init; }
    public required Action<LogEntry> Log { get; init; }
    /// <summary>DV 工位序号（从 0 开始；单 DUT 模式为 0）。</summary>
    public int StationIndex { get; init; }
    /// <summary>跨测试项共享的数据（例如 Boot Counter 初始值）。</summary>
    public Dictionary<string, object> State { get; } = new();
    internal Scripts.FigKeyRun? FigKeyRun { get; set; }
    public bool Simulated => Hub.Simulated;
    public bool IsDv => Run.TestKind == nameof(TestKind.DV);
    public bool IsStationItem => Run.Mode == RunMode.Selected && Hub.Station is not null;

    public void Info(string itemId, string message) => Log(new LogEntry(DateTime.Now, itemId, "INFO", message));
    public void Warn(string itemId, string message) => Log(new LogEntry(DateTime.Now, itemId, "WARN", message));
    public void Error(string itemId, string message) => Log(new LogEntry(DateTime.Now, itemId, "ERROR", message));

    public UdsClient RequireUds() =>
        Hub.Uds is { IsConnected: true } uds ? uds
            : throw new TestSetupException("ECU diagnostic channel is disconnected. Check the earlier Connect ECU step.");

    public AgentClient RequireAgent() =>
        Hub.Agent.IsConnected ? Hub.Agent
            : throw new TestSetupException("Agent is disconnected. Check the earlier Connect Agent step.");

    /// <summary>允许的 DTC：工程配置优先，否则取产品配置。</summary>
    public HashSet<int> AllowedDtcs()
    {
        var source = Project.AllowedDtcs.Count > 0 ? Project.AllowedDtcs : Profile.AllowedDtcs;
        var set = new HashSet<int>();
        foreach (var s in source)
        {
            try { set.Add(DtcCatalog.ParseCode(s)); }
            catch (FormatException) { /* 忽略非法配置 */ }
        }
        return set;
    }

    /// <summary>进入扩展会话并完成 Level 1 安全访问，随后启动 TesterPresent 保活。</summary>
    public async Task EnsureUnlockedAsync(TestResult result, CancellationToken ct)
    {
        var uds = RequireUds();
        if (uds.CurrentSession == 0x03 && uds.Unlocked && uds.TesterPresentRunning) return;
        await uds.SessionControlAsync(0x03, ct, result.Raw).ConfigureAwait(false);
        await uds.SecurityAccessAsync((byte)Profile.Diag.SecuritySeedSubFunction, SeedKey.Level1, ct, result.Raw).ConfigureAwait(false);
        uds.StartTesterPresent();
    }
}

/// <summary>测试项参数读取辅助。</summary>
public static class ParamExtensions
{
    public static string GetString(this JsonObject p, string key, string fallback = "") =>
        p[key] is JsonValue v ? v.ToString() : fallback;

    public static double GetDouble(this JsonObject p, string key, double fallback)
    {
        if (p[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<double>(out var d)) return d;
        return double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : fallback;
    }

    /// <summary>读取整数，支持 "0x0A42" 形式的十六进制字符串。</summary>
    public static int GetInt(this JsonObject p, string key, int fallback)
    {
        if (p[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (int)d;
        try { return HexIntConverter.ParseHex(v.ToString()); }
        catch (FormatException) { return fallback; }
    }

    public static bool GetBool(this JsonObject p, string key, bool fallback)
    {
        if (p[key] is not JsonValue v) return fallback;
        if (v.TryGetValue<bool>(out var b)) return b;
        return bool.TryParse(v.ToString(), out b) ? b : fallback;
    }

    /// <summary>把 JSON 数值节点读成 double（兼容整数 / 浮点，以及解析得到或代码构造的节点）。</summary>
    public static bool TryGetNumber(this JsonNode? node, out double value)
    {
        value = double.NaN;
        if (node is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return false;
        return v.TryGetValue(out value)
               || double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>按 a.b.c 路径取结果字段。</summary>
    public static JsonNode? GetPath(this JsonObject obj, string path)
    {
        JsonNode? node = obj;
        foreach (var part in path.Split('.'))
        {
            if (node is not JsonObject o) return null;
            node = o[part];
        }
        return node;
    }
}
