using System.Runtime.InteropServices;
using M57.Core.Comm.Can;
using M57.Core.Comm.DoIp;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Uds;
using M57.Core.Diagnostics;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;
using M57.Core.Simulation;

namespace M57.Core.Tests;

/// <summary>丰柯工具接入：不依赖硬件的部分，以及用丰柯 DoIP 库连接内置仿真 ECU 的端到端验证。</summary>
public sealed class FengkeTests
{
    [Fact]
    public void Native_can_struct_matches_header_layout()
    {
        // fkvcimessage.h：#pragma pack(4)，4 + 4×1 + 4 + 4 + 64 = 80 字节
        Assert.Equal(80, Marshal.SizeOf<FkNative.VciCanData>());
        Assert.Equal(4, (int)Marshal.OffsetOf<FkNative.VciCanData>(nameof(FkNative.VciCanData.Dlc)));
        Assert.Equal(8, (int)Marshal.OffsetOf<FkNative.VciCanData>(nameof(FkNative.VciCanData.TimestampLow)));
        Assert.Equal(16, (int)Marshal.OffsetOf<FkNative.VciCanData>(nameof(FkNative.VciCanData.Data)));
    }

    [Fact]
    public void Can_frame_is_converted_to_native_flags()
    {
        var fd = FkVciCanAdapter.ToNative(new CanFrame(0x756, new byte[12], Extended: false, Fd: true, Brs: true));
        Assert.Equal(12, fd.Dlc);                                    // FKVCI 的 DLC 是实际字节数
        Assert.Equal(FkNative.VciFlagFd | FkNative.VciFlagBrs, fd.Flag);

        var classic = FkVciCanAdapter.ToNative(new CanFrame(0x18DA00F1, new byte[] { 1, 2, 3 }, Extended: true, Fd: false, Brs: true));
        Assert.Equal(FkNative.VciFlagExtended, classic.Flag);        // 经典 CAN 不带 BRS
        Assert.Equal(new byte[] { 1, 2, 3 }, ((ReadOnlySpan<byte>)classic.Data)[..3].ToArray());
        Assert.Equal(64, ((ReadOnlySpan<byte>)classic.Data).Length);
    }

    [Theory]
    [InlineData("FKVCI:0:0", 0, 0, 0)]
    [InlineData("fkvci:3:7:25", 3, 7, 25)]
    [InlineData("FKVCI", 0, 0, 0)]
    [InlineData("FKVCI:192.168.201.131:7", 1, 7, 0)]
    [InlineData("FKVCI:192.168.201.145:0:25", 15, 0, 25)]
    public void Vci_channel_names_are_parsed(string name, int device, int channel, int bind)
    {
        Assert.Equal((device, channel, bind), FkVciCanAdapter.ParseChannel(name));
        Assert.True(FkVciCanAdapter.IsFkChannel(name));
    }

    [Theory]
    [InlineData("PCAN_USBBUS1")]
    [InlineData("FKVCI:16:0")]
    [InlineData("FKVCI:0:8")]
    [InlineData("FKVCI:192.168.201.146:0")]
    [InlineData("FKVCI:10.0.0.1:0")]
    public void Invalid_vci_channel_names_are_rejected(string name) =>
        Assert.Throws<ArgumentException>(() => FkVciCanAdapter.ParseChannel(name));

    [Theory]
    [InlineData(0, 0, 0, "FKVCI:0:0")]
    [InlineData(1, 7, 0, "FKVCI:1:7")]
    [InlineData(15, 3, 25, "FKVCI:15:3:25")]
    public void Vci_channel_names_round_trip(int device, int channel, int bind, string expected)
    {
        Assert.Equal(expected, FkVciCanAdapter.FormatChannel(device, channel, bind));
        Assert.Equal((device, channel, bind), FkVciCanAdapter.ParseChannel(expected));
    }

