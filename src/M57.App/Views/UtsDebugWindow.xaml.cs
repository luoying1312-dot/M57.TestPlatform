using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using M57.App.ViewModels;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.App.Views;

/// <summary>
/// 1:1 复刻 LabVIEW TestMethod/Debug.vi（Debug Test）：
/// 支持在主界面正常运行期间进入单个工位单独 Debug（暂停当前工位主循环，其余工位继续运行，退出时自动恢复）。
/// </summary>
public partial class UtsDebugWindow : Window
{
    private const int MaxDisplayRows = 5000;
    /// <summary>导出复制使用的固定缓冲，避免按归档长度分配 byte[]（超过 2 GiB 时无法分配，且会造成内存峰值）。</summary>
    private const int DisplayArchiveCopyBufferSize = 1024 * 1024;
    private readonly MainViewModel _vm;
    private readonly ObservableCollection<ManualStepQueueItem> _stepItems = new();
    private readonly ObservableCollection<ManualFunctionGroupItem> _functionItems = new();
    private readonly ObservableCollection<ManualDisplayRow> _displayRows = new();
    private readonly object _displayArchiveSync = new();
    private FileStream? _displayArchive;
    private StreamWriter? _displayArchiveWriter;
    private string? _displayArchivePath;
    private string? _displayArchiveError;
    private Task? _displaySaveTask;
    private int _displaySaveBusy;

    private static readonly TimeSpan DebugReleaseDeadline = TimeSpan.FromSeconds(3);

    private CancellationTokenSource? _execCts;
    private CancellationTokenSource? _startCts;
    private Task? _execTask;
    private DebugSession? _debugSession;
    private bool _sessionStarted;
    private bool _isStarting;
    private bool _isExecuting;
    private bool _pausedByThisWindow;
    private bool _windowClosed;
    private bool _closeReady;
    private bool _closing;
    private int? _lockedStationIndex;
    private int _cycleCounter;
    private bool _initializing = true;

    public int? InitialStationIndex { get; }
    public int StationIndex => Math.Max(0, TargetModuleCombo.SelectedIndex);

    public UtsDebugWindow(MainViewModel vm, int? stationIndex = null)
    {
        InitializeComponent();
        _vm = vm;
        InitialStationIndex = stationIndex;

        StepListGrid.ItemsSource = _stepItems;
        FunctionListGrid.ItemsSource = _functionItems;
        DisplayTableGrid.ItemsSource = _displayRows;

        var idx = stationIndex ?? (vm.IsDv ? vm.SelectedStation?.Index ?? 0 : 0);
        TargetModuleCombo.SelectedIndex = Math.Clamp(idx, 0, Math.Max(0, TargetModuleCombo.Items.Count - 1));
        Title = $"Debug Test (Module {StationIndex + 1})";

        ReloadScriptItems();
        UpdateRunStateBanner();

        Closing += OnWindowClosing;
        _initializing = false;
    }

    private int? CurrentStationIndex => _vm.IsDv ? StationIndex : null;
    private string TargetLabel => $"Module{StationIndex + 1}";

    private void ReloadScriptItems()
    {
        _stepItems.Clear();
        _functionItems.Clear();

        var order = 0;
        foreach (var grp in _vm.FunctionGroups)
        {
            var groupSteps = grp.Children
                .SelectMany(c => c.Definition is not null ? [c] : c.Children)
                .Where(n => n.Definition is not null)
                .ToList();

            foreach (var node in groupSteps)
                _stepItems.Add(new ManualStepQueueItem(++order, node.Definition!));

            _functionItems.Add(new ManualFunctionGroupItem(grp.Title, groupSteps.Count, grp.IsChecked != false));
        }

        if (_stepItems.Count > 0)
        {
            StepListGrid.SelectedIndex = 0;
            PopulateDebugEditor(_stepItems[0]);
        }
        if (_functionItems.Count > 0)
            FunctionListGrid.SelectedIndex = 0;
    }

