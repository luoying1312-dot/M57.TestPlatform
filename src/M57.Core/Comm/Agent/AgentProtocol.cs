using System.Security.Cryptography;
using System.Text;

namespace M57.Core.Comm.Agent;

/// <summary>
/// 下位机 Agent JSON-lines 协议常量、有界行读取器与可选共享密钥挑战-响应辅助。
/// 说明：实际 DUT Agent 源码不在本仓库，未配置共享密钥时默认保留对旧部署的无鉴权兼容路径；
/// DV/PV 流程不使用 Agent，仅 EE/EMC 测试使用。
/// </summary>
public static class AgentProtocol
{
    public const int DefaultMaxLineBytes = 1024 * 1024;
    public const string SharedSecretEnvVar = "M57_AGENT_SHARED_SECRET";
    public const string AuthChallengeCommand = "agent_auth_challenge";
    public const string AuthVerifyCommand = "agent_auth_verify";

    public static string? ResolveSharedSecret(Func<string, string?>? getSetting = null)
    {
        var raw = (getSetting ?? Environment.GetEnvironmentVariable)(SharedSecretEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    public static string GenerateNonce() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string ComputeProof(string secret, string clientNonce, string serverNonce, bool fromServer = false)
    {
        if (string.IsNullOrEmpty(secret))
            throw new ArgumentException("Shared secret cannot be empty.", nameof(secret));
        if (string.IsNullOrEmpty(clientNonce))
            throw new ArgumentException("Client nonce cannot be empty.", nameof(clientNonce));
        if (string.IsNullOrEmpty(serverNonce))
            throw new ArgumentException("Server nonce cannot be empty.", nameof(serverNonce));

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes($"m57-agent-v1:{(fromServer ? "server" : "client")}:{clientNonce}:{serverNonce}");
        var mac = HMACSHA256.HashData(keyBytes, payloadBytes);
        return Convert.ToHexString(mac).ToLowerInvariant();
    }

    public static bool VerifyProof(string secret, string clientNonce, string serverNonce, string? proofHex, bool fromServer = false)
    {
        if (string.IsNullOrEmpty(secret) ||
            string.IsNullOrEmpty(clientNonce) ||
            string.IsNullOrEmpty(serverNonce) ||
            string.IsNullOrWhiteSpace(proofHex))
        {
            return false;
        }

        byte[] actual;
        try
        {
            actual = Convert.FromHexString(proofHex.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes($"m57-agent-v1:{(fromServer ? "server" : "client")}:{clientNonce}:{serverNonce}");
        var expected = HMACSHA256.HashData(keyBytes, payloadBytes);
        return actual.Length == expected.Length && CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>有界 UTF-8 行读取器：限制单行最大字节数，并在大行、截断或取消时明确拒绝。</summary>
public sealed class BoundedLineReader
{
    private static readonly UTF8Encoding Utf8Strict = new(false, throwOnInvalidBytes: true);
    private readonly Stream _stream;
    private readonly int _maxLineBytes;
    private readonly byte[] _buffer = new byte[8192];
    private int _pos;
    private int _len;

    public BoundedLineReader(Stream stream, int maxLineBytes = AgentProtocol.DefaultMaxLineBytes)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        if (maxLineBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxLineBytes), "Max line bytes must be positive.");
        _maxLineBytes = maxLineBytes;
    }

    public async ValueTask<string?> ReadLineAsync(CancellationToken ct = default)
    {
        MemoryStream? ms = null;
        var totalBytes = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (_pos < _len)
            {
                var span = _buffer.AsSpan(_pos, _len - _pos);
                var nl = span.IndexOf((byte)'\n');
                if (nl >= 0)
                {
                    if (totalBytes + nl > _maxLineBytes)
                        throw new InvalidDataException($"Agent frame exceeded maximum line length of {_maxLineBytes} bytes.");

                    var lineSpan = span[..nl];
                    if (ms is null)
                    {
                        if (lineSpan.Length > 0 && lineSpan[^1] == (byte)'\r')
                            lineSpan = lineSpan[..^1];
                        _pos += nl + 1;
                        return Utf8Strict.GetString(lineSpan);
                    }

                    if (nl > 0)
                        ms.Write(lineSpan);
                    _pos += nl + 1;
                    var combined = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                    if (combined.Length > 0 && combined[^1] == (byte)'\r')
                        combined = combined[..^1];
                    return Utf8Strict.GetString(combined);
                }

                if (totalBytes + span.Length > _maxLineBytes)
                    throw new InvalidDataException($"Agent frame exceeded maximum line length of {_maxLineBytes} bytes.");

                ms ??= new MemoryStream();
                ms.Write(span);
                totalBytes += span.Length;
                _pos = _len = 0;
            }

            var read = await _stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (ms is null || ms.Length == 0)
                    return null;
                throw new EndOfStreamException("Agent stream closed before completing line.");
            }
            _pos = 0;
            _len = read;
        }
    }
}
