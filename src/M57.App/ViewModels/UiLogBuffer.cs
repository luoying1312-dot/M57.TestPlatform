using System.Collections.ObjectModel;
using System.Windows.Threading;
using M57.Core.Models;

namespace M57.App.ViewModels;

/// <summary>
/// UI 日志缓冲器：合并短时间内的大量日志推送，按固定间隔批量写入列表并触发一次滚动。
/// </summary>
public sealed class UiLogBuffer : IDisposable
{
    private const int MaxRowsPerFlush = 128;
    private readonly ObservableCollection<LogRow> _target;
    private readonly Dispatcher _ui;
    private readonly int _maxRows;
    private readonly object _sync = new();
    private readonly Queue<LogRow> _pending = new();
    private readonly DispatcherTimer _timer;
    private bool _flushScheduled;
    private volatile bool _disposed;

    public event Action? BatchAppended;

    public UiLogBuffer(ObservableCollection<LogRow> target, Dispatcher ui, int maxRows = 4000, int flushIntervalMs = 50)
    {
        _target = target;
        _ui = ui;
        _maxRows = maxRows;
        _timer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(flushIntervalMs) };
        _timer.Tick += (_, _) => Flush();
    }

    public void Enqueue(LogEntry entry, string station = "")
    {
        if (_disposed) return;
        var row = new LogRow(entry.Time.ToString("HH:mm:ss.fff"), station, entry.ItemId, entry.Level, entry.Message);
        lock (_sync)
        {
            if (_disposed) return;
            _pending.Enqueue(row);
            while (_pending.Count > _maxRows) _pending.Dequeue();
            if (_flushScheduled) return;
            _flushScheduled = true;
        }
        if (_ui.CheckAccess()) StartTimer();
        else _ui.InvokeAsync(StartTimer, DispatcherPriority.Background);
    }

    private void StartTimer()
    {
        if (!_disposed) _timer.Start();
    }

    private void Flush()
    {
        List<LogRow> batch;
        lock (_sync)
        {
            var count = Math.Min(_pending.Count, MaxRowsPerFlush);
            batch = new List<LogRow>(count);
            for (var i = 0; i < count; i++) batch.Add(_pending.Dequeue());
            if (_pending.Count == 0)
            {
                _timer.Stop();
                _flushScheduled = false;
            }
        }

        if (batch.Count == 0) return;
        if (batch.Count >= _maxRows)
        {
            _target.Clear();
            foreach (var row in batch.Skip(batch.Count - _maxRows)) _target.Add(row);
        }
        else
        {
            var overflow = _target.Count + batch.Count - _maxRows;
            if (overflow > 0)
            {
                for (var i = 0; i < overflow && _target.Count > 0; i++)
                    _target.RemoveAt(0);
            }
            foreach (var row in batch) _target.Add(row);
        }

        BatchAppended?.Invoke();
    }

    public void Clear()
    {
        lock (_sync) _pending.Clear();
        if (_ui.CheckAccess()) _target.Clear();
        else _ui.BeginInvoke(() => _target.Clear());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sync) _pending.Clear();
        if (_ui.CheckAccess()) _timer.Stop();
        else _ui.BeginInvoke(() => _timer.Stop());
    }
}