    private void UpdateRunStateBanner()
    {
        var stIdx = CurrentStationIndex;
        var running = _vm.IsStationRunning(stIdx);
        var paused = _vm.IsStationPaused(stIdx);

        if (_pausedByThisWindow || paused)
        {
            RunStateBadge.Background = (System.Windows.Media.Brush)FindResource("AccentLightBrush");
            RunStateText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            RunStateText.Text = $"{TargetLabel} · Paused for Single-Station Debug (others running normally)";
        }
        else if (running)
        {
            RunStateBadge.Background = (System.Windows.Media.Brush)FindResource("AccentLightBrush");
            RunStateText.Foreground = (System.Windows.Media.Brush)FindResource("RunBrush");
            RunStateText.Text = $"{TargetLabel} · Running (click Start to pause this station for Debug)";
        }
        else
        {
            RunStateBadge.Background = (System.Windows.Media.Brush)FindResource("PanelBrush");
            RunStateText.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
            RunStateText.Text = $"{TargetLabel} · Standby Ready";
        }
        CurrentModuleText.Text = TargetLabel;
    }

    private void UpdateControlStates()
    {
        var busy = _isStarting || _isExecuting;
        var sessionHeld = _debugSession is not null;
        TargetModuleCombo.IsEnabled = !_sessionStarted && !busy && !sessionHeld;
        BtnReload.IsEnabled = !busy && !sessionHeld;
        BtnStart.IsEnabled = !_sessionStarted && !busy && !sessionHeld;
        BtnStop.IsEnabled = _sessionStarted || busy || sessionHeld;
        BtnSendHeader.IsEnabled = _sessionStarted && !busy;
        BtnDebugSend.IsEnabled = _sessionStarted && !busy;
        UpdateRunStateBanner();
    }

    private void PopulateDebugEditor(ManualStepQueueItem item)
    {
        DebugTypeBox.Text = item.Type;
        DebugStepNoBox.Text = item.StepNo;
        DebugCommandBox.Text = item.Command;
        DebugResponseBox.Text = item.Response;
        CurrentModuleText.Text = TargetLabel;
        CurrentFunctionText.Text = item.Function;
        CurrentStepText.Text = item.StepNo;
    }

