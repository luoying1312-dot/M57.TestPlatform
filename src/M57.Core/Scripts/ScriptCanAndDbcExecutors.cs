using System.Collections.Concurrent;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M57.Core.Comm.Can;
using M57.Core.Comm.Fengke;
using M57.Core.Comm.Rsu;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

/// <summary>
/// script.can：表格脚本里的 CAN 报文步骤（CAN1 / CANFD1 / CANFDB1，可带 _Cyc 和 _Judge）。
/// 发送一帧或开始周期发送；字典里填了 Respond 时等待匹配的响应帧，再按判定表从响应数据里取值判定。
/// 判定表的起始字节从 1 开始数，第 1 个字节是响应帧数据的第 1 个字节。
/// </summary>
public sealed class ScriptCanExecutor : ITestExecutor
{
    public string Key => ScriptFormat.CanExecutor;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated && item.Params.GetBool("synthetic_data", false))
            throw new TestSetupException($"Not executable in hardware mode: {item.Params.GetString("synthetic_reason", "uses synthetic placeholder data")}");

        var p = item.Params;
        var channel = p.GetInt("channel", 1);
        var kindName = p.GetString("kind", "CAN").ToUpperInvariant();
        var period = p.GetInt("period_ms", 0);
        var timeout = Math.Max(1, p.GetInt("timeout_ms", 1000));
        var rxOnly = p.GetBool("rx_only", false);
        var forwardRelay = p.GetString("legacy_can_forward_relay");
        var reserveRelay = p.GetString("legacy_can_reserve_relay");
        var forwarded = forwardRelay.Length > 0;
        CanMessage message;
        CanRespond? respond;
        try
        {
            message = rxOnly ? new CanMessage(0, false, []) : CanMessage.Parse(p.GetString("message"));
            var respondText = p.GetString("respond");
            respond = forwarded ? CanRespond.ForForwardedDiagnostic(message) :
                respondText.Length > 0 ? CanRespond.Parse(respondText) : null;
        }
        catch (FormatException e)
        {
            throw new TestSetupException("Invalid script parameters: " + e.Message);
        }
        var fd = kindName != "CAN";
        if (!fd && message.Data.Length > 8) throw new TestSetupException($"Classical CAN supports up to 8 bytes. This frame has {message.Data.Length} bytes.");
        // CAN FD 的数据长度只有固定的几档，不足的部分补 0x00
        var data = fd ? message.Data.Concat(new byte[CanFd.RoundUp(message.Data.Length) - message.Data.Length]).ToArray() : message.Data;
        var frame = new CanFrame(message.Id, data, message.Extended, fd, kindName == "CANFDB");

        var txChannel = channel;
        if (forwarded)
        {
            var station = ctx.Hub.Bench?.Station(ctx.StationIndex);
            var aux = station?.LegacyDcan;
            if (rxOnly || period != 0 || respond is null || channel is not (1 or 2))
                throw new TestSetupException("CAN forwarding requires a single request and a response on CANFD1 or CANFD2.");
            if (ctx.Simulated)
            {
                txChannel = aux?.CanChannel ?? 3;
            }
            else
            {
                if (station is null || aux is not { IsUsable: true } || aux.CanChannel == channel ||
                    station.CanChannels.Count < Math.Max(channel, aux.CanChannel) ||
                    string.IsNullOrWhiteSpace(station.CanChannels[channel - 1]) ||
                    string.IsNullOrWhiteSpace(station.CanChannels[aux.CanChannel - 1]) ||
                    station.CanChannels[channel - 1].Equals(station.CanChannels[aux.CanChannel - 1], StringComparison.OrdinalIgnoreCase))
                    throw new TestSetupException($"CAN forwarding requires distinct physical auxiliary DCAN TX and CANFD{channel} RX channels.");
                txChannel = aux.CanChannel;
            }
        }

        var requiredRelay = forwarded ? forwardRelay : reserveRelay;
        if (!ctx.Simulated && requiredRelay.Length > 0)
        {
            var dmc = ctx.Hub.Bench?.Station(ctx.StationIndex)?.DmcManual;
            if (dmc is null || !dmc.CanRelays.TryGetValue(requiredRelay, out var mapping) ||
                mapping.Bus != channel || !dmc.OperateCanRelay(requiredRelay, null, ct))
                throw new TestSetupException($"{requiredRelay} relay is not selected on CANFD{channel}. Run {requiredRelay}-T before sending.");
        }

        var bus = ctx.Hub.RequireScriptCan(ctx.Profile, ctx.Project);
        var canRoute = forwarded ? $"DCAN(CAN{txChannel}) TX / CANFD{channel}(CAN{channel}) RX" : $"CAN{channel}";
        if (forwarded) _ = bus.Adapter(txChannel);
        var armed = 0;
        CanFrame? lastSameId = null;
        using var listener = respond is null ? null : bus.Listen(channel, f =>
        {
            if (forwarded && (Volatile.Read(ref armed) == 0 || f.Remote || f.Extended != message.Extended)) return false;
            if (f.Id != respond.Id) return false;
            lastSameId = f;
            return respond.Pattern.Matches(f.Data);
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        string sent;
        if (rxOnly)
        {
            sent = $"CAN{channel} Wait {respond}";
            result.Measurements.Add(Measurement.Text("Receive", sent));
        }
        else
        {
            try
            {
                Volatile.Write(ref armed, 1);
                if (period > 0) bus.StartCyclic(txChannel, frame, period);
                else bus.Send(txChannel, frame);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or DllNotFoundException or FileNotFoundException or ArgumentException)
            {
                throw new TestSetupException($"CAN{txChannel} transmission failed: {e.Message}");
            }
            sent = $"CAN{txChannel} {kindName} {new CanMessage(frame.Id, frame.Extended, frame.Data)}" + (period > 0 ? $" (cycle {period} ms)" : "");
            result.Measurements.Add(Measurement.Text(forwarded ? "Aux DCAN TX" : period > 0 ? "Cyclic Transmission" : "Send", sent));
        }

        if (respond is null)
        {
            result.Raw.Add(new RawExchange { Channel = $"CAN{channel}", Request = sent, Response = " (send only)", ElapsedMs = sw.Elapsed.TotalMilliseconds });
            result.Status = TestStatus.Pass;
            result.Message = period > 0 ? $"Started cyclic transmission at {period} ms intervals" : "Sent";
            return;
        }

        // 仿真模式下没有被测件：按期望的响应模板回一帧（通配字节填 00），用来走通流程和检查判定表的写法
        if (ctx.Simulated)
        {
            // 原有台架工作簿的步骤：仿真数据按判定表生成，隔离仿真时判定结果有意义
            var simulated = p.GetBool("sim_satisfy", false)
                ? SimulatedData.Build(respond.Pattern, p["judges"] as JsonArray, fd ? 64 : 8, ctx.Hub.SimulateFailure?.Invoke(item) == true)
                : respond.Pattern.Fill(fd ? 64 : 8);
            bus.Inject(channel, new CanFrame(respond.Id, simulated, respond.Id > 0x7FF, fd, fd));
        }

        var response = await listener!.WaitAsync(timeout, ct).ConfigureAwait(false);
        var received = response is { } r ? new CanMessage(r.Id, r.Extended, r.Data).ToString() : "";
        result.Raw.Add(new RawExchange
        {
            Channel = canRoute, Request = sent, ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Response = response is null ? " (timeout)" : received + (ctx.Simulated ? " (simulated echo)" : ""),
        });
        if (response is null)
        {
            var seen = lastSameId is { } other ? $"Received {new CanMessage(other.Id, other.Extended, other.Data)}, which did not match the expected response" : $"Timed out after {timeout} ms waiting for 0x{respond.Id:X}";
            result.Measurements.Add(Measurement.Text(forwarded ? $"Main CANFD{channel} RX" : "Response", seen, respond.ToString(), false));
        }
        else
        {
            result.Measurements.Add(Measurement.Text(forwarded ? $"Main CANFD{channel} RX" : "Response", received, respond.ToString(), true));
            if (p["judges"] is JsonArray judges)
                foreach (var node in judges)
                    if (node is JsonObject judge) result.Measurements.Add(ScriptUdsExecutor.Evaluate(judge, response.Value.Data));
        }
        result.JudgeFromMeasurements(forwarded ? $"Forwarded request verified on main CANFD{channel}" :
            result.Measurements.Count > 2 ? "Response received and all checks passed" : "Received the expected response");
    }
}

