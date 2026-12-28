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
    public const int MapByteLimit = 64 << 20;
    public const int OriginalLimit = 10_000;
    private const int SegmentLimit = 4_000_000;
    public sealed record Original(string Url, string? Content, bool Ignored = false);
    public readonly record struct Position(int Line, int Column, int Source, int OriginalLine, int OriginalColumn);

    public static List<Original> InlineSources(string text, string scriptUrl)
    {
        if (Reference(text) is not { } address || !address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return [];
        try { return ReadMap(Decode(address), scriptUrl).Where(source => source.Content != null).ToList(); }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or InvalidDataException)
        { return []; }
    }

    public static string? Reference(string text)
    {
        const string marker = "sourceMappingURL=";
        var end = text.Length;
        while (end > 0)
        {
            var index = text.AsSpan(0, end).LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0) break;
            end = index;
            while (index > 0 && text[index - 1] is ' ' or '\t') index--;
            if (index < 3 || text.AsSpan(index - 3, 3) is not ("//#" or "//@" or "/*#" or "/*@")) continue;
            var url = text.AsSpan(end + marker.Length).TrimStart();
            var newline = url.IndexOfAny('\n', '\r');
            if (newline >= 0) url = url[..newline];
            if (text[index - 2] == '*' && url.IndexOf("*/") is var close && close >= 0) url = url[..close];
            url = url.TrimEnd();
            return url.Length is > 0 and <= MapByteLimit ? url.ToString() : null;
        }
        return null;
    }

    public static byte[] Decode(string url)
    {
        var comma = url.IndexOf(',');
        if (comma < 5 || url.Length > MapByteLimit || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid source map data URL.");
        return url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
            ? Convert.FromBase64String(url[(comma + 1)..])
            : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(url[(comma + 1)..]));
    }

    // The usual large map is an ASCII base64 comment in a UTF-8 script.
    // Decode the response buffer in place to avoid duplicating a multi-MB
    // script into a JSON DOM, managed UTF-16 text and base64 substrings.
    public static ReadOnlyMemory<byte> InlineMapBytes(Memory<byte> script)
    {
        var buffer = script.Span;
        var marker = "sourceMappingURL="u8;
        var at = buffer.LastIndexOf(marker);
        if (at < 3) return default;
        var start = at;
        while (start > 0 && buffer[start - 1] is 32 or 9) start--;
        if (start < 3 || buffer[start - 3] != '/' || buffer[start - 2] is not (47 or 42) ||
            buffer[start - 1] is not (35 or 64)) return default;
        var value = buffer[(at + marker.Length)..];
        var comma = value.IndexOf((byte)',');
        if (comma is < 5 or > 256 || !value.StartsWith("data:"u8) || !value[..comma].EndsWith(";base64"u8)) return default;
        var payload = value[(comma + 1)..];
        var end = payload.IndexOfAny((byte)'\n', (byte)'\r');
        if (end >= 0) payload = payload[..end];
        if (buffer[start - 2] == '*' && payload.IndexOf("*/"u8) is var close && close >= 0) payload = payload[..close];
        if (payload.Length > MapByteLimit || System.Buffers.Text.Base64.DecodeFromUtf8InPlace(payload, out var length) !=
            System.Buffers.OperationStatus.Done) throw Invalid();
        return script.Slice(at + marker.Length + comma + 1, length);
    }

    // A map may refer to a sibling map only on the inspected page's own
    // origin. Names inside a map are labels, never file paths or requests.
    public static Uri? ExternalMap(string page, string script, string reference)
    {
        if (reference.Length is 0 or > 8192 || !Uri.TryCreate(page, UriKind.Absolute, out var document) ||
            !Uri.TryCreate(script, UriKind.Absolute, out var source) || !Uri.TryCreate(source, reference, out var map) ||
            map.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(map.UserInfo) ||
            !string.IsNullOrEmpty(source.UserInfo) || !string.IsNullOrEmpty(document.UserInfo) ||
            !(map.AbsolutePath.EndsWith(".map", StringComparison.OrdinalIgnoreCase) ||
              map.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))) return null;
        var origin = map.GetLeftPart(UriPartial.Authority);
        return origin == source.GetLeftPart(UriPartial.Authority) && origin == document.GetLeftPart(UriPartial.Authority)
            ? map : null;
    }

    public static List<Original> ReadMap(ReadOnlyMemory<byte> data, string address,
        Action<Position>? collect = null, CancellationToken token = default, DeveloperSourceLinks? links = null)
    {
        if (data.Length > MapByteLimit || !Uri.TryCreate(address, UriKind.Absolute, out var baseUrl))
            throw new InvalidDataException("Source map exceeds the limit or has no base address.");
        token.ThrowIfCancellationRequested();
        if (data.Span.StartsWith(")]}"u8)) data = data[(data.Span.IndexOf((byte)'\n') + 1)..];
        using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 24 });
        var originals = new List<Original>();
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var remaining = SegmentLimit;
        var sourceBudget = OriginalLimit;
        var sectionBudget = 4096;
        var urlBudget = 4 << 20;
        Add(document.RootElement, 0, 0, 0);
        links?.Finish(originals);
        return originals;

        void Add(JsonElement map, int line, int column, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (map.ValueKind != JsonValueKind.Object || map.Integer("version") != 3 || depth > 4 || --sectionBudget < 0)
                throw Invalid();
            if (map.TryGetProperty("sections", out var sections))
            {
                if (sections.ValueKind != JsonValueKind.Array) throw Invalid();
                foreach (var section in sections.EnumerateArray())
                {
                    if (section.ValueKind != JsonValueKind.Object || !section.TryGetProperty("map", out var inner)) continue;
                    var offset = section.Field("offset");
                    var y = Coordinate(offset, "line");
                    var x = Coordinate(offset, "column");
                    Add(inner, Plus(line, y), y == 0 ? Plus(column, x) : x, depth + 1);
                }
                return;
            }
            var prefix = map.Text("sourceRoot") ?? "";
            if (prefix.Length > 8192) throw Invalid();
            if (prefix.Length != 0 && !prefix.EndsWith('/')) prefix += "/";
            var contents = map.Field("sourcesContent");
            var values = contents.ValueKind == JsonValueKind.Array ? contents.EnumerateArray() : default;
            var names = map.Field("sources");
            var count = names.ValueKind == JsonValueKind.Array ? names.GetArrayLength() : 0;
            if ((sourceBudget -= count) < 0) throw Invalid();
            var local = new int[count];
            Array.Fill(local, -1);
            if (count > 0)
            {
                var i = -1;
                foreach (var item in names.EnumerateArray())
                {
                    i++;
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var content = contents.ValueKind == JsonValueKind.Array && values.MoveNext() &&
                        values.Current.ValueKind == JsonValueKind.String ? values.Current.GetString() : null;
                    if (item.ValueKind != JsonValueKind.String) continue;
                    var name = item.GetString()!;
                    if (name.Length == 0 || prefix.Length + name.Length > 8192) continue;
                    if (prefix.Length != 0 && !name.Contains("://", StringComparison.Ordinal)) name = prefix + name.TrimStart('/');
                    if (!Uri.TryCreate(baseUrl, name, out var resolved) || resolved.AbsoluteUri.Length > 8192 ||
                        resolved.AbsolutePath.Count(c => c == '/') > 48) continue;
                    var url = resolved.AbsoluteUri;
                    if ((urlBudget -= url.Length) < 0) throw Invalid();
                    content = content?.Replace("\r\n", "\n").Replace('\r', '\n');
                    if (!indices.TryGetValue(url, out var index))
                    {
                        indices[url] = index = originals.Count;
                        originals.Add(new(url, content));
                    }
                    else if (originals[index].Content == null && content != null)
                        originals[index] = originals[index] with { Content = content };
                    local[i] = index;
                }
            }
            var ignore = map.Field("ignoreList");
            if (ignore.ValueKind != JsonValueKind.Array) ignore = map.Field("x_google_ignoreList");
            if (ignore.ValueKind == JsonValueKind.Array)
                foreach (var member in ignore.EnumerateArray().Take(OriginalLimit))
                    if (member.ValueKind == JsonValueKind.Number && member.TryGetInt32(out var id) &&
                        id >= 0 && id < local.Length && local[id] >= 0)
                        originals[local[id]] = originals[local[id]] with { Ignored = true };
            if (map.Text("mappings") is { } mappings)
            {
                Action<Position>? sink = collect;
                if (links != null && links.Accepts(mappings.Length)) sink = links.Add;
                ReadMappings(mappings, line, column, local, sink, ref remaining, token);
            }
        }
    }

    private static int Coordinate(JsonElement offset, string key)
    {
        if (offset.ValueKind != JsonValueKind.Object || !offset.TryGetProperty(key, out var value)) return 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0
            ? number : throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid or oversized source map.");

    private static int Plus(int start, int delta)
    {
        var result = (long)start + delta;
        return result is >= 0 and <= int.MaxValue ? (int)result : throw Invalid();
    }

    // Validate signed base64 VLQs and every cumulative position before
    // publishing any authored files. Never allocate a list per segment.
    private static void ReadMappings(string text, int baseLine, int baseColumn, int[] indices,
        Action<Position>? collect, ref int remaining, CancellationToken token)
    {
        Span<int> fields = stackalloc int[5];
        int count = 0, line = 0, column = 0, source = 0, originalLine = 0, originalColumn = 0, name = 0, shift = 0;
        uint value = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            var c = i == text.Length ? ',' : text[i];
            if (c is ',' or ';')
            {
                if (shift != 0 || --remaining < 0) throw Invalid();
                if (count is 1 or 4 or 5)
                {
                    column = Plus(column, fields[0]);
                    var mappedColumn = line == 0 ? Plus(column, baseColumn) : column;
                    var mappedLine = Plus(line, baseLine);
                    if (count >= 4)
                    {
                        source = Plus(source, fields[1]);
                        originalLine = Plus(originalLine, fields[2]);
                        originalColumn = Plus(originalColumn, fields[3]);
                        if (count == 5) name = Plus(name, fields[4]);
                    }
                    if (collect != null && (count == 1 || source < indices.Length && indices[source] >= 0))
                        collect(new(mappedLine, mappedColumn, count == 1 ? -1 : indices[source], originalLine, originalColumn));
                }
                if (c == ';') { line++; column = 0; }
                count = 0;
                continue;
            }
            var digit = c switch
            {
                >= 'A' and <= 'Z' => c - 'A',
                >= 'a' and <= 'z' => c - 'a' + 26,
                >= '0' and <= '9' => c - '0' + 52,
                '+' => 62, '/' => 63, _ => -1
            };
            if (digit < 0 || shift > 30 || shift == 30 && digit > 3) throw Invalid();
            value |= (uint)(digit & 31) << shift;
            if ((digit & 32) != 0) { shift += 5; continue; }
            if (count >= fields.Length) throw Invalid();
            fields[count++] = (value & 1) == 0 ? (int)(value >> 1) : -(int)(value >> 1);
            shift = 0;
            value = 0;
        }
    }
}

