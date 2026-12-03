using ClosedXML.Excel;
using M57.Core.Comm.Can;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

/// <summary>表格脚本：模板生成、加载、通用 UDS / 延时步骤的执行。</summary>
public sealed class ScriptTests : IAsyncLifetime
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "m57-scripts-" + Guid.NewGuid().ToString("N"));
    private readonly List<ProductProfile> _profiles = new() { ProfileFactory.Create(ProfileFactory.Core8M), ProfileFactory.Create(ProfileFactory.M57H) };
    private readonly DeviceHub _hub = new();

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _hub.DisposeAsync();
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    private string Template(ProductProfile profile, TestKind kind, Action<XLWorkbook>? edit = null)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}_{ScriptTemplateWriter.DefaultFileName(profile, kind)}");
        ScriptTemplateWriter.Write(profile, kind, path);
        if (edit is not null)
        {
            using var wb = new XLWorkbook(path);
            edit(wb);
            wb.Save();
        }
        return path;
    }

    /// <summary>只启用 TestGroup 里指定的分组。</summary>
    private static void EnableOnly(XLWorkbook wb, string group)
    {
        var ws = wb.Worksheet(ScriptFormat.GroupSheet);
        foreach (var row in ws.RowsUsed().Skip(1))
            row.Cell(3).SetValue(row.Cell(1).GetString() == group ? "√" : "");
    }

    [Theory]
    [InlineData(0, TestKind.EE)]
    [InlineData(0, TestKind.EMC)]
    [InlineData(0, TestKind.DV)]
    [InlineData(1, TestKind.EE)]
    [InlineData(1, TestKind.EMC)]
    [InlineData(1, TestKind.DV)]
    public void Generated_template_loads_back_as_the_product_default_sequence(int profileIndex, TestKind kind)
    {
        var profile = _profiles[profileIndex];
        var script = ExcelScriptLoader.Load(Template(profile, kind), _profiles);

        Assert.Equal(profile.Id, script.ProductId);
        Assert.Equal(kind, script.TestKind);
        Assert.Empty(script.Warnings);
        var expected = kind == TestKind.DV
            ? profile.DvSequence
            : new[] { SequenceConnection.Agent, SequenceConnection.Ecu }
                .Concat(profile.Items.Where(i => i.Category == TestCategory.EE).Select(i => i.Id)).ToList();
        Assert.Equal(expected, script.Items.Select(i => i.Id).ToList());
        // 测试项的执行器、判定条件、默认勾选状态都原样带过来
        foreach (var item in script.Items)
        {
            var source = profile.FindItem(item.Id)!;
            Assert.Equal(source.Executor, item.Executor);
            Assert.Equal(source.Limits.Count, item.Limits.Count);
            Assert.Equal(source.DefaultSelected, item.DefaultSelected);
            Assert.Contains(item.Group, script.Groups);
        }
    }

    [Fact]
    public void Empty_dv_template_loads_without_test_steps()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        profile.DvSequence.Clear();

        var script = ExcelScriptLoader.Load(Template(profile, TestKind.DV), [profile]);

        Assert.Empty(script.Items);
        Assert.Contains(script.Warnings, warning => warning.Contains("Test skipped"));
    }

    [Fact]
    public void Default_dv_template_omits_agent_rows_from_existing_product_profiles()
    {
        var profile = ProfileFactory.Create(ProfileFactory.Core8M);
        profile.DvSequence.InsertRange(1, [SequenceConnection.Agent, "DV-SIG-01"]);

        var script = ExcelScriptLoader.Load(Template(profile, TestKind.DV), [profile]);

        Assert.Equal(new[] { "DV-BOOT-01", "DV-BOOT-02" }, script.Items.Take(2).Select(item => item.Id));
        Assert.DoesNotContain(script.Items, item => item.Id is SequenceConnection.Agent or "DV-SIG-01");
    }

    [Fact]
    public void Performance_groups_load_only_after_being_ticked_in_TestGroup()
    {
        var profile = _profiles[0];
        var script = ExcelScriptLoader.Load(Template(profile, TestKind.EE, wb =>
        {
            foreach (var row in wb.Worksheet(ScriptFormat.GroupSheet).RowsUsed().Skip(1))
                if (row.Cell(1).GetString() != ScriptTemplateWriter.ExampleSheet) row.Cell(3).SetValue("√");
        }), _profiles);

        var expected = new[] { SequenceConnection.Agent, SequenceConnection.Ecu }
            .Concat(profile.Items.Where(i => i.Category is TestCategory.EE or TestCategory.PT).Select(i => i.Id)).ToList();
        Assert.Equal(expected, script.Items.Select(i => i.Id).ToList());
    }

    [Fact]
    public void Sequence_column_reorders_groups_and_hash_rows_are_comments()
    {
        var profile = _profiles[0];
        var script = ExcelScriptLoader.Load(Template(profile, TestKind.DV, wb =>
        {
            var groups = wb.Worksheet(ScriptFormat.GroupSheet);
            foreach (var row in groups.RowsUsed().Skip(1))
            {
                row.Cell(3).SetValue("√");
                if (row.Cell(1).GetString() == ScriptTemplateWriter.ExampleSheet) row.Cell(2).SetValue("0");   // 排到最前
            }
        }), _profiles);

        Assert.Equal(new[] { ScriptTemplateWriter.ExampleSheet, ScriptTemplateWriter.DvSheet }, script.Groups);
        var example = script.Items.Where(i => i.Group == ScriptTemplateWriter.ExampleSheet).ToList();
        Assert.Equal(8, example.Count);                                     // 最后一行以 # 开头，不加载
        Assert.Equal(Enumerable.Range(1, 8).Select(n => $"Example-{n:00}").ToArray(), example.Select(i => i.Id).ToArray());
        Assert.Equal(ScriptFormat.WaitExecutor, example[0].Executor);
        Assert.All(example.Skip(1).Take(3), i => Assert.Equal(ScriptFormat.UdsExecutor, i.Executor));
        Assert.All(example.Skip(4).Take(3), i => Assert.Equal(ScriptFormat.CanExecutor, i.Executor));
        Assert.Equal(ScriptFormat.CanOffExecutor, example[7].Executor);
        Assert.Equal((ScriptTemplateWriter.ExampleSheet, 2), script.Sources["Example-01"]);      // 记得每一步来自哪张表的哪一行
        Assert.All(example, i => Assert.Equal(TestCategory.DV, i.Category));     // DV 脚本里的通用步骤按 DV 流程处理（失败不中止）
    }

    [Fact]
    public void Repeated_item_gets_a_unique_id_and_parameter_column_overrides_params()
    {
        var profile = _profiles[0];
        var first = profile.DvSequence[0];
        var script = ExcelScriptLoader.Load(Template(profile, TestKind.DV, wb =>
        {
            var ws = wb.Worksheet(ScriptTemplateWriter.DvSheet);
            var row = ws.LastRowUsed()!.RowNumber() + 1;
            ws.Cell(row, 1).SetValue("再上电一次");
            ws.Cell(row, 2).SetValue("Item");
            ws.Cell(row, 3).SetValue(first);
            ws.Cell(row, 7).SetValue("");
            ws.Cell(row, 8).SetValue("{\"scriptOnly\": 7}");
        }), _profiles);

        var last = script.Items[^1];
        Assert.Equal(first + "#2", last.Id);
        Assert.Equal("再上电一次", last.Name);
        Assert.False(last.DefaultSelected);
        Assert.Equal(7, last.Params.GetInt("scriptOnly", 0));
        Assert.Null(profile.FindItem(first)!.Params["scriptOnly"]);          // 不改动产品配置本身
    }

    [Fact]
    public void All_format_problems_are_reported_together_with_their_location()
    {
        var path = Template(_profiles[0], TestKind.DV, wb =>
        {
            wb.Worksheet(ScriptFormat.ConfigSheet).Cell(3, 2).SetValue("DVT");
            var ws = wb.Worksheet(ScriptTemplateWriter.DvSheet);
            ws.Cell(2, 3).SetValue("NO-SUCH-ITEM");
            ws.Cell(3, 2).SetValue("Voltage");
            wb.Worksheet(ScriptFormat.JudgeFSheet).Cell(2, 2).SetValue("Byte;0,2");
        });

        var ex = Assert.Throws<ScriptFormatException>(() => ExcelScriptLoader.Load(path, _profiles));
        Assert.Contains("TestKind", ex.Message);
        Assert.Contains($"{ScriptTemplateWriter.DvSheet} row 2", ex.Message);
        Assert.Contains("NO-SUCH-ITEM", ex.Message);
        Assert.Contains($"{ScriptTemplateWriter.DvSheet} row 3", ex.Message);
        Assert.Contains("Voltage", ex.Message);
        Assert.Contains($"{ScriptFormat.JudgeFSheet} row 2", ex.Message);
    }

    [Fact]
    public void Data_spec_counts_bytes_from_one_including_the_service_id()
    {
        byte[] response = { 0x62, 0x03, 0x66, 0x42, 0x5C, 0x00, 0x00, 0x01, 0x2C, 0x56, 0x31, 0x00 };

        Assert.True(DataSpec.Parse("Float;4,4").TryNumber(response, out var f));
        Assert.Equal(55.0, f, 3);
        Assert.True(DataSpec.Parse("Byte;8,2").TryNumber(response, out var n));
        Assert.Equal(300, n);
        Assert.True(DataSpec.Parse("Ascii;10,0").TryText(response, out var text));
        Assert.Equal("V1", text);
        Assert.True(DataSpec.Parse("hex; 1 , 3").TryText(response, out var hex));
        Assert.Equal("62 03 66", hex);
        Assert.False(DataSpec.Parse("Byte;12,2").TryNumber(response, out _));       // 超出响应长度
        Assert.Throws<FormatException>(() => DataSpec.Parse("Byte;0,2"));
        Assert.Throws<FormatException>(() => DataSpec.Parse("Float;4,3"));
        Assert.Throws<FormatException>(() => DataSpec.Parse("Word;4,2"));
        Assert.Equal(new byte[] { 0x22, 0xF1, 0x89 }, ScriptFormat.ParseHex("0x22, f1 89"));
    }

    [Fact]
    public async Task Generic_uds_and_wait_steps_run_against_the_simulated_ecu()
    {
        var profile = _profiles[0];
        var script = ExcelScriptLoader.Load(Template(profile, TestKind.EMC, wb => EnableOnly(wb, ScriptTemplateWriter.ExampleSheet)), _profiles);
        var project = new TestProject { ProductId = profile.Id, TestKind = script.TestKind, ReportDirectory = Path.Combine(_tempDir, "reports") };
        await _hub.StartSimulationAsync(profile);
        await _hub.ConnectEcuAsync(profile, project);

        var run = await new TestEngine(_hub).RunAsync(profile, project, script.Items, RunMode.Selected);

        Assert.True(run.Overall == "PASS", string.Join("\n", run.Results.Select(r => $"{r.ItemId} {r.Status} {r.Message}")));
        Assert.Equal(8, run.Results.Count);
        Assert.True(run.Results[0].DurationMs >= 450, "Wait 0.5 s 应确实延时");
        // CAN 步骤：单帧、周期发送、等响应并解析、停止周期报文
        Assert.Contains("0x638:E1 40", run.Results[4].Measurements.Single().Value);
        Assert.Contains("cycle 100 ms", run.Results[5].Measurements.Single().Value);
        var volt = run.Results[6].Measurements.Single(m => m.Name.StartsWith("Board Voltage"));
        Assert.True(volt.Pass);
        Assert.Equal("V", volt.Unit);
        Assert.Contains("simulated echo", run.Results[6].Raw.Single().Response);
        Assert.Equal(1, run.Results[7].Measurements.Single().Numeric);       // 停掉了第 6 步开始的那条周期报文
        Assert.Null(_hub.ScriptCan);                                         // 执行结束后 CAN 通道已关闭
        var version = run.Results[1].Measurements.Single(m => m.Name == "ECU Software Version");
        Assert.Equal(M57.Core.Simulation.SimulatedEcu.SwVersion, version.Value);
        Assert.Null(version.Pass);                                           // 期望值为空：仅记录
        var temperature = run.Results[2].Measurements.Single(m => m.Name == "Temperature Channel 1");
        Assert.True(temperature.Pass);
        Assert.InRange(temperature.Numeric!.Value, -48, 120);
        Assert.Equal("℃", temperature.Unit);
    }

    [Fact]
    public async Task Out_of_range_value_and_wrong_expected_string_fail_the_step()
    {
        var profile = _profiles[0];
        var script = ExcelScriptLoader.Load(Template(profile, TestKind.EMC, wb =>
        {
            EnableOnly(wb, ScriptTemplateWriter.ExampleSheet);
            wb.Worksheet(ScriptFormat.JudgeFSheet).Cell(2, 6).SetValue("-10");               // 上限改成 -10 ℃
            wb.Worksheet(ScriptFormat.JudgeSSheet).Cell(2, 3).SetValue("NOT-THIS-VERSION");
        }), _profiles);
        var project = new TestProject { ProductId = profile.Id, ReportDirectory = Path.Combine(_tempDir, "reports") };
        await _hub.StartSimulationAsync(profile);
        await _hub.ConnectEcuAsync(profile, project);

        var run = await new TestEngine(_hub).RunAsync(profile, project, script.Items, RunMode.Selected);

        Assert.Equal(TestStatus.Pass, run.Results[0].Status);
        Assert.Equal(TestStatus.Fail, run.Results[1].Status);
        Assert.Equal(TestStatus.Fail, run.Results[2].Status);
        Assert.Equal(TestStatus.Pass, run.Results[3].Status);
        Assert.Equal("FAIL", run.Overall);
    }

    // ============================ CAN 报文、样板表格的写法、脚本编辑 ============================

    [Theory]
    [InlineData("UDS", StepFamily.Uds, 0, CanFrameKind.Can, 0, '\0')]
    [InlineData("UDS2_Jugde_F", StepFamily.Uds, 0, CanFrameKind.Can, 0, 'F')]          // 样板表格的拼法
    [InlineData("uds_judge_s", StepFamily.Uds, 0, CanFrameKind.Can, 0, 'S')]
    [InlineData("CAN", StepFamily.Can, 1, CanFrameKind.Can, 0, '\0')]
    [InlineData("CAN2", StepFamily.Can, 2, CanFrameKind.Can, 0, '\0')]
    [InlineData("CANFD3", StepFamily.Can, 3, CanFrameKind.CanFd, 0, '\0')]
    [InlineData("CANFDB2_Cyc1", StepFamily.Can, 2, CanFrameKind.CanFdBrs, 1, '\0')]
    [InlineData("CANFDB8_Judge_F", StepFamily.Can, 8, CanFrameKind.CanFdBrs, 0, 'F')]
    [InlineData("CAN_CycOff", StepFamily.CanCycleOff, 0, CanFrameKind.Can, 0, '\0')]
    [InlineData("CAN_CycOff2", StepFamily.CanCycleOff, 2, CanFrameKind.Can, 0, '\0')]
    public void Step_types_follow_the_template_naming(string text, StepFamily family, int channel, CanFrameKind kind, int cycle, char judge)
    {
        Assert.True(ScriptStepType.TryParse(text, out var type));
        Assert.Equal(new ScriptStepType(family, channel, kind, cycle, judge), type);
    }

    [Theory]
    [InlineData("CAN9")]
    [InlineData("CAN1_Cyc6")]
    [InlineData("CANFDB0")]
    [InlineData("UDS2EOL")]
    [InlineData("Voltage")]
    public void Unsupported_step_types_are_rejected(string text) => Assert.False(ScriptStepType.TryParse(text, out _));

    [Fact]
    public void Can_message_and_response_templates_are_parsed()
    {
        var message = CanMessage.Parse("0x638:E1 55 00 00 00 00 00 00");
        Assert.Equal(0x638u, message.Id);
        Assert.False(message.Extended);
        Assert.Equal(8, message.Data.Length);
        Assert.True(CanMessage.Parse("0x10DBFEF1:02 3E 80").Extended);                 // 超过 11 位按扩展帧
        Assert.Equal("0x638:E1 55", CanMessage.Parse("638 : e155").ToString());
        Assert.Throws<FormatException>(() => CanMessage.Parse("10 03"));               // 没有冒号的是 UDS 请求
        Assert.Throws<FormatException>(() => CanMessage.Parse("0xZZ:00"));

        var pattern = BytePattern.Parse("71 03 03 32 01 FD 01 XX");
        Assert.True(pattern.Matches(new byte[] { 0x71, 0x03, 0x03, 0x32, 0x01, 0xFD, 0x01, 0x7F, 0x00 }));     // 前缀匹配，XX 处不比较
        Assert.False(pattern.Matches(new byte[] { 0x71, 0x03, 0x03, 0x32, 0x01, 0xFD, 0x02, 0x7F }));
        Assert.False(pattern.Matches(new byte[] { 0x71, 0x03 }));

        var respond = CanRespond.Parse("0x7D6:62 XX");
        Assert.True(respond.Matches(new CanFrame(0x7D6, new byte[] { 0x62, 0x11, 0x22 })));
        Assert.False(respond.Matches(new CanFrame(0x7D7, new byte[] { 0x62, 0x11 })));
        Assert.True(CanRespond.Parse("0x7D6").Matches(new CanFrame(0x7D6, Array.Empty<byte>())));
    }

    /// <summary>按样板表格的表名、列名和写法搭一份脚本（CAN-Diag、CAN_Jugde_F、“指令名 for 标签”、Wait_1 …）。</summary>
    private string TemplateStyleScript(Action<XLWorkbook>? edit = null)
    {
        var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}_debug.xlsx");
        using var wb = new XLWorkbook();
        void Sheet(string name, params string[][] rows)
        {
            var ws = wb.AddWorksheet(name);
            for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
                ws.Cell(r + 1, c + 1).SetValue(rows[r][c]);
        }
        Sheet("Config", new[] { "Key", "Value" }, new[] { "Product", _profiles[0].Id }, new[] { "TestKind", "EMC" }, new[] { "Cyc2", "20" }, new[] { "CanTimeoutMs", "300" });
        Sheet("TestGroup", new[] { "Part Group", "Sequence", "TEST?" }, new[] { "Power", "P", "√" }, new[] { "Sleep", "P", "√" }, new[] { "Unused", "P", "" });
        Sheet("Power", new[] { "Function", "Type", "CAN Message", "Limit(Min.)", "Limit(Max.)", "Unit", "TestGroup" },
            new[] { "Power", "CANFDB2_Cyc2", "Keep" },
            new[] { "Power", "Wait", "Wait_0.2" },
            new[] { "Power", "CANFDB2_Jugde_F", "Read_System_Volt", "9", "16", "V" },
            new[] { "Power", "CAN2_Jugde_S", "Read_Board_ID" },
            new[] { "Power", "CAN2", "#Skipped" },
            new[] { "Power", "UDS2", "Enter_Session" });
        Sheet("Sleep", new[] { "Function", "Type", "CAN Message" },
            new[] { "Sleep", "CAN2", "Open the door" },
            new[] { "Sleep", "CAN_CycOff" });
        Sheet("Unused", new[] { "Function", "Type", "CAN Message" }, new[] { "x", "Voltage", "Measure Voltage" });       // 没启用的分组不检查
        Sheet("CAN-Diag", new[] { "CAN Message", "Command", "Respond" },
            new[] { "Keep", "0x10DBFEF1:02 3E 80 AA AA AA AA AA" },
            new[] { "Open the door", "0x200:80 00 00 00 00 00 00 00", "/" },
            new[] { "Read_System_Volt", "0x7A0:31 03 03 32", "0x7A8:71 03 03 32 XX XX" },
            new[] { "Read_Board_ID", "0x7A0:31 03 03 33", "0x7A8:71 03 03 33" },
            new[] { "Enter_Session", "10 03", "50 03 XX XX" });
        Sheet("CAN_Jugde_F", new[] { "CAN Message", "CAN DATA", "Factor", "Offset", "Min.", "Max.", "Unit", "TestGroup" },
            new[] { "Read_System_Volt for KL30", "Byte;5,2", "0.001", "", "8", "17" },
            new[] { "Read_System_Volt for KL15", "Byte;7,2", "0.001", "", "8", "17" });
        Sheet("CAN_Jugde_S", new[] { "CAN Message", "CAN DATA", "Expected Result", "TestGroup" }, new[] { "Read_Board_ID", "Byte;5,2", "0951" });
        edit?.Invoke(wb);
        wb.SaveAs(path);
        return path;
    }

    [Fact]
    public void Script_written_in_the_template_style_loads()
    {
        var script = ExcelScriptLoader.Load(TemplateStyleScript(), _profiles);

        Assert.Equal(new[] { "Power", "Sleep" }, script.Groups);
        Assert.Equal(7, script.Items.Count);                                         // # 开头的一行不加载
        var keep = script.Items[0];
        Assert.Equal(ScriptFormat.CanExecutor, keep.Executor);
        Assert.Equal(2, keep.Params.GetInt("channel", 0));
        Assert.Equal("CANFDB", keep.Params.GetString("kind"));
        Assert.Equal(20, keep.Params.GetInt("period_ms", 0));                        // Config 表的 Cyc2
        Assert.Equal(0.2, script.Items[1].Params.GetDouble("seconds", 0));           // Wait + Wait_0.2

        var volt = script.Items[2];
        Assert.Equal("0x7A8:71 03 03 32 XX XX", volt.Params.GetString("respond"));
        Assert.Equal(300, volt.Params.GetInt("timeout_ms", 0));
        var judges = volt.Params["judges"]!.AsArray();
        Assert.Equal(new[] { "KL30", "KL15" }, judges.Select(j => j!["name"]!.ToString()).ToArray());        // “指令名 for 标签”
        Assert.All(judges, j => Assert.Equal(9, j!["min"]!.GetValue<double>()));     // 步骤行的上下限覆盖判定表
        Assert.Equal("0951", script.Items[3].Params["judges"]![0]!["expected"]!.ToString());

        Assert.Equal(ScriptFormat.UdsExecutor, script.Items[4].Executor);            // UDS2：数字不影响，走产品的诊断通道
        Assert.Equal("50 03 XX XX", script.Items[4].Params.GetString("expect"));
        Assert.Equal("", script.Items[5].Params.GetString("respond"));               // Respond 填 / 表示不等响应
        Assert.Equal(ScriptFormat.CanOffExecutor, script.Items[6].Executor);
    }

    [Fact]
    public void Mistakes_in_can_steps_are_reported_with_their_location()
    {
        var path = TemplateStyleScript(wb =>
        {
            var power = wb.Worksheet("Power");
            power.Cell(2, 2).SetValue("CAN2_Cyc2");                                  // 经典 CAN 发不了 8 字节以上？Keep 正好 8 字节，合法
            power.Cell(3, 2).SetValue("CAN2");
            power.Cell(3, 3).SetValue("Enter_Session");                              // UDS 请求当成 CAN 报文发
            power.Cell(7, 2).SetValue("UDS");
            power.Cell(7, 3).SetValue("Keep");                                       // CAN 报文当成 UDS 请求发
            wb.Worksheet("CAN-Diag").Cell(4, 3).SetValue("");                        // 带判定但没写响应 ID
            wb.Worksheet("Sleep").Cell(3, 2).SetValue("CAN1_Cyc9");
        });

        var ex = Assert.Throws<ScriptFormatException>(() => ExcelScriptLoader.Load(path, _profiles));
        Assert.Contains("Power row 3", ex.Message);
        Assert.Contains("Power row 7", ex.Message);
        Assert.Contains("Power row 4", ex.Message);
        Assert.Contains("Respond", ex.Message);
        Assert.Contains("Sleep row 3", ex.Message);
        Assert.Contains("CAN1_Cyc9", ex.Message);
        Assert.DoesNotContain("Power row 2", ex.Message);
    }

    [Fact]
    public async Task Can_bus_sends_cyclic_frames_and_matches_responses_from_a_real_peer()
    {
        var name = "script-test-" + Guid.NewGuid().ToString("N");
        using var bus = new ScriptCanBus(ch => (new VirtualCanAdapter(), new CanBusConfig { Channel = $"{name}-{ch}" }));
        using var peer = new VirtualCanAdapter();
        peer.Open(new CanBusConfig { Channel = $"{name}-2" });
        var seen = new System.Collections.Concurrent.ConcurrentQueue<CanFrame>();
        peer.FrameReceived += frame =>
        {
            seen.Enqueue(frame);
            if (frame.Id == 0x7A0) peer.Send(new CanFrame(0x7A8, new byte[] { 0x71, 0x03, 0x2E, 0xE0 }));        // 被测件应答
        };

        // 请求 → 响应：发送前就开始监听，带通配符匹配
        var respond = CanRespond.Parse("0x7A8:71 XX 2E");
        using (var listener = bus.Listen(2, respond.Matches))
        {
            bus.Send(2, new CanFrame(0x7A0, new byte[] { 0x31, 0x03 }));
            var frame = await listener.WaitAsync(1000, CancellationToken.None);
            Assert.NotNull(frame);
            Assert.Equal(0xE0, frame.Value.Data[3]);
        }
        // 没有匹配的响应：超时返回 null
        using (var listener = bus.Listen(2, CanRespond.Parse("0x7A8:72").Matches))
        {
            bus.Send(2, new CanFrame(0x7A0, new byte[] { 0x31, 0x03 }));
            Assert.Null(await listener.WaitAsync(150, CancellationToken.None));
        }

        // 周期发送：同一 ID 再次开始时替换数据；按通道停止
        bus.StartCyclic(2, new CanFrame(0x111, new byte[] { 0x01 }), 20);
        bus.StartCyclic(2, new CanFrame(0x111, new byte[] { 0x02 }), 20);
        bus.StartCyclic(3, new CanFrame(0x222, new byte[] { 0x03 }), 20);
        Assert.Equal(2, bus.CyclicCount);
        await Task.Delay(260);
        Assert.Equal(0, bus.StopCyclic(1));
        Assert.Equal(1, bus.StopCyclic(2));
        Assert.Equal(1, bus.CyclicCount);
        await Task.Delay(60);
        var cyclic = seen.Where(f => f.Id == 0x111).ToList();
        Assert.InRange(cyclic.Count(f => f.Data[0] == 0x02), 6, 16);                 // 约 260 ms / 20 ms
        Assert.Equal(1, cyclic.Count(f => f.Data[0] == 0x01));                       // 被替换前只发出了第一帧
        var before = cyclic.Count;
        await Task.Delay(100);
        Assert.Equal(before, seen.Count(f => f.Id == 0x111));                        // 停止后不再发送
        Assert.Equal(1, bus.StopCyclic());
    }

    [Fact]
    public async Task Template_style_script_runs_and_cyclic_frames_stop_when_the_run_ends()
    {
        var profile = _profiles[0];
        var script = ExcelScriptLoader.Load(TemplateStyleScript(wb =>
        {
            wb.Worksheet("TestGroup").Cell(3, 3).SetValue("");                       // 不跑 Sleep：序列里就没有 CAN_CycOff
        }), _profiles);
        var project = new TestProject { ProductId = profile.Id, TestKind = script.TestKind, ReportDirectory = Path.Combine(_tempDir, "reports") };
        await _hub.StartSimulationAsync(profile);
        await _hub.ConnectEcuAsync(profile, project);
        var log = new List<string>();
        var engine = new TestEngine(_hub);
        engine.Log += e => { lock (log) log.Add(e.Message); };

        var run = await engine.RunAsync(profile, project, script.Items, RunMode.Selected);

        Assert.Equal(TestStatus.Pass, run.Results[0].Status);                        // 周期发送
        // 仿真回显的数据是 0：电压 0 V 不在 9~16 V 内，字符串 00 00 ≠ 0951 —— 判定确实按表执行了
        Assert.Equal(TestStatus.Fail, run.Results[2].Status);
        Assert.Equal(new bool?[] { true, false, false }, run.Results[2].Measurements.Skip(1).Select(m => m.Pass).ToArray());
        Assert.Equal(TestStatus.Fail, run.Results[3].Status);
        Assert.Equal("00 00", run.Results[3].Measurements.Last().Value);
        Assert.Equal(TestStatus.Pass, run.Results[4].Status);                        // UDS 10 03，期望带通配符
        Assert.Null(_hub.ScriptCan);
        Assert.Contains(log, m => m.Contains("Stopped 1 active cyclic messages from the script"));
    }

    [Fact]
    public void Script_document_round_trips_edits_and_keeps_text_cells_intact()
    {
        var path = TemplateStyleScript();
        var doc = ScriptDocument.Load(path);
        Assert.Equal("0951", doc.Find("CAN_Jugde_S")!.Rows[0][2]);

        // 改一个单元格、加一行、新建分组、删掉一个分组
        var dict = doc.Find("CAN-Diag")!;
        dict.Rows[0][1] = "0x10DBFEF1:02 3E 80";
        dict.Rows.Add(new List<string> { "Wake", "0x638:E1 40", "" });
        var group = doc.AddGroup("Extra");
        group.Rows.Add(new List<string> { "唤醒", "CAN1", "Wake", "", "", "", "√", "", "" });
        group.Rows.Add(new List<string> { "等一下", "Wait", "0.5", "", "", "", "√", "", "" });
        doc.RemoveGroup("Unused");
        Assert.Throws<ArgumentException>(() => doc.AddGroup("Extra"));               // 重名
        Assert.Throws<ArgumentException>(() => doc.AddGroup("a/b"));
        Assert.Throws<ArgumentException>(() => doc.RemoveGroup("CAN-Diag"));         // 不是分组表

        var saved = Path.Combine(_tempDir, "edited.xlsx");
        doc.Save(saved);
        Assert.Equal(saved, doc.Path);

        var again = ScriptDocument.Load(saved);
        Assert.Null(again.Find("Unused"));
        Assert.DoesNotContain(again.Find("TestGroup")!.Rows, r => r[0] == "Unused");
        Assert.Contains(again.Find("TestGroup")!.Rows, r => r[0] == "Extra" && r[2] == "√");
        Assert.Equal("0951", again.Find("CAN_Jugde_S")!.Rows[0][2]);                 // 前导零没有被当成数字吃掉
        Assert.Equal("0.001", again.Find("CAN_Jugde_F")!.Rows[0][2]);
        using (var wb = new XLWorkbook(saved))
        {
            Assert.Equal(XLDataType.Text, wb.Worksheet("CAN_Jugde_S").Cell(2, 3).DataType);
            Assert.Equal(XLDataType.Number, wb.Worksheet("CAN_Jugde_F").Cell(2, 3).DataType);
        }

        var script = ExcelScriptLoader.Load(saved, _profiles);
        Assert.Equal(new[] { "Power", "Sleep", "Extra" }, script.Groups);
        Assert.Equal("0x638:E1 40", script.Items[^2].Params.GetString("message"));
        Assert.Equal("0x10DBFEF1:02 3E 80", script.Items[0].Params.GetString("message"));
    }

    [Fact]
    public async Task A_single_step_can_be_built_and_sent_on_its_own_for_debugging()
    {
        var profile = _profiles[0];
        // 别处有格式错误（没启用的 Unused 之外再弄坏一行）也不妨碍调试单步
        var path = TemplateStyleScript(wb => wb.Worksheet("Sleep").Cell(2, 2).SetValue("NoSuchType"));
        Assert.Throws<ScriptFormatException>(() => ExcelScriptLoader.Load(path, _profiles));

        var project = new TestProject { ProductId = profile.Id };
        await _hub.StartSimulationAsync(profile);
        var registry = ExecutorRegistry.CreateDefault();

        // 字典里的一条 UDS 指令：没连接 ECU 时给出明确的提示，连接后收到响应
        var uds = ExcelScriptLoader.BuildStep(path, _profiles, null, new ScriptStep("", "UDS", "Enter_Session"));
        var offline = await ScriptDebugRunner.RunAsync(_hub, registry, profile, project, uds);
        Assert.Equal(TestStatus.Error, offline.Status);
        Assert.Contains("disconnected", offline.Message);
        await _hub.ConnectEcuAsync(profile, project);
        var online = await ScriptDebugRunner.RunAsync(_hub, registry, profile, project, uds);
        Assert.Equal(TestStatus.Pass, online.Status);
        Assert.StartsWith("50 03", online.Measurements[0].Value);

        // CAN 步骤 + 判定：原始报文和逐项解析结果都在结果里
        var can = ExcelScriptLoader.BuildStep(path, _profiles, null, new ScriptStep("", "CANFDB1_Judge_F", "Read_System_Volt"));
        var parsed = await ScriptDebugRunner.RunAsync(_hub, registry, profile, project, can);
        Assert.StartsWith("CAN1 CANFDB 0x7A0:31 03 03 32", parsed.Raw.Single().Request);
        Assert.StartsWith("0x7A8:71 03 03 32", parsed.Raw.Single().Response);
        Assert.Equal(new[] { "Send", "Response", "KL30", "KL15" }, parsed.Measurements.Select(m => m.Name).ToArray());

        // 写错的步骤：说明错在哪
        var bad = Assert.Throws<ScriptFormatException>(() => ExcelScriptLoader.BuildStep(path, _profiles, null, new ScriptStep("", "CAN1", "No_Such_Message")));
        Assert.Contains("No_Such_Message", bad.Message);

        // 调试中开始的周期报文留着（方便接着发别的步骤），由调用方关闭
        var keep = ExcelScriptLoader.BuildStep(path, _profiles, null, new ScriptStep("", "CANFDB2_Cyc2", "Keep"));
        Assert.Equal(TestStatus.Pass, (await ScriptDebugRunner.RunAsync(_hub, registry, profile, project, keep)).Status);
        Assert.Equal(1, _hub.ScriptCan!.CyclicCount);
        Assert.Equal(1, await _hub.CloseScriptCanAsync());
    }
}
