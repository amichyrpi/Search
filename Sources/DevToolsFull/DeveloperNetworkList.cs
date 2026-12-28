using System.Text.Json;

namespace Search.Core;

public enum NetworkMove { Up, Down, PageUp, PageDown, Home, End }

public static class DeveloperNetworkKeyboard
{
    public static int Index(NetworkMove move, int index, int count, int page)
    {
        if (count < 1) return -1;
        if (index < 0 || index >= count)
            return move is NetworkMove.Up or NetworkMove.PageUp or NetworkMove.End ? count - 1 : 0;
        var step = Math.Clamp(page, 1, count);
        return move switch
        {
            NetworkMove.Up => Math.Max(0, index - 1),
            NetworkMove.Down => Math.Min(count - 1, index + 1),
            NetworkMove.PageUp => Math.Max(0, index - step),
            NetworkMove.PageDown => Math.Min(count - 1, index + step),
            NetworkMove.Home => 0,
            _ => count - 1
        };
    }
}

public sealed class DeveloperNetworkInitiators
{
    private readonly Dictionary<string, string?> parents = new(StringComparer.Ordinal);
    private readonly DeveloperNetworkRequest[] requests;

    public DeveloperNetworkInitiators(IEnumerable<DeveloperNetworkRequest> requests)
    {
        this.requests = requests.ToArray();
        foreach (var request in this.requests) parents.TryAdd(request.Url, request.InitiatorUrl);
    }

    private IEnumerable<string> Parents(DeveloperNetworkRequest request)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var url = request.InitiatorUrl; url != null && url != request.Url && seen.Count < 10 && seen.Add(url);
            url = parents.GetValueOrDefault(url))
            yield return url;
    }

    public IEnumerable<(string Url, int Depth, bool Current)> Chain(DeveloperNetworkRequest request)
    {
        var depth = 0;
        foreach (var url in Parents(request).Reverse()) yield return (url, depth++, false);
        yield return (request.Url, depth, true);
        foreach (var child in requests.Where(r => r != request && r.InitiatorUrl == request.Url).Take(100))
            yield return (child.Url, depth + 1, false);
    }

    public (HashSet<DeveloperNetworkRequest> Ancestors, HashSet<DeveloperNetworkRequest> Descendants)
        Graph(DeveloperNetworkRequest request)
    {
        var urls = Parents(request).ToHashSet(StringComparer.Ordinal);
        var ancestors = new HashSet<DeveloperNetworkRequest>();
        var descendants = new HashSet<DeveloperNetworkRequest>();
        foreach (var other in requests)
        {
            if (other == request) continue;
            if (urls.Contains(other.Url)) ancestors.Add(other);
            else if (Parents(other).Contains(request.Url)) descendants.Add(other);
        }
        return (ancestors, descendants);
    }
}

public sealed record NetworkFrame(string Id, string? Parent, string Url, string Name);
public sealed record NetworkGroup(string Id, string Title, int Count, bool Expanded);
public sealed record NetworkEntry(DeveloperNetworkRequest Request, NetworkGroup? Group = null);

public static class DeveloperNetworkFrameGroups
{
    public static IReadOnlyList<NetworkFrame> Read(JsonElement tree)
    {
        var frames = new List<NetworkFrame>();
        Visit(tree, null);
        return frames;

        void Visit(JsonElement node, string? parent)
        {
            var frame = node.Field("frame");
            if (frames.Count >= 200 || frame.Text("id") is not { Length: > 0 } id) return;
            frames.Add(new(id, parent, frame.Text("url") ?? "", frame.Text("name") ?? ""));
            if (node.Field("childFrames") is { ValueKind: JsonValueKind.Array } children)
                foreach (var child in children.EnumerateArray()) Visit(child, id);
        }
    }

    public static string? Main(IEnumerable<NetworkFrame> frames, IEnumerable<DeveloperNetworkRequest> requests) =>
        frames.FirstOrDefault(frame => frame.Parent == null)?.Id ??
        requests.FirstOrDefault(row => row.Type == "Document" && row.FrameId != null)?.FrameId ??
        requests.FirstOrDefault(row => row.FrameId != null)?.FrameId;

    public static IEnumerable<NetworkEntry> Entries(IReadOnlyList<DeveloperNetworkRequest> rows,
        IReadOnlyList<NetworkFrame> frames, string? main, IReadOnlySet<string> expanded)
    {
        var groups = rows.Where(r => r.FrameId != null && r.FrameId != main).ToLookup(r => r.FrameId!);
        var placed = new HashSet<string>();
        foreach (var row in rows)
        {
            if (row.FrameId is not string id || id == main)
            {
                yield return new(row);
                continue;
            }
            if (!placed.Add(id)) continue;
            var group = groups[id];
            var frame = frames.FirstOrDefault(f => f.Id == id);
            var title = frame?.Name is { Length: > 0 } name ? name : frame?.Url is { Length: > 0 } url ? url :
                group.FirstOrDefault(r => r.Type == "Document")?.Url ??
                group.Select(r => r.DocumentUrl).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? id;
            yield return new(row, new(id, title, group.Count(), expanded.Contains(id)));
            if (expanded.Contains(id))
                foreach (var request in group) yield return new(request);
        }
    }
}
