using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace M57.Core.Models;

/// <summary>测试大类：EE TEST / 性能测试 / DV-PV。</summary>
public enum TestCategory { EE, PT, DV }

/// <summary>测试项状态。</summary>
public enum TestStatus { NotRun, Running, Pass, Fail, Warn, Skipped, Aborted, Error }

/// <summary>失败处理策略：失败继续 / 失败中止。</summary>
public enum FailPolicy { Skip, Abort }

/// <summary>执行模式。</summary>
public enum RunMode { Selected, EeBatch, PtBatch, DvPvAuto }

/// <summary>
/// 测试类型：同一时刻只进行一种。EE 与 EMC 共用同一套测试项与界面（单 DUT），
/// DV 为多工位并行的 DV/PV 全自动流程。
/// </summary>
public enum TestKind { EE, EMC, DV }

/// <summary>对 Agent 返回结果字段的判定条件。</summary>
public sealed class Criterion
{
    /// <summary>结果 JSON 中的字段名（支持 a.b 路径）。</summary>
    public string Field { get; set; } = "";
    public string? Label { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    /// <summary>期望的精确值（字符串比较，忽略大小写）。</summary>
    public string? Expect { get; set; }
    public string? Unit { get; set; }
    /// <summary>false 表示仅记录不判定。</summary>
    public bool Judge { get; set; } = true;
}

/// <summary>测试项定义（由产品配置文件加载，数据驱动）。</summary>
public sealed class TestItemDefinition
{
    [JsonIgnore] internal Scripts.FigKeySequence? FigKeySequence { get; set; }
    [JsonIgnore] internal JsonObject? FigKeyStep { get; set; }
    [JsonIgnore] internal Scripts.FigKeyPhase FigKeyPhase { get; set; }
    [JsonIgnore] public bool IsFigKeyStep => FigKeySequence is not null;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TestCategory Category { get; set; }
    /// <summary>测试树中的分组名称，例如 “I²C 接口”。</summary>
    public string Group { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>验收标准（文字描述，显示在参数面板和报告中）。</summary>
    public string Acceptance { get; set; } = "";
    /// <summary>执行器键值，例如 agent / uds.floats / uds.versions。</summary>
    public string Executor { get; set; } = "agent";
    /// <summary>Agent 命令名（Executor=agent 时使用）。</summary>
    public string? Command { get; set; }
    /// <summary>可在界面右侧面板编辑的参数。</summary>
    public JsonObject Params { get; set; } = new();
    public List<Criterion> Limits { get; set; } = new();
    public const int DefaultTimeoutMs = 5000;
    public int TimeoutMs { get; set; } = DefaultTimeoutMs;
    /// <summary>关键步骤：失败后中止整个序列（DV/PV 使用）。</summary>
    public bool AbortOnFail { get; set; }
    /// <summary>失败时仅告警、不计为 FAIL。</summary>
    public bool WarnOnly { get; set; }
    public string Priority { get; set; } = "P1";
    public bool DefaultSelected { get; set; } = true;

    public TestItemDefinition Clone()
    {
        var c = (TestItemDefinition)MemberwiseClone();
        c.Params = (JsonObject)(Params.DeepClone());
        c.Limits = Limits.ToList();
        return c;
    }
}

/// <summary>单个测量值及其判定。</summary>
public sealed class Measurement
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public double? Numeric { get; set; }
    public string? Unit { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string? Expected { get; set; }
    /// <summary>null = 仅记录不判定。</summary>
    public bool? Pass { get; set; }

    [JsonIgnore]
    public string ExpectedText
    {
        get
        {
            if (!string.IsNullOrEmpty(Expected)) return Expected!;
            if (Min is null && Max is null) return Pass is null ? "Record only" : "";
            var u = string.IsNullOrEmpty(Unit) ? "" : " " + Unit;
            if (Min is not null && Max is not null) return $"{Min:0.###} ~ {Max:0.###}{u}";
            return Min is not null ? $"≥ {Min:0.###}{u}" : $"≤ {Max:0.###}{u}";
        }
    }

    [JsonIgnore]
    public string ValueText => string.IsNullOrEmpty(Unit) ? Value : $"{Value} {Unit}";

    [JsonIgnore]
    public string PassText => Pass switch { true => "PASS", false => "FAIL", _ => "—" };

    public static Measurement Number(string name, double value, string? unit, double? min, double? max, bool judge = true, string format = "0.###")
    {
        bool? pass = null;
        if (judge)
        {
            if (!double.IsFinite(value))
                pass = false;
            else if (min is not null || max is not null)
                pass = (min is null || value >= min) && (max is null || value <= max);
        }
        return new Measurement
        {
            Name = name, Value = value.ToString(format, System.Globalization.CultureInfo.InvariantCulture),
            Numeric = value, Unit = unit, Min = min, Max = max, Pass = pass,
        };
    }

    public static Measurement Text(string name, string value, string? expected = null, bool? pass = null) =>
        new() { Name = name, Value = value, Expected = expected, Pass = pass };
}

/// <summary>一次原始通信交互（UDS 请求/响应或 Agent 命令）。</summary>
public sealed class RawExchange
{
    public DateTime Time { get; set; } = DateTime.Now;
    public string Channel { get; set; } = "UDS";
    public string Request { get; set; } = "";
    public string Response { get; set; } = "";
    public double ElapsedMs { get; set; }
    [JsonIgnore] public uint? TxCanId { get; set; }
    [JsonIgnore] public uint? RxCanId { get; set; }
    [JsonIgnore] public byte[]? RxCanData { get; set; }
}

/// <summary>测试项执行结果。</summary>
public sealed class TestResult
{
    public string ItemId { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TestCategory Category { get; set; }
    public string Group { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TestStatus Status { get; set; } = TestStatus.NotRun;
    public string Message { get; set; } = "";
    /// <summary>报告分区标签：version / bootcounter / dtc / fault / current / voltage / temperature。</summary>
    public string Section { get; set; } = "";
    public List<Measurement> Measurements { get; set; } = new();
    public List<RawExchange> Raw { get; set; } = new();
    public DateTime StartTime { get; set; } = DateTime.Now;
    public double DurationMs { get; set; }

    /// <summary>根据测量值汇总状态：任一 FAIL 则 FAIL。</summary>
    public void JudgeFromMeasurements(string? passMessage = null)
    {
        var failed = Measurements.Where(m => m.Pass == false).ToList();
        if (failed.Count > 0)
        {
            Status = TestStatus.Fail;
            Message = "Out of range: " + string.Join("; ", failed.Select(m => $"{m.Name}={m.ValueText} (required {m.ExpectedText})"));
        }
        else
        {
            Status = TestStatus.Pass;
            if (string.IsNullOrEmpty(Message)) Message = passMessage ?? "All checks passed";
        }
    }

    /// <summary>生成适合六工位矩阵单元格展示的紧凑实测值摘要（如 3.3~12.1V、38.5℃、0 DTC）。</summary>
    public string SummarizeValue()
    {
        if (Status is TestStatus.NotRun or TestStatus.Running or TestStatus.Skipped or TestStatus.Aborted)
            return "";

        // 1. 存在失败测量项：优先突出首个超限/失败值，便于一眼定位根因
        var failed = Measurements.Where(m => m.Pass == false).ToList();
        if (failed.Count > 0)
        {
            var first = failed[0];
            var val = FormatMeasurementCompact(first);
            var label = ShortMetricName(first.Name);
            var head = string.IsNullOrEmpty(label) ? val
                : string.IsNullOrEmpty(val) ? label
                : $"{label}:{val}";
            return failed.Count > 1 ? $"{head} (+{failed.Count - 1})" : head;
        }

        // 2. 告警态且属于版本配置缺失等提示（unconfigured 可能出现在 Expected 或 Message）
        if (Status == TestStatus.Warn)
        {
            var unconf = Measurements.Count(m =>
                (m.Expected?.Contains("unconfigured", StringComparison.OrdinalIgnoreCase) ?? false) ||
                m.Value.Contains("unconfigured", StringComparison.OrdinalIgnoreCase) ||
                m.Value.Contains("Not Configured", StringComparison.OrdinalIgnoreCase) ||
                m.Value.Contains("未配置", StringComparison.Ordinal));
            if (unconf > 0) return $"{unconf} Unconfigured";
            if (Message.Contains("unconfigured", StringComparison.OrdinalIgnoreCase) ||
                Message.Contains("Master File", StringComparison.OrdinalIgnoreCase))
                return "Baseline Unconfigured";
        }

        // 3. 领域特征明确的计数型指标（DTC Count / Fault Count 常为 Measurement.Text）
        var dtc = Measurements.FirstOrDefault(m =>
            m.Name.Contains("DTC Count", StringComparison.OrdinalIgnoreCase) ||
            (m.Name.Contains("DTC", StringComparison.OrdinalIgnoreCase) && m.Numeric is not null));
        if (dtc is not null)
        {
            var val = dtc.Numeric is double dv ? FormatCompactDouble(dv) : TruncateCompact(dtc.Value.Trim(), 6);
            return $"{val} DTC";
        }

        var fault = Measurements.FirstOrDefault(m =>
            m.Name.Contains("Fault Count", StringComparison.OrdinalIgnoreCase) ||
            (m.Name.Contains("Fault", StringComparison.OrdinalIgnoreCase) && m.Numeric is not null));
        if (fault is not null)
        {
            var val = fault.Numeric is double fv ? FormatCompactDouble(fv) : TruncateCompact(fault.Value.Trim(), 6);
            return $"{val} Faults";
        }

        // 4. 数值测量：单值直接带单位显示，多值按同单位聚合区间（如 0.8~12.1V、34.2~41℃）
        var numerics = Measurements
            .Where(m => m.Numeric is double v && !double.IsNaN(v) && !double.IsInfinity(v))
            .ToList();
        if (numerics.Count == 1)
            return FormatMeasurementCompact(numerics[0]);

        if (numerics.Count > 1)
        {
            var unitGroups = numerics
                .Where(m => !string.IsNullOrWhiteSpace(m.Unit))
                .GroupBy(m => m.Unit!.Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ToList();

            if (unitGroups.Count > 0)
            {
                var dominant = unitGroups[0];
                var min = dominant.Min(m => m.Numeric!.Value);
                var max = dominant.Max(m => m.Numeric!.Value);
                var unit = dominant.Key;
                return Math.Abs(max - min) < 1e-6
                    ? $"{FormatCompactDouble(min)}{unit}"
                    : $"{FormatCompactDouble(min)}~{FormatCompactDouble(max)}{unit}";
            }

            var noUnitMin = numerics.Min(m => m.Numeric!.Value);
            var noUnitMax = numerics.Max(m => m.Numeric!.Value);
            return Math.Abs(noUnitMax - noUnitMin) < 1e-6
                ? $"{FormatCompactDouble(noUnitMin)} ({numerics.Count} items)"
                : $"{FormatCompactDouble(noUnitMin)}~{FormatCompactDouble(noUnitMax)}";
        }

        // 5. 纯文本测量（如会话/安全解锁、版本、Ping/状态）
        if (Measurements.Any(m => m.Value.Contains("Unlocked", StringComparison.OrdinalIgnoreCase)))
            return "Unlocked";

        if (Measurements.Count > 0)
        {
            var firstText = StripParentheses(Measurements[0].Value);
            if (Measurements.Count > 1 && Measurements.All(m =>
                    string.Equals(m.Value.Trim(), "OK", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Value.Trim(), "PASS", StringComparison.OrdinalIgnoreCase)))
                return $"{Measurements.Count} OK";
            return TruncateCompact(firstText, 14);
        }

        // 6. 无测量列表时回落到耗时或简短说明
        if (DurationMs > 0) return $"{DurationMs:0}ms";
        return string.IsNullOrWhiteSpace(Message) ? "" : TruncateCompact(StripParentheses(Message), 14);
    }

    /// <summary>生成悬停提示与底部详情栏用的关键测量项明文汇总。</summary>
    public string SummarizeDetails(int maxItems = 6)
    {
        if (Measurements.Count == 0)
            return string.IsNullOrWhiteSpace(Message) ? "" : Message;

        var parts = Measurements
            .Take(maxItems)
            .Select(m => $"{m.Name}={m.ValueText}")
            .ToList();
        var text = string.Join(" · ", parts);
        if (Measurements.Count > maxItems)
            text += $" …({Measurements.Count} total)";
        return text;
    }

    private static string FormatMeasurementCompact(Measurement m)
    {
        if (m.Numeric is double v && !double.IsNaN(v) && !double.IsInfinity(v))
        {
            var unit = string.IsNullOrWhiteSpace(m.Unit) ? "" : m.Unit.Trim();
            return $"{FormatCompactDouble(v)}{unit}";
        }
        return TruncateCompact(StripParentheses(m.Value), 12);
    }

    private static string FormatCompactDouble(double v)
    {
        var abs = Math.Abs(v);
        if (abs >= 100 || Math.Abs(v - Math.Round(v)) < 1e-4)
            return v.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        if (abs >= 10)
            return v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string ShortMetricName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var clean = StripParentheses(name).Trim();
        foreach (var prefix in new[] { "DVDD_", "AVDD_", "PVDD_", "VDD_" })
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && clean.Length > prefix.Length)
            {
                clean = clean[prefix.Length..];
                break;
            }
        }
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var token = parts.Length > 1 && clean.Length > 6 ? parts[^1] : clean;
        return TruncateCompact(token, 6);
    }

    private static string StripParentheses(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var idx = text.IndexOf('(');
        var trimmed = idx > 0 ? text[..idx] : text;
        return trimmed.Trim();
    }

    private static string TruncateCompact(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}

/// <summary>一次完整执行（批次）的记录，用于入库与生成报告。</summary>
public sealed class RunRecord
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N");
    public string ProductId { get; set; } = "";
    public string ProductName { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RunMode Mode { get; set; }
    public TestCycle? Cycle { get; set; }
    /// <summary>测试类型：EE / EMC / DV。</summary>
    public string TestKind { get; set; } = "";
    /// <summary>工位名称（DV 多工位并行时填写，单 DUT 为空）。</summary>
    public string Station { get; set; } = "";
    public string Operator { get; set; } = "";
    public string Mis { get; set; } = "";
    public string SoftwareVersion { get; set; } = "";
    public string AgentVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string Mcm6cVersion { get; set; } = "";
    public bool Simulated { get; set; }
    public DateTime StartTime { get; set; } = DateTime.Now;
    public DateTime EndTime { get; set; } = DateTime.Now;
    public bool Aborted { get; set; }
    public List<TestResult> Results { get; set; } = new();

    [JsonIgnore] public int PassCount => Results.Count(r => r.Status == TestStatus.Pass);
    [JsonIgnore] public int FailCount => Results.Count(r => r.Status is TestStatus.Fail or TestStatus.Error);
    [JsonIgnore] public int WarnCount => Results.Count(r => r.Status == TestStatus.Warn);
    [JsonIgnore] public int SkipCount => Results.Count(r => r.Status is TestStatus.Skipped or TestStatus.Aborted);
    [JsonIgnore] public string Overall => Aborted || FailCount > 0 ? "FAIL"
        : Results.Count == 0 ? "N/A"
        : Results.All(r => r.Status == TestStatus.Skipped) ? "SKIP"
        : Mode == RunMode.Selected && Station.Length > 0 && WarnCount > 0 ? "WARN" : "PASS";

    /// <summary>结果库写入失败的原因。不是测量值，不参与 <see cref="Overall"/>。</summary>
    [JsonIgnore] public string? PersistenceError { get; set; }

    /// <summary>最近一次 <c>SaveRun</c> 已提交。写入失败时为 false，内存中的记录仍可按同一 RunId 重试。</summary>
    [JsonIgnore] public bool Persisted { get; set; }

    /// <summary>共享台架收尾尚未完成，引擎还没有把这次运行写成最终记录。</summary>
    [JsonIgnore] public bool FinalizationDeferred { get; set; }

    /// <summary>序列内报告导出时的快照。收尾改变结论后用它判断报告是否过期。</summary>
    [JsonIgnore] public ReportExportSnapshot? ReportExport { get; set; }
}

/// <summary>序列内 report.generate 已经写出的报告快照。共享台架上的第一次导出是暂定产物，不是最终报告。</summary>
public sealed class ReportExportSnapshot
{
    public bool ReportDone { get; init; }
    /// <summary>文件还不是最终报告。正式文件要等共享收尾之后再发布。</summary>
    public bool Provisional { get; init; }
    public int ExportedResultCount { get; init; }
    public string ExportedOverall { get; init; } = "";
    public bool ExportedAborted { get; init; }
    public string ExportedMis { get; init; } = "";
    /// <summary>导出这份文件时的入库失败说明。空字符串表示当时没有入库失败。</summary>
    public string? ExportedPersistenceError { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
}

/// <summary>同一批循环测试的标识、当前轮次与计划轮数。</summary>
public sealed record TestCycle(Guid BatchId, int Round, int TotalRounds)
{
    public TimeSpan? DurationLimit { get; init; }
    public override string ToString() => TotalRounds > 0 ? $"Round {Round} / {TotalRounds}" : $"Round {Round}";
}

/// <summary>日志条目。</summary>
public sealed record LogEntry(DateTime Time, string ItemId, string Level, string Message);
