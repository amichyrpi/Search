using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public sealed partial class Preferences
{
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.performance.memory")]
    public bool InspectorPerformanceMemory { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("developerTools.performance.disableJavaScriptSamples")]
    public bool InspectorDisableJavaScriptSamples { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("developerTools.performance.dimThirdParties")]
    public bool InspectorDimThirdParties { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.performance.sidebar")]
    public bool InspectorPerformanceSidebar { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("developerTools.performance.flameChartNavigation")]
    public string InspectorFlameChartNavigation { get; set; } = "modern";
}

internal static class DeveloperFlameChartNavigation
{
    internal static (double Zoom, double Pan, double Scroll) Move(bool classic, double across, double up,
        bool control, bool shift)
    {
        if (control) return (up, 0, 0);
        return (classic, shift) switch
        {
            (false, true) when across == 0 => (0, up, 0),
            (false, _) => (0, across, up),
            (true, true) => (0, 0, up == 0 ? across : up),
            _ => (up, across, 0)
        };
    }
}

public sealed record DeveloperPerformanceEvent(string Type, string Title, double Start, double Duration,
    string Detail = "", int Depth = 0, double? HeapBytes = null)
{
    public DeveloperSourceLocation? Source { get; init; }
    internal IReadOnlyDictionary<string, string>? FindFields { get; init; }
    public double End => Start + Duration;
    public string Category => Type switch
    {
        "Resource" or "NetworkRequest" or "ParseHTML" or "Navigation" or "ResourceSendRequest" or
            "ResourceReceiveResponse" or "ResourceReceivedData" or "ResourceFinish" or "ParseAuthorStyleSheet" => "Loading",
        "Layout" or "RecalculateStyles" or "UpdateLayoutTree" or "RenderingFrame" or
            "ScheduleStyleRecalculation" or "InvalidateLayout" or "HitTest" or "LayoutShift" => "Rendering",
        "Paint" or "CompositeLayers" or "Rasterize" or "Composite" or "DecodeImage" or "Screenshot" => "Painting",
        "JavaScriptFrame" when Title is "(idle)" or "(program)" => "System",
        "JavaScriptFrame" or "FunctionCall" or "EvaluateScript" or "TimerFire" or "EventDispatch" or
            "TimerInstall" or "TimerRemove" or "RequestAnimationFrame" or "CancelAnimationFrame" or
            "FireAnimationFrame" or "ObserverCallback" or "ProbeSample" or "ConsoleProfile" or "Time" or
            "TimeEnd" or "XHRReadyStateChange" or "XHRLoad" or "GCEvent" => "Scripting",
        "Mark" or "Measure" or "PageTiming" or "TimeStamp" or "Annotation" => "Timings",
        _ => "System"
    };
    public string Activity => Detail.Length == 0 ? Title : $"{Title} — {Detail}";
    public override string ToString() => $"{Start,9:0.00} ms   {Duration,8:0.00} ms   {Activity}";
}

public static class DeveloperPerformanceFind
{
    public static IEnumerable<int> Matches(string input, IReadOnlyList<DeveloperPerformanceEvent> events,
        IReadOnlySet<int>? hidden = null)
    {
        var query = input.Trim();
        if (query.Length == 0) yield break;
        bool Found(string text) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
        var count = 0;
        for (var index = 0; index < events.Count; index++)
        {
            if (hidden?.Contains(index) == true) continue;
            var item = events[index];
            if (!Found(item.Title) && !Found(item.Detail) && !Found(item.Type) &&
                !(item.Source is { Url: var url } && Found(url)) &&
                !(item.FindFields?.Values.Any(Found) ?? false)) continue;
            yield return index;
            if (++count == 10_000) yield break;
        }
    }

    internal static PerformanceRange Reveal(PerformanceRange window, double duration, DeveloperPerformanceEvent item)
    {
        if (item.Duration > window.Span * .9)
        {
            var pad = Math.Max(12, item.Duration * .08);
            return new(Math.Max(0, item.Start - pad), Math.Min(duration, item.End + pad));
        }
        if (item.Start >= window.Start && item.End <= window.End) return window;
        var start = Math.Clamp(item.Start + (item.Duration - window.Span) / 2, 0, Math.Max(0, duration - window.Span));
        return new(start, Math.Min(duration, start + window.Span));
    }

    public static int Step(int current, int count, bool backwards) => count <= 0 ? -1 :
        current < 0 || current >= count ? backwards ? count - 1 : 0 : (current + (backwards ? -1 : 1) + count) % count;

    public static string Status(int current, int count) => count == 0 ? "No matches" : $"{current + 1:N0} of {count:N0}";
}

public static class DeveloperPerformanceThirdParties
{
    // Same display heuristic as the Performance insights panel. This grouping
    // is used only for chart styling and attribution, never for permissions.
    public static string? Site(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.Host.Length == 0) return null;
        var host = address.Host.TrimEnd('.').ToLowerInvariant();
        if (address.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return host;
        var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2 || labels.All(label => int.TryParse(label, out _))) return host;
        return string.Join(".", labels.TakeLast(labels[^1].Length == 2 && labels[^2].Length <= 3 ? 3 : 2));
    }

    public static HashSet<int> Dimmed(DeveloperPerformanceProfile profile)
    {
        var result = new HashSet<int>();
        if (profile.PageSite is not { } page) return result;
        var parents = new Stack<(int Depth, double End, bool ThirdParty)>();
        for (var index = 0; index < profile.Events.Length; index++)
        {
            var entry = profile.Events[index];
            if (entry.Type is "NetworkRequest" or "Resource" or "Navigation" or "PageTiming" or "Memory" or "Mark" or "Measure") continue;
            while (parents.TryPeek(out var top) && (top.Depth >= entry.Depth || top.End + .001 < entry.End))
                parents.Pop();
            var third = Site(entry.Detail) is { } site ? site != page : parents.TryPeek(out var parent) && parent.ThirdParty;
            if (third) result.Add(index);
            parents.Push((entry.Depth, entry.End, third));
        }
        return result;
    }
}

