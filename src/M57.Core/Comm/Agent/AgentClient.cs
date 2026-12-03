using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M57.Core.Comm.Agent;

/// <summary>Agent 响应帧（附录 A）。</summary>
public sealed class AgentResponse
{
    public long Id { get; set; }
    /// <summary>ok / error / running。</summary>
    public string Status { get; set; } = "";
    public JsonObject? Result { get; set; }
    public string? ErrorMsg { get; set; }
    public string? Timestamp { get; set; }
    public bool IsOk => string.Equals(Status, "ok", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Agent 主动推送的事件（日志 / 遥测）。</summary>
public sealed record AgentEvent(string Name, JsonObject? Data);

/// <summary>
/// 下位机 Agent 客户端。链路：TCP；帧格式：一行一个 UTF-8 JSON（以 '\n' 结尾）。
/// 请求 {id, cmd, params, timeout_ms}，响应 {id, status, result, error_msg, timestamp}；
/// status=running 为中间进度帧；带 event 字段且无对应请求的帧为主动推送。
/// </summary>
public sealed class AgentClient : IAsyncDisposable
{
    private sealed record Pending(TaskCompletionSource<AgentResponse> Tcs, Action<AgentResponse>? Progress);

    private TcpClient? _tcp;
    private Stream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private long _nextId;
    private volatile bool _connected;
    private volatile bool _authenticating;
    private bool _disposed;

    public bool IsConnected => _connected && !_authenticating;
    public bool IsAuthenticated { get; private set; }
    /// <summary>保留对未实现共享密钥认证的旧版实机 Agent 的显式兼容开关。</summary>
    public bool AllowLegacyUnauthenticated { get; set; }
    public int MaxLineBytes { get; set; } = AgentProtocol.DefaultMaxLineBytes;
    public string Host { get; private set; } = "";
    public int Port { get; private set; }
    public string Version { get; private set; } = "";
    public event Action<bool>? ConnectionChanged;
    public event Action<AgentEvent>? EventReceived;

    public async Task ConnectAsync(string host, int port, int timeoutMs = 3000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await CloseAsync().ConfigureAwait(false);
        var tcp = new TcpClient { NoDelay = true };
        tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try { await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new TimeoutException($"Timed out connecting to Agent {host}:{port}");
        }
        catch { tcp.Dispose(); throw; }

        _tcp = tcp;
        _stream = tcp.GetStream();
        var reader = new BoundedLineReader(_stream, MaxLineBytes);
        _cts = new CancellationTokenSource();
        var readToken = _cts.Token;
        Host = host;
        Port = port;
        IsAuthenticated = false;
        var secret = AgentProtocol.ResolveSharedSecret();
        _authenticating = secret is not null;
        _connected = true;
        _readTask = Task.Run(() => ReadLoopAsync(reader, readToken));
        try
        {
            if (secret is not null)
                await AuthenticateAsync(secret, AllowLegacyUnauthenticated, timeout.Token).ConfigureAwait(false);
            if (!_connected) throw new IOException("Agent disconnected before the connection was ready");
        }
        catch
        {
            await CloseAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _authenticating = false;
        }
        InvokeConnectionChanged(true);
    }

    /// <summary>使用本地共享密钥执行挑战-响应认证（不发送明文密钥）。</summary>
    public async Task AuthenticateAsync(string sharedSecret, bool allowLegacyUnauthenticated = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sharedSecret))
            throw new ArgumentException("Shared secret cannot be empty.", nameof(sharedSecret));

        var clientNonce = AgentProtocol.GenerateNonce();
        var challengeResp = await SendCoreAsync(
            AgentProtocol.AuthChallengeCommand,
            new JsonObject { ["client_nonce"] = clientNonce },
            3000,
            null,
            ct).ConfigureAwait(false);

        if (!challengeResp.IsOk)
        {
            if (allowLegacyUnauthenticated &&
                challengeResp.ErrorMsg?.Contains("Unknown command", StringComparison.OrdinalIgnoreCase) == true)
            {
                IsAuthenticated = false;
                return;
            }
            throw new UnauthorizedAccessException(challengeResp.ErrorMsg ?? "Agent rejected authentication challenge.");
        }

        var serverNonce = challengeResp.Result?["server_nonce"]?.ToString();
        if (string.IsNullOrWhiteSpace(serverNonce))
            throw new UnauthorizedAccessException("Agent challenge response missing server_nonce.");

        var serverProof = challengeResp.Result?["server_proof"]?.ToString();
        if (!AgentProtocol.VerifyProof(sharedSecret, clientNonce, serverNonce, serverProof, fromServer: true))
            throw new UnauthorizedAccessException("Agent could not prove possession of the shared secret");
        var proof = AgentProtocol.ComputeProof(sharedSecret, clientNonce, serverNonce);
        var verifyResp = await SendCoreAsync(
            AgentProtocol.AuthVerifyCommand,
            new JsonObject { ["proof"] = proof },
            3000,
            null,
            ct).ConfigureAwait(false);

        if (!verifyResp.IsOk)
            throw new UnauthorizedAccessException(verifyResp.ErrorMsg ?? "Agent authentication failed.");

        IsAuthenticated = true;
    }

