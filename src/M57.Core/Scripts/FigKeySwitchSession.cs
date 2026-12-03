using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M57.Core.Comm.Fengke;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal sealed class FigKeySwitchSession(FigKeyResource resource, string scriptDirectory) : IDisposable
{
    private readonly FkSwitchClient _client = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private bool _pending;
    private bool _exitSeen;
    private string _markerTail = "";

    public Task<JsonObject> RunAsync(string type, JsonObject p, TestResult result, CancellationToken ct) =>
        Task.Run(() => Execute(type, p, result, ct), ct);

    private JsonObject Execute(string type, JsonObject p, TestResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var output = new JsonObject
        {
            ["resourceId"] = resource.Id, ["simulated"] = resource.Simulated, ["statusCode"] = 0
        };
        if (p.GetString("ethernet") is { Length: > 0 } ethernet)
        {
            output["ethernet"] = ethernet;
            output["switchName"] = resource.Connection.GetString("switchName");
            output["switchAddress"] = resource.Connection.GetString("address");
        }
        if (type == "NetworkSwitch.Disconnect") { Dispose(); return output; }
        if (!resource.Simulated && !_client.IsConnected) _client.Connect(resource.SwitchAddress());
        ct.ThrowIfCancellationRequested();
        var timeout = FigKeyValues.Integer(p, "timeoutMs", type == "NetworkSwitch.Iperf" ? 30000 : 10000, 1, 3_600_000);
        switch (type)
        {
            case "NetworkSwitch.Connect":
                break;
            case "NetworkSwitch.Send":
                Send(FigKeyValues.Required(p, "command"));
                break;
            case "NetworkSwitch.Receive":
                ReadInto(output, timeout, p.GetBool("untilExit", true), ct);
                break;
            case "NetworkSwitch.Execute":
                RunCommand(FigKeyValues.Required(p, "command"), output, result, timeout, ct);
                break;
            case "NetworkSwitch.Stop":
            case "NetworkSwitch.StopAndClear":
                Stop(type.EndsWith("AndClear", StringComparison.Ordinal));
                break;
            case "NetworkSwitch.Ping":
                var target = FigKeyResource.Ipv4(FigKeyValues.Required(p, "targetIp"), "Ping target");
                var count = FigKeyValues.Integer(p, "count", 4, 1, 1000);
                var lossLimit = FigKeyValues.Number(p, "maxLossPercent", 0);
                if (lossLimit is < 0 or > 100) throw new TestSetupException("Ping max loss rate must be between 0 and 100.");
                RunCommand($"ping {target} -c {count} -W 2", output, result, timeout, ct);
                output["targetIp"] = target.ToString();
                if (!resource.Simulated)
                {
                    var response = output.GetString("output");
                    var match = Regex.Match(response, @"(\d+(?:\.\d+)?)%\s+packet loss", RegexOptions.CultureInvariant);
                    if (!match.Success) throw new InvalidDataException("Switch did not return Ping packet loss statistics.");
                    var loss = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (loss > 100) throw new InvalidDataException("Ping packet loss rate exceeds 100%.");
                    output["lossPercent"] = loss;
                    output["value"] = loss;
                    var rtt = Regex.Match(response, @"=\s*[\d.]+/([\d.]+)/[\d.]+", RegexOptions.CultureInvariant);
                    if (rtt.Success) output["avgMs"] = double.Parse(rtt.Groups[1].Value, CultureInfo.InvariantCulture);
                    result.Measurements.Add(Measurement.Number("Ping Packet Loss", loss, "%", 0, lossLimit));
                }
                break;
            case "NetworkSwitch.Iperf":
                Iperf(p, output, result, timeout, ct);
                break;
            case "NetworkSwitch.DownloadFile":
                var destination = LocalPath(p, "localPath");
                var source = FigKeyValues.Required(p, "remotePath");
                if (!resource.Simulated && !_client.DownloadFile(source, destination, p.GetBool("deleteRemote", false)))
                    throw new IOException("Switch failed to download file.");
                output["localPath"] = destination;
                break;
            case "NetworkSwitch.ConfigureNetwork":
            case "NetworkSwitch.SyncNetwork":
            case "NetworkSwitch.SetupAutostart":
            case "NetworkSwitch.ConfigureSystem":
                Configure(type, p, output);
                break;
            default:
                throw new TestSetupException($"Unknown switch step {type}.");
        }
        return output;
    }

    private void Iperf(JsonObject p, JsonObject output, TestResult result, int timeout, CancellationToken ct)
    {
        var target = FigKeyResource.Ipv4(FigKeyValues.Required(p, "targetIp"), "iperf3 target");
        var protocol = p.GetString("protocol", "TCP").Trim().ToUpperInvariant();
        if (protocol is not ("TCP" or "UDP")) throw new TestSetupException("iperf3 protocol must be TCP or UDP.");
        var port = FigKeyValues.Integer(p, "serverPort", 5201, 1, 65535);
        var seconds = FigKeyValues.Integer(p, "durationSeconds", 10, 1, 3600);
        var streams = FigKeyValues.Integer(p, "parallelStreams", 1, 1, 128);
        var reverse = p.GetBool("reverse", false);
        var bandwidth = FigKeyValues.Number(p, "bandwidthMbps", 100);
        var min = FigKeyValues.Number(p, "minMbps", 0);
        if (min < 0 || bandwidth <= 0) throw new TestSetupException("Invalid iperf3 rate parameters.");
        var command = $"iperf3 -c {target} -p {port} -t {seconds} -P {streams} -J";
        if (protocol == "UDP") command += " -u -b " + bandwidth.ToString("G", CultureInfo.InvariantCulture) + "M";
        if (reverse) command += " -R";
        RunCommand(command, output, result, timeout, ct);
        output["targetIp"] = target.ToString();
        output["command"] = command;
        output["protocol"] = protocol;
        output["serverPort"] = port;
        output["reverse"] = reverse;
        output["metricsAvailable"] = !resource.Simulated;
        if (resource.Simulated) return;
        var rate = Throughput(output.GetString("output"));
        output["throughputMbps"] = rate;
        output["value"] = rate;
        result.Measurements.Add(Measurement.Number("RX Throughput", rate, "Mbps", min, null));
    }

    private void Configure(string type, JsonObject p, JsonObject output)
    {
        if (resource.Simulated) return;
        var success = type switch
        {
            "NetworkSwitch.ConfigureNetwork" => _client.ConfigureNetwork(LocalPath(p, "configPath")),
            "NetworkSwitch.SyncNetwork" => _client.SyncNetwork(LocalPath(p, "localPath")),
            "NetworkSwitch.SetupAutostart" => _client.SetupAutostart(),
            "NetworkSwitch.ConfigureSystem" => _client.ConfigureSystem(FigKeyValues.Required(p, "command")),
            _ => false
        };
        if (!success) throw new IOException($"Switch operation {type} failed.");
        if (type == "NetworkSwitch.SyncNetwork") output["localPath"] = LocalPath(p, "localPath");
    }

    private string LocalPath(JsonObject p, string key) => Path.GetFullPath(FigKeyValues.Required(p, key), scriptDirectory);

    private void Send(string command)
    {
        if (_pending) throw new InvalidOperationException("Previous switch command output has not been read yet; receive or stop and flush buffer first.");
        _pending = true;
        _decoder.Reset();
        _markerTail = "";
        _exitSeen = false;
        if (!resource.Simulated) _client.Send(command);
    }

    private void RunCommand(string command, JsonObject output, TestResult result, int timeout, CancellationToken ct)
    {
        Send(command);
        try
        {
            ReadInto(output, timeout, true, ct);
            result.Raw.Add(new RawExchange { Channel = "NWSwitch", Request = command, Response = output.GetString("output") });
        }
        catch (Exception error)
        {
            try { Stop(true); }
            catch (Exception cleanup) { throw new AggregateException("Switch command failed and cleanup did not complete.", error, cleanup); }
            throw;
        }
    }

    private void ReadInto(JsonObject output, int timeout, bool untilExit, CancellationToken ct)
    {
        if (!_pending) throw new TestSetupException("A command must be sent before receiving from switch.");
        var read = resource.Simulated ? (Text: "[SIM] Command completed [exit]", Status: 0, Done: untilExit) : Read(timeout, untilExit, ct);
        if (read.Done) _pending = false;
        output["output"] = read.Text;
        output["value"] = read.Text;
        output["statusCode"] = read.Status;
        output["completed"] = read.Done;
        output["hasData"] = read.Text.Length > 0;
    }

    private (string Text, int Status, bool Done) Read(int timeout, bool untilExit, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var bytes = new byte[65536];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var output = new StringBuilder();
        var idle = 0;
        var status = FkNative.SwitchReadEmpty;
        while (timer.ElapsedMilliseconds < timeout)
        {
            ct.ThrowIfCancellationRequested();
            int count;
            (status, count) = _client.ReceiveChunk(bytes, bytes.Length, (int)Math.Clamp(timeout - timer.ElapsedMilliseconds, 1, 100));
            if (count > 0)
            {
                var text = new string(chars, 0, _decoder.GetChars(bytes, 0, count, chars, 0, false));
                output.Append(text);
                if (output.Length > 1_048_576) throw new IOException("Switch command output exceeded 1 MiB.");
                var match = _markerTail + text;
                _exitSeen |= match.Contains("[exit]", StringComparison.Ordinal);
                _markerTail = match.Length > 5 ? match[^5..] : match;
                idle = 0;
                if (!untilExit) return (output.ToString(), status, false);
            }
            else
            {
                if (_exitSeen && ++idle >= 2) return (output.ToString(), 0, true);
                if (status == 0) Thread.Sleep(1);
            }
        }
        if (untilExit) throw new TimeoutException($"Switch command did not receive complete end marker within {timeout} ms.");
        return (output.ToString(), status, false);
    }

    private void Stop(bool clear)
    {
        if (!resource.Simulated) _client.StopChecked(clear);
        if (clear) _pending = false;
    }

    public void Dispose()
    {
        try { if (_pending) Stop(true); }
        finally { _client.Dispose(); _pending = false; }
    }

    internal static double Throughput(string response)
    {
        var start = response.IndexOf('{');
        if (start < 0) throw new InvalidDataException("iperf3 did not return JSON statistics.");
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(response[start..]));
            using var parsed = JsonDocument.ParseValue(ref reader);
            var root = parsed.RootElement;
            if (root.TryGetProperty("error", out var error)) throw new InvalidDataException($"iperf3 failed: {error}.");
            if (root.TryGetProperty("end", out var end))
            {
                if (end.TryGetProperty("sum_received", out var received)) return Bits(received) / 1e6;
                if (end.TryGetProperty("sum", out var sum))
                {
                    if (sum.TryGetProperty("lost_packets", out var lost))
                    {
                        var lostCount = Nonnegative(lost);
                        var loss = sum.TryGetProperty("lost_percent", out var percent) ? Nonnegative(percent) / 100
                            : sum.TryGetProperty("packets", out var total) ? lostCount / Nonnegative(total)
                            : lostCount == 0 ? 0 : double.NaN;
                        if (double.IsFinite(loss) && loss is >= 0 and <= 1) return Bits(sum) * (1 - loss) / 1e6;
                    }
                    else if (sum.TryGetProperty("sender", out var sender) && sender.ValueKind == JsonValueKind.False)
                        return Bits(sum) / 1e6;
                }
            }
            throw new InvalidDataException("iperf3 did not return usable receiver throughput.");
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid iperf3 statistics JSON format.", error); }
    }

    private static double Bits(JsonElement sum) => sum.TryGetProperty("bits_per_second", out var value) ? Nonnegative(value)
        : throw new InvalidDataException("iperf3 statistics missing bits_per_second.");
    private static double Nonnegative(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number
        : throw new InvalidDataException("iperf3 statistics must be a finite non-negative number.");
}
