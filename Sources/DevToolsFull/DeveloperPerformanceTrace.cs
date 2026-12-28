using System.Text.Json;
using static Search.Core.DeveloperPerformanceProfile;

namespace Search.Core;

public static class DeveloperPerformanceTrace
{
    public const int ByteLimit = 32 * 1024 * 1024;
    private static readonly string[] FindFieldNames = ["url", "scriptName", "name", "functionName", "type", "message"];

    public static byte[] Export(DeveloperPerformanceProfile profile)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            Header("process_name", "Renderer");
            Header("thread_name", "CrRendererMain");
            JsonSerializer.Serialize(json, new { name = "TracingStartedInBrowser", ph = "I", s = "t",
                cat = "disabled-by-default-devtools.timeline", pid = 1, tid = 1, ts = 0,
                args = new { data = new { frameTreeNodeId = 1, persistentIds = true,
                    frames = new[] { new { frame = "search-main-frame", url = "", name = "", processId = 1 } } } } });
            JsonSerializer.Serialize(json, new { name = "SearchRecording", ph = "M", cat = "__metadata", pid = 1, tid = 1, ts = 0,
                args = new { duration = profile.Duration, metrics = profile.Metrics, site = profile.PageSite } });
            foreach (var item in profile.Events)
            {
                JsonSerializer.Serialize(json, new
                {
                    name = item.Type switch { "RecalculateStyles" => "UpdateLayoutTree", "Composite" => "CompositeLayers",
                        "GCEvent" => "MajorGC", _ => item.Type }, ph = "X", cat = "devtools.timeline", pid = 1, tid = 1,
                    ts = item.Start * 1000, dur = item.Duration * 1000,
                    args = new { data = new { name = item.Title, detail = item.Detail, url = item.Source?.Url,
                            lineNumber = item.Source?.Line, columnNumber = item.Source?.Column },
                        search = new { type = item.Type, depth = item.Depth, heap = item.HeapBytes, find = item.FindFields } }
                });
                if (json.BytesCommitted + json.BytesPending > ByteLimit) throw new InvalidDataException("Profile exceeds 32 MiB.");
            }
            foreach (var shot in profile.Screenshots.Frames)
            {
                JsonSerializer.Serialize(json, new
                {
                    name = "Screenshot", cat = "disabled-by-default-devtools.screenshot", ph = "O", id = "0x1",
                    pid = 1, tid = 1, ts = shot.Time * 1000, args = new { snapshot = shot.Data }
                });
            }
            foreach (var note in profile.Annotations.Take(256))
            {
                JsonSerializer.Serialize(json, new
                {
                    name = "SearchAnnotation", ph = "X", cat = "search.annotation", pid = 1, tid = 1,
                    ts = note.Range.Start * 1000, dur = note.Range.Span * 1000,
                    args = new { id = note.Id, label = note.Label, linkFrom = Link(note.From), linkTo = Link(note.To) }
                });
            }
            json.WriteEndArray();
            static object? Link(DeveloperPerformanceAnnotation.Anchor? end) =>
                end == null ? null : new { name = end.Name, start = end.Start, end = end.End };
            void Header(string name, string title) => JsonSerializer.Serialize(json, new
            {
                name, ph = "M", cat = "__metadata", pid = 1, tid = 1, ts = 0, args = new { name = title }
            });
        }
        if (buffer.Length > ByteLimit) throw new InvalidDataException("Profile exceeds 32 MiB.");
        return buffer.ToArray();
    }

    public static DeveloperPerformanceProfile Import(byte[] bytes, string label)
    {
        if (bytes.Length > ByteLimit) throw new InvalidDataException("Profile exceeds 32 MiB.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("nodes", out _))
                return new(Samples(root), (Number(root, "endTime") - Number(root, "startTime")) / 1000, label);
            if (!root.TryGetProperty("traceEvents", out var array) && !root.TryGetProperty("records", out array))
                throw new InvalidDataException("The file is not a performance recording.");
            root = array;
        }
        if (root.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Expected a trace event array.");
        static (double Process, double Thread) ThreadId(JsonElement item) => (Number(item, "pid"), Number(item, "tid"));
        var renderer = root.EnumerateArray().Where(item => Text(item, "ph") == "M" &&
            Text(item, "name") == "thread_name" && Text(Child(item, "args"), "name") == "CrRendererMain")
            .Select(ThreadId).Distinct().Take(2048).ToDictionary(id => id, _ => 0);
        if (renderer.Count > 1)
            foreach (var item in root.EnumerateArray())
                if (Text(item, "ph") != "M" && renderer.ContainsKey(ThreadId(item))) renderer[ThreadId(item)]++;
        var main = renderer.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key).FirstOrDefault().Key;
        var metrics = new Dictionary<string, double>();
        var spans = new List<DeveloperPerformanceEvent>();
        var stacks = new Dictionary<(double, double), Stack<DeveloperPerformanceEvent>>();
        var started = 0;
        var notes = new List<DeveloperPerformanceAnnotation>();
        var frames = new DeveloperPerformanceScreenshots();
        var duration = 0d;
        string? pageAddress = null;
        var own = false;
        foreach (var item in root.EnumerateArray())
        {
            if (spans.Count >= Limit) break;
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("startTime", out _)) { ReadWebKit(item, 0); continue; }
            if (Text(item, "name") == "TracingStartedInBrowser" &&
                Child(Child(Child(item, "args"), "data"), "frames") is { ValueKind: JsonValueKind.Array } initialFrames)
            {
                var top = initialFrames.EnumerateArray().FirstOrDefault(frame => Text(frame, "parent").Length == 0);
                pageAddress = Text(top, "url");
                continue;
            }
            // Chrome's filmstrip can be on the compositor thread.
            if (Text(item, "name") == "Screenshot")
            {
                AddScreenshot(Number(item, "ts", -1) / 1000, Child(Child(item, "args"), "snapshot"));
                continue;
            }
            var thread = ThreadId(item);
            if (renderer.Count != 0 && thread != main) continue;
            var phase = Text(item, "ph");
            var name = Text(item, "name");
            var args = Child(item, "args");
            if (phase == "M" && name == "SearchRecording")
            {
                own = true;
                duration = Number(args, "duration");
                if (Text(args, "site") is { Length: > 0 } site) pageAddress = "https://" + site;
                var samples = Child(args, "metrics");
                if (samples.ValueKind == JsonValueKind.Object)
                    foreach (var metric in samples.EnumerateObject().Take(32))
                        if (metric.Value.ValueKind == JsonValueKind.Number && metric.Value.TryGetDouble(out var value) &&
                            double.IsFinite(value)) metrics[Short(metric.Name, 64)] = value;
                continue;
            }
            if (phase is not ("X" or "I" or "i" or "R" or "B" or "E") ||
                name is "TracingStartedInBrowser" or "TracingStartedInPage" or "TracingSessionIdForWorker" or "ScriptRundown" or "ScriptRundownSource") continue;
            var start = Number(item, "ts", -1) / 1000;
            if (start < 0) continue;
            if (Text(item, "cat") == "search.annotation")
            {
                var caption = Short(Text(args, "label"), 120);
                var end = start + Math.Max(0, Number(item, "dur") / 1000);
                if (notes.Count < 256 && caption.Length > 0 && double.IsFinite(end))
                    notes.Add(new(Guid.TryParse(Text(args, "id"), out var uid) ? uid : Guid.NewGuid(), caption,
                        new(start, end), Anchor(Child(args, "linkFrom")), Anchor(Child(args, "linkTo"))));
                continue;
            }
            stacks.TryGetValue(thread, out var stack);
            if (phase == "E")
            {
                if (stack != null && stack.TryPop(out var open))
                {
                    started--;
                    if (stack.Count == 0) stacks.Remove(thread);
                    spans.Add(open with { Duration = Math.Max(0, start - open.Start) });
                }
                continue;
            }
            if (name.Length == 0) continue;
            var data = Child(args, "data");
            var search = Child(args, "search");
            var type = Text(search, "type") is { Length: > 0 } saved ? saved : name switch
            {
                "UpdateLayoutTree" => "RecalculateStyles", "CompositeLayers" => "Composite",
                "MajorGC" or "MinorGC" => "GCEvent", "ScheduleStyleInvalidationTracking" => "ScheduleStyleRecalculation",
                _ => name
            };
            var title = Text(data, "name") is { Length: > 0 } text ? text :
                Text(data, "functionName") is { Length: > 0 } function ? function : name;
            var detail = Text(data, "detail") is { Length: > 0 } note ? note :
                Text(data, "url") is { Length: > 0 } url ? Url(url) :
                Text(data, "scriptName") is { Length: > 0 } script ? Url(script) : Text(data, "message");
            if (search.ValueKind != JsonValueKind.Object)
            {
                var marker = name switch
                {
                    "firstPaint" => "First Paint", "firstContentfulPaint" => "First Contentful Paint",
                    "largestContentfulPaint::Candidate" => "Largest Contentful Paint",
                    "MarkDOMContent" => "DOMContentLoaded event", "MarkLoad" => "Onload event", _ => null
                };
                if (marker != null) { type = "PageTiming"; title = marker; }
                else if (Text(item, "cat").Contains("blink.user_timing", StringComparison.Ordinal))
                    type = Number(item, "dur") > 0 ? "Measure" : "Mark";
            }
            var heap = Number(search, "heap", -1);
            var entry = new DeveloperPerformanceEvent(type, title, start, phase == "X" ? Math.Max(0, Number(item, "dur") / 1000) : 0, detail,
                (int)Math.Clamp(Number(search, "depth", stack?.Count ?? 0), 0, 64),
                type == "Memory" && heap >= 0 ? heap : null)
                { Source = DeveloperSourceLocation.FromEvent(type, data) };
            entry = WithFindFields(entry, data, Child(search, "find"));
            if (phase == "B")
            {
                if (stack == null) stacks[thread] = stack = new();
                if (++started > Limit) throw new InvalidDataException("Too many open trace events.");
                if (stack.Count >= 256) throw new InvalidDataException("Trace nesting exceeds 256 levels.");
                stack.Push(entry);
            }
            else spans.Add(entry);
        }
        var origin = !own ? Math.Min(spans.Count == 0 ? double.MaxValue : spans.Min(span => span.Start),
            frames.Frames.FirstOrDefault()?.Time ?? double.MaxValue) : 0;
        var screenshots = new DeveloperPerformanceScreenshots();
        foreach (var frame in frames.Frames)
            if (frame.Time - origin <= 86_400_000) screenshots.Add(frame.Time - origin, frame.Data);
        var profile = new DeveloperPerformanceProfile(spans.Select(span => span with { Start = span.Start - origin }),
            duration, label, metrics, screenshots, pageAddress);
        foreach (var note in notes)
        {
            var start = Math.Clamp(note.Range.Start - origin, 0, profile.Duration);
            profile.Annotations.Add(note with { Range = new(start, Math.Clamp(note.Range.End - origin, start, profile.Duration)) });
        }
        return profile;

        void AddScreenshot(double time, JsonElement snapshot)
        {
            if (frames.Full || time < 0 || snapshot.ValueKind != JsonValueKind.String) return;
            if (DeveloperPerformanceScreenshots.Decode(snapshot.GetString()!) is { } data) frames.Add(time, data);
        }

        static DeveloperPerformanceAnnotation.Anchor? Anchor(JsonElement item)
        {
            var name = Text(item, "name");
            var start = Number(item, "start", -1);
            var end = Number(item, "end", -1);
            return name.Length > 0 && start >= 0 && end >= start ? new(name, start, end) : null;
        }

        void ReadWebKit(JsonElement entry, int depth)
        {
            if (spans.Count >= Limit || depth > 64) return;
            var name = Text(entry, "type");
            var start = Number(entry, "startTime", -1);
            if (name.Length == 0 || start < 0) return;
            var data = Child(entry, "data");
            if (name == "Screenshot")
            {
                AddScreenshot(start * 1000, Child(data, "imageData"));
                return;
            }
            var title = Text(data, "name") is { Length: > 0 } text ? text : name;
            var address = Text(data, "url") is { Length: > 0 } url ? url : Text(data, "scriptName");
            var span = new DeveloperPerformanceEvent(name, title, start * 1000,
                Math.Max(0, Number(entry, "endTime", start) - start) * 1000,
                Url(address), depth) { Source = DeveloperSourceLocation.FromEvent(name, data) };
            spans.Add(WithFindFields(span, data));
            if (Child(entry, "children") is { ValueKind: JsonValueKind.Array } nested)
                foreach (var child in nested.EnumerateArray()) ReadWebKit(child, depth + 1);
        }

        static DeveloperPerformanceEvent WithFindFields(DeveloperPerformanceEvent entry, JsonElement data,
            JsonElement saved = default)
        {
            Dictionary<string, string>? fields = null;
            foreach (var key in FindFieldNames)
            {
                var savedValue = Text(saved, key);
                var value = savedValue.Length == 0 ? Text(data, key) : savedValue;
                // Keep the same URL boundaries as the displayed trace. Saved
                // file URLs appear as local file names without their paths.
                var containsAddress = value.IndexOfAny([':', '/', '\\', '?', '#']) >= 0;
                if ((key == "url" && (savedValue.Length == 0 || containsAddress)) || (key == "scriptName" && containsAddress))
                    value = Url(value);
                if (value.Length == 0 || value == entry.Title || value == entry.Type ||
                    value == entry.Detail || value == entry.Source?.Url) continue;
                (fields ??= new())[key] = value;
            }
            return fields == null ? entry : entry with { FindFields = fields };
        }

        static JsonElement Child(JsonElement item, string name) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    }
}
