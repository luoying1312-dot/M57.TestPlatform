using CommunityToolkit.Mvvm.Input;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.App.ViewModels;

public partial class MainViewModel
{
    private readonly HashSet<TestNodeViewModel> _markedItems = new();
    private TestNodeViewModel? _selectionAnchor;
    private TestNodeViewModel? _rangeEnd;
    private HashSet<TestNodeViewModel>? _selectionBeforeRange;

    internal void ClearTestItemSelection(TestNodeViewModel? anchor = null)
    {
        foreach (var item in _markedItems) item.IsMultiSelected = false;
        _markedItems.Clear();
        _selectionAnchor = anchor;
        _rangeEnd = null;
        _selectionBeforeRange = null;
        RunTreeNodesCommand.NotifyCanExecuteChanged();
    }

    internal void ToggleTestItemSelection(TestNodeViewModel item)
    {
        if (_markedItems.Remove(item)) item.IsMultiSelected = false;
        else
        {
            _markedItems.Add(item);
            item.IsMultiSelected = true;
        }
        _selectionAnchor = item;
        _rangeEnd = null;
        _selectionBeforeRange = null;
        RunTreeNodesCommand.NotifyCanExecuteChanged();
    }

    internal void SelectTestItemRange(TestNodeViewModel item) =>
        SelectTestItemRange(item, VisibleTestItems(Nodes).ToList());

    internal TestNodeViewModel? ExtendTestItemRange(int direction)
    {
        var visible = VisibleTestItems(Nodes).ToList();
        if (visible.Count == 0) return null;
        var focus = _rangeEnd ?? SelectedNode ?? _selectionAnchor;
        var current = focus is null ? -1 : visible.IndexOf(focus);
        var next = current < 0 ? (direction > 0 ? 0 : visible.Count - 1) : Math.Clamp(current + direction, 0, visible.Count - 1);
        var item = visible[next];
        SelectTestItemRange(item, visible);
        return item;
    }

    private void SelectTestItemRange(TestNodeViewModel item, List<TestNodeViewModel> visible)
    {
        var end = visible.IndexOf(item);
        if (end < 0) return;
        var anchor = _selectionAnchor ?? SelectedNode;
        var start = anchor is null ? -1 : visible.IndexOf(anchor);
        if (start < 0) start = end;
        _selectionAnchor = visible[start];
        _rangeEnd = item;

        // 缩短连续范围时撤销该范围多选出的项，保留此前逐项选中的内容。
        _selectionBeforeRange ??= new HashSet<TestNodeViewModel>(_markedItems);
        var next = new HashSet<TestNodeViewModel>(_selectionBeforeRange);
        for (var i = Math.Min(start, end); i <= Math.Max(start, end); i++) next.Add(visible[i]);

        foreach (var previous in _markedItems)
            if (!next.Contains(previous)) previous.IsMultiSelected = false;
        _markedItems.Clear();
        foreach (var selected in next)
        {
            _markedItems.Add(selected);
            selected.IsMultiSelected = true;
        }
        RunTreeNodesCommand.NotifyCanExecuteChanged();
    }

    private static IEnumerable<TestNodeViewModel> VisibleTestItems(IEnumerable<TestNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.IsItem) yield return node;
            else if (node.IsExpanded)
                foreach (var item in VisibleTestItems(node.Children)) yield return item;
        }
    }

    private IEnumerable<TestItemDefinition> RunnableTreeItems(TestNodeViewModel? clicked) =>
        (clicked is not { IsItem: true } ? Enumerable.Empty<TestNodeViewModel>()
            : _markedItems.Contains(clicked) ? AllLeaves().Where(_markedItems.Contains) : [clicked])
        .Select(node => node.Definition!)
        .Where(item => item.Executor != TestEngine.ReportExecutorKey);

    internal string GetTreeRunLabel(TestNodeViewModel? clicked)
    {
        if (clicked is null || !_markedItems.Contains(clicked) || _markedItems.Count < 2) return RunNodeLabel;
        var count = RunnableTreeItems(clicked).Count();
        if (count == 0) return RunNodeLabel;
        return IsDv ? $"▶ Run {count} selected on {SelectedStation?.DisplayName ?? "Selected Station"}" : $"▶ Run {count} selected";
    }

    private bool CanRunTreeNodes(TestNodeViewModel? clicked) =>
        CanRunSelection && RunnableTreeItems(clicked).Any();

    [RelayCommand(CanExecute = nameof(CanRunTreeNodes))]
    private Task RunTreeNodesAsync(TestNodeViewModel? clicked)
    {
        if (!CanRunSelection) return Task.CompletedTask;
        var items = RunnableTreeItems(clicked).ToList();
        return items.Count == 0 ? Task.CompletedTask
            : RunRoundsAsync(RunMode.Selected, items, 1, TimeSpan.Zero, IsDv ? SelectedStation : null);
    }
}