public sealed record DeveloperSourceLocation(string Url, int? Line, int? Column, bool Ignored = false)
{
    public static bool HasSource(string? url) => !string.IsNullOrWhiteSpace(url) && url is not ("[native code]" or "undefined");

    public static DeveloperSourceLocation? FromEvent(string type, JsonElement data, bool zeroBased = false)
    {
        if (type is not ("FunctionCall" or "EvaluateScript" or "JavaScriptFrame")) return null;
        var call = type == "FunctionCall";
        var address = (call ? data.Text("scriptName") : null) ?? data.Text("url");
        if (!HasSource(address)) return null;
        int? Coordinate(string key, string alternate)
        {
            var field = call && data.Field(alternate).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                ? data.Field(alternate) : data.Field(key);
            if (field.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
                !int.TryParse(field.ToString(), out var number)) return null;
            return zeroBased ? number is >= 0 and < int.MaxValue ? number + 1 : null : number > 0 ? number : null;
        }
        var url = DeveloperPerformanceProfile.Url(address!);
        if (url.Length == 0 && address!.Length <= 512 && !address.Contains(':') && !address.Contains('/') &&
            !address.Contains('\\') && !address.Contains('?') && !address.Contains('#')) url = address;
        return url.Length == 0 ? null : new(url, Coordinate("lineNumber", "scriptLine"), Coordinate("columnNumber", "scriptColumn"));
    }
}

