using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Search.Core;

public sealed record DeveloperFormField(string Name, string Value, string? FileName = null, string? ContentType = null)
{
    public string Display => FileName == null ? $"{Name}: {Value}" :
        $"{Name}: {FileName} ({ContentType ?? "file"}, file contents omitted)";
}

public static class DeveloperNetworkPayload
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? Query(string url)
    {
        var query = url.IndexOf('?');
        var fragment = url.IndexOf('#');
        var end = fragment < 0 ? url.Length : fragment;
        return query >= 0 && query + 1 < end ? url[(query + 1)..end] : null;
    }

    public static IReadOnlyList<DeveloperFormField> Parameters(string text, bool decoded)
    {
        if (text.Length == 0) return [];
        var fields = new List<DeveloperFormField>();
        foreach (var pair in text.Split('&'))
        {
            var equals = pair.IndexOf('=');
            fields.Add(new(Decode(equals < 0 ? pair : pair[..equals]), equals < 0 ? "" : Decode(pair[(equals + 1)..])));
        }
        return fields;

        string Decode(string part)
        {
            if (!decoded) return part;
            if (!part.Contains('%')) return part.Replace('+', ' ');
            var bytes = Encoding.UTF8.GetBytes(part.Replace('+', ' '));
            var length = 0;
            const string invalid = "(unable to decode value)";
            for (var index = 0; index < bytes.Length; index++)
            {
                if (bytes[index] != '%') bytes[length++] = bytes[index];
                else if (index + 2 < bytes.Length && byte.TryParse(bytes.AsSpan(index + 1, 2), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var value))
                {
                    bytes[length++] = value;
                    index += 2;
                }
                else return invalid;
            }
            try { return StrictUtf8.GetString(bytes, 0, length); }
            catch (DecoderFallbackException) { return invalid; }
        }
    }

    // Only delimiter lines terminate parts. A boundary-like substring embedded in a value is ordinary data.
    public static IReadOnlyList<DeveloperFormField>? Multipart(string contentType, string body)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mime) ||
            !string.Equals(mime.MediaType, "multipart/form-data", StringComparison.OrdinalIgnoreCase)) return null;
        var boundary = Unquote(mime.Parameters.FirstOrDefault(p => p.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase))?.Value);
        if (boundary is not { Length: > 0 and <= 70 } || boundary.IndexOfAny(['\r', '\n']) >= 0) return null;
        var marker = "--" + boundary;
        var fields = new List<DeveloperFormField>();
        var section = -1;
        for (var offset = 0; offset < body.Length;)
        {
            var end = body.IndexOf('\n', offset);
            var line = body.AsSpan(offset, (end < 0 ? body.Length : end) - offset).TrimEnd();
            var next = end < 0 ? body.Length : end + 1;
            if (line.StartsWith(marker, StringComparison.Ordinal) && (line.Length == marker.Length || line[marker.Length..].SequenceEqual("--")))
            {
                if (section >= 0)
                {
                    var part = body.AsSpan(section, offset - section);
                    var separator = part.IndexOf("\r\n\r\n");
                    var gap = 4;
                    if (separator < 0) { separator = part.IndexOf("\n\n"); gap = 2; }
                    if (separator < 0) return null;
                    string? name = null, file = null, type = null;
                    foreach (var header in part[..separator].ToString().Split('\n'))
                    {
                        var colon = header.IndexOf(':');
                        if (colon < 1) continue;
                        var key = header[..colon].Trim();
                        var value = header[(colon + 1)..].Trim();
                        if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) type = value;
                        if (!key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) ||
                            !ContentDispositionHeaderValue.TryParse(value, out var disposition)) continue;
                        name = Unquote(disposition.Name);
                        file = disposition.FileNameStar ?? Unquote(disposition.FileName);
                    }
                    if (name == null) return null;
                    var content = part[(separator + gap)..];
                    if (content.EndsWith("\r\n")) content = content[..^2];
                    else if (content.EndsWith("\n")) content = content[..^1];
                    fields.Add(new(name, file == null ? content.ToString() : "", file, type));
                }
                if (line.Length > marker.Length) return fields;
                section = next;
            }
            offset = next;
        }
        return null;

        static string? Unquote(string? value) => value is ['"', .., '"'] ?
            value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\") : value;
    }
}

public sealed record DeveloperInitiatorFrame(string Function, string Url, int? Line, int? Column)
{
    public string Text => Function + " @ " + Url + (Line == null ? "" : ":" + Line);
    public override string ToString() => Text;

    internal static IReadOnlyList<DeveloperInitiatorFrame> Read(JsonElement initiator)
    {
        var result = new List<DeveloperInitiatorFrame>();
        for (var stack = initiator.Field("stack"); stack.ValueKind == JsonValueKind.Object; stack = stack.Field("parent"))
        {
            if (stack.Field("callFrames") is not { ValueKind: JsonValueKind.Array } frames) continue;
            foreach (var frame in frames.EnumerateArray())
            {
                if (frame.Text("url") is not { Length: > 0 } url || !DeveloperSourceLocation.HasSource(url)) continue;
                result.Add(new(frame.Text("functionName") is { Length: > 0 } function ? function : "(anonymous)",
                    url, Position(frame.Integer("lineNumber")), Position(frame.Integer("columnNumber"))));
                if (result.Count == 100) return result;
            }
        }
        return result;

        // CDP uses zero-based locations, the inspector displays one-based lines and columns.
        static int? Position(int? value) => value is >= 0 and < int.MaxValue ? value + 1 : null;
    }
}
