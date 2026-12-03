using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using M57.Core.Comm.Rsu;

namespace M57.App.Views;

/// <summary>1:1 复刻 UTS CCU _8397 Display Relay.vi，并与 LxiRsuClient 实时矩阵/继电器状态联动。</summary>
public partial class UtsDisplayRelayWindow : Window
{
    public sealed record RelayChannelRow(string Signal, string Slot1, string Slot2, string Slot3, string Slot4, string Slot5, string Slot6);

    private static readonly (string Signal, string[] BaseCells)[] DefaultRows =
    {
        ("Current_N+ / -", new[] { "CH101 / CH102", "CH201 / CH202", "CH301 / CH302", "CH401 / CH402", "CH501 / CH502", "CH601 / CH602" }),
        ("Current_Q+ / -", new[] { "CH103 / CH104", "CH203 / CH204", "CH303 / CH304", "CH403 / CH404", "CH503 / CH504", "CH603 / CH604" }),
        ("Voltage_M-",     new[] { "CH105 (VBAT)",  "CH205 (VBAT)",  "CH305 (VBAT)",  "CH405 (VBAT)",  "CH505 (VBAT)",  "CH605 (VBAT)" }),
        ("M1 / M2 (DMM)",  new[] { "MUX-1A",        "MUX-2A",        "MUX-3A",        "MUX-4A",        "MUX-5A",        "MUX-6A" }),
        ("A1_SW1+",        new[] { "K1.1",          "K2.1",          "K3.1",          "K4.1",          "K5.1",          "K6.1" }),
        ("A13_SW2+",       new[] { "K1.2",          "K2.2",          "K3.2",          "K4.2",          "K5.2",          "K6.2" }),
        ("A7_FL+",         new[] { "Audio-FL1",     "Audio-FL2",     "Audio-FL3",     "Audio-FL4",     "Audio-FL5",     "Audio-FL6" }),
        ("A12_FR+",        new[] { "Audio-FR1",     "Audio-FR2",     "Audio-FR3",     "Audio-FR4",     "Audio-FR5",     "Audio-FR6" }),
        ("A8_RL+",         new[] { "Audio-RL1",     "Audio-RL2",     "Audio-RL3",     "Audio-RL4",     "Audio-RL5",     "Audio-RL6" }),
        ("A2_RR+",         new[] { "Audio-RR1",     "Audio-RR2",     "Audio-RR3",     "Audio-RR4",     "Audio-RR5",     "Audio-RR6" }),
        ("A9_CENTER+",     new[] { "Audio-C1",      "Audio-C2",      "Audio-C3",      "Audio-C4",      "Audio-C5",      "Audio-C6" }),
        ("C5_AVAS+",       new[] { "AVAS-CH1",      "AVAS-CH2",      "AVAS-CH3",      "AVAS-CH4",      "AVAS-CH5",      "AVAS-CH6" }),
    };

    private readonly ObservableCollection<RelayChannelRow> _rows = new();
    private readonly LxiRsuClient? _fixedRsu;
    private readonly Func<LxiRsuClient?>? _rsuProvider;
    private readonly Func<bool> _isRunningProvider;

    public UtsDisplayRelayWindow() : this((LxiRsuClient?)null)
    {
    }

    public UtsDisplayRelayWindow(LxiRsuClient? rsu)
    {
        InitializeComponent();
        _fixedRsu = rsu ?? new LxiRsuClient(simulated: false);
        _isRunningProvider = () => false;
        RelayGrid.ItemsSource = _rows;
        RefreshView("Loaded RSU matrix & live relay view");
    }

    public UtsDisplayRelayWindow(Func<LxiRsuClient?> rsuProvider, Func<bool> isRunningProvider)
    {
        InitializeComponent();
        _rsuProvider = rsuProvider ?? throw new ArgumentNullException(nameof(rsuProvider));
        _isRunningProvider = isRunningProvider ?? (() => false);
        RelayGrid.ItemsSource = _rows;
        RefreshView("Loaded RSU matrix & live relay view");
    }

    private LxiRsuClient? CurrentRsu => _rsuProvider is not null ? _rsuProvider() : _fixedRsu;

    private bool CanWriteRsu(out LxiRsuClient rsu, out string blockReason)
    {
        if (_isRunningProvider())
        {
            rsu = CurrentRsu!;
            blockReason = "Test is running; Display Relay is locked read-only (writes blocked during execution)";
            return false;
        }
        var active = CurrentRsu;
        if (active is null)
        {
            rsu = null!;
            blockReason = "No RSU device available";
            return false;
        }
        if (!active.Simulated)
        {
            rsu = active;
            blockReason = "Display Relay is read-only in live hardware mode; manual hardware relay toggling is blocked";
            return false;
        }
        rsu = active;
        blockReason = "";
        return true;
    }

