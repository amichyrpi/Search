using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Search.Core;

public enum DeveloperBinaryMode { Base64, Hex, Utf8 }

public sealed class DeveloperNetworkBody
{
    public const int RenderLimit = 1_048_576;
    private readonly byte[] bytes;
    public int Length => bytes.Length;
    public bool Encoded { get; }

    public DeveloperNetworkBody(string body, bool encoded)
    {
        bytes = encoded ? Convert.FromBase64String(body) : Encoding.UTF8.GetBytes(body);
        Encoded = encoded;
    }

    public string Format(DeveloperBinaryMode mode, int limit = int.MaxValue)
    {
        var data = bytes.AsSpan(0, Math.Clamp(limit, 0, bytes.Length));
        return mode switch
        {
            DeveloperBinaryMode.Base64 => Convert.ToBase64String(data),
            DeveloperBinaryMode.Hex => Hex(data),
            _ => Encoding.UTF8.GetString(data)
        };
    }

    // CDP may send text as base64 too. Keep arbitrary bytes intact when
    // they aren't UTF-8 or would be truncated by a NUL-terminated clipboard.
    public string CopyResponse()
    {
        if (bytes.AsSpan().Contains((byte)0)) return Convert.ToBase64String(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Convert.ToBase64String(bytes); }
    }

    private static string Hex(ReadOnlySpan<byte> data)
    {
        const string digits = "0123456789abcdef";
        var text = new StringBuilder((data.Length / 16 + 1) * 78);
        for (var start = 0; start < data.Length; start += 16)
        {
            if (start > 0) text.Append('\n');
            text.Append(start.ToString("x8", CultureInfo.InvariantCulture)).Append("  ");
            var row = data.Slice(start, Math.Min(16, data.Length - start));
            for (var column = 0; column < 16; column++)
            {
                if (column == 8) text.Append(' ');
                if (column >= row.Length) text.Append("  ");
                else text.Append(digits[row[column] >> 4]).Append(digits[row[column] & 15]);
                text.Append(' ');
            }
            text.Append(' ');
            foreach (var b in row) text.Append(b is >= 32 and < 127 ? (char)b : '.');
        }
        return text.ToString();
    }

    public static string ResourceType(string? mime)
    {
        var type = mime?.ToLowerInvariant() ?? "";
        if (type.Contains("javascript") || type.Contains("ecmascript")) return "Script";
        if (type.Contains("css")) return "Stylesheet";
        if (type.Contains("html") || type.Contains("xml") || type.Contains("svg")) return "Document";
        return "";
    }
}

// Rows share one parsed document. Only expanded branches need display rows.
public sealed class DeveloperJsonRow
{
    private readonly JsonElement value;
    private readonly int lower;
    private readonly int count;

    private DeveloperJsonRow(JsonElement value, string? name, string path, int lower = 0, int count = -1)
    {
        this.value = value;
        Name = name;
        Path = path;
        this.lower = lower;
        this.count = count;
    }

    public string? Name { get; }
    public string Path { get; }
    public bool Range => count >= 0;
    public JsonValueKind Kind => value.ValueKind;
    public bool Expandable => Range || Kind == JsonValueKind.Object && value.EnumerateObject().Any() ||
        Kind == JsonValueKind.Array && value.GetArrayLength() > 0;
    public string Label => Range ? $"[{lower} … {lower + count - 1}]" :
        (Name == null ? "" : DisplayKey(Name) + ": ") + Summary(value, 10_000);
    public string CopyValue() => Kind == JsonValueKind.String ? value.GetString()! : Pretty();

    public static DeveloperJsonRow? Parse(string text, string? mime)
    {
        if (text.StartsWith('\uFEFF')) text = text[1..];
        if (mime?.Contains("json", StringComparison.OrdinalIgnoreCase) != true &&
            !(text.AsSpan().TrimStart() is ['{' or '[', ..])) return null;
        try
        {
            using var document = JsonDocument.Parse(ReplaceUnpairedEscapes(text), new JsonDocumentOptions { MaxDepth = 1000 });
            return new(document.RootElement.Clone(), null, "");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    // The preview displays a replacement character for isolated UTF-16 units.
    // Keep valid pairs and escaped backslashes intact, and let the JSON parser
    // reject malformed escape syntax. This applies to keys and values alike.
    private static string ReplaceUnpairedEscapes(string text)
    {
        static int Unit(ReadOnlySpan<char> escape) => escape.Length >= 6 && escape[0] == '\\' && escape[1] == 'u' &&
            int.TryParse(escape.Slice(2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
                ? value : -1;
        char[]? repaired = null;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\\') continue;
            var unit = Unit(text.AsSpan(index));
            if (unit < 0) { index++; continue; }
            if (unit is >= 0xd800 and <= 0xdbff && Unit(text.AsSpan(index + 6)) is >= 0xdc00 and <= 0xdfff)
                index += 6;
            else if (unit is >= 0xd800 and <= 0xdfff)
            {
                repaired ??= text.ToCharArray();
                "fffd".CopyTo(0, repaired, index + 2, 4);
            }
            index += 5;
        }
        return repaired == null ? text : new string(repaired);
    }

    private static bool Canonical(string key) => key.Length > 0 && (key.Length == 1 || key[0] != '0') && key.All(char.IsAsciiDigit);

    private static IEnumerable<KeyValuePair<string, JsonElement>> Members(JsonElement obj)
    {
        // Reassignment retains insertion order. Canonical uint32 keys, except 2^32-1, come first.
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject()) members[property.Name] = property.Value;
        return members.OrderBy(pair => Canonical(pair.Key) && uint.TryParse(pair.Key, NumberStyles.None,
            CultureInfo.InvariantCulture, out var index) ? index : uint.MaxValue);
    }

    // JSON.stringify leaves printable Unicode (including surrogate pairs)
    // intact. The same spelling is used in bracket paths and copied objects.
    private static string Quote(string text)
    {
        var result = new StringBuilder(text.Length + 2).Append('"');
        foreach (var c in text)
        {
            if (c >= ' ' && c != '"' && c != '\\') result.Append(c);
            else result.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f",
                '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", _ => $"\\u{(int)c:x4}"
            });
        }
        return result.Append('"').ToString();
    }