    private void OnTargetModuleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        Title = $"Debug Test (Module {StationIndex + 1})";
        UpdateRunStateBanner();
    }

    private async void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (_isStarting || _isExecuting || _windowClosed) return;
        BtnReload.IsEnabled = false;
        try
        {
            var path = _vm.EditableScriptPath;
            if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
                await _vm.LoadScriptAsync(path, remember: false);
            ReloadScriptItems();
            CurrentStepText.Text = $"Refreshed ({_stepItems.Count} steps)";
        }
        catch (Exception ex)
        {
            CurrentStepText.Text = "Refresh failed: " + ex.Message;
        }
        finally
        {
            if (!_windowClosed) UpdateControlStates();
        }
    }

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (_isStarting || _sessionStarted || _isExecuting || _windowClosed) return;
        if (_vm.IsCycleRunning)
        {
            CurrentStepText.Text = "Cycle test is running; single-station Debug is blocked.";
            return;
        }

        _isStarting = true;
        _lockedStationIndex = CurrentStationIndex;
        _startCts?.Dispose();
        _startCts = new CancellationTokenSource();
        var startCt = _startCts.Token;
        CurrentStepText.Text = "Entering Debug...";
        UpdateControlStates();
        DebugEntry entry = default;
        try
        {
            entry = await _vm.EnterStationDebugAsync(_lockedStationIndex, startCt);
            if (!string.IsNullOrEmpty(entry.DenialReason) || entry.Session is null)
            {
                CurrentStepText.Text = string.IsNullOrEmpty(entry.DenialReason)
                    ? "Debug was not started."
                    : entry.DenialReason;
                return;
            }
            _debugSession = entry.Session;
            _pausedByThisWindow = entry.StationPaused;
            if (_windowClosed || startCt.IsCancellationRequested)
            {
                var released = await ReleaseDebugOwnershipAsync();
                if (!released && !_windowClosed)
                    CurrentStepText.Text = "Debug start was cancelled, but the station is still held: " + CurrentStepText.Text;
                return;
            }
            _sessionStarted = true;
            CurrentStepText.Text = _pausedByThisWindow ? "Station paused · Ready to send" : "Single-station Debug active · Ready to send";
        }
        catch (OperationCanceledException)
        {
            _sessionStarted = false;
            if (_debugSession is not null)
                await ReleaseDebugOwnershipAsync();
            if (!_windowClosed) CurrentStepText.Text = "Debug start cancelled";
        }
        catch (Exception ex)
        {
            _sessionStarted = false;
            if (_debugSession is not null)
                await ReleaseDebugOwnershipAsync();
            if (!_windowClosed) CurrentStepText.Text = "Failed to start Debug: " + ex.Message;
        }
        finally
        {
            _isStarting = false;
            _startCts?.Dispose();
            _startCts = null;
            if (!_windowClosed) UpdateControlStates();
        }
    }

    private async void OnStopClick(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        _startCts?.Cancel();
        try { _execCts?.Cancel(); } catch (ObjectDisposedException) { }
        _sessionStarted = false;
        UpdateControlStates();
        var released = await ReleaseDebugOwnershipAsync();
        if (_windowClosed) return;
        CurrentStepText.Text = released ? "Debug stopped" : CurrentStepText.Text;
        UpdateControlStates();
    }

    /// <summary>
    /// 先让会话拒绝新命令并等在途命令结束，清理成功后才恢复工位。
    /// 超时或 CAN 关闭失败时保留原因，工位继续暂停。
    /// </summary>
    private async Task<bool> ReleaseDebugOwnershipAsync()
    {
        var session = _debugSession;
        if (session is null)
            return true;

        DebugReleaseResult release;
        try
        {
            release = await _vm.ReleaseStationDebugAsync(session, DebugReleaseDeadline);
        }
        catch (Exception ex)
        {
            CurrentStepText.Text = "Debug release failed: " + ex.GetType().Name + ": " + ex.Message;
            return false;
        }

        if (!release.ReadyToResume)
        {
            CurrentStepText.Text = release.Reason;
            return false;
        }

        _debugSession = null;
        _pausedByThisWindow = false;
        return true;
    }

    private void OnStepSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StepListGrid.SelectedItem is ManualStepQueueItem item)
            PopulateDebugEditor(item);
    }

    private async void OnHeaderSendClick(object sender, RoutedEventArgs e)
    {
        if (!_sessionStarted || _debugSession is null || _isExecuting) return;

        List<ManualStepQueueItem> targets;
        if (LeftModeTabs.SelectedIndex == 1)
        {
            var groups = FunctionListGrid.SelectedItems
                .OfType<ManualFunctionGroupItem>()
                .Select(g => g.Function)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (groups.Count == 0 && FunctionListGrid.SelectedItem is ManualFunctionGroupItem single)
                groups.Add(single.Function);
            targets = _stepItems.Where(s => groups.Contains(s.Function)).ToList();
        }
        else
        {
            targets = StepListGrid.SelectedItems
                .OfType<ManualStepQueueItem>()
                .OrderBy(s => s.Order)
                .ToList();
        }

        if (targets.Count == 0)
        {
            CurrentStepText.Text = "Select at least one test item first";
            return;
        }

        await ExecuteStepsAsync(targets);
    }

    private async void OnBottomSendClick(object sender, RoutedEventArgs e)
    {
        if (!_sessionStarted || _debugSession is null || _isExecuting) return;

        var selected = StepListGrid.SelectedItem as ManualStepQueueItem;
        var customCmd = (DebugCommandBox.Text ?? "").Trim();
        var typeText = (DebugTypeBox.Text ?? "").Trim();
        var respOverride = (DebugResponseBox.Text ?? "").Trim();

        // 未选中步骤或 Type 栏为空时，走明确定义的直发
        if (selected is null || string.IsNullOrWhiteSpace(typeText))
        {
            if (string.IsNullOrWhiteSpace(customCmd))
            {
                CurrentStepText.Text = "Command cannot be empty";
                return;
            }
            if (!string.IsNullOrWhiteSpace(respOverride))
            {
                CurrentStepText.Text = "Direct send does not support Response check; clear Response for direct send, or select a UDS script step";
                return;
            }
            _isExecuting = true;
            UpdateControlStates();
            try
            {
                CurrentModuleText.Text = TargetLabel;
                CurrentFunctionText.Text = string.IsNullOrWhiteSpace(typeText) ? "Direct" : typeText;
                CurrentStepText.Text = string.IsNullOrWhiteSpace(DebugStepNoBox.Text) ? customCmd : DebugStepNoBox.Text;

                var sent = await _vm.RunDebugSessionTransmitAsync(
                    _debugSession!, CurrentStationIndex, customCmd, 1, CanFrameKind.CanFdBrs, 0, CancellationToken.None);
                var outcome = new DirectProtocolOutcome(sent.Ok, sent.Summary, sent.Summary);
                AppendDisplayRow(new ManualDisplayRow
                {
                    StepNo = string.IsNullOrWhiteSpace(DebugStepNoBox.Text) ? "DirectCmd" : DebugStepNoBox.Text.Trim(),
                    Command = customCmd,
                    Response = respOverride,
                    Data = outcome.DisplaySummary.Replace('\r', ' ').Replace('\n', ' ').Trim(),
                    Result = outcome.Ok ? "Pass" : "Fail",
                });
                if (_displayRows.Count > 0) DisplayTableGrid.ScrollIntoView(_displayRows[^1]);
                CurrentStepText.Text = outcome.Ok ? "Direct send done" : "Direct send error";
            }
            catch (Exception ex)
            {
                CurrentStepText.Text = "Direct send failed: " + ex.Message;
            }
            finally
            {
                _isExecuting = false;
                UpdateControlStates();
            }
            return;
        }

        var typeChanged = !string.Equals(typeText, selected.Type, StringComparison.OrdinalIgnoreCase);
        var cmdChanged = !string.Equals(customCmd, selected.Command, StringComparison.Ordinal);
        var respChanged = !string.Equals(respOverride, selected.Response, StringComparison.Ordinal);

        if (!typeChanged && !cmdChanged && !respChanged)
        {
            await ExecuteStepsAsync([new ManualStepQueueItem(selected.Order, selected.Definition.Clone())]);
            return;
        }

        if (typeChanged)
        {
            CurrentStepText.Text = $"Changing step type '{selected.Type}' to '{typeText}' is not supported; clear Type for direct send";
            return;
        }

        if (selected.Definition.Executor != ScriptFormat.UdsExecutor)
        {
            CurrentStepText.Text = $"Overriding request/response for executor '{selected.Definition.Executor}' is not supported";
            return;
        }

        if (string.IsNullOrWhiteSpace(customCmd))
        {
            CurrentStepText.Text = "Command cannot be empty";
            return;
        }

        var itemToRun = selected.Definition.Clone();
        itemToRun.Command = customCmd;
        itemToRun.Params["request"] = customCmd;
        itemToRun.Params["expect"] = respOverride;

        await ExecuteStepsAsync([new ManualStepQueueItem(selected.Order, itemToRun)]);
    }

    private async Task ExecuteStepsAsync(IReadOnlyList<ManualStepQueueItem> targets)
    {
        var prevCts = _execCts;
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        var cts = new CancellationTokenSource();
        _execCts = cts;
        var ct = cts.Token;

        _isExecuting = true;
        UpdateControlStates();
        var runTask = RunStepsCoreAsync(targets, ct);
        _execTask = runTask;
        try
        {
            await runTask;
        }
        finally
        {
            if (ReferenceEquals(_execTask, runTask)) _execTask = null;
            if (ReferenceEquals(_execCts, cts)) _execCts = null;
            cts.Dispose();
            _isExecuting = false;
            if (!_windowClosed) UpdateControlStates();
        }
    }

    private async Task RunStepsCoreAsync(IReadOnlyList<ManualStepQueueItem> targets, CancellationToken ct)
    {
        try
        {
            foreach (var step in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (_windowClosed) return;
                CurrentModuleText.Text = TargetLabel;
                CurrentFunctionText.Text = step.Function;
                CurrentStepText.Text = step.StepNo;
                PopulateDebugEditor(step);

                _cycleCounter++;
                if (_debugSession is null)
                {
                    CurrentStepText.Text = "Debug session is not active.";
                    return;
                }
                var res = await _vm.RunDebugSessionStepAsync(_debugSession, step.Definition, CurrentStationIndex, ct);
                if (_windowClosed) return;
                foreach (var row in ManualDebugHelper.BuildDisplayRows(step.Definition, res, _cycleCounter))
                    AppendDisplayRow(row);

                if (_displayRows.Count > 0)
                    DisplayTableGrid.ScrollIntoView(_displayRows[^1]);
                CurrentStepText.Text = $"{res.Status}: {step.StepNo}";
            }
        }
        catch (OperationCanceledException)
        {
            if (!_windowClosed) CurrentStepText.Text = "Aborted";
        }
        catch (Exception ex)
        {
            if (!_windowClosed) CurrentStepText.Text = "Execution failed: " + ex.Message;
        }
    }

    private void AppendDisplayRow(ManualDisplayRow row)
    {
        if (_windowClosed) return;
        lock (_displayArchiveSync)
        {
            try
            {
                if (_displayArchiveWriter is null)
                {
                    var path = Path.Combine(Path.GetTempPath(), $"m57-debug-{Guid.NewGuid():N}.csv");
                    // 允许另开只读句柄做快照。不共享写，避免别的句柄改归档。
                    // FileShare.Delete 让快照句柄在 DeleteOnClose 期间仍能打开。
                    _displayArchive = CreateDisplayArchiveStream(path);
                    _displayArchivePath = path;
                    _displayArchiveWriter = new StreamWriter(_displayArchive, new UTF8Encoding(true), leaveOpen: true);
                    _displayArchiveWriter.WriteLine(ManualDebugHelper.DisplayCsvHeader);
                }
                ManualDebugHelper.WriteDisplayCsvRow(_displayArchiveWriter, row);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _displayArchiveError = error.Message;
                throw;
            }

            if (_displayRows.Count >= MaxDisplayRows)
            {
                var drop = Math.Min(_displayRows.Count, _displayRows.Count - MaxDisplayRows + 200);
                for (var i = 0; i < drop; i++) _displayRows.RemoveAt(0);
            }
            _displayRows.Add(row);
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        lock (_displayArchiveSync)
        {
            DisposeDisplayArchive();
            _displayArchiveError = null;
            _displayRows.Clear();
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e) =>
        await SaveDisplayArchiveAsync(() => ManualDebugHelper.SelectDisplayCsvPath(this, $"Debug_{TargetLabel}"));

    private async Task SaveDisplayArchiveAsync(Func<string?> selectPath)
    {
        if (_displayArchiveError is { } archiveError)
        {
            CurrentStepText.Text = "Debug result archive is incomplete: " + archiveError;
            return;
        }
        if (Interlocked.Exchange(ref _displaySaveBusy, 1) != 0) return;

        Task? save = null;
        DisplayArchiveSnapshot? snapshot = null;
        try
        {
            var path = selectPath();
            if (string.IsNullOrWhiteSpace(path) || _windowClosed)
                return;

            // 确认保存路径后同步固定归档快照，避免后台启动前被 Clear 清空。
            snapshot = CaptureDisplayArchiveSnapshot();
            var captured = snapshot.Value;
            save = Task.Run(() => SaveDisplayArchiveSnapshot(path, captured));
            snapshot = null;
            _displaySaveTask = save;

            await save;
            if (!_windowClosed)
                CurrentStepText.Text = $"Saved: {Path.GetFileName(path)}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (!_windowClosed)
                CurrentStepText.Text = "Save failed: " + error.Message;
        }
        finally
        {
            snapshot?.Reader?.Dispose();
            if (save is not null && ReferenceEquals(_displaySaveTask, save)) _displaySaveTask = null;
            Interlocked.Exchange(ref _displaySaveBusy, 0);
        }
    }

    /// <summary>
    /// 后台导出已捕获的固定长度归档快照。复制在锁外用固定缓冲完成，
    /// 追加、清空和关窗不会被整文件读取堵住。
    /// 不移动写入流位置，复制失败后的追加仍写在归档末尾。
    /// 临时文件与目标在同一目录，成功后才替换，失败不截断已有文件。
    /// 没有归档文件时改为流式导出当前表格。
    /// </summary>
    private static void SaveDisplayArchiveSnapshot(string path, DisplayArchiveSnapshot snapshot)
    {
        try
        {
            var buffer = new byte[DisplayArchiveCopyBufferSize];
            CommitDisplayCsv(path, destination => WriteDisplayArchiveSnapshot(destination, snapshot, buffer));
        }
        finally
        {
            snapshot.Reader?.Dispose();
        }
    }

    /// <summary>
    /// 在归档锁内取得一致的长度和读取句柄。读取句柄有自己的文件位置，
    /// 写入句柄保持在末尾，清空或关窗释放写入句柄后快照仍可读。
    /// </summary>
    private DisplayArchiveSnapshot CaptureDisplayArchiveSnapshot()
    {
        lock (_displayArchiveSync)
        {
            if (_displayArchiveError is { } archiveError)
                throw new IOException("Debug result archive is incomplete: " + archiveError);
            if (_displayArchive is null)
                return new DisplayArchiveSnapshot(_displayRows.ToArray());

            _displayArchiveWriter?.Flush();
            _displayArchive.Flush(flushToDisk: false);
            var length = _displayArchive.Length;
            if (string.IsNullOrEmpty(_displayArchivePath))
                throw new IOException("Debug result archive is unavailable.");
            var reader = OpenDisplayArchiveSnapshot(_displayArchivePath);
            return new DisplayArchiveSnapshot(reader, length);
        }
    }

    private static void WriteDisplayArchiveSnapshot(Stream destination, DisplayArchiveSnapshot snapshot, byte[] buffer)
    {
        if (snapshot.Reader is { } reader)
            CopyExact(reader, destination, snapshot.Length, buffer);
        else
            WriteDisplayRows(destination, snapshot.Rows ?? []);
    }

    private static FileStream CreateDisplayArchiveStream(string path) =>
        new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete,
            bufferSize: 16 * 1024, FileOptions.DeleteOnClose);

    private static FileStream OpenDisplayArchiveSnapshot(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 64 * 1024, FileOptions.SequentialScan);

    /// <summary>按 long 长度分块复制。缓冲大小固定，不随归档变大。</summary>
    private static void CopyExact(Stream source, Stream destination, long count, byte[] buffer)
    {
        if (count < 0)
            throw new IOException("Debug result archive length is invalid.");
        if (buffer.Length == 0)
            throw new ArgumentException("Copy buffer is empty.", nameof(buffer));
        var remaining = count;
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = source.Read(buffer, 0, toRead);
            if (read == 0)
                throw new EndOfStreamException("Debug result archive ended before it could be copied.");
            destination.Write(buffer, 0, read);
            remaining -= read;
        }
    }

    private static void WriteDisplayRows(Stream destination, IReadOnlyList<ManualDisplayRow> rows)
    {
        using var writer = new StreamWriter(destination, new UTF8Encoding(true), bufferSize: 16 * 1024, leaveOpen: true);
        writer.WriteLine(ManualDebugHelper.DisplayCsvHeader);
        foreach (var row in rows)
            ManualDebugHelper.WriteDisplayCsvRow(writer, row);
    }

    private static void CommitDisplayCsv(string path, Action<Stream> write)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new IOException("The CSV destination does not have a directory.");
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       bufferSize: 64 * 1024, FileOptions.SequentialScan))
            {
                write(temp);
                temp.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
                File.Replace(tempPath, fullPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, fullPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    private readonly struct DisplayArchiveSnapshot
    {
        public DisplayArchiveSnapshot(ManualDisplayRow[] rows)
        {
            Rows = rows;
        }

        public DisplayArchiveSnapshot(FileStream reader, long length)
        {
            Reader = reader;
            Length = length;
        }

        public FileStream? Reader { get; }
        public long Length { get; }
        public ManualDisplayRow[]? Rows { get; }
    }

    private void CloseDisplayArchive()
    {
        lock (_displayArchiveSync)
            DisposeDisplayArchive();
    }

    private void DisposeDisplayArchive()
    {
        try { _displayArchiveWriter?.Dispose(); }
        catch (IOException) { }
        finally
        {
            _displayArchiveWriter = null;
            var stream = _displayArchive;
            _displayArchive = null;
            _displayArchivePath = null;
            stream?.Dispose();
        }
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();

    private async void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closeReady) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _windowClosed = true;
        try { _startCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _execCts?.Cancel(); } catch (ObjectDisposedException) { }
        _sessionStarted = false;

        var saveError = "";
        try
        {
            if (_displaySaveTask is { IsCompleted: false } save)
            {
                var finished = await Task.WhenAny(save, Task.Delay(DebugReleaseDeadline));
                if (!ReferenceEquals(finished, save))
                    saveError = $"Display save was still running when the {DebugReleaseDeadline.TotalSeconds:0.###}s close deadline expired.";
            }
        }
        catch (Exception ex)
        {
            saveError = "Display save failed: " + ex.GetType().Name + ": " + ex.Message;
        }

        var released = false;
        try
        {
            released = await ReleaseDebugOwnershipAsync();
        }
        catch (Exception ex)
        {
            CurrentStepText.Text = "Debug close failed: " + ex.GetType().Name + ": " + ex.Message;
        }

        if (!released || !string.IsNullOrEmpty(saveError))
        {
            if (!string.IsNullOrEmpty(saveError))
                CurrentStepText.Text = string.IsNullOrEmpty(CurrentStepText.Text) ? saveError : CurrentStepText.Text + " " + saveError;
            _windowClosed = false;
            _closing = false;
            try { UpdateControlStates(); } catch (Exception) { /* 窗口正在销毁时控件可能已不可用 */ }
            return;
        }

        CloseDisplayArchive();

        // 若前面的清理全部同步完成，当前仍处于 WM_CLOSE / OnClosing 调用栈内；
        // 先让出 Dispatcher 帧退出本次 Closing，再二次触发真正的 Close()。
        await System.Windows.Threading.Dispatcher.Yield();
        _closeReady = true;
        Close();
    }

    internal async Task ExerciseDemoAsync()
    {
        _sessionStarted = true;
        UpdateControlStates();
        if (_stepItems.Count > 1)
        {
            StepListGrid.SelectedIndex = 1;
            PopulateDebugEditor(_stepItems[1]);
            CurrentStepText.Text = $"Ready: {_stepItems[1].StepNo}";
        }
        await Task.Delay(80);
    }
}
