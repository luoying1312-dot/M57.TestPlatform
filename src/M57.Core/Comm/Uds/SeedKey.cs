using System.Globalization;

namespace M57.Core.Comm.Uds;

/// <summary>
/// 8MP 平台 0x27 安全访问种子-密钥算法（来源：《8MP 平台 27服务种子及算法》，
/// SYSL20_RS-41069310 / SYSL20_RS-40893881）。
/// </summary>
public static class SeedKey
{
    public const string Level3KeyEnvVar = "M57_UDS_LEVEL3_KEY";

    /// <summary>Level 1（0x27 0x01/0x02）：key = ((((seed &gt;&gt; 4) ^ seed) &lt;&lt; 3) ^ seed)。</summary>
    public static uint Level1(uint seed) => (((seed >> 4) ^ seed) << 3) ^ seed;

    /// <summary>
    /// Level 3 刷写（0x27 0x11/0x12）：从本地配置环境变量 <see cref="Level3KeyEnvVar"/> 获取 4 字密钥并计算。
    /// 缺少或格式不正确时抛出 <see cref="InvalidOperationException"/>，不回退到任何默认密钥。
    /// </summary>
    public static uint Level3(uint seed) => Level3(seed, ResolveLevel3Key());

    /// <summary>Level 3 刷写（0x27 0x11/0x12）：使用调用方注入的 4 字密钥执行 64 轮 XTEA 变体。</summary>
    public static uint Level3(uint seed, ReadOnlySpan<uint> key)
    {
        if (key.Length != 4)
            throw new ArgumentException("Level 3 key must contain exactly 4 32-bit words.", nameof(key));

        var y = SwapBytes(seed);    // y = LOW_PART
        uint z = 0U, sum = 0U;      // z = HIGH_PART
        for (var n = 64; n > 0; n--)
        {
            unchecked
            {
                y += (((z << 4) ^ (z >> 5)) + z) ^ (sum + key[(int)(sum & 3U)]);
                sum += 0x8f750a1dU;
                z += (((y << 4) ^ (y >> 5)) + y) ^ (sum + key[(int)((sum >> 11) & 3U)]);
            }
        }
        return SwapBytes(z);
    }

    /// <summary>从本地配置解析 Level 3 的 4 个 32 位十六进制密钥字。</summary>
    public static uint[] ResolveLevel3Key(Func<string, string?>? getSetting = null)
    {
        var raw = (getSetting ?? Environment.GetEnvironmentVariable)(Level3KeyEnvVar);
        return ParseLevel3Key(raw);
    }

    /// <summary>解析 4 个 32 位十六进制密钥字（支持逗号/空白分隔或 32 位连续十六进制字符串）。</summary>
    public static uint[] ParseLevel3Key(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException(
                $"UDS Level 3 key is not configured. Set {Level3KeyEnvVar} to 4 32-bit hex words.");

        var trimmed = raw.Trim();
        if (trimmed.Length == 32 && trimmed.All(Uri.IsHexDigit))
        {
            var words = new uint[4];
            for (var i = 0; i < 4; i++)
                words[i] = uint.Parse(trimmed.AsSpan(i * 8, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return words;
        }

        var parts = trimmed.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4)
            throw new InvalidOperationException(
                $"UDS Level 3 key in {Level3KeyEnvVar} must contain 4 32-bit hex words.");

        var result = new uint[4];
        for (var i = 0; i < 4; i++)
        {
            var token = parts[i].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? parts[i][2..]
                : parts[i];
            if (token.Length is 0 or > 8 ||
                !uint.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result[i]))
            {
                throw new InvalidOperationException(
                    $"UDS Level 3 key in {Level3KeyEnvVar} contains an invalid 32-bit hex word at index {i}.");
            }
        }
        return result;
    }

    private static uint SwapBytes(uint v) =>
        ((v << 24) & 0xff000000U) + ((v << 8) & 0xff0000U) + ((v >> 8) & 0xff00U) + ((v >> 24) & 0xffU);
}