public readonly record struct PerformanceRange(double Start, double End)
{
    public double Span => End - Start;
}

public sealed record DeveloperPerformanceScreenshot(double Time, byte[] Data);

public sealed class DeveloperPerformanceScreenshots
{
    public const int Limit = 256, FrameBytes = 256 * 1024, TotalBytes = 8 * 1024 * 1024;
    private readonly List<DeveloperPerformanceScreenshot> frames = [];
    private int bytes;
    public IReadOnlyList<DeveloperPerformanceScreenshot> Frames => frames;
    public bool Full => frames.Count >= Limit || bytes >= TotalBytes;

    public static byte[]? Decode(string text)
    {
        if (text.Length > FrameBytes * 2) return null;
        var marker = text.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
        if (marker >= 0) text = text[(marker + 7)..];
        try
        {
            var data = Convert.FromBase64String(text);
            return data.Length <= FrameBytes && Supported(data) ? data : null;
        }
        catch (FormatException) { return null; }
    }

    private static bool Supported(ReadOnlySpan<byte> data) =>
        data is [0xff, 0xd8, 0xff, ..] or [137, 80, 78, 71, 13, 10, 26, 10, ..];

    public bool Add(double time, byte[] data)
    {
        if (Full || !double.IsFinite(time) || time < 0 || data.Length > FrameBytes ||
            data.Length > TotalBytes - bytes || !Supported(data)) return false;
        var index = frames.FindLastIndex(item => item.Time <= time);
        frames.Insert(index + 1, new(time, data));
        bytes += data.Length;
        return true;
    }

    public DeveloperPerformanceScreenshot? At(double time) => frames.FindLast(frame => frame.Time <= time)
        ?? (frames.Count > 0 && frames[0].Time - time < 1 ? frames[0] : null);

    // Each screen slot shows the most recent image at its right edge.
    public IEnumerable<(double X, DeveloperPerformanceScreenshot Shot)> Strip(double duration, double width, double slot)
    {
        if (frames.Count == 0 || duration <= 0 || width <= 0 || slot <= 0 ||
            !double.IsFinite(duration + width + slot)) yield break;
        var index = 0;
        for (var i = 0; i < 4096 && i * slot < width; i++)
        {
            var time = ((i + 1) * slot) / width * duration;
            while (index + 1 < frames.Count && frames[index + 1].Time <= time) index++;
            if (frames[index].Time <= time) yield return (i * slot, frames[index]);
        }
    }
}

public static class DeveloperPerformanceRuler
{
    public static double Step(double span, double width, double spacing = 80)
    {
        var least = span * spacing / width;
        if (least <= 0 || !double.IsFinite(least)) return 1;
        var power = Math.Pow(10, Math.Floor(Math.Log10(least)));
        foreach (var multiple in new[] { 1, 2, 5, 10 })
            if (power * multiple >= least) return power * multiple;
        return power * 10;
    }

    public static IEnumerable<double> Ticks(PerformanceRange range, double width)
    {
        var step = Step(range.Span, width);
        var tick = Math.Ceiling(range.Start / step) * step;
        for (var index = 0; index < 500 && tick <= range.End; index++, tick += step) yield return tick;
    }

