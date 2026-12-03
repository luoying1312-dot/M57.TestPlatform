using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using M57.Core.Engine;

namespace M57.Core.Scripts;

/// <summary>解释 FigKey 序列中的变量和表达式。仅处理值与运算符。</summary>
internal sealed class FigKeyExpressions(Func<string, JsonNode?> lookup)
{
    private const int MaxDepth = 64;
    private static readonly Regex Variable = new(@"\$\{([^{}]+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex Token = new(@"\G\s*(\$\{[^{}]+\}|""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|0[xX][0-9a-fA-F]+|(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?|[\p{L}_][\p{L}\p{N}_.]*|\|\||&&|==|!=|>=|<=|[+\-*/%!<>,()])",
        RegexOptions.CultureInvariant);

    public JsonNode? Expand(JsonNode? node) => Expand(node, 0);

    private JsonNode? Expand(JsonNode? node, int depth)
    {
        if (depth > MaxDepth)
            throw new TestSetupException("FigKey expression expansion exceeded maximum nesting depth.");
        return node switch
        {
            JsonObject obj => new JsonObject(obj.Select(pair => KeyValuePair.Create(pair.Key, Expand(pair.Value, depth + 1)))),
            JsonArray arr => new JsonArray(arr.Select(item => Expand(item, depth + 1)).ToArray()),
            JsonValue value when value.TryGetValue<string>(out var text) => ExpandText(text),
            _ => node?.DeepClone()
        };
    }

    private JsonNode? ExpandText(string text)
    {
        var match = Variable.Match(text);
        if (!match.Success) return JsonValue.Create(text);
        if (match.Index == 0 && match.Length == text.Length) return lookup(match.Groups[1].Value.Trim())?.DeepClone();
        return JsonValue.Create(Variable.Replace(text, part => lookup(part.Groups[1].Value.Trim())?.ToString() ?? ""));
    }

    public JsonNode? Evaluate(string text)
    {
        var parser = new Parser(text.Trim(), lookup);
        var result = parser.Read();
        parser.ExpectEnd();
        if (result is double number && !double.IsFinite(number))
            throw new TestSetupException("FigKey expression result is outside finite numeric range.");
        return result is null ? null : JsonSerializer.SerializeToNode(result);
    }

    public bool IsTrue(string text) => Truth(Scalar(Evaluate(text)));
    public static bool Equal(JsonNode? left, JsonNode? right) => CompareEqual(Scalar(left), Scalar(right));

    private static object? Scalar(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var text) => text,
        JsonValue v when v.TryGetValue<bool>(out var flag) => flag,
        JsonValue v when v.TryGetNumber(out var number) => number,
        _ => value.ToJsonString()
    };