/// <summary>
/// script.candbc：原有台架工作簿的 CANDBC 步骤。等到指定 ID 的报文后按 DBC 的信号定义解析，
/// 每个信号一条测量值，上下限取步骤行上的值（留空则只记录）。信号定义在加载脚本时从 DBC 读入。
/// </summary>
public sealed class ScriptDbcExecutor : ITestExecutor
{
    public string Key => ScriptFormat.DbcExecutor;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        if (!ctx.Simulated && item.Params.GetBool("synthetic_data", false))
            throw new TestSetupException($"Not executable in hardware mode: {item.Params.GetString("synthetic_reason", "uses synthetic placeholder data")}");

        var p = item.Params;
        var channel = p.GetInt("channel", 1);
        var timeout = Math.Max(1, p.GetInt("timeout_ms", 1000));
        uint id;
        var signals = new List<DbcSignal>();
        DbcSignal? muxSignal = null;
        try
        {
            id = CanMessage.ParseId(p.GetString("id"));
            if (p["mux_signal"] is JsonObject ms)
                muxSignal = new DbcSignal(ms.GetString("name", "MUX"), ms.GetInt("start", 0), ms.GetInt("length", 1), ms.GetBool("le", true), ms.GetBool("signed", false), 1, 0, "") { IsMultiplexor = true };
            foreach (var node in p["signals"] as JsonArray ?? new JsonArray())
            {
                if (node is not JsonObject s) continue;
                long? muxVal = s["mux"] is JsonValue mv && mv.TryGetValue<long>(out var parsedMux) ? parsedMux : null;
                signals.Add(new DbcSignal(s.GetString("name"), s.GetInt("start", 0), s.GetInt("length", 1), s.GetBool("le", true), s.GetBool("signed", false),
                    s.GetDouble("factor", 1), s.GetDouble("offset", 0), s.GetString("unit")) { MultiplexValue = muxVal });
            }
        }
        catch (FormatException e) { throw new TestSetupException("Invalid script parameters: " + e.Message); }
        if (signals.Count == 0) throw new TestSetupException("The CANDBC step has no signal definitions");
        double? min = p["min"].TryGetNumber(out var lo) ? lo : null;
        double? max = p["max"].TryGetNumber(out var hi) ? hi : null;
        var expectedMuxValues = signals.Where(s => s.MultiplexValue is not null).Select(s => s.MultiplexValue!.Value).Distinct().ToList();

