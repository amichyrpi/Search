using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public static class DeveloperConsoleObjects
{
    public static string Describe(JsonElement value)
    {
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
