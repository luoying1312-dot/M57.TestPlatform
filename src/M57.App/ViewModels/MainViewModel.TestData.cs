using System.IO;
using M57.Core.Cycle;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.App.ViewModels;

public sealed partial class MainViewModel
{
    private NonCycleLogSession? _activeRunLog;

    private string ResolveStationDut(int index)
    {
        var uiDut = index >= 0 && index < Project.Uts.DutInfos.Count
            ? Project.Uts.DutInfos[index]?.Trim() ?? ""
            : "";
        if (uiDut.Length > 0) return uiDut;
        return _bench.Station(index)?.Dut?.Trim() ?? "";
    }

    private string[] ResolveSlotDuts()
    {
        var slots = new string[TestProject.StationCount];
        for (var i = 0; i < slots.Length; i++)
            slots[i] = ResolveStationDut(i);
        return slots;
    }

    private EnvironmentReading CurrentEnvironmentReading() => CurrentEnvironmentReading(-1);

    private EnvironmentReading CurrentEnvironmentReading(int stationIndex)
    {
        var st = stationIndex >= 0 && stationIndex < Stations.Count ? Stations[stationIndex] : null;
        return new EnvironmentReading(
            EffectiveTraceTempC() ?? double.NaN,
            EffectiveTraceHumidity() ?? double.NaN,
            st?.LatestCoolingTemp ?? _latestCoolingTempC ?? double.NaN,
            st?.LatestCoolingFlow ?? _latestCoolingFlow ?? double.NaN);
    }

    private string ResolveTestName(string sequencePath, string fallback = "")
    {
        if (!string.IsNullOrWhiteSpace(Project.Uts.TestCaseName))
            return Project.Uts.TestCaseName.Trim();
        if (!string.IsNullOrWhiteSpace(fallback))
            return fallback;
        var file = Path.GetFileNameWithoutExtension(sequencePath);
        return !string.IsNullOrWhiteSpace(file)
            ? file
            : (SelectedProfile?.DisplayName ?? SelectedProfile?.Id ?? "FigKeyTest");
    }

    private NonCycleLogSession? StartNonCycleRunLog(
        IReadOnlyList<CycleStation> stations,
        string sequencePath,
        int totalRounds)
    {
        if (stations.Count == 0) return null;
        var txId = (uint)(SelectedProfile?.Diag.CanRequestId ?? 0x756);
        var rxId = (uint)(SelectedProfile?.Diag.CanResponseId ?? 0x7D6);
        try
        {
            return new NonCycleLogSession(
                TestLogDir,
                DateTime.Now,
                stations,
                ResolveSlotDuts(),
                sequencePath,
                VersionBadgeText,
                ResolveTestName(sequencePath),
                totalRounds,
                txId,
                rxId,
                CurrentEnvironmentReading);
        }
        catch (Exception e)
        {
            Info("WARN", $"Failed to create test data log directory: {e.Message}");
            return null;
        }
    }
}
