using System.Text;

namespace SteamAchievementHunter.Services;

/// <summary>
/// Lightweight, zero-dependency parser for Valve KeyValues (both Text VDF/ACF and Binary VDF stats/schemas).
/// </summary>
public static class VdfParser
{
    public sealed class VdfNode
    {
        public string? StringValue { get; set; }
        public int? IntValue { get; set; }
        public float? FloatValue { get; set; }
        public ulong? UInt64Value { get; set; }
        public Dictionary<string, VdfNode>? Children { get; set; }

        public bool IsObject => Children != null;

        public VdfNode? this[string key] =>
            Children != null && Children.TryGetValue(key, out var val) ? val : null;

        public string AsString(string fallback = "")
        {
            if (StringValue != null) return StringValue;
            if (IntValue.HasValue) return IntValue.Value.ToString();
            if (UInt64Value.HasValue) return UInt64Value.Value.ToString();
            if (FloatValue.HasValue) return FloatValue.Value.ToString();
            return fallback;
        }

        public int AsInt(int fallback = 0)
        {
            if (IntValue.HasValue) return IntValue.Value;
            if (UInt64Value.HasValue && UInt64Value.Value <= int.MaxValue) return (int)UInt64Value.Value;
            if (StringValue != null && int.TryParse(StringValue, out int parsed)) return parsed;
            return fallback;
        }

        public long AsLong(long fallback = 0)
        {
            if (IntValue.HasValue) return IntValue.Value;
            if (UInt64Value.HasValue && UInt64Value.Value <= long.MaxValue) return (long)UInt64Value.Value;
            if (StringValue != null && long.TryParse(StringValue, out long parsed)) return parsed;
            return fallback;
        }
    }

    // --- Text VDF / ACF Parser ---
    public static VdfNode ParseText(string text)
    {
        var root = new VdfNode { Children = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase) };
        if (string.IsNullOrEmpty(text)) return root;

        int pos = 0;
        ParseTextObject(text, ref pos, root.Children);
        return root;
    }

    private static void ParseTextObject(string s, ref int pos, Dictionary<string, VdfNode> target)
    {
        int len = s.Length;
        while (pos < len)
        {
            SkipWhitespaceAndComments(s, ref pos);
            if (pos >= len) break;

            if (s[pos] == '}')
            {
                pos++;
                return;
            }

            string? key = ReadTextToken(s, ref pos);
            if (key == null) break;

            SkipWhitespaceAndComments(s, ref pos);
            if (pos >= len) break;

            if (s[pos] == '{')
            {
                pos++;
                var child = new VdfNode { Children = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase) };
                ParseTextObject(s, ref pos, child.Children);
                target[key] = child;
            }
            else if (s[pos] == '}')
            {
                pos++;
                return;
            }
            else
            {
                string? val = ReadTextToken(s, ref pos);
                target[key] = new VdfNode { StringValue = val ?? "" };
            }
        }
    }

    private static void SkipWhitespaceAndComments(string s, ref int pos)
    {
        int len = s.Length;
        while (pos < len)
        {
            char c = s[pos];
            if (char.IsWhiteSpace(c))
            {
                pos++;
                continue;
            }
            if (c == '/' && pos + 1 < len && s[pos + 1] == '/')
            {
                pos += 2;
                while (pos < len && s[pos] != '\n') pos++;
                continue;
            }
            break;
        }
    }

    private static string? ReadTextToken(string s, ref int pos)
    {
        SkipWhitespaceAndComments(s, ref pos);
        int len = s.Length;
        if (pos >= len) return null;

        if (s[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < len)
            {
                char c = s[pos++];
                if (c == '\\' && pos < len)
                {
                    char next = s[pos++];
                    sb.Append(next switch
                    {
                        'n' => '\n',
                        't' => '\t',
                        'r' => '\r',
                        '\\' => '\\',
                        '"' => '"',
                        _ => next
                    });
                }
                else if (c == '"')
                {
                    break;
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        if (s[pos] == '{' || s[pos] == '}')
            return null;

        int start = pos;
        while (pos < len && !char.IsWhiteSpace(s[pos]) && s[pos] != '"' && s[pos] != '{' && s[pos] != '}')
            pos++;
        return s.Substring(start, pos - start);
    }

    // --- Binary VDF Parser (UserGameStatsSchema_*.bin & UserGameStats_*.bin) ---
    public static VdfNode ParseBinary(byte[] data)
    {
        var root = new VdfNode { Children = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase) };
        if (data == null || data.Length == 0) return root;

        int pos = 0;
        ParseBinaryObject(data, ref pos, root.Children, depth: 0);
        return root;
    }

    private static void ParseBinaryObject(byte[] data, ref int pos, Dictionary<string, VdfNode> target, int depth)
    {
        if (depth > 32) return;
        int len = data.Length;

        while (pos < len)
        {
            byte type = data[pos++];
            if (type == 0x08 || type == 0x0B) // End of object
                return;

            string key = ReadNullTerminatedUtf8(data, ref pos);
            if (pos > len) return;

            switch (type)
            {
                case 0x00: // Nested object
                {
                    var child = new VdfNode { Children = new Dictionary<string, VdfNode>(StringComparer.OrdinalIgnoreCase) };
                    ParseBinaryObject(data, ref pos, child.Children, depth + 1);
                    target[key] = child;
                    break;
                }
                case 0x01: // UTF-8 String
                {
                    string val = ReadNullTerminatedUtf8(data, ref pos);
                    target[key] = new VdfNode { StringValue = val };
                    break;
                }
                case 0x02: // Int32
                case 0x04: // Pointer (32-bit)
                case 0x06: // Color (32-bit)
                {
                    if (pos + 4 > len) return;
                    int val = BitConverter.ToInt32(data, pos);
                    pos += 4;
                    target[key] = new VdfNode { IntValue = val };
                    break;
                }
                case 0x03: // Float32
                {
                    if (pos + 4 > len) return;
                    float val = BitConverter.ToSingle(data, pos);
                    pos += 4;
                    target[key] = new VdfNode { FloatValue = val };
                    break;
                }
                case 0x05: // Wide string (UTF-16LE null-terminated)
                {
                    string val = ReadNullTerminatedUtf16(data, ref pos);
                    target[key] = new VdfNode { StringValue = val };
                    break;
                }
                case 0x07: // UInt64
                case 0x0A: // Int64
                {
                    if (pos + 8 > len) return;
                    ulong val = BitConverter.ToUInt64(data, pos);
                    pos += 8;
                    target[key] = new VdfNode { UInt64Value = val };
                    break;
                }
                default:
                    // Unknown type marker -> stop reading this object cleanly
                    return;
            }
        }
    }

    private static string ReadNullTerminatedUtf8(byte[] data, ref int pos)
    {
        int start = pos;
        int len = data.Length;
        while (pos < len && data[pos] != 0) pos++;
        string result = pos > start ? Encoding.UTF8.GetString(data, start, pos - start) : "";
        if (pos < len) pos++; // Skip null terminator
        return result;
    }

    private static string ReadNullTerminatedUtf16(byte[] data, ref int pos)
    {
        int start = pos;
        int len = data.Length;
        while (pos + 1 < len && !(data[pos] == 0 && data[pos + 1] == 0)) pos += 2;
        string result = pos > start ? Encoding.Unicode.GetString(data, start, pos - start) : "";
        if (pos + 1 < len) pos += 2;
        return result;
    }
}
