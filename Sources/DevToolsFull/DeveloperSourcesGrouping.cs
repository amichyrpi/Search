using System.Text;
using System.Text.Json;

namespace Search.Core;

public sealed partial class Preferences
{
    [System.Text.Json.Serialization.JsonPropertyName("inspector.groupSources")]
    public bool GroupSourcesByAuthored { get; set; }
}

public static class DeveloperSourcesGrouping
{
    public sealed record Original(string Url, string Content);

    // Embedded source maps are untrusted metadata. Only display the content
    // already present in the map. A sources entry is never opened as a path.
    public static List<Original> InlineSources(string text, string scriptUrl)
    {
        const string marker = "sourceMappingURL=";
        var index = text.LastIndexOf(marker, StringComparison.Ordinal);
        if (index < 0 || !Uri.TryCreate(scriptUrl, UriKind.Absolute, out var script)) return [];
        var url = text[(index + marker.Length)..].Trim();
        if (url.EndsWith("*/", StringComparison.Ordinal)) url = url[..^2].TrimEnd();
        var comma = url.IndexOf(',');
        if (comma < 5 || url.Length > 512 * 1024 || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return [];
        try
        {
            var json = url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(url[(comma + 1)..])
                : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(url[(comma + 1)..]));
            using var map = JsonDocument.Parse(json);
            var root = map.RootElement;
            if (root.Integer("version") != 3 || root.Field("sources") is not { ValueKind: JsonValueKind.Array } names ||
                root.Field("sourcesContent") is not { ValueKind: JsonValueKind.Array } contents) return [];
            var prefix = root.Text("sourceRoot") ?? "";
            if (prefix.Length != 0 && !prefix.EndsWith('/')) prefix += "/";
            var originals = new List<Original>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var count = Math.Min(500, Math.Min(names.GetArrayLength(), contents.GetArrayLength()));
            for (var n = 0; n < count; n++)
            {
                if (names[n].ValueKind != JsonValueKind.String || contents[n].ValueKind != JsonValueKind.String) continue;
                var name = names[n].GetString()!;
                if (name.Length == 0 || prefix.Length + name.Length > 8192) continue;
                if (prefix.Length != 0 && !name.Contains("://", StringComparison.Ordinal)) name = prefix + name.TrimStart('/');
                if (!Uri.TryCreate(script, name, out var resolved) || !seen.Add(resolved.AbsoluteUri)) continue;
                originals.Add(new Original(resolved.AbsoluteUri, contents[n].GetString()!.Replace("\r\n", "\n").Replace('\r', '\n')));
            }
            return originals;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException) { return []; }
    }
}
