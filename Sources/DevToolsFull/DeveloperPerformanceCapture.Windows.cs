using System.Diagnostics;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

// Profiler and Performance are scoped to this WebView2 target. Browser-wide
// Tracing would collect unrelated tabs and cannot supply that isolation.
internal sealed class DeveloperPerformanceCapture(CoreWebView2 core, bool samples, bool memory, bool screenshots = false) : IDisposable
{
    private bool disposed, profilerEnabled, metricsEnabled;
    private readonly Stopwatch clock = new();
    private readonly DeveloperPerformanceTraffic traffic = new();
    private readonly DeveloperPerformanceScreenshots frames = new();
    private Task? pendingFrame;
    private double lastFrame = -500;
    internal int FrameCount => frames.Frames.Count;

    internal Task CaptureFrame(bool force = false)
    {
        if (!screenshots || disposed || !clock.IsRunning || frames.Full) return Task.CompletedTask;
        if (pendingFrame is { IsCompleted: false }) return pendingFrame;
        var time = clock.Elapsed.TotalMilliseconds;
        if (!force && time - lastFrame < 480) return Task.CompletedTask;
        lastFrame = time;
        return pendingFrame = CaptureViewport(time);
    }

    private async Task CaptureViewport(double time)
    {
        try
        {
            // This API captures the inspected WebView only. Never capture the
            // host window, the desktop or a different tab.
            using var output = new MemoryStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, output);
            if (disposed || !clock.IsRunning || output.Length > 16 * 1024 * 1024) return;
            var data = output.ToArray();
            var thumbnail = await Task.Run(() => Thumbnail(data));
            if (!disposed && clock.IsRunning && thumbnail != null) frames.Add(time, thumbnail);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or NotSupportedException or FormatException or OverflowException or OperationCanceledException) { }
    }

    private static byte[]? Thumbnail(byte[] data)
    {
        if (Preview(data) is not { } image) return null;
        var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    internal static BitmapSource? Preview(byte[] data)
    {
        if (data.Length < 8) return null;
        try
        {
            using var input = new MemoryStream(data, writable: false);
            // Read dimensions before decoding any imported pixels.
            BitmapDecoder decoder = data[0] == 137
                ? new PngBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None)
                : new JpegBitmapDecoder(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var header = decoder.Frames[0];
            var width = header.PixelWidth;
            var height = header.PixelHeight;
            if (width <= 0 || height <= 0 || (long)width * height > 32_000_000) return null;
            input.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (width > height) image.DecodePixelWidth = Math.Min(400, width);
            else image.DecodePixelHeight = Math.Min(400, height);
            image.StreamSource = input;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or NotSupportedException or FormatException or OverflowException) { return null; }
    }
    private readonly List<DeveloperPerformanceEvent> heapSamples = [];
    private bool measuringHeap;
    internal void OnNetworkEvent(string name, JsonElement message)
    {
        if (clock.IsRunning) traffic.Apply(name, message, clock.Elapsed.TotalMilliseconds);
    }
    private long epoch;
    private Dictionary<string, double> baseline = [];
    internal TimeSpan Elapsed => clock.Elapsed;
    internal bool Sampling { get; private set; }

    internal async Task Start()
    {
        try
        {
            metricsEnabled = true;
            await InspectorProtocol.Call(core, "Performance.enable");
            if (disposed) return;
            baseline = await Metrics();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        if (disposed) return;
        if (samples)
        {
            try
            {
                profilerEnabled = true;
                await InspectorProtocol.Call(core, "Profiler.enable");
                if (disposed) return;
                await InspectorProtocol.Call(core, "Profiler.start");
                Sampling = true;
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
        epoch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        clock.Restart();
        AddHeap(0, baseline);
    }

    private void AddHeap(double time, Dictionary<string, double> metrics)
    {
        if (memory && metrics.TryGetValue("JSHeapUsedSize", out var value) && value >= 0)
            heapSamples.Add(new("Memory", "JS heap", time, 0, $"{value / 1048576:N2} MiB", HeapBytes: value));
    }

    internal async Task MeasureHeap()
    {
        if (!memory || measuringHeap || !metricsEnabled || !clock.IsRunning || heapSamples.Count >= 500) return;
        measuringHeap = true;
        try
        {
            var sample = await Metrics();
            if (!disposed && clock.IsRunning) AddHeap(clock.Elapsed.TotalMilliseconds, sample);
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        finally { measuringHeap = false; }
    }

    private async Task<Dictionary<string, double>> Metrics()
    {
        var data = new Dictionary<string, double>();
        var report = await InspectorProtocol.Call(core, "Performance.getMetrics");
        foreach (var metric in report.GetProperty("metrics").EnumerateArray())
            if (metric.GetProperty("name").GetString() is { } name &&
                metric.GetProperty("value").TryGetDouble(out var value) && double.IsFinite(value)) data[name] = value;
        return data;
    }

    internal async Task<DeveloperPerformanceProfile> Stop(string label, bool paused, string? pageAddress)
    {
        clock.Stop();
        var span = clock.Elapsed.TotalMilliseconds;
        var rows = new List<DeveloperPerformanceEvent>();
        var metrics = new Dictionary<string, double>();
        if (Sampling)
        {
            try
            {
                var response = await InspectorProtocol.Call(core, "Profiler.stop");
                var cpu = response.GetProperty("profile");
                rows = await Task.Run(() => DeveloperPerformanceProfile.Samples(cpu));
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is FormatException) { }
        }
        if (!disposed && metricsEnabled)
        {
            try
            {
                var end = await Metrics();
                AddHeap(span, end);
                foreach (var name in new[] { "TaskDuration", "ScriptDuration", "LayoutDuration", "RecalcStyleDuration", "LayoutCount" })
                {
                    if (!end.TryGetValue(name, out var value) || !baseline.TryGetValue(name, out var before)) continue;
                    metrics[name] = (value >= before ? value - before : value) * (name == "LayoutCount" ? 1 : 1000);
                }
                if (memory && end.TryGetValue("JSHeapUsedSize", out var heap))
                {
                    metrics["JSHeapUsedSize"] = heap;
                    if (baseline.TryGetValue("JSHeapUsedSize", out var before)) metrics["JSHeapStart"] = before;
                }
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
        var network = traffic.Events(span).ToArray();
        rows.AddRange(heapSamples);
        rows.AddRange(network);
        var recordedUrls = network.Select(request => request.Detail).ToHashSet(StringComparer.Ordinal);
        if (!disposed && !paused)
        {
            try
            {
                var expression = $$"""
                    (() => {
                        const offset = performance.timeOrigin - {{epoch}};
                        const entries = [];
                        function add(type, name, start, duration = 0, detail = "") {
                            const at = start + offset;
                            if (at >= 0 && Number.isFinite(at) && entries.length < 2000)
                                entries.push({type, name: String(name).slice(0,512), at, duration, detail});
                        }
                        const nav = performance.getEntriesByType("navigation")[0];
                        if (nav && offset >= 0) {
                            add("Navigation", "Navigation", 0, nav.duration);
                            if (nav.domContentLoadedEventStart > 0) add("PageTiming", "DOMContentLoaded", nav.domContentLoadedEventStart);
                            if (nav.loadEventStart > 0) add("PageTiming", "Load", nav.loadEventStart);
                            if (nav.responseStart > 0) add("PageTiming", "First byte", nav.responseStart);
                        }
                        const hasLongTasks = globalThis.PerformanceObserver?.supportedEntryTypes?.includes("longtask") ?? false;
                        if (hasLongTasks) {
                            const observer = new PerformanceObserver(() => {});
                            try {
                                observer.observe({type: "longtask", buffered: true});
                                for (const task of observer.takeRecords())
                                    add("LongTask", "Main-thread task", task.startTime, task.duration);
                            } finally {
                                observer.disconnect();
                            }
                        }
                        const viewport = document.querySelector('meta[name="viewport" i]')?.content;
                        add("PageInfo", "Viewport", performance.now(), 0,
                            !viewport ? "Missing" : /(?:^|[,;\s])width\s*=\s*device-width(?=$|[,;\s])/i.test(viewport) ? "Device width" : "Check width");
                        for (const [kind, type] of [["paint","Paint"], ["mark","Mark"], ["measure","Measure"], ["resource","Resource"]]) {
                            for (const row of performance.getEntriesByType(kind).slice(-2000)) {
                                const extra = row.detail?.devtools;
                                const track = kind === "measure" && extra?.dataType === "track-entry" &&
                                    typeof extra.track === "string" ? extra.track.slice(0,120) : "";
                                const marker = kind === "mark" && extra?.dataType === "marker";
                                add(type, row.name, row.startTime, row.duration,
                                    track ? "Track: " + track : marker ? "Marker" : "");
                            }
                        }
                        return { entries, hasLongTasks };
                    })()
                    """;
                var answer = await InspectorProtocol.Call(core, "Runtime.evaluate", new
                {
                    expression, silent = true, returnByValue = true, userGesture = false, timeout = 1000
                }).WaitAsync(TimeSpan.FromSeconds(2));
                var captured = answer.GetProperty("result").GetProperty("value");
                if (captured.GetProperty("hasLongTasks").GetBoolean()) metrics["SearchLongTaskTiming"] = 1;
                foreach (var entry in captured.GetProperty("entries").EnumerateArray().Take(2000))
                {
                    var start = entry.GetProperty("at").GetDouble();
                    var type = entry.GetProperty("type").GetString() ?? "";
                    if (type == "PageInfo") start = span;
                    if (start < 0 || start > span) continue;
                    var duration = Math.Clamp(entry.GetProperty("duration").GetDouble(), 0, span - start);
                    var name = DeveloperPerformanceProfile.Short(entry.GetProperty("name").GetString() ?? "");
                    if (type == "Resource")
                    {
                        var url = DeveloperPerformanceProfile.Url(name);
                        if (!recordedUrls.Contains(url)) rows.Add(new(type, "Resource", start, duration, url));
                    }
                    else if (type is "Mark" or "Measure" or "Paint" or "Navigation" or "PageTiming" or "PageInfo" or "LongTask")
                        rows.Add(new(type, name, start, duration,
                            DeveloperPerformanceProfile.Short(entry.GetProperty("detail").GetString() ?? "")));
                }
            }
            catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is TimeoutException or FormatException) { }
        }
        if (rows.Count == 0 && metrics.Count > 0) rows.Add(new("RecordingBounds", "Recording interval", 0, span));
        return new DeveloperPerformanceProfile(rows, span, label, metrics, frames, pageAddress);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        clock.Stop();
        if (profilerEnabled) _ = Disable("Profiler.disable");
        if (metricsEnabled) _ = Disable("Performance.disable");

        async Task Disable(string method)
        {
            try { await InspectorProtocol.Call(core, method); }
            catch (Exception error) when (InspectorProtocol.Unavailable(error)) { }
        }
    }
}