    private static bool Truth(object? value) => value switch
    {
        null => false, bool flag => flag, double number => number != 0,
        string text => text.Length > 0 && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase),
        _ => true
    };

    private static bool TryNumber(object? value, out double number)
    {
        if (value is double d) { number = d; return double.IsFinite(d); }
        if (value is bool b) { number = b ? 1 : 0; return true; }
        return double.TryParse(Text(value), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    }

    private static double Number(object? value) => TryNumber(value, out var number) ? number
        : throw new TestSetupException($"Cannot convert '{Text(value)}' in FigKey expression to a number.");

    private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";

    private static bool TryBoolLiteral(object? value, out bool flag)
    {
        if (value is bool b) { flag = b; return true; }
        if (value is double d && (d == 0 || d == 1)) { flag = d != 0; return true; }
        if (value is string s)
        {
            if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) { flag = true; return true; }
            if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) { flag = false; return true; }
        }
        flag = false;
        return false;
    }

    private static bool CompareEqual(object? a, object? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        // 双字符串按精确文本比对，避免把车载十六进制串如 "00E1" 当科学计数法 0 与 "0000" 误判相等
        if (a is string sa && b is string sb)
            return string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is bool ba) return TryBoolLiteral(b, out var bb) && ba == bb;
        if (b is bool bb2) return TryBoolLiteral(a, out var ba2) && ba2 == bb2;
        return TryNumber(a, out var x) && TryNumber(b, out var y) ? x.Equals(y) : Text(a) == Text(b);
    }

    private sealed class Parser(string text, Func<string, JsonNode?> resolve)
    {
        private int _offset;
        private int _depth;

        private string Peek()
        {
            if (_offset >= text.Length) return "";
            var match = Token.Match(text, _offset);
            return match.Success ? match.Groups[1].Value : throw Error();
        }

        private string Take()
        {
            if (_offset >= text.Length) return "";
            var match = Token.Match(text, _offset);
            if (!match.Success) throw Error();
            _offset += match.Length;
            return match.Groups[1].Value;
        }

        private bool Accept(string token)
        {
            if (Peek() != token) return false;
            Take();
            return true;
        }

        public void ExpectEnd() { if (Peek().Length > 0) throw Error(); }
        private Exception Error() => new TestSetupException($"Cannot parse FigKey expression at position {_offset + 1} ({text}).");

        private void EnterDepth()
        {
            if (++_depth > MaxDepth)
                throw new TestSetupException("FigKey expression exceeded maximum nesting depth.");
        }

        public object? Read(int minimum = 1, bool evaluate = true)
        {
            EnterDepth();
            try
            {
                var value = Atom(evaluate);
                while (Precedence(Peek()) >= minimum)
                {
                    var op = Take();
                    var nextMin = Precedence(op) + 1;
                    if (op == "&&")
                    {
                        var leftTrue = evaluate && Truth(value);
                        var right = Read(nextMin, leftTrue);
                        value = leftTrue && Truth(right);
                        continue;
                    }
                    if (op == "||")
                    {
                        var leftTrue = evaluate && Truth(value);
                        var right = Read(nextMin, evaluate && !leftTrue);
                        value = leftTrue || (evaluate && Truth(right));
                        continue;
                    }
                    var rhs = Read(nextMin, evaluate);
                    if (evaluate)
                        value = Apply(op, value, rhs);
                }
                return value;
            }
            finally { _depth--; }
        }

        private object? Atom(bool evaluate)
        {
            EnterDepth();
            try
            {
                var token = Take();
                if (token.Length == 0) throw Error();
                if (token == "-")
                {
                    var operand = Atom(evaluate);
                    return evaluate ? -Number(operand) : null;
                }
                if (token == "+")
                {
                    var operand = Atom(evaluate);
                    return evaluate ? Number(operand) : null;
                }
                if (token == "!")
                {
                    var operand = Atom(evaluate);
                    return evaluate ? !Truth(operand) : null;
                }
                if (token == "(")
                {
                    var value = Read(1, evaluate);
                    if (!Accept(")")) throw Error();
                    return value;
                }
                if (token[0] == '$') return evaluate ? Scalar(resolve(token[2..^1].Trim())) : null;
                if (token[0] == '"')
                {
                    try { return JsonSerializer.Deserialize<string>(token); }
                    catch (JsonException) { return UnescapeQuoted(token[1..^1], '"'); }
                }
                if (token[0] == '\'') return UnescapeQuoted(token[1..^1], '\'');
                if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                    ulong.TryParse(token.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex)) return (double)hex;
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric) && double.IsFinite(numeric)) return numeric;
                if (token is "true" or "false") return token == "true";
                if (token == "null") return null;
                if (!char.IsLetter(token[0]) && token[0] != '_') throw Error();
                if (!Accept("(")) return evaluate ? Scalar(resolve(token)) : null;
                var arguments = new List<object?>();
                if (!Accept(")"))
                {
                    do { arguments.Add(Read(1, evaluate)); } while (Accept(","));
                    if (!Accept(")")) throw Error();
                }
                return evaluate ? Call(token, arguments) : null;
            }
            finally { _depth--; }
        }

        private static string UnescapeQuoted(string raw, char quote)
        {
            var sb = new System.Text.StringBuilder(raw.Length);
            for (var i = 0; i < raw.Length; i++)
            {
                if (raw[i] == '\\' && i + 1 < raw.Length)
                {
                    var next = raw[++i];
                    sb.Append(next switch
                    {
                        '\\' => '\\',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ when next == quote => quote,
                        _ => next
                    });
                }
                else sb.Append(raw[i]);
            }
            return sb.ToString();
        }

        private static int Precedence(string token) => token switch
        {
            "||" => 1, "&&" => 2, "==" or "!=" => 3, "<" or ">" or "<=" or ">=" => 4,
            "+" or "-" => 5, "*" or "/" or "%" => 6, _ => 0
        };

        private static double CheckedFinite(double value, string op)
        {
            if (!double.IsFinite(value))
                throw new TestSetupException($"FigKey arithmetic operation '{op}' produced a non-finite number.");
            return value;
        }

        private static object Apply(string op, object? a, object? b) => op switch
        {
            "||" => Truth(a) || Truth(b), "&&" => Truth(a) && Truth(b),
            "==" => CompareEqual(a, b), "!=" => !CompareEqual(a, b),
            "<" => Number(a) < Number(b), ">" => Number(a) > Number(b),
            "<=" => Number(a) <= Number(b), ">=" => Number(a) >= Number(b),
            "+" when a is string || b is string => Text(a) + Text(b),
            "+" => CheckedFinite(Number(a) + Number(b), op),
            "-" => CheckedFinite(Number(a) - Number(b), op),
            "*" => CheckedFinite(Number(a) * Number(b), op),
            "/" => Number(b) == 0 ? throw new TestSetupException("Division by zero in FigKey expression.") : CheckedFinite(Number(a) / Number(b), op),
            "%" => Number(b) == 0 ? throw new TestSetupException("Modulo by zero in FigKey expression.") : CheckedFinite(Number(a) % Number(b), op),
            _ => throw new InvalidOperationException(op)
        };

        private static object Call(string name, List<object?> list)
        {
            object? Arg(int index) => index < list.Count ? list[index] : throw new TestSetupException($"FigKey function {name} is missing argument.");
            return name switch
            {
                "abs" => Math.Abs(Number(Arg(0))), "min" => Math.Min(Number(Arg(0)), Number(Arg(1))),
                "max" => Math.Max(Number(Arg(0)), Number(Arg(1))), "round" => Math.Round(Number(Arg(0)), list.Count > 1 ? (int)Number(Arg(1)) : 0),
                "len" => (double)Text(Arg(0)).Length, "contains" => Text(Arg(0)).Contains(Text(Arg(1)), StringComparison.Ordinal),
                "startsWith" => Text(Arg(0)).StartsWith(Text(Arg(1)), StringComparison.Ordinal),
                "endsWith" => Text(Arg(0)).EndsWith(Text(Arg(1)), StringComparison.Ordinal),
                "isNull" => Arg(0) is null, "toNumber" => Number(Arg(0)), "toString" => Text(Arg(0)),
                _ => throw new TestSetupException($"FigKey expression contains unsupported function {name}.")
            };
        }
    }
}
