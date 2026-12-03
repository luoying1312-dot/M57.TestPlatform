using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using M57.Core.Comm.Agent;
using M57.Core.Models;
using M57.Core.Simulation;

namespace M57.Core.Tests;

public sealed class AgentProtocolTests
{
    [Fact]
    public async Task BoundedLineReader_rejects_oversized_line()
    {
        var payload = Encoding.UTF8.GetBytes(new string('a', 128) + "\n");
        using var ms = new MemoryStream(payload);
        var reader = new BoundedLineReader(ms, maxLineBytes: 64);

        await Assert.ThrowsAsync<InvalidDataException>(async () => await reader.ReadLineAsync());
    }

    [Fact]
    public async Task BoundedLineReader_rejects_truncated_line_on_eof()
    {
        var payload = Encoding.UTF8.GetBytes("{\"id\":1,\"status\":\"ok\"");
        using var ms = new MemoryStream(payload);
        var reader = new BoundedLineReader(ms, maxLineBytes: 1024);

        await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadLineAsync());
    }

    [Fact]
    public async Task BoundedLineReader_honors_cancellation()
    {
        using var blocker = new BlockingReadStream();
        var reader = new BoundedLineReader(blocker, maxLineBytes: 1024);
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.ReadLineAsync(cts.Token));
    }

    [Fact]
    public async Task AgentClient_rejects_oversized_response_and_cleans_up()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var serverClient = await listener.AcceptTcpClientAsync();
            var stream = serverClient.GetStream();
            var reader = new BoundedLineReader(stream, 4096);
            _ = await reader.ReadLineAsync();
            var huge = "{\"id\":1,\"status\":\"ok\",\"result\":{\"data\":\"" + new string('x', 512) + "\"}}\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(huge));
        });

        await using var client = new AgentClient { MaxLineBytes = 128 };
        await client.ConnectAsync("127.0.0.1", port);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.SendAsync("agent_version", timeoutMs: 2000));
        Assert.False(client.IsConnected);
        await serverTask;
    }

    [Fact]
    public async Task AgentClient_isolates_throwing_event_subscriber()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var serverClient = await listener.AcceptTcpClientAsync();
            var stream = serverClient.GetStream();
            var reader = new BoundedLineReader(stream, 4096);
            var reqLine = await reader.ReadLineAsync();
            var req = JsonNode.Parse(reqLine!)!.AsObject();
            var id = req["id"]!.GetValue<long>();

            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"event\":\"telemetry\",\"data\":{\"temp\":42}}\n"));
            await stream.WriteAsync(Encoding.UTF8.GetBytes($"{{\"id\":{id},\"status\":\"ok\",\"result\":{{\"version\":\"1.0\"}}}}\n"));
        });

        await using var client = new AgentClient();
        var secondCalled = false;
        client.EventReceived += _ => throw new InvalidOperationException("subscriber failure");
        client.EventReceived += ev => { if (ev.Name == "telemetry") secondCalled = true; };

        await client.ConnectAsync("127.0.0.1", port);
        var version = await client.QueryVersionAsync();

        Assert.Equal("1.0", version);
        Assert.True(secondCalled);
        await serverTask;
    }

    [Fact]
    public async Task SimulatedAgentServer_and_AgentClient_shared_secret_auth_accepts_valid_and_rejects_invalid()
    {
        const string testSecret = "sim-test-vector-secret";
        var ecu = new SimulatedEcu(ProfileFactory.Create(ProfileFactory.Core8M));
        await using var server = new SimulatedAgentServer(ecu) { SharedSecret = testSecret };

        await using var client = new AgentClient();
        await client.ConnectAsync("127.0.0.1", server.Port);

        var unauthResp = await client.SendAsync("agent_version");
        Assert.False(unauthResp.IsOk);
        Assert.Contains("Authentication required", unauthResp.ErrorMsg);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            client.AuthenticateAsync("wrong-secret", allowLegacyUnauthenticated: false));
        Assert.False(client.IsAuthenticated);

        await client.AuthenticateAsync(testSecret, allowLegacyUnauthenticated: false);
        Assert.True(client.IsAuthenticated);
        Assert.Equal(server.Version, await client.QueryVersionAsync());
    }

    [Fact]
    public async Task AgentClient_handles_legacy_unauthenticated_agent_boundary()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var serverClient = await listener.AcceptTcpClientAsync();
            var stream = serverClient.GetStream();
            var reader = new BoundedLineReader(stream, 4096);
            while (await reader.ReadLineAsync() is { } line)
            {
                var req = JsonNode.Parse(line)!.AsObject();
                var id = req["id"]!.GetValue<long>();
                var cmd = req["cmd"]!.ToString();
                var resp = cmd == AgentProtocol.AuthChallengeCommand
                    ? $"{{\"id\":{id},\"status\":\"error\",\"error_msg\":\"Unknown command: {cmd}\"}}\n"
                    : $"{{\"id\":{id},\"status\":\"ok\",\"result\":{{\"version\":\"legacy-0.9\"}}}}\n";
                await stream.WriteAsync(Encoding.UTF8.GetBytes(resp));
            }
        });

        await using var strictClient = new AgentClient();
        await strictClient.ConnectAsync("127.0.0.1", port);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            strictClient.AuthenticateAsync("sim-test-vector-secret", allowLegacyUnauthenticated: false));

        await strictClient.AuthenticateAsync("sim-test-vector-secret", allowLegacyUnauthenticated: true);
        Assert.False(strictClient.IsAuthenticated);
        Assert.Equal("legacy-0.9", await strictClient.QueryVersionAsync());
        await strictClient.CloseAsync();
        await serverTask;
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
    }
}