        bool FrameMatches(CanFrame f)
        {
            if (f.Remote || f.Id != id) return false;
            if (muxSignal is null || expectedMuxValues.Count == 0) return true;
            if (!muxSignal.TryDecodeRaw(f.Data, out var rawMux)) return false;
            var activeMux = muxSignal.Signed ? rawMux : unchecked((long)(ulong)rawMux);
            return expectedMuxValues.Contains(activeMux);
        }

        var bus = ctx.Hub.RequireScriptCan(ctx.Profile, ctx.Project);
        using var listener = bus.Listen(channel, FrameMatches);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (ctx.Simulated)
        {
            var violate = ctx.Hub.SimulateFailure?.Invoke(item) == true;
            var data = new byte[Math.Max(8, CanFd.RoundUp(Math.Max(p.GetInt("length", 8), 1)))];
            if (muxSignal is not null && expectedMuxValues.Count > 0)
                muxSignal.Encode(data, expectedMuxValues[0]);
            foreach (var s in signals)
            {
                if (s.MultiplexValue is { } mv && expectedMuxValues.Count > 0 && mv != expectedMuxValues[0]) continue;
                var target = min is not null && max is not null ? (min.Value + max.Value) / 2 : min ?? max ?? 0;
                if (violate && (min is not null || max is not null)) target = max is not null ? max.Value + Math.Max(1, Math.Abs(max.Value)) : min!.Value - Math.Max(1, Math.Abs(min.Value));
                s.Encode(data, target);
            }
            bus.Inject(channel, new CanFrame(id, data, p.GetBool("extended", false), data.Length > 8, data.Length > 8));
        }