    private void RefreshView(string? statusNote = null)
    {
        _rows.Clear();
        var rsu = CurrentRsu;
        if (rsu is null)
        {
            RsuStatusText.Text = "[Disconnected] No RSU instance available";
            if (statusNote is not null) LastFrameText.Text = statusNote;
            return;
        }
        var namedStates = rsu.GetNamedRelayStates();
        byte matrixPos = ResolvePrimaryMatrixPosition(rsu);

        foreach (var (signal, baseCells) in DefaultRows)
        {
            var cells = new string[6];
            for (int slot = 0; slot < 6; slot++)
            {
                string cell = baseCells[slot];
                if (rsu.MatrixMap.TryGetValue((slot + 1, signal), out var pt))
                {
                    byte bus = rsu.GetMatrixChannelBus(matrixPos, pt.Channel);
                    cell = bus > 0 ? $"C{matrixPos}-CH{pt.Channel} (Bus{bus})" : $"C{matrixPos}-CH{pt.Channel} (OFF)";
                }
                else if (namedStates.TryGetValue($"{signal}_S{slot + 1}", out bool slotOn) ||
                         namedStates.TryGetValue(signal, out slotOn))
                {
                    cell = $"{cell} ({(slotOn ? "ON" : "OFF")})";
                }
                cells[slot] = cell;
            }
            _rows.Add(new(signal, cells[0], cells[1], cells[2], cells[3], cells[4], cells[5]));
        }

        // 实时附加 LXI MatrixMap 中的其余信号映射行
        var extraSignals = rsu.MatrixMap.Keys
            .Select(k => k.Signal)
            .Where(s => !DefaultRows.Any(d => string.Equals(d.Signal, s, StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

        foreach (string sig in extraSignals)
        {
            var cells = new string[6];
            for (int slot = 0; slot < 6; slot++)
            {
                if (rsu.MatrixMap.TryGetValue((slot + 1, sig), out var pt))
                {
                    byte bus = rsu.GetMatrixChannelBus(matrixPos, pt.Channel);
                    cells[slot] = bus > 0 ? $"P{matrixPos}-CH{pt.Channel}:Bus{bus}" : $"P{matrixPos}-CH{pt.Channel}:OFF";
                }
                else
                {
                    cells[slot] = "-";
                }
            }
            _rows.Add(new(sig, cells[0], cells[1], cells[2], cells[3], cells[4], cells[5]));
        }

        // 实时附加已触发的命名继电器/切换状态行
        foreach (var kv in namedStates.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string stateText = kv.Value ? "ON" : "OFF";
            _rows.Add(new($"[Relay] {kv.Key}", stateText, stateText, stateText, stateText, stateText, stateText));
        }

        // 实时附加主 M32X4 卡前 6 通道总线占用视图
        var chCells = new string[6];
        for (int ch = 1; ch <= 6; ch++)
        {
            byte bus = rsu.GetMatrixChannelBus(matrixPos, (byte)ch);
            chCells[ch - 1] = bus > 0 ? $"CH{ch} -> Bus{bus}" : $"CH{ch} (OPEN)";
        }
        _rows.Add(new($"[M32X4@P{matrixPos}] CH1-6", chCells[0], chCells[1], chCells[2], chCells[3], chCells[4], chCells[5]));

        int onCount = namedStates.Count(kv => kv.Value);
        string mode = _isRunningProvider() ? "Running · Read-Only" : "Hardware Read-Only";
        RsuStatusText.Text = $"[{mode}] Boards: {rsu.CardPositions.Count} | Matrix Points: {rsu.MatrixMap.Count} | Active Relays: {onCount} | Sent Frames: {rsu.SentFrames.Count}";

        if (statusNote is not null)
        {
            string lastHex = rsu.SentFrames.LastOrDefault() is { } frame
                ? BitConverter.ToString(frame).Replace('-', ' ')
                : "-";
            LastFrameText.Text = $"{statusNote} | Last Frame: {lastHex}";
        }
    }

    private static byte ResolvePrimaryMatrixPosition(LxiRsuClient rsu)
    {
        foreach (var kv in rsu.CardPositions)
        {
            if (kv.Key.Contains("M32X4", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Contains("Matrix", StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return rsu.CardPositions.Count > 0 ? rsu.CardPositions.Values.First() : (byte)1;
    }

    private int SelectedSlotIndex => Math.Clamp(SlotCombo.SelectedIndex, 0, 5);

    private async void OnQuickSwitchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string cmd }) return;
        if (!CanWriteRsu(out var rsu, out var blockReason))
        {
            RefreshView(blockReason);
            return;
        }
        try
        {
            string result = await rsu.ExecuteNamedSwitchAsync(cmd, SelectedSlotIndex);
            RefreshView($"Executed [{cmd}] (Slot {SelectedSlotIndex + 1}): {result}");
        }
        catch (Exception ex)
        {
            RefreshView($"Execute [{cmd}] failed: {ex.Message}");
        }
    }

    private async void OnToggleMatrixBus1Click(object sender, RoutedEventArgs e)
    {
        if (!CanWriteRsu(out var rsu, out var blockReason))
        {
            RefreshView(blockReason);
            return;
        }
        byte pos = ResolvePrimaryMatrixPosition(rsu);
        byte ch = (byte)(SelectedSlotIndex + 1);
        byte current = rsu.GetMatrixChannelBus(pos, ch);
        byte nextBus = current == 1 ? (byte)0 : (byte)1;
        try
        {
            await rsu.SetMatrixChannelAsync(pos, ch, nextBus);
            RefreshView($"M32X4 P{pos}-CH{ch} switched to {(nextBus == 0 ? "OPEN(0)" : "Bus1")}");
        }
        catch (Exception ex)
        {
            RefreshView($"Toggle M32X4 P{pos}-CH{ch} failed: {ex.Message}");
        }
    }

    private async void OnReleaseAllRelaysClick(object sender, RoutedEventArgs e)
    {
        if (!CanWriteRsu(out var rsu, out var blockReason))
        {
            RefreshView(blockReason);
            return;
        }
        byte pos = ResolvePrimaryMatrixPosition(rsu);
        try
        {
            await rsu.ReleaseAllRelaysAsync(LxiCardType.M32X4, pos);
            RefreshView($"Released all M32X4 (Pos={pos}) relays");
        }
        catch (Exception ex)
        {
            RefreshView($"Release relays failed: {ex.Message}");
        }
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshView("Refreshed RSU live matrix & relay status");
}