public sealed class DeveloperSourceLinks(int limit = 100_000)
{
    private readonly List<DeveloperSourcesGrouping.Position> pending = [];
    private DeveloperSourcesGrouping.Position[] positions = [];
    private IReadOnlyList<DeveloperSourcesGrouping.Original> sources = [];
    private bool exceeded;
    public int Count => positions.Length;

    internal bool Accepts(int length)
    {
        if (length > 1_000_000 || limit <= 0) exceeded = true;
        return !exceeded;
    }

    internal void Add(DeveloperSourcesGrouping.Position item)
    {
        if (pending.Count >= limit) exceeded = true;
        if (!exceeded) pending.Add(item);
    }

    internal void Finish(IReadOnlyList<DeveloperSourcesGrouping.Original> originals)
    {
        if (!exceeded)
        {
            positions = pending.OrderBy(item => item.Line).ThenBy(item => item.Column).ToArray();
            sources = originals;
        }
        pending.Clear();
        pending.TrimExcess();
    }

    // Both ends of the UI link are one-based. A position before the first
    // segment uses that segment only when it belongs to the same line.
    public DeveloperSourceLocation Linked(DeveloperSourceLocation generated)
    {
        if (generated.Line is not > 0 || positions.Length == 0) return generated;
        var line = generated.Line.Value - 1;
        var column = Math.Max(1, generated.Column ?? 1) - 1;
        int low = 0, high = positions.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            var item = positions[middle];
            if (item.Line < line || item.Line == line && item.Column <= column) low = middle + 1;
            else high = middle;
        }
        var index = low > 0 && positions[low - 1].Line == line ? low - 1 : low;
        if (index >= positions.Length || positions[index].Line != line) return generated;
        var hit = positions[index];
        if (hit.Source < 0 || hit.Source >= sources.Count ||
            hit.OriginalLine == int.MaxValue || hit.OriginalColumn == int.MaxValue) return generated;
        var original = sources[hit.Source];
        return original.Content == null ? generated with { Ignored = original.Ignored } :
            new(original.Url, hit.OriginalLine + 1, hit.OriginalColumn + 1, original.Ignored);
    }
}

public static class DeveloperIgnoredFrames
{
    public static (IReadOnlyList<T> Frames, int Hidden) Filter<T>(IReadOnlyList<T> frames,
        Func<T, bool> ignored, Func<T, bool>? boundary = null)
    {
        var shown = new List<T>();
        var pending = -1;
        var hidden = 0;
        for (var index = 0; index < frames.Count; index++)
        {
            if (boundary?.Invoke(frames[index]) == true)
            {
                if (shown.Count > 0) pending = index;
                continue;
            }
            if (ignored(frames[index])) { hidden++; continue; }
            if (pending != -1) shown.Add(frames[pending]);
            pending = -1;
            shown.Add(frames[index]);
        }
        return shown.Count > 0 && hidden > 0 ? (shown, hidden) : (frames, 0);
    }

    public static string ToggleTitle(int count, bool showing) => showing ? "Show less" :
        count == 1 ? "Show 1 more frame" : $"Show {count} more frames";
}