    private static bool Identifier(string text)
    {
        var first = true;
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is not ('$' or '_') && !Rune.IsLetter(rune) &&
                (first || rune.Value is not (0x200C or 0x200D) && !Rune.IsDigit(rune) &&
                 Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.NonSpacingMark or
                     UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))) return false;
            first = false;
        }
        return !first;
    }
    private static string DisplayKey(string name) => name.Length == 0 || name != name.Trim() || name.Contains('\n')
        ? "\"" + name.Replace('\n', '↵') + "\"" : name;

    public IEnumerable<DeveloperJsonRow> Children()
    {
        if (Kind == JsonValueKind.Object)
        {
            foreach (var (key, member) in Members(value))
            {
                var suffix = Canonical(key) ? $"[{key}]" : Identifier(key)
                    ? (Path.Length == 0 ? "" : ".") + key : "[" + Quote(key) + "]";
                yield return new(member, key, Path + suffix);
            }
        }
        if (Kind != JsonValueKind.Array) yield break;
        var length = Range ? count : value.GetArrayLength();
        var size = 1;
        while ((long)size * 100 < length) size *= 100;
        for (var i = lower; i < lower + length; i += size)
        {
            if (size > 1) yield return new(value, null, Path, i, Math.Min(size, lower + length - i));
            else yield return new(value[i], i.ToString(CultureInfo.InvariantCulture), Path + $"[{i}]");
        }
    }

    private static string Scalar(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String) return Quote(item.GetString()!);
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var number) || !double.IsFinite(number))
            return item.GetRawText();
        return number == 0 ? "0" : DeveloperConsoleObjects.Number(number);
    }

    private static string Summary(JsonElement item, int limit)
    {
        if (item.ValueKind == JsonValueKind.String)
        {
            var text = item.GetString()!;
            if (text.Length > limit && char.IsHighSurrogate(text[limit - 1])) limit--;
            return "\"" + (text.Length > limit ? text[..limit] + "…" : text).Replace('\n', '↵') + "\"";
        }
        if (item.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return Scalar(item);
        var obj = item.ValueKind == JsonValueKind.Object;
        var output = new StringBuilder(obj ? "{" : "[");
        var pairs = obj ? Members(item) : item.EnumerateArray().Select(v => new KeyValuePair<string, JsonElement>("", v));
        foreach (var (name, child) in pairs)
        {
            var label = obj ? DisplayKey(name) + ": " : "";
            var room = 100 - output.Length - label.Length;
            var summary = room > 0 ? Summary(child, room) : "";
            if (room <= 0 || summary.Length > room) { output.Append(",…"); break; }
            if (output.Length > 1) output.Append(", ");
            output.Append(label).Append(summary);
        }
        return output.Append(obj ? '}' : ']').ToString();
    }

    public string Pretty()
    {
        var output = new StringBuilder();
        Write(value, 0);
        return output.ToString();

        void Write(JsonElement item, int indent)
        {
            if (output.Length > 16 * DeveloperNetworkBody.RenderLimit)
                throw new InvalidDataException("Formatted JSON is too large to display.");
            if (item.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            {
                output.Append(Scalar(item));
                return;
            }
            var obj = item.ValueKind == JsonValueKind.Object;
            var pairs = obj ? Members(item) : item.EnumerateArray().Select(v => new KeyValuePair<string, JsonElement>("", v));
            output.Append(obj ? '{' : '[');
            var first = true;
            foreach (var (name, child) in pairs)
            {
                if (!first) output.Append(',');
                first = false;
                output.Append('\n').Append(' ', indent + 2);
                if (obj) output.Append(Quote(name)).Append(": ");
                Write(child, indent + 2);
            }
            if (!first) output.Append('\n').Append(' ', indent);
            output.Append(obj ? '}' : ']');
        }
    }
}
