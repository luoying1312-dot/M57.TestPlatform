using System.Net;
using System.Net.Sockets;
using ClosedXML.Excel;
using M57.Core.Bench;
using M57.Core.Comm.Instruments;
using M57.Core.Engine;
using M57.Core.Models;
using M57.Core.Scripts;

namespace M57.Core.Tests;

public sealed class Cmw100ScriptTests
{
    private const string StateQuery = "FETCh:LTE:MEAS1:MEValuation:STATe?";
    private const string ResultQuery = "FETCh:LTE:MEAS1:MEValuation:MODulation:AVERage?";

    [Fact]
    public void Legacy_workbook_loads_Cmw100_steps_and_flags_malformed_rows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cmw100-{Guid.NewGuid():N}.xlsx");
        try
        {
            using var workbook = new XLWorkbook();
            var groups = workbook.AddWorksheet("TestGroup");
            groups.Cell("A1").Value = "Part Group";
            groups.Cell("B1").Value = "Sequence";
            groups.Cell("C1").Value = "TEST?";
            groups.Cell("A2").Value = "RF_TX";
            groups.Cell("B2").Value = 1;
            groups.Cell("C2").Value = "√";
            workbook.AddWorksheet("CAN-Diag").Cell("A1").Value = "CAN Message";
            var steps = workbook.AddWorksheet("RF_TX");
            steps.Cell("A1").Value = "Function";
            steps.Cell("B1").Value = "Type";
            steps.Cell("C1").Value = "Step Name";
            steps.Cell("B2").Value = "VS_W";
            steps.Cell("C2").Value = "Start|INITiate:LTE:MEAS1:MEValuation";
            steps.Cell("B3").Value = "VS_D";
            steps.Cell("C3").Value = $"Wait|{StateQuery}";
            steps.Cell("B4").Value = "VS_R";
            steps.Cell("C4").Value = $"Tx power|{ResultQuery}|17";
            steps.Cell("B5").Value = "VS_R";
            steps.Cell("C5").Value = $"Bad field|{ResultQuery}|-1";
            workbook.SaveAs(path);

            var script = ExcelScriptLoader.Load(path, [ProfileFactory.CreateL243()], BenchConfig.CreateLabViewDefault());
            Assert.Equal(4, script.Items.Count);
            Assert.All(script.Items.Take(3), item => Assert.Equal(ScriptFormat.LabViewExecutor, item.Executor));
            Assert.True(ExcelScriptLoader.IsUnavailable(script.Items[3]));
            Assert.Equal(17, Cmw100Step.Parse("VS_R", $"Power|{ResultQuery}|17", "", "", "").Field);
            Assert.Equal(1, Cmw100Step.Parse("VS_R", $"Power|{ResultQuery}", "", "", "").Field);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Cmw100_sequence_writes_polls_reads_and_turns_generator_off()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            (StateQuery, "RUN"),
            (StateQuery, "RDY"),
            (ResultQuery, "0,99,23.7"),
            (ResultQuery, "4,99,23.7"),
            (ResultQuery, "0,99,NAV"),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var profile = ProfileFactory.CreateL243();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = profile, Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var write = new TestResult();
        await executor.ExecuteAsync(Item("VS_W", "RF on|SOURce:GPRF:GEN1:STATe ON"), write, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, write.Status);
        var wait = new TestResult();
        await executor.ExecuteAsync(Item("VS_D", $"Wait|{StateQuery}"), wait, ctx, deadline.Token);
        Assert.Equal(new[] { "RUN", "RDY" }, wait.Raw.Select(exchange => exchange.Response));
        var read = Item("VS_R", $"TX power|{ResultQuery}|2", "19", "26", "dBm");
        var result = new TestResult();
        await executor.ExecuteAsync(read, result, ctx, deadline.Token);
        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal("23.7", Assert.Single(result.Measurements).Value);
        Assert.Contains("reliability", (await Assert.ThrowsAsync<IOException>(() =>
            executor.ExecuteAsync(read, new TestResult(), ctx, deadline.Token))).Message);
        Assert.Contains("valid measurement", (await Assert.ThrowsAsync<IOException>(() =>
            executor.ExecuteAsync(read, new TestResult(), ctx, deadline.Token))).Message);
        await hub.CloseCmw100Async();
        await instrument;
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public async Task Cmw100_waveform_load_requires_instrument_completion(string opc, bool completed)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        const string command = "SOURce:GPRF:GEN:ARB:FILE \"@WAVEFORM/test.wv\"";
        var instrument = ServeAsync(listener, [
            (command, null),
            ("*OPC?", opc),
            ..(completed ? [("SYST:ERR?", "+0,\"No error\"")] : Array.Empty<(string, string?)>()),
        ], deadline.Token);
        var session = new Cmw100Session($"127.0.0.1:{port}");

        if (completed)
            Assert.Equal("+0,\"No error\"", await session.WriteCheckedAsync(command, deadline.Token));
        else
            Assert.Contains("did not confirm completion", (await Assert.ThrowsAsync<IOException>(
                () => session.WriteCheckedAsync(command, deadline.Token))).Message);

        await instrument;
        await session.CloseAsync();
    }

