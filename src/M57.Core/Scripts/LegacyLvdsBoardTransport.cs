using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using M57.Core.Bench;
using M57.Core.Engine;
using M57.Core.Models;

namespace M57.Core.Scripts;

internal static class LegacyLvdsBoardTransport
{
    internal static UdpClient Open(LegacyLvdsCardConfig route, string target)
    {
        if (!IPAddress.TryParse(route.LocalIp, out var local) || local.AddressFamily != AddressFamily.InterNetwork ||
            !IPAddress.TryParse(route.ServerIp, out var server) || server.AddressFamily != AddressFamily.InterNetwork ||
            local.Equals(server))
            throw new TestSetupException($"Invalid LVDS endpoint for {target}.");

        var client = new UdpClient(new IPEndPoint(local, 0));
        try
        {
            client.Connect(server, 5555);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal static async Task<byte[]> ExchangeAsync(UdpClient client, string target, byte[] request, TestResult result,
        CancellationToken ct, int timeoutMs = 2000)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        var watch = Stopwatch.StartNew();
        try
        {
            await client.SendAsync(request, deadline.Token).ConfigureAwait(false);
            var reply = (await client.ReceiveAsync(deadline.Token).ConfigureAwait(false)).Buffer;
            result.Raw.Add(new RawExchange
            {
                Time = DateTime.Now, Channel = target, Request = ScriptFormat.Hex(request),
                Response = ScriptFormat.Hex(reply), ElapsedMs = watch.Elapsed.TotalMilliseconds,
            });
            return reply;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"No response from {target} within {timeoutMs} ms.");
        }
    }
}