    public static string Label(double milliseconds)
    {
        var value = Math.Abs(milliseconds);
        if (value == 0) return "0 ms";
        if (value < 1) return (milliseconds * 1000).ToString("F0", CultureInfo.InvariantCulture) + " µs";
        if (value < 1000) return milliseconds.ToString(value < 10 ? "0.#" : "F0", CultureInfo.InvariantCulture) + " ms";
        return (milliseconds / 1000).ToString("0.##", CultureInfo.InvariantCulture) + " s";
    }
}

public sealed record DeveloperPerformanceAnnotation(Guid Id, string Label, PerformanceRange Range,
    DeveloperPerformanceAnnotation.Anchor? From = null, DeveloperPerformanceAnnotation.Anchor? To = null)
{
    public sealed record Anchor(string Name, double Start, double End)
    {
        public static Anchor At(DeveloperPerformanceEvent entry) => new(entry.Title, entry.Start, entry.End);

        public int Find(DeveloperPerformanceEvent[] events) => Array.FindIndex(events, entry => entry.Title == Name &&
            Math.Abs(entry.Start - Start) <= .001 && Math.Abs(entry.End - End) <= .001);
    }

    public static DeveloperPerformanceAnnotation Link(DeveloperPerformanceEvent from, DeveloperPerformanceEvent to) =>
        new(Guid.NewGuid(), DeveloperPerformanceProfile.Short(from.Title + " → " + to.Title, 120),
            new(Math.Min(from.Start, to.Start), Math.Max(from.End, to.End)), Anchor.At(from), Anchor.At(to));

    public override string ToString() => $"{Range.Start:N2}–{Range.End:N2} ms   {Label}";
}

// Keep only timings and sanitized addresses, independently of whether
// the Network panel is recording, cleared, or following a redirect.
public sealed class DeveloperPerformanceTraffic
{
    private sealed class Request(double start, double timestamp, string title, string url)
    {
        internal readonly double Start = start, Timestamp = timestamp;
        internal readonly string Title = title, Url = url;
        internal double? End;
        internal string Result = "";
    }

    private readonly Dictionary<string, Request> active = [];
    private readonly List<Request> requests = [];

    public void Apply(string name, JsonElement message, double elapsed)
    {
        if (name is not ("Network.requestWillBeSent" or "Network.responseReceived" or "Network.loadingFinished" or "Network.loadingFailed"))
            return;
        var id = DeveloperPerformanceProfile.Text(message, "requestId");
        var timestamp = DeveloperPerformanceProfile.Number(message, "timestamp", -1);
        if (id.Length == 0 || timestamp < 0) return;
        if (active.TryGetValue(id, out var current))
        {
            if (name == "Network.responseReceived")
            {
                if (message.TryGetProperty("response", out var response))
                    current.Result = DeveloperPerformanceProfile.Number(response, "status").ToString(CultureInfo.InvariantCulture);
                return;
            }
            if (name == "Network.loadingFailed") current.Result = "failed";
            if (name == "Network.requestWillBeSent") current.Result = "redirect";
            current.End = current.Start + Math.Max(0, timestamp - current.Timestamp) * 1000;
            active.Remove(id);
        }
        if (name != "Network.requestWillBeSent" || requests.Count == 2000 ||
            !message.TryGetProperty("request", out var request)) return;
        var url = DeveloperPerformanceProfile.Url(DeveloperPerformanceProfile.Text(request, "url"));
        if (url.Length == 0) return;
        var type = DeveloperPerformanceProfile.Text(message, "type");
        var next = new Request(elapsed, timestamp, type.Length == 0 ? "Resource" : type, url);
        active[id] = next;
        requests.Add(next);
    }

    public IEnumerable<DeveloperPerformanceEvent> Events(double duration)
    {
        foreach (var request in requests)
        {
            if (request.Start > duration) continue;
            var status = request.Result.Length == 0 ? "" : " · " + request.Result;
            yield return new("NetworkRequest", request.Title + status, request.Start,
                Math.Min(duration, request.End ?? duration) - request.Start, request.Url);
        }
    }
}

public sealed class DeveloperPerformanceBreadcrumbs(double duration)
{
    private readonly List<PerformanceRange> ranges = [new(0, duration)];
    public IReadOnlyList<PerformanceRange> Ranges => ranges;
    public int Active { get; private set; }
    public PerformanceRange Current => ranges[Active];
    public string Label(int index)
    {
        if (index < 0 || index >= ranges.Count) return "";
        var span = DeveloperPerformanceRuler.Label(ranges[index].Span);
        return index == 0 ? $"Full range ({span})" : span;
    }

