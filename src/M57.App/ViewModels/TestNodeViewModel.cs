using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using M57.Core.Models;

namespace M57.App.ViewModels;

public enum NodeKind { Category, Group, Item }

/// <summary>测试树节点：大类 → 分组 → 测试项，支持三态勾选。</summary>
public partial class TestNodeViewModel : ObservableObject
{
    private bool? _isChecked = false;
    private bool _updating;

    public NodeKind Kind { get; }
    public string Title { get; }
    public TestItemDefinition? Definition { get; }
    public TestNodeViewModel? Parent { get; }
    public ObservableCollection<TestNodeViewModel> Children { get; } = new();
    public ICommand? RunCommand { get; init; }
    /// <summary>是否为循环准备/休眠阶段展示的辅助节点（不参与工作勾选和 Config 序列勾选）。</summary>
    public bool IsCycleAux { get; init; }

    [ObservableProperty] private TestStatus _status = TestStatus.NotRun;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isMultiSelected;
    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRuntimeBadge))]
    private string _runtimeBadge = "";

    public bool HasRuntimeBadge => !string.IsNullOrEmpty(RuntimeBadge);

    /// <summary>分组在原台架 TestGroup 表 Sequence 列的取值：S = 多工位轮流，P = 多工位并行；未标注时按并行显示 P。</summary>
    public string SequenceMode
    {
        get
        {
            var definition = Definition ?? Children.FirstOrDefault(c => c.Definition is not null)?.Definition;
            var mode = definition?.Params[M57.Core.Scripts.ScriptFormat.GroupSequenceParam]?.ToString();
            return string.IsNullOrWhiteSpace(mode) ? "P" : mode.Trim().ToUpperInvariant();
        }
    }

    public TestNodeViewModel(NodeKind kind, string title, TestNodeViewModel? parent = null, TestItemDefinition? definition = null)
    {
        Kind = kind;
        Title = title;
        Parent = parent;
        Definition = definition;
    }

    public string Id => Definition?.Id ?? "";
    public bool IsItem => Kind == NodeKind.Item;
    public string Display => IsItem ? $"{Definition!.Id}  {Definition.Name}" : Title;

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            // 用户点击三态复选框时，从“选中”切到“不确定”视为取消勾选
            if (!_updating && value is null) value = false;
            if (!SetProperty(ref _isChecked, value)) return;
            if (_updating) return;
            if (value is bool b)
                foreach (var child in Children) child.SetFromParent(b);
            Parent?.RefreshFromChildren();
            CheckedChanged?.Invoke();
        }
    }

    /// <summary>勾选状态变化（仅由用户操作的节点触发一次）。</summary>
    public event Action? CheckedChanged;

    private void SetFromParent(bool value)
    {
        _updating = true;
        IsChecked = value;
        _updating = false;
        foreach (var child in Children) child.SetFromParent(value);
    }

    private void RefreshFromChildren()
    {
        bool? state = Children.All(c => c.IsChecked == true) ? true
            : Children.All(c => c.IsChecked == false) ? false : null;
        _updating = true;
        IsChecked = state;
        _updating = false;
        Parent?.RefreshFromChildren();
    }

    /// <summary>不触发事件地设置叶子节点勾选状态（加载工程时使用）。</summary>
    public void SetCheckedSilently(bool value)
    {
        _updating = true;
        IsChecked = value;
        _updating = false;
    }

    public void RefreshUpwards()
    {
        if (Children.Count > 0)
        {
            foreach (var c in Children) c.RefreshUpwards();
            bool? state = Children.All(c => c.IsChecked == true) ? true
                : Children.All(c => c.IsChecked == false) ? false : null;
            _updating = true;
            IsChecked = state;
            _updating = false;
        }
    }

    public IEnumerable<TestNodeViewModel> Leaves()
    {
        if (IsItem) { yield return this; yield break; }
        foreach (var c in Children)
        foreach (var leaf in c.Leaves())
            yield return leaf;
    }

    /// <summary>根据子节点汇总分组状态与统计。</summary>
    public void RefreshGroupStatus()
    {
        if (IsItem) return;
        foreach (var c in Children) c.RefreshGroupStatus();
        var leaves = Leaves().ToList();
        var ran = leaves.Where(l => l.Status != TestStatus.NotRun).ToList();
        if (leaves.Any(l => l.Status == TestStatus.Running)) Status = TestStatus.Running;
        else if (ran.Count == 0) Status = TestStatus.NotRun;
        else if (ran.Any(l => l.Status is TestStatus.Fail or TestStatus.Error)) Status = TestStatus.Fail;
        else if (ran.Any(l => l.Status is TestStatus.Warn or TestStatus.Aborted)) Status = TestStatus.Warn;
        else Status = TestStatus.Pass;
        Summary = ran.Count == 0 ? $"{leaves.Count} items" : $"{ran.Count(l => l.Status == TestStatus.Pass)}/{leaves.Count}";
    }
}

/// <summary>参数面板中的一行（值以 JSON 文本编辑）。</summary>
public partial class ParamRow : ObservableObject
{
    public string Key { get; init; } = "";
    [ObservableProperty] private string _value = "";
}

/// <summary>执行日志的一行。</summary>
public sealed record LogRow(string Time, string Station, string ItemId, string Level, string Message);

/// <summary>结果表的一行。</summary>
public sealed class ResultRow
{
    public int Index { get; init; }
    public required TestResult Result { get; init; }
    public string ItemId => Result.ItemId;
    public string Name => Result.Name;
    public TestStatus Status => Result.Status;
    public string StatusText => M57.Core.Engine.TestEngine.StatusText(Result.Status);
    public string Message => Result.Message;
    public string Duration => Result.DurationMs.ToString("0");
    public string Time => Result.StartTime.ToString("HH:mm:ss");
    public IReadOnlyList<Measurement> Measurements => Result.Measurements;
    public IReadOnlyList<RawExchange> Raw => Result.Raw;
}