    [Fact]
    public void Native_alias_and_shared_instrument_preflight_use_project_configuration()
    {
        var project = new TestProject();
        Assert.Equal("VISA:CMW100", Cmw100Session.ResolveAddress(project.Uts));
        project.Uts.NiMaxInstruments.Add(new() { Alias = "CMW100", VisaResource = "TCPIP0::127.0.0.1::inst0::INSTR" });
        Assert.Equal("TCPIP0::127.0.0.1::inst0::INSTR", Cmw100Session.ResolveAddress(project.Uts));
        var steps = new[] { Item("VS_D", $"Wait|{StateQuery}") };
        Cmw100Step.ValidateHardwareRun(1, steps, project.Uts);
        Cmw100Step.ValidateHardwareRun(6, steps, project.Uts);
        project.Uts.NiMaxInstruments[0].Enabled = false;
        Assert.Throws<TestSetupException>(() => Cmw100Step.ValidateHardwareRun(1, steps, project.Uts));
    }

    [Fact]
    public void Wifi_rf1_on_generator_compatibility_matches_only_original_row()
    {
        const string originalCommand = "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON";
        var step = Cmw100Step.Parse("VS_W", originalCommand, "", "", "");

        Assert.True(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "RF_TX", srcRow: 8)));
        Assert.False(step.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 9)));

        var wrongLabel = Cmw100Step.Parse("VS_W", "RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", "", "", "");
        Assert.False(wrongLabel.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));

        var wrongPort = Cmw100Step.Parse("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R12, ON", "", "", "");
        Assert.False(wrongPort.ShouldEnableWifiGenerator(Item("VS_W", originalCommand, srcSheet: "WIFI_TEST", srcRow: 8)));

        var queryStep = Cmw100Step.Parse("VS_D", $"Wait|{StateQuery}", "", "", "");
        Assert.False(queryStep.ShouldEnableWifiGenerator(Item("VS_D", $"Wait|{StateQuery}", srcSheet: "WIFI_TEST", srcRow: 8)));
    }

    [Fact]
    public async Task Wifi_test_r008_enables_gprf_gen1_after_port_config_and_cleans_up_on_close()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateL243(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var result = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            result,
            ctx,
            deadline.Token);

        Assert.Equal(TestStatus.Pass, result.Status);
        Assert.Equal(
            new[] { "CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", "SOURce:GPRF:GEN1:STATe ON" },
            result.Raw.Select(exchange => exchange.Request));

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public async Task Wifi_test_r008_does_not_enable_gprf_gen1_when_port_config_fails()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "-200,\"Execution error\""),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateL243(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var result = new TestResult();
        await Assert.ThrowsAnyAsync<Exception>(() => executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            result,
            ctx,
            deadline.Token));
        Assert.Empty(result.Raw);
        await instrument;
    }

    [Theory]
    [InlineData("0", true)]
    [InlineData("NAV", true)]
    [InlineData("OFF", false)]
    public async Task Wifi_test_r018_retunes_with_rf_off_and_checks_arb_playback(string segment, bool playing)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var isSingleWaveform = segment.Equals("NAV", StringComparison.OrdinalIgnoreCase);
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency?", "5.775E+009"),
            ("SOURce:GPRF:GEN1:STATe?", "ON"),
            ("SOURce:GPRF:GEN1:ARB:STATus?", segment),
            ..(isSingleWaveform ? [("SYST:ERR?", "+0,\"No error\"")] : Array.Empty<(string, string?)>()),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateL243(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var portResult = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            portResult,
            ctx,
            deadline.Token);
        Assert.Equal(TestStatus.Pass, portResult.Status);

        var freqResult = new TestResult();
        var retune = Item("VS_W", "WLAN_RX_Cfg_CH155|SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", srcSheet: "WIFI_TEST", srcRow: 18);
        if (playing)
        {
            await executor.ExecuteAsync(retune, freqResult, ctx, deadline.Token);
            Assert.Equal(TestStatus.Pass, freqResult.Status);
            var expected = isSingleWaveform ? "5775 MHz, GEN1 ON, ARB single-waveform" : "5775 MHz, GEN1 ON, ARB segment 0";
            Assert.Equal(expected, Assert.Single(freqResult.Measurements).Value);
        }
        else
        {
            var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(retune, freqResult, ctx, deadline.Token));
            Assert.Contains("ARB playback could not be confirmed", error.Message);
        }

        await hub.CloseCmw100Async();
        await instrument;
    }

    [Fact]
    public async Task Wifi_test_r018_does_not_reenable_gprf_gen1_when_frequency_readback_mismatches()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var instrument = ServeAsync(listener, [
            ("CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:STATe ON", null),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", null),
            ("*OPC?", "1"),
            ("SYST:ERR?", "+0,\"No error\""),
            ("SOURce:GPRF:GEN1:RFSettings:FREQuency?", "2.412E+009"),
            ("SOURce:GPRF:GEN1:STATe OFF", null),
            ("SOURce:GPRF:GEN1:STATe?", "OFF"),
        ], deadline.Token);
        await using var hub = new DeviceHub();
        var project = new TestProject();
        project.Uts.Cmw100Name = $"127.0.0.1:{port}";
        var ctx = new TestContext { Hub = hub, Profile = ProfileFactory.CreateL243(), Project = project, Run = new RunRecord(), Log = _ => { } };
        var executor = new ScriptLabViewExecutor();

        var portResult = new TestResult();
        await executor.ExecuteAsync(
            Item("VS_W", "SOUCE_RF1_ON|CONFigure:GPRF:GEN:CMWS:USAGe:TX R11, ON", srcSheet: "WIFI_TEST", srcRow: 8),
            portResult,
            ctx,
            deadline.Token);
        Assert.Equal(TestStatus.Pass, portResult.Status);

        var freqResult = new TestResult();
        var error = await Assert.ThrowsAsync<IOException>(() => executor.ExecuteAsync(
            Item("VS_W", "WLAN_RX_Cfg_CH155|SOURce:GPRF:GEN1:RFSettings:FREQuency 5775000000", srcSheet: "WIFI_TEST", srcRow: 18),
            freqResult,
            ctx,
            deadline.Token));
        Assert.Contains("expected 5775000000 Hz", error.Message);

        await hub.CloseCmw100Async();
        await instrument;
    }

    private static TestItemDefinition Item(string type, string command, string min = "", string max = "", string unit = "", string? srcSheet = null, int? srcRow = null)
    {
        var item = new TestItemDefinition
        {
            Executor = ScriptFormat.LabViewExecutor,
            Params = new() { ["lv_type"] = type, ["lv_command"] = command, ["lv_min"] = min, ["lv_max"] = max, ["lv_unit"] = unit },
        };
        if (srcSheet is not null) item.Params["src_sheet"] = srcSheet;
        if (srcRow is not null) item.Params["src_row"] = srcRow.Value;
        return item;
    }

    private static async Task ServeAsync(TcpListener listener, (string Command, string? Reply)[] exchanges, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        using var reader = new StreamReader(client.GetStream());
        using var writer = new StreamWriter(client.GetStream()) { NewLine = "\n", AutoFlush = true };
        foreach (var (command, reply) in exchanges)
        {
            Assert.Equal(command, await reader.ReadLineAsync(ct));
            if (reply is not null) await writer.WriteLineAsync(reply.AsMemory(), ct);
        }
    }
}