        var frame = await listener.WaitAsync(timeout, ct).ConfigureAwait(false);
        var received = frame is { } r ? new CanMessage(r.Id, r.Extended, r.Data).ToString() : "";
        result.Raw.Add(new RawExchange
        {
            Channel = $"CAN{channel}", Request = $"Wait for 0x{id:X}", ElapsedMs = sw.Elapsed.TotalMilliseconds,
            Response = frame is null ? " (timeout)" : received + (ctx.Simulated ? " (simulated)" : ""),
        });
        if (frame is null)
        {
            result.Measurements.Add(Measurement.Text("Frame", $"Timed out after {timeout} ms waiting for 0x{id:X} on CAN{channel}", $"0x{id:X}", false));
            result.JudgeFromMeasurements();
            return;
        }
        foreach (var s in signals)
        {
            if (muxSignal is not null && s.MultiplexValue is { } reqMux)
            {
                if (!muxSignal.TryDecodeRaw(frame.Value.Data, out var rawMux) ||
                    (muxSignal.Signed ? rawMux : unchecked((long)(ulong)rawMux)) != reqMux)
                {
                    result.Measurements.Add(Measurement.Text(s.Name, $"Skipped: multiplexor mismatch (requires m{reqMux})", null, null));
                    continue;
                }
            }
            if (!s.TryDecode(frame.Value.Data, out var value))
            {
                result.Measurements.Add(Measurement.Text(s.Name, $"The frame has only {frame.Value.Data.Length} bytes; the signal does not fit", null, false));
                continue;
            }
            result.Measurements.Add(Measurement.Number(s.Name, value, s.Unit.Length > 0 ? s.Unit : null, min, max, format: "0.######"));
        }
        result.JudgeFromMeasurements(min is null && max is null ? "Signals recorded" : "All signals within limits");
    }
}

/// <summary>script.canoff：停止周期发送的 CAN 报文；无后缀 CAN_CycOff（channel==0）同步释放 UDS/DoIP/FKVCI 设备以允许 ECU 休眠。</summary>
public sealed class ScriptCanOffExecutor : ITestExecutor
{
    public string Key => ScriptFormat.CanOffExecutor;

    public async Task ExecuteAsync(TestItemDefinition item, TestResult result, TestContext ctx, CancellationToken ct)
    {
        var channel = item.Params.GetInt("channel", 0);
        int count;
        if (channel == 0)
        {
            // Match LabVIEW 测试项.vi / Wait Sleep.vi: CAN_CycOff closes UDS services, DoIP, and FKVCI hardware
            // so TesterPresent keepalives and CAN transceiver ACKs stop before entering Bus-Sleep.
            count = await ctx.Hub.CloseScriptCanAsync().ConfigureAwait(false);
            await ctx.Hub.DisconnectEcuAsync().ConfigureAwait(false);
        }
        else
        {
            count = ctx.Hub.ScriptCan?.StopCyclic(channel) ?? 0;
        }
        result.Measurements.Add(Measurement.Number("Stopped Cyclic Messages", count, "messages", null, null, judge: false, "0"));
        result.Status = TestStatus.Pass;
        result.Message = channel == 0
            ? $"Stopped {count} cyclic messages and released CAN/UDS bus"
            : (count > 0 ? $"Stopped {count} cyclic messages" : "No cyclic messages are active");
    }
}