    private static bool TryParseId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is not JsonValue val) return false;
        if (val.TryGetValue(out long l)) { id = l; return true; }
        if (val.TryGetValue(out string? s) && long.TryParse(s, out l)) { id = l; return true; }
        return false;
    }

    private async Task ReadLoopAsync(BoundedLineReader reader, CancellationToken ct)
    {
        Exception? disconnectError = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0) continue;
                JsonObject? obj;
                try { obj = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (obj is null) continue;

                try
                {
                    TryParseId(obj["id"], out var id);
                    if (obj["event"] is JsonNode ev && (id == 0 || !_pending.ContainsKey(id)))
                    {
                        InvokeEventIsolated(new AgentEvent(ev.ToString(), obj["data"] as JsonObject ?? obj["result"] as JsonObject));
                        continue;
                    }
                    if (id == 0 || !_pending.TryGetValue(id, out var pending)) continue;
                    var resp = new AgentResponse
                    {
                        Id = id,
                        Status = obj["status"]?.ToString() ?? "",
                        Result = obj["result"] as JsonObject,
                        ErrorMsg = obj["error_msg"]?.ToString(),
                        Timestamp = obj["timestamp"]?.ToString(),
                    };
                    if (string.Equals(resp.Status, "running", StringComparison.OrdinalIgnoreCase))
                    {
                        InvokeProgressIsolated(pending.Progress, resp);
                        continue;
                    }
                    if (_pending.TryRemove(id, out _)) pending.Tcs.TrySetResult(resp);
                }
                catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException)
                {
                    // 单帧字段格式异常不应拖垮整条长连接
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            disconnectError = e;
        }
        finally
        {
            if (_connected)
            {
                Version = "";
                _connected = false;
                IsAuthenticated = false;
                try { _tcp?.Dispose(); } catch { /* ignore */ }
                FailAllPending(disconnectError ?? new IOException("Agent connection lost"));
                InvokeConnectionChanged(false);
            }
        }
    }

    private void InvokeEventIsolated(AgentEvent agentEvent)
    {
        var handlers = EventReceived;
        if (handlers is null) return;
        foreach (Action<AgentEvent> handler in handlers.GetInvocationList())
        {
            try { handler(agentEvent); }
            catch { /* 隔离业务事件订阅异常，避免拖垮接收循环 */ }
        }
    }

    private static void InvokeProgressIsolated(Action<AgentResponse>? progress, AgentResponse resp)
    {
        if (progress is null) return;
        foreach (Action<AgentResponse> handler in progress.GetInvocationList())
        {
            try { handler(resp); }
            catch { /* 隔离进度回调异常 */ }
        }
    }

    private void InvokeConnectionChanged(bool connected)
    {
        var handlers = ConnectionChanged;
        if (handlers is null) return;
        foreach (Action<bool> handler in handlers.GetInvocationList())
        {
            try { handler(connected); }
            catch { /* 隔离连接状态订阅异常 */ }
        }
    }

    private void FailAllPending(Exception e)
    {
        foreach (var key in _pending.Keys)
            if (_pending.TryRemove(key, out var p)) p.Tcs.TrySetException(e);
    }

    /// <summary>发送命令并等待最终响应（ok / error）。超时抛出 <see cref="TimeoutException"/>。</summary>
    public Task<AgentResponse> SendAsync(string cmd, JsonObject? parameters = null, int timeoutMs = 5000,
        Action<AgentResponse>? progress = null, CancellationToken ct = default)
    {
        if (_authenticating) throw new InvalidOperationException("Agent authentication is in progress");
        return SendCoreAsync(cmd, parameters, timeoutMs, progress, ct);
    }

    private async Task<AgentResponse> SendCoreAsync(string cmd, JsonObject? parameters, int timeoutMs,
        Action<AgentResponse>? progress, CancellationToken ct)
    {
        var stream = _stream;
        if (!_connected || stream is null) throw new InvalidOperationException("Agent is disconnected");
        var id = Interlocked.Increment(ref _nextId);
        var request = new JsonObject
        {
            ["id"] = id,
            ["cmd"] = cmd,
            ["params"] = parameters?.DeepClone() ?? new JsonObject(),
            ["timeout_ms"] = timeoutMs,
            ["timestamp"] = DateTimeOffset.Now.ToString("o"),
        };
        var pending = new Pending(new TaskCompletionSource<AgentResponse>(TaskCreationOptions.RunContinuationsAsynchronously), progress);
        _pending[id] = pending;
        try
        {
            // 断开可能刚好发生在连接检查与登记请求之间。
            if (!_connected || !ReferenceEquals(stream, _stream)) throw new IOException("Agent connection lost");
            var bytes = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs + 1000);   // 给 Agent 留 1 s 上报超时结果的余量
            try
            {
                await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
                try { await stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false); }
                finally { _writeLock.Release(); }

                return await pending.Tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException($"Agent command {cmd} timed out ({timeoutMs} ms)"); }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>查询 Agent 版本（agent_version）。</summary>
    public async Task<string> QueryVersionAsync(CancellationToken ct = default)
    {
        var resp = await SendAsync("agent_version", null, 3000, null, ct).ConfigureAwait(false);
        Version = resp.Result?["version"]?.ToString() ?? "";
        return Version;
    }

    public async Task CloseAsync()
    {
        var was = _connected;
        _connected = false;
        IsAuthenticated = false;
        Version = "";
        var cancellation = _cts;
        var readTask = _readTask;
        _cts = null;
        _readTask = null;
        cancellation?.Cancel();
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _tcp?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        _tcp = null;
        FailAllPending(new IOException("Agent connection closed"));
        if (was) InvokeConnectionChanged(false);
        // 重连前等旧接收任务退出，避免旧任务的 finally 将新连接标为断开。
        try
        {
            if (readTask is not null) await readTask.ConfigureAwait(false);
        }
        finally
        {
            cancellation?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
