using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Alpha.Contract
{
    /// <summary>Error codes of the world/service contract (v1). Stable strings are used for fixtures.</summary>
    public enum ErrorCode
    {
        None = 0,
        MalformedJson,
        DuplicateKey,
        NonFiniteNumber,
        TooLarge,
        TooDeep,
        UnknownVersion,
        UnknownType,
        UnknownField,
        MissingField,
        WrongType,
        BadValue,
        BindingMismatch,
        StaleSession,
        StaleGeneration,
        StaleWindow,
        DeadlineExpired,
        ProtocolConflict,
        InvalidState,
        ReconcileConflict,
        NoPendingAck,
        StorageFailed,
    }

    public readonly struct ContractError
    {
        public readonly ErrorCode Code;
        public readonly string Detail;

        public ContractError(ErrorCode code, string detail)
        {
            Code = code;
            Detail = detail ?? string.Empty;
        }

        public override string ToString() => Code + ": " + Detail;
    }

    public sealed class ContractException : Exception
    {
        public ErrorCode Code { get; }
        public ContractException(ErrorCode code, string detail) : base(code + ": " + detail) { Code = code; }
    }

    public abstract class JsonValue
    {
        public abstract string KindName { get; }
    }

    public sealed class JsonObject : JsonValue
    {
        private readonly List<string> _order = new List<string>();
        private readonly Dictionary<string, JsonValue> _map = new Dictionary<string, JsonValue>(StringComparer.Ordinal);
        public override string KindName => "object";
        public int Count => _order.Count;
        public IReadOnlyList<string> Keys => _order;
        public bool ContainsKey(string key) => _map.ContainsKey(key);
        public bool TryGet(string key, out JsonValue value) => _map.TryGetValue(key, out value);
        public void Add(string key, JsonValue value)
        {
            if (_map.ContainsKey(key)) throw new ContractException(ErrorCode.DuplicateKey, "duplicate key '" + key + "'");
            _map.Add(key, value);
            _order.Add(key);
        }
    }

    public sealed class JsonArray : JsonValue
    {
        public readonly List<JsonValue> Items = new List<JsonValue>();
        public override string KindName => "array";
    }

    public sealed class JsonString : JsonValue
    {
        public readonly string Value;
        public JsonString(string value) { Value = value; }
        public override string KindName => "string";
    }

    public sealed class JsonNumber : JsonValue
    {
        public readonly double Value;
        public readonly bool IsInteger;
        public readonly string Raw;

        public JsonNumber(double value, bool isInteger, string raw)
        {
            Value = value;
            IsInteger = isInteger;
            Raw = raw;
        }

        public override string KindName => "number";
    }

    public sealed class JsonBool : JsonValue
    {
        public readonly bool Value;
        public JsonBool(bool value) { Value = value; }
        public override string KindName => "boolean";
    }

    public sealed class JsonNull : JsonValue
    {
        public override string KindName => "null";
    }

    /// <summary>
    /// Strict JSON (RFC 8259 subset without extensions): rejects duplicate keys, non-finite numbers,
    /// trailing content, control characters, excessive depth/size. No comments.
    /// </summary>
    public static class StrictJson
    {
        public const int MaxInputChars = 65536;
        public const int MaxDepth = 32;
        public const int MaxObjectKeys = 64;
        public const int MaxArrayItems = 64;

        public static bool TryParse(string text, out JsonValue value, out ContractError error)
        {
            try
            {
                var parser = new Parser(text ?? string.Empty);
                value = parser.ParseDocument();
                error = default;
                return true;
            }
            catch (ContractException ex)
            {
                value = null;
                error = new ContractError(ex.Code, ex.Message);
                return false;
            }
        }

        private sealed class Parser
        {
            private readonly string _text;
            private int _pos;
            private int _depth;

            public Parser(string text) { _text = text; }

            public JsonValue ParseDocument()
            {
                if (_text.Length > MaxInputChars)
                    throw new ContractException(ErrorCode.TooLarge, "input exceeds " + MaxInputChars + " chars");
                if (_text.Length == 0)
                    throw new ContractException(ErrorCode.MalformedJson, "empty input");
                SkipWs();
                var value = ParseValue();
                SkipWs();
                if (_pos != _text.Length)
                    throw new ContractException(ErrorCode.MalformedJson, "trailing content at " + _pos);
                return value;
            }

            private void SkipWs()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _pos++;
                    else break;
                }
            }

            private JsonValue ParseValue()
            {
                _depth++;
                if (_depth > MaxDepth)
                    throw new ContractException(ErrorCode.TooDeep, "nesting exceeds " + MaxDepth);
                try
                {
                    if (_pos >= _text.Length)
                        throw new ContractException(ErrorCode.MalformedJson, "unexpected end of input");
                    char c = _text[_pos];
                    switch (c)
                    {
                        case '{': return ParseObject();
                        case '[': return ParseArray();
                        case '"': return new JsonString(ParseString());
                        case 't': ExpectLiteral("true"); return new JsonBool(true);
                        case 'f': ExpectLiteral("false"); return new JsonBool(false);
                        case 'n': ExpectLiteral("null"); return new JsonNull();
                        default:
                            if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                            throw new ContractException(ErrorCode.MalformedJson, "unexpected char '" + c + "' at " + _pos);
                    }
                }
                finally
                {
                    _depth--;
                }
            }

            private void ExpectLiteral(string literal)
            {
                if (_pos + literal.Length > _text.Length ||
                    string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                    throw new ContractException(ErrorCode.MalformedJson, "invalid literal at " + _pos);
                _pos += literal.Length;
            }

            private JsonObject ParseObject()
            {
                var obj = new JsonObject();
                _pos++; // {
                SkipWs();
                if (_pos < _text.Length && _text[_pos] == '}') { _pos++; return obj; }
                while (true)
                {
                    SkipWs();
                    if (_pos >= _text.Length || _text[_pos] != '"')
                        throw new ContractException(ErrorCode.MalformedJson, "expected object key at " + _pos);
                    string key = ParseString();
                    SkipWs();
                    if (_pos >= _text.Length || _text[_pos] != ':')
                        throw new ContractException(ErrorCode.MalformedJson, "expected ':' at " + _pos);
                    _pos++;
                    SkipWs();
                    var val = ParseValue();
                    if (obj.ContainsKey(key))
                        throw new ContractException(ErrorCode.DuplicateKey, "duplicate key '" + key + "'");
                    if (obj.Count >= MaxObjectKeys)
                        throw new ContractException(ErrorCode.TooLarge, "object exceeds " + MaxObjectKeys + " keys");
                    obj.Add(key, val);
                    SkipWs();
                    if (_pos >= _text.Length)
                        throw new ContractException(ErrorCode.MalformedJson, "unterminated object");
                    char c = _text[_pos++];
                    if (c == '}') return obj;
                    if (c != ',')
                        throw new ContractException(ErrorCode.MalformedJson, "expected ',' or '}' at " + (_pos - 1));
                }
            }

            private JsonArray ParseArray()
            {
                var arr = new JsonArray();
                _pos++; // [
                SkipWs();
                if (_pos < _text.Length && _text[_pos] == ']') { _pos++; return arr; }
                while (true)
                {
                    SkipWs();
                    var val = ParseValue();
                    if (arr.Items.Count >= MaxArrayItems)
                        throw new ContractException(ErrorCode.TooLarge, "array exceeds " + MaxArrayItems + " items");
                    arr.Items.Add(val);
                    SkipWs();
                    if (_pos >= _text.Length)
                        throw new ContractException(ErrorCode.MalformedJson, "unterminated array");
                    char c = _text[_pos++];
                    if (c == ']') return arr;
                    if (c != ',')
                        throw new ContractException(ErrorCode.MalformedJson, "expected ',' or ']' at " + (_pos - 1));
                }
            }

            private string ParseString()
            {
                _pos++; // opening quote
                var sb = new StringBuilder();
                while (true)
                {
                    if (_pos >= _text.Length)
                        throw new ContractException(ErrorCode.MalformedJson, "unterminated string");
                    char c = _text[_pos++];
                    if (c == '"') break;
                    if (c < 0x20)
                        throw new ContractException(ErrorCode.MalformedJson, "control character in string");
                    if (c == '\\')
                    {
                        if (_pos >= _text.Length)
                            throw new ContractException(ErrorCode.MalformedJson, "unterminated escape");
                        char e = _text[_pos++];
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 > _text.Length)
                                    throw new ContractException(ErrorCode.MalformedJson, "short unicode escape");
                                int code = 0;
                                for (int i = 0; i < 4; i++)
                                {
                                    int h = HexValue(_text[_pos + i]);
                                    if (h < 0) throw new ContractException(ErrorCode.MalformedJson, "bad unicode escape");
                                    code = (code << 4) | h;
                                }
                                _pos += 4;
                                sb.Append((char)code);
                                break;
                            default:
                                throw new ContractException(ErrorCode.MalformedJson, "invalid escape '\\" + e + "'");
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    if (sb.Length > Constant.MaxStringChars)
                        throw new ContractException(ErrorCode.TooLarge, "string exceeds " + Constant.MaxStringChars + " chars");
                }
                return sb.ToString();
            }

            private static int HexValue(char c)
            {
                if (c >= '0' && c <= '9') return c - '0';
                if (c >= 'a' && c <= 'f') return c - 'a' + 10;
                if (c >= 'A' && c <= 'F') return c - 'A' + 10;
                return -1;
            }

            private JsonNumber ParseNumber()
            {
                int start = _pos;
                if (_text[_pos] == '-') _pos++;
                if (_pos >= _text.Length) throw new ContractException(ErrorCode.MalformedJson, "bad number");
                if (_text[_pos] == '0')
                {
                    _pos++;
                    if (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9')
                        throw new ContractException(ErrorCode.MalformedJson, "leading zero in number");
                }
                else if (_text[_pos] >= '1' && _text[_pos] <= '9')
                {
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                }
                else
                {
                    throw new ContractException(ErrorCode.MalformedJson, "bad number at " + _pos);
                }

                bool isInteger = true;
                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    isInteger = false;
                    _pos++;
                    if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9')
                        throw new ContractException(ErrorCode.MalformedJson, "bad fraction");
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                }
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    isInteger = false;
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                    if (_pos >= _text.Length || _text[_pos] < '0' || _text[_pos] > '9')
                        throw new ContractException(ErrorCode.MalformedJson, "bad exponent");
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                }

                string raw = _text.Substring(start, _pos - start);
                double value;
                if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                    throw new ContractException(ErrorCode.NonFiniteNumber, "number out of finite range: " + raw);
                if (double.IsNaN(value) || double.IsInfinity(value))
                    throw new ContractException(ErrorCode.NonFiniteNumber, "number out of finite range: " + raw);
                return new JsonNumber(value, isInteger, raw);
            }
        }
    }

    internal static class Constant
    {
        public const int MaxStringChars = 4096;
    }

    /// <summary>Minimal deterministic JSON writer for contract messages (fixed key order, no whitespace).</summary>
    public static class JsonOut
    {
        public static string Escape(string value)
        {
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        public static string Str(string value) => Escape(value ?? string.Empty);
        public static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);
        public static string Bool(bool value) => value ? "true" : "false";
        public static string Num(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));
            string s = value.ToString("R", CultureInfo.InvariantCulture);
            return s;
        }
    }
}
