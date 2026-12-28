using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public static class DeveloperConsoleObjects
{
    public static string Describe(JsonElement value)
    {
        if (CustomHeader(value) is { } header) return header;
        if (value.Text("unserializableValue") is { } special) return special;
        var literal = value.Field("value");
        switch (literal.ValueKind)
        {
            case JsonValueKind.String: return literal.GetString()!;
            case JsonValueKind.Number: return Number(literal.GetDouble());
            case JsonValueKind.Undefined: break;
            default: return literal.GetRawText();
        }
        var preview = value.Field("preview");
        if (preview.Field("properties") is { ValueKind: JsonValueKind.Array } properties &&
            preview.Text("subtype") is null or "array")
        {
            var array = preview.Text("subtype") == "array";
            var parts = properties.EnumerateArray().Select(property =>
            {
                var name = property.Text("name") ?? "";
                var text = property.Text("value") ?? (property.Text("type") == "accessor" ? "(…)" : "");
                if (property.Text("type") == "string") text = JsonSerializer.Serialize(text);
                return array && uint.TryParse(name, out _) ? text : name + ": " + text;
            }).ToList();
            if (preview.Flag("overflow")) parts.Add("…");
            var description = preview.Text("description");
            var prefix = array || description is null or "Object" ? "" : description + " ";
            return prefix + (array ? "[" : "{") + string.Join(", ", parts) + (array ? "]" : "}");
        }
        return value.Text("description") ?? value.Text("type") ?? "";
    }

    // V8 supplies the formatter header as serialized JsonML. Consume
    // inert text only. Page-supplied styles, URLs and object IDs never
    // become controls, markup, or calls back into the page.
    private static string? CustomHeader(JsonElement remote)
    {
        if (remote.Field("customPreview").Text("header") is not { Length: > 0 and <= 32768 } json) return null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 24 });
            var output = new System.Text.StringBuilder();
            if (document.RootElement.ValueKind != JsonValueKind.Array || !Write(document.RootElement)) return null;
            var text = output.ToString().TrimEnd('\n');
            return string.IsNullOrWhiteSpace(text) ? null : text;

            bool Write(JsonElement node)
            {
                if (output.Length > 8192) return false;
                if (node.ValueKind == JsonValueKind.Array)
                {
                    if (node.GetArrayLength() == 0 || node[0].ValueKind != JsonValueKind.String) return false;
                    var tag = node[0].GetString();
                    if (tag is not ("span" or "div" or "ol" or "ul" or "li" or "table" or "tr" or "td")) return false;
                    var block = tag is "div" or "li" or "tr";
                    if (block && output.Length != 0 && output[^1] != '\n') output.Append('\n');
                    if (tag == "li") output.Append("\u2022 ");
                    for (var i = 1; i < node.GetArrayLength(); i++)
                    {
                        if (i == 1 && node[i].ValueKind == JsonValueKind.Object) continue;
                        if (!Write(node[i])) return false;
                    }
                    if (block) output.Append('\n');
                    if (tag == "td") output.Append('\t');
                }
                else if (node.ValueKind == JsonValueKind.String) output.Append(node.GetString());
                else if (node.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    output.Append(node.GetRawText());
                else return false;
                return output.Length <= 8192;
            }
        }
        catch (JsonException) { return null; }
    }

    public static string Number(double value)
    {
        if (value == 0) return double.IsNegative(value) ? "-0" : "0";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        var marker = text.IndexOf('E');
        if (marker < 0) return text;
        var exponent = int.Parse(text.AsSpan(marker + 1), CultureInfo.InvariantCulture);
        if (exponent is < -6 or >= 21)
            return text[..marker] + "e" + (exponent >= 0 ? "+" : "") + exponent.ToString(CultureInfo.InvariantCulture);

        var start = value < 0 ? 1 : 0;
        var mantissa = text[start..marker];
        var digits = mantissa.Replace(".", "");
        var point = 1 + exponent;
        var expanded = point <= 0 ? "0." + new string('0', -point) + digits
            : point >= digits.Length ? digits + new string('0', point - digits.Length)
            : digits.Insert(point, ".");
        return (start == 1 ? "-" : "") + expanded;
    }

    public static string? ObjectExpression(string expression)
    {
        var text = expression.Trim().TrimEnd(';').TrimEnd();
        return text.StartsWith('{') && text.EndsWith('}') ? "(" + text + ")" : null;
    }

    public static string ExceptionText(JsonElement details) =>
        details.Field("exception").ValueKind == JsonValueKind.Object
            ? Describe(details.Field("exception"))
            : details.Text("text") ?? "JavaScript exception";
}

internal static class DeveloperToolsJson
{
    internal static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    internal static string? Text(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    internal static bool Flag(this JsonElement value, string name) => value.Field(name).ValueKind == JsonValueKind.True;

    internal static double? Number(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } field &&
        field.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    internal static int? Integer(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : null;
}