    public void Reset(double fullDuration)
    {
        ranges.Clear();
        ranges.Add(new(0, fullDuration));
        Active = 0;
    }
    public void Select(int index)
    {
        if (index >= 0 && index < ranges.Count) Active = index;
    }

    public void Push(PerformanceRange next)
    {
        if (!double.IsFinite(next.Start) || !double.IsFinite(next.End) || next.Span <= 0) return;
        while (Active > 0 && !Contains(Current)) Active--;
        ranges.RemoveRange(Active + 1, ranges.Count - Active - 1);
        if (!Contains(Current) || Math.Abs(Current.Start - next.Start) <= .0001 && Math.Abs(Current.End - next.End) <= .0001) return;
        Active++;
        ranges.Add(next);
        bool Contains(PerformanceRange outer) => next.Start >= outer.Start - .0001 && next.End <= outer.End + .0001;
    }
}

public sealed class DeveloperPerformanceProfile
{
    public const int Limit = 20_000;
    private const double MaxTime = 86_400_000;
    public DeveloperPerformanceEvent[] Events { get; }
    internal DeveloperPerformanceHides Hides { get; }
    public Dictionary<string, double> Metrics { get; }
    public double Duration { get; }
    public string Label { get; }
    public string? PageSite { get; }
    public DeveloperPerformanceScreenshots Screenshots { get; }
    public List<DeveloperPerformanceAnnotation> Annotations { get; } = [];
    public override string ToString() => $"{Label} · {Duration:N0} ms";

    public DeveloperPerformanceProfile(IEnumerable<DeveloperPerformanceEvent> events, double duration, string label,
        Dictionary<string, double>? metrics = null, DeveloperPerformanceScreenshots? screenshots = null,
        string? pageAddress = null)
    {
        Screenshots = screenshots ?? new();
        Events = events.Where(item => item.Start is >= 0 and <= MaxTime && item.Duration >= 0 && item.End <= MaxTime)
            .Take(Limit).OrderBy(item => item.Start).ThenBy(item => item.Depth).ToArray();
        Hides = new(Events);
        if (Events.Length == 0 && Screenshots.Frames.Count == 0) throw new InvalidDataException("The profile has no events to show.");
        Duration = Math.Max(Events.Length == 0 ? 0 : Events.Max(item => item.End), duration is > 0 and <= MaxTime ? duration : 0);
        Duration = Math.Max(Duration, Screenshots.Frames.LastOrDefault()?.Time ?? 0);
        Duration = Math.Max(Duration, .001);
        Label = label;
        PageSite = DeveloperPerformanceThirdParties.Site(pageAddress) ??
            DeveloperPerformanceThirdParties.Site(Events.FirstOrDefault(entry => entry.Type == "NetworkRequest" &&
                entry.Title.StartsWith("Document", StringComparison.Ordinal))?.Detail);
        Metrics = metrics ?? [];
    }

    public sealed record Activity(string Name, double Self, double Total, int Count)
    {
        public override string ToString() => $"{Self,8:0.00} ms self    {Total,8:0.00} ms total    ×{Count}    {Name}";
    }

    // Subtract only direct child frames. Timings and resources can overlap
    // JavaScript activity and must not be billed to a JavaScript caller.
    public IEnumerable<Activity> Activities(bool bottomUp, PerformanceRange? window = null)
    {
        var range = window ?? new PerformanceRange(0, Duration);
        var frames = Events.Select((item, index) => (item, index)).Where(entry =>
            !Hides.Hidden.Contains(entry.index) && entry.item.Duration > 0 && entry.item.End > range.Start &&
            entry.item.Start < range.End && entry.item.Type is not ("Navigation" or "RecordingBounds" or
                "Resource" or "NetworkRequest" or "Measure" or "Annotation"))
            .Select(entry => entry.item with {
                Start = Math.Max(entry.item.Start, range.Start),
                Duration = Math.Min(entry.item.End, range.End) - Math.Max(entry.item.Start, range.Start),
                Depth = Hides.Depths[entry.index]
            }).ToArray();
        var children = new double[frames.Length];
        var stack = new Stack<int>();
        var paths = new string[frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            while (stack.Count > 0 && (frames[stack.Peek()].Depth >= frame.Depth ||
                frames[stack.Peek()].End + .001 < frame.End)) stack.Pop();
            if (stack.TryPeek(out var parent)) children[parent] += frame.Duration;
            paths[i] = bottomUp ? frame.Activity : stack.Count == 0 ? frame.Title :
                Short(paths[stack.Peek()] + " › " + frame.Title, 512);
            stack.Push(i);
        }
        var groups = Enumerable.Range(0, frames.Length).GroupBy(i => paths[i]).Select(group =>
            new Activity(group.Key, group.Sum(i => Math.Max(0, frames[i].Duration - children[i])),
                group.Sum(i => frames[i].Duration), group.Count()));
        return bottomUp ? groups.OrderByDescending(row => row.Self) : groups.OrderByDescending(row => row.Total);
    }