    private static void ValidateStations(ProductProfile profile, params string[] ecuIps)
    {
        var project = new TestProject { UseSimulation = false };
        project.EnsureStations();
        for (var i = 0; i < project.Stations.Count; i++)
        {
            project.Stations[i].Enabled = i < ecuIps.Length;
            if (i < ecuIps.Length) project.Stations[i].EcuIp = ecuIps[i];
        }
        var manager = new StationManager(project.Stations);
        StationManager.ValidateEcuAddresses(manager.Stations.Where(s => s.Config.Enabled).ToList(), profile, project);
    }

    private static void ValidateCollector(ProductProfile profile, Action<ToolingConfig> configure, int enabledStations = 6)
    {
        var project = new TestProject { UseSimulation = false };
        project.EnsureStations();
        for (var i = 0; i < project.Stations.Count; i++) project.Stations[i].Enabled = i < enabledStations;
        configure(project.Tooling);
        var manager = new StationManager(project.Stations);
        StationManager.ValidateCollector(manager.Stations.Where(s => s.Config.Enabled).ToList(), profile, project);
    }

    [Fact]
    public void Collector_settings_are_checked_before_a_parallel_run()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        ValidateCollector(profile, _ => { });                                             // 默认设置：6 个工位占第 1~6 路
        ValidateCollector(profile, t => t.CollectorDutChannel = 2);                       // 第 3~8 路，刚好用满
        ValidateCollector(profile, t => t.CollectorDutChannel = 5, enabledStations: 3);   // 只启用前 3 个工位
        ValidateCollector(profile, t => { t.CollectorDutChannel = 3; t.CollectorModuleCount = 2; });
        ValidateCollector(profile, t => { t.CurrentTool = ToolingConfig.ScpiMeter; t.CollectorChannel = "x"; });

        var range = Assert.Throws<TestSetupException>(() => ValidateCollector(profile, t => t.CollectorDutChannel = 3));
        Assert.Contains("Station 6", range.Message);
        Assert.Contains("current input 9", range.Message);

        var name = Assert.Throws<TestSetupException>(() => ValidateCollector(profile, t => t.CollectorChannel = "FKVCI:0:9"));
        Assert.Contains("Invalid collector CAN channel setting", name.Message);

