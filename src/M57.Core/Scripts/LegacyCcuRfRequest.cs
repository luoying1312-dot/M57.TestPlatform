using System.Text;
using System.Text.RegularExpressions;

namespace M57.Core.Scripts;

internal static partial class LegacyCcuRfRequest
{
    // CEA2.x CDCU EOL EMC DV PV V2.3, protocol rows 147–155.
    internal static byte[] Parse(string request)
    {
        var separator = request.IndexOf('<');
        if (separator <= 0)
            throw new FormatException("Expected hex prefix followed by '<' and RF command text.");
        var prefix = ScriptFormat.ParseHex(request[..separator]);
        var text = request[(separator + 1)..].Trim();
        if (text.Length == 0 || text.Any(c => c is < ' ' or > '~' or '<' or '>'))
            throw new FormatException("RF command must contain one printable ASCII argument string.");

        if (prefix is [0x31, 0x01, 0xC0, 0xCA, 0x03, 0x01])
        {
            var at = AtCommandRegex().Match(text);
            if (!at.Success)
            {
                if (RawAtDeInitRegex().IsMatch(text))
                    return [..prefix, ..LengthPrefixedAscii(text)];
                throw new FormatException("The AT command and arguments must be separated by '='.");
            }

            var parameters = at.Groups["args"].Value;
            if (!AtParameterRegex().IsMatch(parameters))
                throw new FormatException("Expected a comma-separated list of decimal integers or quoted strings.");
            return [..prefix, ..LengthPrefixedAscii(at.Groups["command"].Value), ..LengthPrefixedAscii(parameters)];
        }

        if (prefix is [0x31, 0x01, 0xC0, 0xCA, 0x03, 0x0B] ||
            prefix is [0x31, 0x01, 0xC0, 0xC9, 0x03, 0x07 or 0x0B, 0x01] ||
            prefix is [0x31, 0x01, 0xC0, 0xC9, 0x03, 0x02 or 0x03, 0x01, 0x01])
            return [..prefix, ..LengthPrefixedAscii(text)];

        throw new FormatException("No verified ASCII encoding rule for this RF command prefix.");
    }

    private static byte[] LengthPrefixedAscii(string value)
    {
        if (value.Length > byte.MaxValue)
            throw new FormatException("RF command field exceeds the protocol's one-byte length.");
        return [(byte)value.Length, ..Encoding.ASCII.GetBytes(value)];
    }

    [GeneratedRegex(@"^(?<command>AT\+(?:EGMC|ERFTX))=(?<args>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex AtCommandRegex();

    [GeneratedRegex("""^AT\+EGMC\d+,(?:"[A-Za-z0-9_]+"|[+-]?[0-9]+)(?:,(?:"[A-Za-z0-9_]+"|[+-]?[0-9]+))*$""", RegexOptions.CultureInvariant)]
    private static partial Regex RawAtDeInitRegex();

    [GeneratedRegex("""^(?:"[A-Za-z0-9_]+"|[+-]?[0-9]+)(?:,(?:"[A-Za-z0-9_]+"|[+-]?[0-9]+))*$""", RegexOptions.CultureInvariant)]
    private static partial Regex AtParameterRegex();
}
