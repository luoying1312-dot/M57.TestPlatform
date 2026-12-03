using M57.Core.Comm.Fengke;
using M57.Core.Models;

namespace M57.App.ViewModels;

/// <summary>工程设置里的“测试工具”：丰柯工具与原有工具（PCAN / 内置 DoIP / PC iperf3）的选择。</summary>
public partial class MainViewModel
{
    public IReadOnlyList<string> DoIpStackOptions { get; } = new[] { ToolingConfig.FkDoIp, ToolingConfig.BuiltinDoIp };
    public IReadOnlyList<string> CanAdapterOptions { get; } = new[] { ToolingConfig.FkVci, ToolingConfig.Pcan };
    public IReadOnlyList<string> IperfToolOptions { get; } = new[] { ToolingConfig.FkSwitch, ToolingConfig.PcIperf };

    public IReadOnlyList<string> CurrentToolOptions { get; } = new[] { ToolingConfig.FkCollector, ToolingConfig.ScpiMeter };
    public string CurrentTool
    {
        get => Project.Tooling.CurrentTool;
        set
        {
            var next = value ?? ToolingConfig.FkCollector;
            if (Project.Tooling.CurrentTool == next) return;
            Project.Tooling.CurrentTool = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }
    public string[] CollectorCanChannelOptions { get; } = Enumerable.Range(1, FkVciCanAdapter.ChannelCount).Select(n => $"CAN{n}").ToArray();

    // 采集通道保存在 Tooling.CollectorChannel（FKVCI:设备:通道[:本地网卡]），设备段可以是索引或 IP。
    // 这里按段读写，IP 输错时原样保存，让用户看到自己填的内容并给出提示，不偷偷改掉。
    private string[] CollectorParts => (Project.Tooling.CollectorChannel ?? "").Split(':', StringSplitOptions.TrimEntries);

    private string CollectorDeviceToken
    {
        get
        {
            var parts = CollectorParts;
            if (parts.Length < 2) return FkVciCanAdapter.DeviceIps[0];
            return int.TryParse(parts[1], out var d) && d >= 0 && d < FkVciCanAdapter.DeviceIps.Length ? FkVciCanAdapter.DeviceIps[d] : parts[1];
        }
    }

    private int CollectorChannelIndex
    {
        get
        {
            var parts = CollectorParts;
            return parts.Length > 2 && int.TryParse(parts[2], out var c) && c >= 0 && c < FkVciCanAdapter.ChannelCount ? c : 0;
        }
    }

    private void SetCollector(string device, int channel)
    {
        var parts = CollectorParts;
        var bind = parts.Length > 3 && parts[3].Length > 0 ? ":" + parts[3] : "";
        var next = $"FKVCI:{device}:{channel}{bind}";
        if (Project.Tooling.CollectorChannel == next) return;
        Project.Tooling.CollectorChannel = next;
        MarkProjectDirty();
    }

    /// <summary>采集模块所在 CAN 卡的 IP，手动填写。</summary>
    public string CollectorCanIp
    {
        get => CollectorDeviceToken;
        set
        {
            SetCollector((value ?? "").Trim(), CollectorChannelIndex);
            OnPropertyChanged();
            OnPropertyChanged(nameof(CollectorCanIpError));
        }
    }

    /// <summary>CAN 卡 IP 不在厂商库支持的范围内时的提示；没有问题时为空。</summary>
    public string CollectorCanIpError
    {
        get
        {
            var ip = CollectorCanIp;
            if (Array.IndexOf(FkVciCanAdapter.DeviceIps, ip) >= 0) return "";
            var range = $"{FkVciCanAdapter.DeviceIps[0]}~{FkVciCanAdapter.DeviceIps[^1]}";
            return ip.Length == 0 ? $"Please enter CAN card IP ({range})" : $"CAN card IP should be between {range} (FigKey library maps fixed IP by device index)";
        }
    }

    public string CollectorCanChannel
    {
        get => CollectorCanChannelOptions[CollectorChannelIndex];
        set
        {
            var channel = Array.IndexOf(CollectorCanChannelOptions, value);
            if (channel < 0) return;
            SetCollector(CollectorParts.Length > 1 ? CollectorParts[1] : "0", channel);
            OnPropertyChanged();
        }
    }

    public string CollectorDutChannelText
    {
        get => (Project.Tooling.CollectorDutChannel + 1).ToString();
        set
        {
            var next = int.TryParse(value, out var n) && n >= 1 ? n - 1 : 0;
            if (Project.Tooling.CollectorDutChannel == next) { OnPropertyChanged(); return; }
            Project.Tooling.CollectorDutChannel = next;
            OnPropertyChanged();
            MarkProjectDirty();
        }
    }

    public string DoIpStack
    {
        get => Project.Tooling.DoIpStack;
        set { var next = value ?? ToolingConfig.FkDoIp; if (Project.Tooling.DoIpStack == next) return; Project.Tooling.DoIpStack = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string DoIpBindLocalIp
    {
        get => Project.Tooling.DoIpBindLocalIp;
        set { var next = value ?? ""; if (Project.Tooling.DoIpBindLocalIp == next) return; Project.Tooling.DoIpBindLocalIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string CanAdapter
    {
        get => Project.Tooling.CanAdapter;
        set { var next = value ?? ToolingConfig.FkVci; if (Project.Tooling.CanAdapter == next) return; Project.Tooling.CanAdapter = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string FkVciChannel
    {
        get => Project.Tooling.FkVciChannel;
        set { var next = value ?? ""; if (Project.Tooling.FkVciChannel == next) return; Project.Tooling.FkVciChannel = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string IperfTool
    {
        get => Project.Tooling.IperfTool;
        set { var next = value ?? ToolingConfig.FkSwitch; if (Project.Tooling.IperfTool == next) return; Project.Tooling.IperfTool = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string SwitchAddress
    {
        get => Project.Tooling.SwitchAddress;
        set { var next = value ?? ""; if (Project.Tooling.SwitchAddress == next) return; Project.Tooling.SwitchAddress = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
    public string SwitchTargetIp
    {
        get => Project.Tooling.SwitchTargetIp;
        set { var next = value ?? ""; if (Project.Tooling.SwitchTargetIp == next) return; Project.Tooling.SwitchTargetIp = next; OnPropertyChanged(); MarkProjectDirty(); }
    }
}