        ValidateCollector(profile, t => t.FkVciChannel = t.CollectorChannel);             // DoIP 诊断不占 CAN 通道
        profile.Diag.Transport = "DoCAN";
        var clash = Assert.Throws<TestSetupException>(() => ValidateCollector(profile, t => t.FkVciChannel = "FKVCI:192.168.201.130:0"));
        Assert.Contains("CAN1", clash.Message);
        ValidateCollector(profile, t => t.FkVciChannel = "FKVCI:0:1");
    }

    [Fact]
    public async Task Fengke_doip_connect_honours_cancellation_without_leaking_the_connection()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        await using var server = new DoIpEcuServer(new SimulatedEcu(profile));
        await using var transport = new FkDoIpTransport { TesterAddress = (ushort)profile.Diag.TesterAddress, EcuAddress = (ushort)profile.Diag.EcuAddress };
        using var cts = new CancellationTokenSource();
        var connecting = transport.ConnectAsync("127.0.0.1", server.Port, cts.Token);
        cts.Cancel();                                            // 连接进行中取消：库调用返回后应断开并报告取消
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.False(transport.IsConnected);

        await transport.ConnectAsync("127.0.0.1", server.Port);  // 同一地址随后能正常重连
        Assert.True(transport.IsConnected);
    }

    [Fact]
    public void Stations_with_their_own_product_ip_are_accepted()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        ValidateStations(profile, "172.31.3.201", "172.31.3.202", "172.31.3.203", "172.31.3.204", "172.31.3.205", "172.31.3.206");
        ValidateStations(profile, "");                                   // 只有一个工位时可以沿用产品配置的地址
    }

    [Fact]
    public void Stations_sharing_a_product_ip_are_rejected_before_they_disconnect_each_other()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var same = Assert.Throws<TestSetupException>(() => ValidateStations(profile, "172.31.3.201", "172.31.3.201"));
        Assert.Contains("Station 1, Station 2", same.Message);

        var blank = Assert.Throws<TestSetupException>(() => ValidateStations(profile, profile.Diag.EcuIp, ""));      // 留空回落到产品配置
        Assert.Contains(profile.Diag.EcuIp, blank.Message);

        var malformed = Assert.Throws<TestSetupException>(() => ValidateStations(profile, "172.31.3"));
        Assert.Contains("Station 1", malformed.Message);

        profile.Diag.Transport = "DoCAN";                                // DoCAN 不经过 IP，不做这项检查
        ValidateStations(profile, "", "");
    }

    [Fact]
    public void DoIp_connect_command_carries_addresses_and_timing()
    {
        var transport = new FkDoIpTransport { TesterAddress = 0x0E80, EcuAddress = 0x0756, BindLocalIp = "172.31.3.10", ResponseTimeoutMs = 2000, PendingTimeoutMs = 6000 };
        var commands = transport.BuildCommands("172.31.3.202", 13400);
        Assert.Contains("--serverIp 172.31.3.202 --serverTcpPort 13400", commands);
        Assert.Contains("--sourceAddress 0x0E80 --targetAddress 0x0756", commands);
        Assert.Contains("--diagnoseResponseWaitTime 2000 --responsePendingWaitTime 6000", commands);
        Assert.Contains("--bindLocalIp 172.31.3.10", commands);
        Assert.Contains("--reconnectFlag false", commands);
    }

    [Fact]
    public void Iperf_json_is_extracted_from_terminal_output()
    {
        const string json = """{"start":{},"end":{"sum_received":{"bits_per_second":9.4e7}}}""";
        Assert.Equal(json, HostIperfExecutor.ExtractJson("root@switch:~# iperf3 -c 10.0.0.2 -J\r\n" + json + "\r\nroot@switch:~# "));
        Assert.Null(HostIperfExecutor.ExtractJson("root@switch:~# iperf3 -c 10.0.0.2 -J\r\n{\"start\":{\"connected\":["));   // 还没输出完
        Assert.Null(HostIperfExecutor.ExtractJson("ping: unknown host"));
        Assert.NotNull(HostIperfExecutor.ExtractJson("""{"error":"unable to connect to server"}"""));
    }

    [Fact]
    public void Tooling_defaults_to_fengke_and_keeps_original_tools_selectable()
    {
        var tooling = new TestProject().Tooling;
        Assert.True(tooling.UseFkDoIp);
        Assert.True(tooling.UseFkVci);
        Assert.True(tooling.UseFkSwitch);

        tooling.CanAdapter = ToolingConfig.Pcan;
        tooling.DoIpStack = ToolingConfig.BuiltinDoIp;
        tooling.IperfTool = ToolingConfig.PcIperf;
        Assert.False(tooling.UseFkDoIp || tooling.UseFkVci || tooling.UseFkSwitch);
    }

    [Fact]
    public void Fengke_libraries_are_deployed_next_to_the_program()
    {
        Assert.True(FkNative.IsAvailable(FkNative.VciLib), FkNative.LibraryPath(FkNative.VciLib));
        Assert.True(FkNative.IsAvailable(FkNative.DoIpLib), FkNative.LibraryPath(FkNative.DoIpLib));
        Assert.True(FkNative.IsAvailable(FkNative.SwitchLib), FkNative.LibraryPath(FkNative.SwitchLib));
    }

    /// <summary>真实加载 doip_api.dll，经回环网络连接内置仿真 ECU，跑通会话、安全访问、读 DID 与负响应。</summary>
    [Fact]
    public async Task Fengke_doip_library_talks_to_simulated_ecu()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        var ecu = new SimulatedEcu(profile);
        await using var server = new DoIpEcuServer(ecu);
        await using var transport = new FkDoIpTransport
        {
            TesterAddress = (ushort)profile.Diag.TesterAddress,
            EcuAddress = (ushort)profile.Diag.EcuAddress,
        };
        await transport.ConnectAsync("127.0.0.1", server.Port);
        Assert.True(transport.IsConnected);

        var uds = new UdsClient(transport) { P2ClientMs = 7000 };
        await uds.SessionControlAsync(0x03);
        await uds.SecurityAccessAsync(0x01, SeedKey.Level1);
        Assert.True(uds.Unlocked);

        var voltages = DidParsers.ParseVoltages(await uds.ReadDidAsync(0x0367), profile.Voltages, true);
        Assert.Equal(16, voltages.Count);
        Assert.DoesNotContain(voltages, m => m.Pass == false);
        Assert.Equal(84, (await uds.ReadDidAsync(0x0335)).Length);

        var negative = await Assert.ThrowsAsync<UdsNegativeResponseException>(() => uds.ReadDidAsync(0x1234));
        Assert.Equal(0x31, negative.Nrc);

        // 3E 80 抑制肯定响应：不应留下多余的响应影响下一条请求
        await transport.SendAsync(new byte[] { 0x3E, 0x80 }, false, CancellationToken.None);
        Assert.Equal(0x922E54, (await uds.ReadDtcByStatusMaskAsync(0x09)).Single().Code);
    }

    [Fact]
    public async Task Fengke_doip_reports_connection_failure_clearly()
    {
        await using var transport = new FkDoIpTransport { ConnectTimeoutMs = 500 };
        var error = await Assert.ThrowsAsync<DoIpException>(() => transport.ConnectAsync("127.0.0.1", 1));
        Assert.Contains("FigKey DoIP could not connect", error.Message);
        Assert.False(transport.IsConnected);
    }

    /// <summary>交付说明里的实测报文：电流 7C 7A FD FF → -165.252 mA，电压 4C D5 B7 00 → 12.047692 V。</summary>
    [Fact]
    public void Collector_frame_is_decoded_as_documented()
    {
        var data = new byte[64];
        new byte[] { 0x7C, 0x7A, 0xFD, 0xFF }.CopyTo(data, 0);          // 第 1 路电流
        new byte[] { 0x01, 0x00, 0x00, 0x80 }.CopyTo(data, 4);          // 第 2 路电流：无效标记
        new byte[] { 0x4C, 0xD5, 0xB7, 0x00 }.CopyTo(data, 32);         // 第 1 路电压
        new byte[] { 0x01, 0x00, 0x00, 0x80 }.CopyTo(data, 36);         // 第 2 路电压：无效标记

        var (currents, voltages) = FkCurrentCollector.Decode(data);
        Assert.Equal(-165.252, currents[0], 6);
        Assert.True(double.IsNaN(currents[1]));
        Assert.Equal(0, currents[2]);
        Assert.Equal(12.047692, voltages[0], 6);
        Assert.True(double.IsNaN(voltages[1]));

        // 旧固件 32 字节帧：电流照常，电压为 NaN
        var legacy = FkCurrentCollector.Decode(data.AsSpan(0, 32));
        Assert.Equal(-165.252, legacy.CurrentsmA[0], 6);
        Assert.All(legacy.VoltagesV, v => Assert.True(double.IsNaN(v)));
    }

    private static byte[] CollectorFrame(params double[] currentsmA)
    {
        var data = new byte[64];
        for (var i = 0; i < 8; i++)
        {
            var raw = i < currentsmA.Length ? (int)Math.Round(currentsmA[i] * 1000) : unchecked((int)0x80000001);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 4), raw);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(32 + i * 4), 12_000_000);
        }
        return data;
    }

    /// <summary>在虚拟 CAN 总线上模拟采集模块周期上报，验证取样平均、通道选择与超时。</summary>
    [Fact]
    public async Task Collector_averages_frames_and_reports_missing_module()
    {
        var bus = new CanBusConfig { Channel = "bus-" + Guid.NewGuid().ToString("N") };
        using var module = new VirtualCanAdapter();
        module.Open(bus);
        using var cts = new CancellationTokenSource();
        var sender = Task.Run(async () =>
        {
            var toggle = false;
            while (!cts.IsCancellationRequested)
            {
                toggle = !toggle;
                module.Send(new CanFrame(0x100, CollectorFrame(toggle ? 0.40 : 0.60, 280, 300)));     // 第 1 路 0.5 mA 上下波动
                module.Send(new CanFrame(0x7FF, new byte[64]));                                        // 无关报文应被忽略
                await Task.Delay(10);
            }
        });

        using var collector = new FkCurrentCollector(new VirtualCanAdapter(), bus) { DutChannel = 1, WindowMs = 200 };
        var snapshot = await collector.ReadSnapshotAsync();
        Assert.Equal(8, snapshot.CurrentsmA.Count);
        Assert.InRange(snapshot.CurrentsmA[0], 0.45, 0.55);
        Assert.Equal(280, snapshot.CurrentsmA[1], 3);
        Assert.True(double.IsNaN(snapshot.CurrentsmA[3]));            // 未接的通道
        Assert.Equal(12.0, snapshot.VoltagesV[0], 3);
        Assert.True(snapshot.Frames > 3);
        Assert.Equal(280, await collector.MeasureCurrentmAAsync(), 3);

        // 第二个模块（0x101）没有上报 → 明确报超时
        using var two = new FkCurrentCollector(new VirtualCanAdapter(), bus) { ModuleCount = 2, TimeoutMs = 300, WindowMs = 50 };
        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => two.ReadSnapshotAsync());
        Assert.Contains("0x101", timeout.Message);

        // 选中的通道是无效标记 → 报错而不是返回 NaN
        using var invalid = new FkCurrentCollector(new VirtualCanAdapter(), bus) { DutChannel = 5, WindowMs = 50 };
        await Assert.ThrowsAsync<InvalidDataException>(() => invalid.MeasureCurrentmAAsync());

        cts.Cancel();
        await sender;
    }

    private sealed class FakeChannelMeter : M57.Core.Comm.Instruments.IChannelCurrentMeter, M57.Core.Comm.Instruments.IPowerSupply
    {
        public double Voltage = 14;
        public Task SetVoltageAsync(double volts, CancellationToken ct = default) { Voltage = volts; return Task.CompletedTask; }
        public Task SetOutputAsync(bool on, CancellationToken ct = default) => Task.CompletedTask;
        public Task<double> MeasureCurrentmAAsync(CancellationToken ct = default) => Task.FromResult(0.0);
        public Task<IReadOnlyList<double>> MeasureChannelsmAAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<double>>(new[] { 1.0, 3900 / Voltage, 9999, double.NaN });
    }

    /// <summary>分路采集时，共享电流扫描把每一路的值带给各工位，工位按自己的通道判定。</summary>
    [Fact]
    public async Task Shared_sweep_carries_per_channel_currents()
    {
        var meter = new FakeChannelMeter();
        var coordinator = new SharedBenchCoordinator(meter, meter) { FirstStationChannel = 1 };
        coordinator.BeginRun(new[] { 0, 1 });
        var first = coordinator.MeasureSweepAsync(0, new double[] { 14, 9 }, 1, 14, CancellationToken.None);
        var second = coordinator.MeasureSweepAsync(1, new double[] { 14, 9 }, 1, 14, CancellationToken.None);
        var sweep = await first;
        Assert.Same(sweep, await second);

        Assert.NotNull(sweep.ChannelmA);
        Assert.Equal(1, sweep.FirstStationChannel);
        Assert.Equal(3900.0 / 14, sweep.ChannelmA![14][1], 6);          // 工位 1 → 第 2 路
        Assert.Equal(3900.0 / 9, sweep.ChannelmA[9][1], 6);
        Assert.Equal(9999, sweep.ChannelmA[14][2]);                     // 工位 2 → 第 3 路
        Assert.Equal(1 + 3900.0 / 14 + 9999, sweep.TotalmA[14], 6);     // 总电流不含无效通道
        Assert.Equal(14, meter.Voltage);                                // 扫描后恢复电压
    }

    /// <summary>FKVCI 与交换机库能加载并在没有设备时返回错误码，而不是崩溃。</summary>
    [Fact]
    public void Vci_and_switch_libraries_load_and_fail_gracefully_without_hardware()
    {
        using var adapter = new FkVciCanAdapter();
        var vci = Assert.Throws<InvalidOperationException>(() => adapter.Open(new CanBusConfig { Channel = "FKVCI:15:0" }));
        Assert.Contains("Could not open", vci.Message);
        Assert.False(adapter.IsOpen);

        using var sw = new FkSwitchClient();
        Assert.Throws<ArgumentException>(() => sw.Connect("192.168.1.120"));      // 缺少 /DUT索引
        Assert.False(sw.IsConnected);
    }

    [Fact]
    public void Lin_and_ssh_reject_unconnected_operations_unless_opened_in_simulation()
    {
        using var lin = new FkVciLinAdapter();
        Assert.False(lin.IsConnected);
        Assert.Throws<InvalidOperationException>(() => lin.Transmit(new LinFrame(0x10, [1, 2, 3])));
        Assert.Throws<InvalidOperationException>(() => lin.Receive());
        Assert.Throws<InvalidOperationException>(() => lin.StartSchedule([(new LinFrame(0x10, [1]), 10)]));
        Assert.False(lin.StopSchedule());

        lin.Simulated = true;
        Assert.False(lin.IsConnected); // 未 Open 前仍为未连接
        lin.Open();
        Assert.True(lin.IsConnected);
        var echoed = lin.Transmit(new LinFrame(0x10, [0xAA, 0xBB]));
        Assert.Equal(new byte[] { 0xAA, 0xBB }, echoed.Data);

        using var ssh = new FkSshClient();
        Assert.False(ssh.IsConnected);
        Assert.Throws<InvalidOperationException>(() => ssh.ExecuteCommand("ls"));
        Assert.False(ssh.StartAsyncCommand("ls"));
        Assert.Throws<InvalidOperationException>(() => ssh.ReadAsyncOutput());

        ssh.Simulated = true;
        Assert.False(ssh.IsConnected);
        Assert.True(ssh.Connect("192.168.1.100", 22, "root", ""));
        Assert.True(ssh.IsConnected);
        Assert.Contains("ls", ssh.ExecuteCommand("ls"));
    }

    [Fact]
    public void Ssh_connect_rejects_ambiguous_characters_without_leaking_password()
    {
        const string secret = "p@ss word\"123";
        using var ssh = new FkSshClient { Simulated = true };
        var ex = Assert.Throws<ArgumentException>(() => ssh.Connect("192.168.1.100", 22, "root", secret));
        Assert.DoesNotContain(secret, ex.Message);
        Assert.Throws<ArgumentException>(() => ssh.Connect("192.168.1.100 --extra", 22, "root", ""));
        Assert.Throws<ArgumentException>(() => ssh.Connect("192.168.1.100", 22, "-baduser", ""));
    }

    [Fact]
    public void Native_library_paths_resolve_to_rooted_paths_for_all_sdk_libraries()
    {
        foreach (var lib in new[] { FkNative.VciLib, FkNative.DoIpLib, FkNative.SwitchLib, FkNative.SimpleSshLib, FkNative.LxiLib, FkNative.LvdsLib })
        {
            Assert.True(Path.IsPathRooted(FkNative.LibraryPath(lib)), lib);
        }
    }

    private sealed class StubUdsTransport : IUdsTransport
    {
        private readonly Queue<byte[]> _responses = new();
        public string Name => "Stub";
        public bool IsConnected => true;
        public event Action<bool>? ConnectionChanged { add { } remove { } }
        public void Enqueue(params byte[][] items) { foreach (var item in items) _responses.Enqueue(item); }
        public Task SendAsync(byte[] uds, bool functional, CancellationToken ct) => Task.CompletedTask;
        public Task<byte[]> ReceiveAsync(int timeoutMs, CancellationToken ct) =>
            _responses.Count > 0
                ? Task.FromResult(_responses.Dequeue())
                : Task.FromException<byte[]>(new TimeoutException("transport-timeout-detail"));
        public void DiscardPending() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Uds_client_matches_subfunction_and_preserves_transport_timeout_detail()
    {
        var transport = new StubUdsTransport();
        transport.Enqueue(new byte[] { 0x62, 0x11, 0x11, 0x00 }, new byte[] { 0x62, 0x03, 0x67, 0xAA });
        await using var uds = new UdsClient(transport) { P2ClientMs = 500 };

        var didData = await uds.ReadDidAsync(0x0367);
        Assert.Equal(new byte[] { 0xAA }, didData);

        var timeout = await Assert.ThrowsAsync<TimeoutException>(() => uds.ReadDidAsync(0x0367));
        Assert.Contains("transport-timeout-detail", timeout.Message);
        Assert.NotNull(timeout.InnerException);

        uds.StartTesterPresent();
        Assert.True(uds.TesterPresentRunning);
        uds.StopTesterPresent();
        Assert.False(uds.TesterPresentRunning);
    }

    [Fact]
    public async Task IsoTp_enforces_wait_limit_consecutive_timeout_and_cancellation()
    {
        var channel = "isotp-" + Guid.NewGuid().ToString("N");
        var cfg = new CanBusConfig { Channel = channel };
        using var ecuCan = new VirtualCanAdapter();
        using var testerCan = new VirtualCanAdapter();
        ecuCan.Open(cfg);
        testerCan.Open(cfg);

        await using var isotp = new IsoTpTransport(testerCan, 0x700, 0x708)
        {
            NBsMs = 100,
            NCrMs = 50,
            MaxFlowControlWait = 2,
            TxDataLength = 8,
        };

        // 1. 流控 WAIT 超过上限应抛 TimeoutException
        ecuCan.FrameReceived += frame =>
        {
            if (frame.Id == 0x700 && (frame.Data[0] >> 4) == 0x1)
            {
                ecuCan.Send(new CanFrame(0x708, new byte[] { 0x31, 0x00, 0x00, 0, 0, 0, 0, 0 }, false, false, false));
                ecuCan.Send(new CanFrame(0x708, new byte[] { 0x31, 0x00, 0x00, 0, 0, 0, 0, 0 }, false, false, false));
                ecuCan.Send(new CanFrame(0x708, new byte[] { 0x31, 0x00, 0x00, 0, 0, 0, 0, 0 }, false, false, false));
            }
        };
        await Assert.ThrowsAsync<TimeoutException>(() => isotp.SendAsync(new byte[20], false, CancellationToken.None));

        // 2. 收到首帧但缺少连续帧时按 N_Cr 超时
        ecuCan.Send(new CanFrame(0x708, new byte[] { 0x10, 0x10, 0x62, 0x01, 0x02, 0x03, 0x04, 0x05 }, false, false, false));
        await Assert.ThrowsAsync<TimeoutException>(() => isotp.ReceiveAsync(2000, CancellationToken.None));

        // 3. 取消优先于超时
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => isotp.ReceiveAsync(2000, cts.Token));
    }

    [Fact]
    public async Task ScriptCan_software_cyclic_cancels_cleanly_without_cyclic_error()
    {
        var busName = "cyc-" + Guid.NewGuid().ToString("N");
        using var bus = new ScriptCanBus(ch => (new VirtualCanAdapter(), new CanBusConfig { Channel = $"{busName}-{ch}" }));
        var errors = new List<string>();
        bus.CyclicError += msg => errors.Add(msg);

        bus.StartCyclic(1, new CanFrame(0x123, new byte[] { 1, 2, 3 }), 20);
        bus.StartCyclic(1, new CanFrame(0x123, new byte[] { 4, 5, 6 }), 20); // 同键重启
        Assert.Equal(1, bus.CyclicCount);

        await Task.Delay(30);
        Assert.Equal(1, bus.StopCyclic(1));
        Assert.Equal(0, bus.CyclicCount);
        Assert.Empty(errors);
        Assert.Equal("", bus.LastCyclicError);
    }
}
