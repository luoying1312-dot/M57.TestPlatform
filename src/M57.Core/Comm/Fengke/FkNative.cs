using System.Reflection;
using System.Runtime.InteropServices;

namespace M57.Core.Comm.Fengke;

/// <summary>
/// 丰柯工具库（FKVCI CAN 卡 / DoIP / 网络交换机）的原生接口声明。
/// 三个库各自带一份 Qt 与 common_api.dll，版本互不相同，所以分目录存放：
/// 程序目录\fengke\{fkvci,doip,nwswitch}\，按完整路径加载，依赖项从各自目录解析。
/// </summary>
public static class FkNative
{
    public const string VciLib = "fengke_fkvci";
    public const string DoIpLib = "fengke_doip";
    public const string SwitchLib = "fengke_nwswitch";
    public const string LxiLib = "lxi_api.dll";
    public const string LvdsLib = "lvds_api.dll";
    public const string SshAliasLib = "fengke_ssh";
    public const string LxiAliasLib = "fengke_lxi";
    public const string LvdsAliasLib = "fengke_lvds";

    private static readonly Dictionary<string, (string Folder, string File, bool AllowBaseDirFallback)> Libraries = new(StringComparer.OrdinalIgnoreCase)
    {
        [VciLib] = ("fkvci", "fkvci.dll", false),
        [DoIpLib] = ("doip", "doip_api.dll", false),
        [SwitchLib] = ("nwswitch", "nwswitch_api.dll", false),
        [SimpleSshLib] = ("ssh", "simple_ssh.dll", true),
        [SshAliasLib] = ("ssh", "simple_ssh.dll", true),
        [LxiLib] = ("lxi", "lxi_api.dll", true),
        [LxiAliasLib] = ("lxi", "lxi_api.dll", true),
        [LvdsLib] = ("lvds", "lvds_api.dll", true),
        [LvdsAliasLib] = ("lvds", "lvds_api.dll", true),
    };

    private static readonly Dictionary<string, IntPtr> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    static FkNative() => NativeLibrary.SetDllImportResolver(typeof(FkNative).Assembly, Resolve);

    internal static void EnsureResolverRegistered() { }