    // CDP timestamps and timeDeltas are microseconds. Build a frame for each
    // continuous stretch of the same stack, retaining nested calls.
    public static List<DeveloperPerformanceEvent> Samples(JsonElement profile)
    {
        var result = new List<DeveloperPerformanceEvent>();
        var functions = new Dictionary<int, (string Name, string Detail, DeveloperSourceLocation? Source)>();
        var parents = new Dictionary<int, int>();
        if (!profile.TryGetProperty("nodes", out var nodes) || !profile.TryGetProperty("samples", out var samples) ||
            !profile.TryGetProperty("timeDeltas", out var deltas)) return result;
        foreach (var node in nodes.EnumerateArray().Take(100_000))
        {
            var id = node.GetProperty("id").GetInt32();
            var frame = node.GetProperty("callFrame");
            var url = Url(Text(frame, "url"));
            var line = Number(frame, "lineNumber", -1);
            functions[id] = (Text(frame, "functionName") is { Length: > 0 } name ? name : "(anonymous)",
                url != "" && line >= 0 ? $"{url}:{line + 1}" : url,
                DeveloperSourceLocation.FromEvent("JavaScriptFrame", frame, zeroBased: true));
            if (node.TryGetProperty("children", out var children))
                foreach (var child in children.EnumerateArray()) parents[child.GetInt32()] = id;
        }
        var timing = deltas.EnumerateArray().Take(250_000).Select(item => Math.Max(0, item.GetDouble() / 1000)).ToArray();
        var end = (Number(profile, "endTime") - Number(profile, "startTime")) / 1000;
        var active = new List<(int Id, int Index)>();
        var stack = new List<int>();
        var elapsed = 0d;
        var sample = 0;
        foreach (var item in samples.EnumerateArray())
        {
            if (sample >= timing.Length || result.Count >= 10_000) break;
            elapsed += timing[sample++];
            var finish = sample < timing.Length ? elapsed + timing[sample] : Math.Max(elapsed, end);
            var id = item.GetInt32();
            stack.Clear();
            while (stack.Count < 64 && functions.TryGetValue(id, out var function) && function.Name != "(root)")
            {
                stack.Add(id);
                if (!parents.TryGetValue(id, out id)) break;
            }
            stack.Reverse();
            var depth = 0;
            while (depth < active.Count && depth < stack.Count && active[depth].Id == stack[depth])
            {
                var index = active[depth++].Index;
                var entry = result[index];
                result[index] = entry with { Duration = finish - entry.Start };
            }
            if (depth < active.Count) active.RemoveRange(depth, active.Count - depth);
            for (; depth < stack.Count && result.Count < 10_000; depth++)
            {
                var frame = functions[stack[depth]];
                active.Add((stack[depth], result.Count));
                result.Add(new("JavaScriptFrame", frame.Name, elapsed, finish - elapsed, frame.Detail, depth) { Source = frame.Source });
            }
        }
        return result;
    }

    public static string Short(string value, int limit = 512) => value.Length > limit ? value[..limit] : value;

    public static string Url(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "";
        return uri.Scheme switch
        {
            "http" or "https" => Short(uri.Scheme + "://" + uri.Authority + uri.AbsolutePath),
            "file" => Path.GetFileName(uri.LocalPath),
            _ => ""
        };
    }

    internal static string Text(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? Short(item.GetString()!) : "";

    internal static double Number(JsonElement obj, string key, double fallback = 0) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var value) && double.IsFinite(value) ? value : fallback;
}

public sealed class DeveloperPerformanceHistory
{
    private readonly List<DeveloperPerformanceProfile> entries = [];
    public IReadOnlyList<DeveloperPerformanceProfile> Entries => entries;
    public void Add(DeveloperPerformanceProfile profile)
    {
        if (entries.Contains(profile)) return;
        entries.Insert(0, profile);
        if (entries.Count > 5) entries.RemoveAt(5);
    }
    public void Clear() => entries.Clear();
}
