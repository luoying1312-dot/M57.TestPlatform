using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using M57.App.ViewModels;
using M57.Core.Models;

namespace M57.App;

/// <summary>
/// 应用入口。命令行：
///   "FigKey Test Suite.exe" [工程文件.fk]
///   "FigKey Test Suite.exe" --demo dv|ee|emc|run [--script 脚本.xlsx] [--tab N] [--shot 截图.png] [--exit]
///     仿真模式下加载脚本、点一次“启动”并可截图，用于演示 / 冒烟验证。dv / ee / emc 加载对应的默认脚本；
///     --script 加载指定脚本（此时 --demo 取任意值都只表示“启动”）。
///   DV 六工位附加参数：[--station N] 选中第 N 个工位  [--disable 2,5] 禁用工位  [--inject voltage|temp|dtc|boot|fault] 向选中工位注入故障
///   循环测试：--script 原有工作簿.xlsx --cycle 循环表.xlsx [--rounds N] [--interval 秒] [--timescale 倍率]（倍率只在仿真模式下有效）
/// </summary>
public partial class App : Application
{
    public const string DisplayName = "FigKey Test Suite";
    private static readonly object ExceptionLogLock = new();
    private int _showingExceptionDialog;
    private bool _automatedCli;

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length >= 2 && e.Args[0] == "--native-worker")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                var code = await M57.Core.Comm.Rsu.NativeWorkerHost.RunAsync(e.Args[1]);
                Environment.Exit(code);
            }
            catch (Exception ex)
            {
                RecordAppException("OnStartup.NativeWorker", ex, isTerminating: true);
                Environment.Exit(1);
            }
            return;
        }
        base.OnStartup(e);
        M57.App.Localization.Loc.Instance.LoadSavedLanguage();
        RegisterGlobalExceptionHandlers();

        string? project = null, demo = null, shot = null, inject = null, disable = null, script = null, editor = null, manualShot = null, nimaxShot = null;
        string? cycle = null, timeScale = null, rounds = null, interval = null, soakMinutes = null, soakResult = null;
        var midShot = 0.0;
        var tab = -1;
        var station = 0;
        var exit = false;
        for (var i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--demo" when i + 1 < e.Args.Length: demo = e.Args[++i]; break;
                case "--shot" when i + 1 < e.Args.Length: shot = e.Args[++i]; break;
                case "--tab" when i + 1 < e.Args.Length: int.TryParse(e.Args[++i], out tab); break;
                case "--station" when i + 1 < e.Args.Length: int.TryParse(e.Args[++i], out station); break;
                case "--inject" when i + 1 < e.Args.Length: inject = e.Args[++i]; break;
                case "--disable" when i + 1 < e.Args.Length: disable = e.Args[++i]; break;
                case "--script" when i + 1 < e.Args.Length: script = e.Args[++i]; break;
                case "--editor" when i + 1 < e.Args.Length: editor = e.Args[++i]; break;
                case "--manual-shot" when i + 1 < e.Args.Length: manualShot = e.Args[++i]; break;
                case "--nimax-shot" when i + 1 < e.Args.Length: nimaxShot = e.Args[++i]; break;
                case "--cycle" when i + 1 < e.Args.Length: cycle = e.Args[++i]; break;
                case "--timescale" when i + 1 < e.Args.Length: timeScale = e.Args[++i]; break;
                case "--rounds" when i + 1 < e.Args.Length: rounds = e.Args[++i]; break;
                case "--interval" when i + 1 < e.Args.Length: interval = e.Args[++i]; break;
                case "--soak-minutes": soakMinutes = i + 1 < e.Args.Length ? e.Args[++i] : ""; break;
                case "--soak-result": soakResult = i + 1 < e.Args.Length ? e.Args[++i] : ""; break;
                case "--midshot" when i + 1 < e.Args.Length: double.TryParse(e.Args[++i], System.Globalization.CultureInfo.InvariantCulture, out midShot); break;
                case "--exit": exit = true; break;
                default:
                    if (ConfigStore.IsProjectFile(e.Args[i])) project = e.Args[i];
                    break;
            }
        }

        TimeSpan? soakDuration = null;
        if (soakMinutes is not null || soakResult is not null)
        {
            if (demo is null || script is null || cycle is null || !exit || string.IsNullOrWhiteSpace(soakResult) ||
                !double.TryParse(soakMinutes, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) ||
                !double.IsFinite(minutes) || minutes <= 0 || minutes > TimeSpan.FromDays(30).TotalMinutes)
            {
                Shutdown(2);
                return;
            }
            soakDuration = TimeSpan.FromMinutes(minutes);
            if (soakDuration <= TimeSpan.Zero)
            {
                Shutdown(2);
                return;
            }
        }

        _automatedCli = exit || demo is not null || shot is not null || editor is not null || manualShot is not null || nimaxShot is not null;
        if (demo is not null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("M57_DATA_DIR")))
        {
            var simulationDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "M57TestPlatform-Simulation");
            Environment.SetEnvironmentVariable("M57_DATA_DIR", simulationDir);
        }
        var vm = new MainViewModel
        {
            // 仅显式传入 --demo 命令行时启用本地仿真模式，正常产线启动始终强制实机硬件模式
            AllowCliSimulation = demo is not null,
            CliCycleDurationLimit = soakDuration,
        };
        var window = new MainWindow(vm)
        {
            SuppressClosePrompts = _automatedCli,
        };
        MainWindow = window;
        window.Show();
        try
        {
            await vm.InitializeAsync(project);
        }
        catch (Exception ex)
        {
            RecordAppException("OnStartup.InitializeAsync", ex);
            if (!_automatedCli)
                MessageBox.Show(window, "Initialization failed:\n" + ex.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
            if (exit) window.Close();
            return;
        }

        if (demo is null && shot is null && editor is null && manualShot is null && nimaxShot is null) return;
        try
        {
            // 演示前先加载脚本：--script 指定的脚本，或对应测试类型的默认脚本
            if (script is not null)
            {
                vm.ManualScriptPath = script;
                if (!await vm.LoadScriptAsync(script) && soakDuration is not null)
                    throw new InvalidDataException("Unable to load the requested soak sequence.");
            }
            else
                switch (demo)
                {
                    case "dv": await vm.SwitchTestKindAsync(TestKind.DV); break;
                    case "emc": await vm.SwitchTestKindAsync(TestKind.EMC); break;
                    case "ee": await vm.SwitchTestKindAsync(TestKind.EE); break;
                }
            // 循环测试：--cycle 循环表.xlsx，仿真验证时用 --timescale 缩短时长；--rounds / --interval 对应界面上的轮数和默认间隔
            if (cycle is not null && !vm.LoadCycleScript(cycle) && soakDuration is not null)
                throw new InvalidDataException("Unable to load the requested soak power table.");
            if (rounds is not null) vm.LoopCountText = rounds;
            if (timeScale is not null) vm.CycleTimeScaleText = timeScale;
            if (interval is not null) vm.CycleIntervalText = interval;
            if (disable is not null)
                foreach (var part in disable.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    if (int.TryParse(part, out var n) && n >= 1 && n <= vm.Stations.Count) vm.Stations[n - 1].Enabled = false;
            if (station >= 1 && station <= vm.Stations.Count) vm.SelectedStation = vm.Stations[station - 1];
            switch (inject)
            {
                case "voltage": vm.InjectVoltage = true; break;
                case "temp": vm.InjectTemperature = true; break;
                case "dtc": vm.InjectDtc = true; break;
                case "boot": vm.InjectBoot = true; break;
                case "fault": vm.InjectFault = true; break;
            }
            // --midshot 秒数：启动后隔这么久先截一张运行中的画面（文件名在 --shot 的基础上加 .running）
            if (demo is not null && shot is not null && midShot > 0)
            {
                var runningShot = Path.ChangeExtension(shot, ".running.png");
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(midShot) };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    if (tab >= 0) vm.SelectedTab = tab;
                    Dispatcher.BeginInvoke(() => SaveScreenshot(window, runningShot), DispatcherPriority.ApplicationIdle);
                };
                timer.Start();
            }
            if (demo is not null) await vm.StartCommand.ExecuteAsync(null);      // 等同于点击“启动”
            if (soakDuration is not null) return;
            if (tab >= 0) vm.SelectedTab = tab;
            // --editor 工作表:行号[,行号…]：打开脚本编辑窗口，依次发送这些行；截图时截编辑窗口
            Window target = window;
            if (editor is not null && window.OpenScriptEditor() is { } editorWindow)
            {
                await editorWindow.DemoAsync(editor);
                target = editorWindow;
            }
            if (shot is not null)
            {
                await Task.Delay(tab == MainViewModel.MonitorTabIndex ? 6000 : 800);      // 监控页多等几秒积累曲线数据
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(target, shot);
            }
            if (manualShot is not null)
            {
                Directory.CreateDirectory(manualShot);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(window, Path.Combine(manualShot, "verify_default_main.png"));

                var mw = new M57.App.Views.UtsManualWindow(vm) { Owner = window };
                mw.Show();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_default_manual.png"));
                await mw.ExerciseDemoAsync(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_manual_tab1.png"));
                await mw.ExerciseDemoAsync(1);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(mw, Path.Combine(manualShot, "verify_manual_tab2.png"));
                mw.Close();

                var dw = new M57.App.Views.UtsDebugWindow(vm) { Owner = window };
                dw.Show();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await dw.ExerciseDemoAsync();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(dw, Path.Combine(manualShot, "verify_debug_win.png"));
                dw.Close();

                var cw = new M57.App.Views.UtsConfigWindow(vm) { Owner = window };
                cw.Show();
                cw.ExerciseConfigDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_script.png"));
                cw.ExerciseConfigDemo(1);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_sys.png"));
                cw.ExerciseConfigDemo(2);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_can.png"));
                cw.ExerciseConfigDemo(3);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(cw, Path.Combine(manualShot, "verify_config_rf.png"));

                var nw = new M57.App.Views.UtsNiMaxWindow(vm) { Owner = cw };
                nw.Show();
                nw.ExerciseDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(nw, Path.Combine(manualShot, "verify_nimax.png"));
                nw.Close();
                cw.Close();
            }
            if (nimaxShot is not null)
            {
                var nw = new M57.App.Views.UtsNiMaxWindow(vm) { Owner = window };
                nw.Show();
                nw.ExerciseDemo(0);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                SaveScreenshot(nw, nimaxShot);
                nw.Close();
            }
        }
        catch (Exception ex)
        {
            RecordAppException("OnStartup.CliDemo", ex);
            if (!_automatedCli)
                MessageBox.Show(window, "CLI demo execution failed:\n" + ex.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (soakDuration is not null)
            {
                var exitCode = 2;
                try
                {
                    var runStatus = vm.RunInfoText;
                    await vm.BeginOrGetShutdownTask();
                    var logsFlushed = vm.FlushSoakLogs();
                    vm.FinalizeShutdownLogs();
                    var summary = vm.LastCycleSummary;
                    var result = new
                    {
                        ProcessId = Environment.ProcessId,
                        DurationRequestedMinutes = soakDuration.Value.TotalMinutes,
                        LogsFlushed = logsFlushed,
                        ApplicationShutdownCompleted = true,
                        Result = summary is null ? null : new
                        {
                            summary.Overall, summary.Error, summary.Aborted, summary.Started, summary.Stopped,
                            summary.DurationLimitReached, summary.RoundsPlanned, summary.RoundsCompleted,
                            summary.TotalPhasesExecuted, summary.PassSteps, summary.FailSteps, summary.WarnSteps, summary.SkipSteps,
                            summary.NotExecutedSteps, summary.UnavailableSteps, summary.IncompletePhases,
                            summary.DataRows, summary.FailRows, summary.BusLogWriteFailures,
                            summary.Stations, summary.LogDirectory,
                        },
                        Status = runStatus,
                    };
                    var destination = Path.GetFullPath(soakResult!);
                    var temporary = destination + ".tmp";
                    File.WriteAllText(temporary, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
                    File.Move(temporary, destination, overwrite: true);
                    if (logsFlushed && summary is { Overall: "PASS", FailRows: 0 })
                        exitCode = 0;
                }
                catch (Exception ex)
                {
                    RecordAppException("OnStartup.SoakShutdown", ex);
                }
                window.FinishAutomatedShutdown(exitCode);
            }
            else if (exit) window.Close();
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            RecordAppException("DispatcherUnhandledException", args.Exception);
            if (IsFatalException(args.Exception)) return;
            args.Handled = true;
            if (!_automatedCli && Interlocked.CompareExchange(ref _showingExceptionDialog, 1, 0) == 0)
            {
                try
                {
                    MessageBox.Show("An unhandled exception occurred:\n" + args.Exception.Message, DisplayName, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    Volatile.Write(ref _showingExceptionDialog, 0);
                }
            }
            if (Windows.Count == 0)
                Shutdown(1);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            RecordAppException("TaskScheduler.UnobservedTaskException", args.Exception);
            if (!IsFatalException(args.Exception))
                args.SetObserved();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            RecordAppException("AppDomain.UnhandledException", args.ExceptionObject as Exception, args.IsTerminating);
        };
    }

    private static bool IsFatalException(Exception? ex)
    {
        if (ex is null) return false;
        if (ex is OutOfMemoryException or StackOverflowException or AccessViolationException
            or AppDomainUnloadedException or BadImageFormatException or InvalidProgramException)
            return true;
        if (ex is AggregateException agg)
            return agg.InnerExceptions.Any(IsFatalException);
        return ex.InnerException is not null && IsFatalException(ex.InnerException);
    }

    private static void RecordAppException(string source, Exception? ex, bool isTerminating = false)
    {
        try
        {
            var dataDir = Environment.GetEnvironmentVariable("M57_DATA_DIR") is { Length: > 0 } custom
                ? custom
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "M57TestPlatform");
            var logDir = Path.Combine(dataDir, "logs");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, $"app_exceptions_{DateTime.Now:yyyyMMdd}.log");
            var detail = ex is null ? "(non-Exception object)" : $"{ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}";
            var entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}]{(isTerminating ? " [Terminating]" : "")}\n{detail}\n\n";
            lock (ExceptionLogLock)
                File.AppendAllText(logPath, entry);
        }
        catch
        {
            // 日志写入失败时不再二次抛出
        }
    }

    private static void SaveScreenshot(Window window, string path)
    {
        if (window.Content is not FrameworkElement root) return;
        var dpi = VisualTreeHelper.GetDpi(root);
        var bitmap = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