    /// <summary>丰柯库所在的根目录，默认是程序目录下的 fengke。</summary>
    public static string RootDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "fengke");

    public static string LibraryPath(string library)
    {
        var (folder, file, allowBaseDirFallback) = Libraries[library];
        var underRoot = Path.GetFullPath(Path.Combine(RootDirectory, folder, file));
        if (!allowBaseDirFallback || File.Exists(underRoot))
            return underRoot;
        var underBase = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, file));
        return File.Exists(underBase) ? underBase : underRoot;
    }

    public static bool IsAvailable(string library) => File.Exists(LibraryPath(library));

    /// <summary>库文件不存在时抛出带路径的说明，避免出现难懂的 DllNotFoundException。</summary>
    public static void EnsureAvailable(string library, string toolName)
    {
        if (!IsAvailable(library))
            throw new FileNotFoundException($"Library for {toolName} was not found: {LibraryPath(library)}. Check the fengke folder in the application directory.");
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!Libraries.ContainsKey(name)) return IntPtr.Zero;
        lock (Sync)
        {
            if (Loaded.TryGetValue(name, out var handle)) return handle;
            // 受控绝对路径加载：禁止落入当前目录或 PATH
            var path = Path.GetFullPath(LibraryPath(name));
            handle = NativeLibrary.Load(path);
            Loaded[name] = handle;
            return handle;
        }
    }

    // ============================ FKVCI（CAN 卡） ============================

    /// <summary>64 字节内联定长缓冲区，使 VciCanData 成为 blittable 结构体，消除轮询收帧的高频托管数组封送分配。</summary>
    [System.Runtime.CompilerServices.InlineArray(64)]
    public struct CanPayload64
    {
        private byte _element0;
    }

    /// <summary>对应 fkvcimessage.h 的 FkVciCanDataType（#pragma pack(4)，共 80 字节）。</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct VciCanData
    {
        public uint CanId;
        /// <summary>数据长度：CAN 0-8，CAN FD 0-64（实际字节数）。</summary>
        public byte Dlc;
        /// <summary>bit0 扩展帧，bit1 远程帧，bit3 BRS，bit6 CAN FD。</summary>
        public byte Flag;
        public byte Rev1;
        /// <summary>接收时：0x01 发送回显，0x02 接收，0x04 错误帧。</summary>
        public byte Rev2;
        public uint TimestampLow;
        public uint TimestampHigh;
        public CanPayload64 Data;
    }

    public const byte VciFlagExtended = 0x01;
    public const byte VciFlagBrs = 0x08;
    public const byte VciFlagFd = 0x40;
    public const byte VciDirectionRx = 0x02;
    public const int VciErrorBufferEmpty = 621;

    [DllImport(VciLib, EntryPoint = "FkVciOpenDev")]
    public static extern int VciOpenDev(int deviceType, int deviceIndex, int reserved);

    [DllImport(VciLib, EntryPoint = "FkVciCloseDev")]
    public static extern int VciCloseDev(int deviceIndex);

    [DllImport(VciLib, EntryPoint = "FkVciGetVersion")]
    public static extern uint VciGetVersion(int deviceIndex);

    [DllImport(VciLib, EntryPoint = "FkVciGetCanChannelCount")]
    public static extern int VciGetCanChannelCount(int deviceIndex);

    [DllImport(VciLib, EntryPoint = "FkVciInitCAN")]
    public static extern int VciInitCan(int deviceIndex, int channelIndex, uint baudRate);

    [DllImport(VciLib, EntryPoint = "FkVciInitCANFD")]
    public static extern int VciInitCanFd(int deviceIndex, int channelIndex, uint baudRate, uint fdBaudRate);

    [DllImport(VciLib, EntryPoint = "FkVciResetCAN")]
    public static extern int VciResetCan(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciClearCAN")]
    public static extern int VciClearCan(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciReceiveCAN")]
    public static extern int VciReceiveCan(int deviceIndex, int channelIndex, [In, Out] VciCanData[] messages, ref uint length, uint timeout);

    [DllImport(VciLib, EntryPoint = "FkVciTransmitCAN")]
    public static extern int VciTransmitCan(int deviceIndex, int channelIndex, [In] VciCanData[] messages, uint length);

    [DllImport(VciLib, EntryPoint = "FkVciSetTerminalResistorCAN")]
    public static extern int VciSetTerminalResistor(int deviceIndex, int channelIndex, int enable);

    [DllImport(VciLib, EntryPoint = "FkVciGetBusLoadCAN")]
    public static extern int VciGetBusLoad(int deviceIndex, [Out] double[] busLoad, int channelSize);

    // ============================ DoIP ============================

    public const int DoIpOk = 0;
    public const int DoIpBufferTooSmall = 1007;
    public const int DoIpResponseTimeout = 1045;
    public const int DoIpUdsNegativeResponse = 1047;

    [DllImport(DoIpLib, EntryPoint = "DoIPClientConnect")]
    public static extern int DoIpConnect([MarshalAs(UnmanagedType.LPUTF8Str)] string commands, out int instanceId);

    [DllImport(DoIpLib, EntryPoint = "DoIPClientDisconnect")]
    public static extern int DoIpDisconnect(int instanceId);

    [DllImport(DoIpLib, EntryPoint = "DoIPClientIsConnected")]
    public static extern int DoIpIsConnected(int instanceId);

    [DllImport(DoIpLib, EntryPoint = "DoIPClientRequestSync")]
    public static extern int DoIpRequestSync(int instanceId, byte[] request, uint requestLength, [Out] byte[] response, ref uint responseLength);

    [DllImport(DoIpLib, EntryPoint = "DoIPGetResultDescription")]
    private static extern IntPtr DoIpGetResultDescriptionRaw(int result, [MarshalAs(UnmanagedType.LPUTF8Str)] string language);

    public static string DoIpDescribe(int result)
    {
        try { return Marshal.PtrToStringUTF8(DoIpGetResultDescriptionRaw(result, "zh-CN")) ?? $"Error code {result}"; }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return $"Error code {result}"; }
    }

    // ============================ FKVCI 扩展功能 (周期报文 / ASC记录 / LIN / UDS) ============================

    public const uint LinModeMaster = 0;
    public const uint LinModeSlave = 1;
    public const byte LinCheckTypeStandard = 0;
    public const byte LinCheckTypeEnhanced = 1;
    public const byte LinMsgTypeUnknown = 0x00;
    public const byte LinMsgTypeMasterWrite = 0x01;
    public const byte LinMsgTypeMasterRead = 0x02;
    public const byte LinMsgTypeSlaveWrite = 0x03;
    public const byte LinMsgTypeSlaveRead = 0x04;
    public const byte LinMsgTypeData = 0x09;
    public const byte LinMsgTypeWakeUp = 0x0B;
    public const byte LinMsgTypeClearData = 0x0C;

    public const int VciUdsResultOk = 0;
    public const int VciUdsResultNegativeResponse = -15765 - 101;
    public const int VciUdsResultBufferTooSmall = 15765 + 304;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct VciLinData
    {
        public byte LinId;
        public byte Dlc;
        public byte CheckType;
        public byte MsgType;
        public byte Pid;
        public byte CheckSum;
        public byte Rev1;
        public byte Rev2;
        public uint TimestampLow;
        public uint TimestampHigh;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct VciCanFdConfig
    {
        public uint BaudRate;
        public uint FdBaudRate;
        public byte NSeg1;
        public byte NSeg2;
        public byte DSeg1;
        public byte DSeg2;
        public byte TerminalResistorEnabled;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct VciUdsRequestStatus
    {
        public int State;
        public int ResultCode;
        public uint Nrc78Count;
        public uint ElapsedMs;
        public byte LastNrc;
        public byte Reserved0;
        public byte Reserved1;
        public byte Reserved2;
    }

    [DllImport(VciLib, EntryPoint = "FkVciOpenLog")]
    public static extern int VciOpenLog([MarshalAs(UnmanagedType.LPUTF8Str)] string logFile, int level, int maxSize, int maxFiles);

    [DllImport(VciLib, EntryPoint = "FkVciCloseLog")]
    public static extern int VciCloseLog();

    [DllImport(VciLib, EntryPoint = "FkVciScanDevice", CallingConvention = CallingConvention.Cdecl)]
    public static extern int VciScanDevice([In, Out] int[] deviceIndices, ref byte count, uint timeout);

    [DllImport(VciLib, EntryPoint = "FkVciGetLinChannelCount")]
    public static extern int VciGetLinChannelCount(int deviceIndex);

    /// <summary>fkvciapi.h：<c>int FkVciStartRecord(const char* command)</c>，命令行风格参数，
    /// 如 <c>--device 0 --protocol CAN --channel 0 --logDir records</c>。</summary>
    [DllImport(VciLib, EntryPoint = "FkVciStartRecord")]
    public static extern int VciStartRecord([MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    /// <summary>fkvciapi.h：<c>int FkVciStopRecord(const char* command)</c>，参数 <c>--device --protocol --channel</c>。</summary>
    [DllImport(VciLib, EntryPoint = "FkVciStopRecord")]
    public static extern int VciStopRecord([MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    public const int VciRecordAlreadyStarted = -702;
    public const int VciRecordNotStarted = -703;

    [DllImport(VciLib, EntryPoint = "FkVciInitCANFDAdvanced")]
    public static extern int VciInitCanFdAdvanced(int deviceIndex, int channelIndex, ref VciCanFdConfig config);

    [DllImport(VciLib, EntryPoint = "FkVciStartPeriodCAN")]
    public static extern int VciStartPeriodCan(int deviceIndex, int channelIndex, ref VciCanData message, uint periodTime);

    [DllImport(VciLib, EntryPoint = "FkVciStartPeriodCANWithDelay")]
    public static extern int VciStartPeriodCanWithDelay(int deviceIndex, int channelIndex, ref VciCanData message, uint periodTime, uint delayTime);

    [DllImport(VciLib, EntryPoint = "FkVciStopPeriodCAN")]
    public static extern int VciStopPeriodCan(int deviceIndex, int channelIndex, int id);

    [DllImport(VciLib, EntryPoint = "FkVciStartFilterCAN")]
    public static extern int VciStartFilterCan(int deviceIndex, int channelIndex, [In] uint[] ids, uint len);

    [DllImport(VciLib, EntryPoint = "FkVciStopFilterCAN")]
    public static extern int VciStopFilterCan(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciSetTerminalResistorCAN")]
    public static extern int VciSetTerminalResistorCan(int deviceIndex, int channelIndex, int enable);

    [DllImport(VciLib, EntryPoint = "FkVciGetBusLoadCAN")]
    public static extern int VciGetBusLoadCan(int deviceIndex, [Out] double[] busLoad, int channelSize);

    [DllImport(VciLib, EntryPoint = "FkVciInitLIN")]
    public static extern int VciInitLin(int deviceIndex, int channelIndex, uint mode, uint baudRate);

    [DllImport(VciLib, EntryPoint = "FkVciResetLIN")]
    public static extern int VciResetLin(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciClearLIN")]
    public static extern int VciClearLin(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciReceiveLIN")]
    public static extern int VciReceiveLin(int deviceIndex, int channelIndex, [Out] VciLinData[] messages, ref uint len, uint timeout);

    [DllImport(VciLib, EntryPoint = "FkVciTransmitLIN")]
    public static extern int VciTransmitLin(int deviceIndex, int channelIndex, ref VciLinData message, uint len);

    [DllImport(VciLib, EntryPoint = "FkVciStartScheduleLIN")]
    public static extern int VciStartScheduleLin(int deviceIndex, int channelIndex, [In] VciLinData[] messages, uint len);

    [DllImport(VciLib, EntryPoint = "FkVciStopScheduleLIN")]
    public static extern int VciStopScheduleLin(int deviceIndex, int channelIndex);

    [DllImport(VciLib, EntryPoint = "FkVciWriteSlaveLIN")]
    public static extern int VciWriteSlaveLin(int deviceIndex, int channelIndex, ref VciLinData message);

    [DllImport(VciLib, EntryPoint = "FkVciGetUdsErrorString")]
    private static extern IntPtr VciGetUdsErrorStringPtr(int udsErrorCode);

    public static string VciUdsDescribe(int udsErrorCode)
    {
        try
        {
            var ptr = VciGetUdsErrorStringPtr(udsErrorCode);
            return ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) ?? $"UDS error {udsErrorCode}" : $"UDS error {udsErrorCode}";
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return $"UDS error {udsErrorCode}";
        }
    }

    [DllImport(VciLib, EntryPoint = "FkVciCreateUdsService")]
    public static extern int VciCreateUdsService(int deviceIndex, int channelIndex, uint reqId, uint resId, out uint udsId);

    [DllImport(VciLib, EntryPoint = "FkVciDestroyUdsService")]
    public static extern int VciDestroyUdsService(uint udsId);

    [DllImport(VciLib, EntryPoint = "FkVciSetUdsConfig")]
    public static extern int VciSetUdsConfig(uint udsId, [MarshalAs(UnmanagedType.LPUTF8Str)] string commands);

    [DllImport(VciLib, EntryPoint = "FkVciUdsRequestSync")]
    public static extern int VciUdsRequestSync(uint udsId, [In] byte[] requestPdu, uint requestLen, [Out] byte[] responsePdu, ref uint responseLen);

    [DllImport(VciLib, EntryPoint = "FkVciUdsRequestAsync")]
    public static extern int VciUdsRequestAsync(uint udsId, [In] byte[] requestPdu, uint requestLen);

    [DllImport(VciLib, EntryPoint = "FkVciUdsReadResponse")]
    public static extern int VciUdsReadResponse(uint udsId, [Out] byte[] responsePdu, ref uint responseLen, uint timeoutMs);

    [DllImport(VciLib, EntryPoint = "FkVciAbortUdsService")]
    public static extern int VciAbortUdsService(uint udsId);

    [DllImport(VciLib, EntryPoint = "FkVciGetUdsRequestStatus")]
    public static extern int VciGetUdsRequestStatus(uint udsId, out VciUdsRequestStatus status);

    [DllImport(VciLib, EntryPoint = "FkVciUdsClearAsyncQueues")]
    public static extern int VciUdsClearAsyncQueues(uint udsId);

    [DllImport(VciLib, EntryPoint = "FkVciUdsPeriodSend")]
    public static extern int VciUdsPeriodSend(uint udsId, [In] byte[] payload, uint length, uint periodMs, out int periodId);

    [DllImport(VciLib, EntryPoint = "FkVciUdsPeriodStop")]
    public static extern int VciUdsPeriodStop(uint udsId, int periodId);

    // ============================ 网络交换机 (nwswitch_api.dll v3.4.1) ============================

    public const int SwitchSuccess = 0;
    public const int SwitchTimeout = -5;
    public const int SwitchReadEmpty = -200;

    [DllImport(SwitchLib, EntryPoint = "NWSwitchOpenLog")]
    public static extern int SwitchOpenLog([MarshalAs(UnmanagedType.LPUTF8Str)] string logFile, int level, int maxSize, int maxFiles);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchCloseLog")]
    public static extern int SwitchCloseLog();

    [DllImport(SwitchLib, EntryPoint = "NWSwitchConnect")]
    public static extern int SwitchConnect([MarshalAs(UnmanagedType.LPUTF8Str)] string ipAddress);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchIsConnected")]
    public static extern int SwitchIsConnected(int instance);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchSendCmd")]
    public static extern int SwitchSendCmd(int instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchReceiveCmdResult")]
    public static extern int SwitchReceiveCmdResult(int instance, [Out] byte[] buffer, uint bufferSize, uint timeout);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchDownloadFile")]
    public static extern int SwitchDownloadFile(int instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string remoteFile, [MarshalAs(UnmanagedType.LPUTF8Str)] string localFile, int isDeleteFile);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchStopCommand")]
    public static extern int SwitchStopCommand(int instance);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchStopAndClearCommand")]
    public static extern int SwitchStopAndClear(int instance);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchClose")]
    public static extern int SwitchClose(int instance);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchClearAll")]
    public static extern int SwitchClearAll();

    [DllImport(SwitchLib, EntryPoint = "NWSwitchConfigureNetwork")]
    public static extern int SwitchConfigureNetwork([MarshalAs(UnmanagedType.LPUTF8Str)] string ipAddress, [MarshalAs(UnmanagedType.LPUTF8Str)] string configFilePath);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchSyncNetwork")]
    public static extern int SwitchSyncNetwork([MarshalAs(UnmanagedType.LPUTF8Str)] string ipAddress, [MarshalAs(UnmanagedType.LPUTF8Str)] string saveFilePath);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchSetupAutostart")]
    public static extern int SwitchSetupAutostart([MarshalAs(UnmanagedType.LPUTF8Str)] string ipAddress);

    [DllImport(SwitchLib, EntryPoint = "NWSwitchConfigureSystem")]
    public static extern int SwitchConfigureSystem([MarshalAs(UnmanagedType.LPUTF8Str)] string ipAddress, [MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    // ============================ 丰柯 SSH (simple_ssh.dll / ssh_api.dll) ============================

    public const string SimpleSshLib = "simple_ssh.dll";
    public const string SshApiLib = "ssh_api.dll";

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHConnect")]
    public static extern int SimpleSshConnect([MarshalAs(UnmanagedType.LPUTF8Str)] string commands);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHClose")]
    public static extern void SimpleSshClose(int instanceId);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHIsConnected")]
    public static extern int SimpleSshIsConnected(int instanceId);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHExecuteCmd")]
    public static extern int SimpleSshExecuteCmd(int instanceId, [MarshalAs(UnmanagedType.LPUTF8Str)] string cmdStr, [Out] byte[] outputBuffer, int bufferSize, out int exitCode, int timeoutMs);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHStartCmdAsync")]
    public static extern int SimpleSshStartCmdAsync(int instanceId, [MarshalAs(UnmanagedType.LPUTF8Str)] string cmdStr);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHReadCmdOutputAsync")]
    public static extern int SimpleSshReadCmdOutputAsync(int instanceId, [Out] byte[] buffer, int bufferSize, out int bytesRead, int timeoutMs);

    [DllImport(SimpleSshLib, EntryPoint = "SimpleSSHStopCmdAsync")]
    public static extern void SimpleSshStopCmdAsync(int instanceId);

    public static string SwitchDescribe(int status) => status switch
    {
        -1 => "Invalid argument",
        -2 => "Connection failed",
        -3 => "Authentication failed",
        -4 => "Command failed",
        -5 => "Operation timed out",
        -6 => "Instance not found",
        -7 => "Network error",
        -8 => "Internal error",
        -9 => "Device busy",
        -10 => "Instance limit reached",
        -11 => "File operation failed",
        -101 => "Invalid configuration",
        -200 => "No data returned",
        _ => $"Status code {status}",
    };
}
