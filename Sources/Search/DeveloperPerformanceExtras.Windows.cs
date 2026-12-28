using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Search.Windows;

// Speedline histogram method, as used in DevToolsShared/SpeedIndex.swift.
// Copyright (c) Pierre-Marie Dartus. See THIRD_PARTY_NOTICES.md.
internal static class InspectorSpeedIndex
{
    internal static int[] Histogram(BitmapSource image)
    {
        var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        var bins = new int[768];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3];
            int Channel(int offset) => 255 - (255 - pixels[i + offset]) * alpha / 255;
            var r = Channel(2);
            var g = Channel(1);
            var b = Channel(0);
            if (r >= 249 && g >= 249 && b >= 249) continue;
            bins[r]++;
            bins[256 + g]++;
            bins[512 + b]++;
        }
        return bins;
    }

    internal static double? Measure(IReadOnlyList<(double Time, int[] Bins)> frames, double firstPaint)
    {
        if (frames.Count == 0 || frames[^1].Time < firstPaint) return null;
        var target = frames[^1].Bins;
        var total = target.Sum();
        double area = 0, last = 0, progress = 0;
        foreach (var (time, bins) in frames)
        {
            var at = Math.Max(firstPaint, time);
            area += (at - last) * (1 - progress);
            last = at;
            var matched = 0;
            for (var i = 0; i < target.Length; i++) matched += Math.Min(target[i], bins[i]);
            progress = total == 0 ? 1 : Math.Floor(100.0 * matched / total) / 100;
        }
        return Math.Max(area, firstPaint);
    }
}

internal sealed partial class InspectorView
{
    private void ConfigureFlameChart()
    {
        performanceChart.ToolTip += " Ctrl+wheel to zoom, Shift+wheel to pan. Right-click for frame options.";
        performanceChart.PreviewMouseWheel += (_, e) =>
        {
            if (performanceProfile == null || performanceChart.ActualWidth <= 0 ||
                Keyboard.Modifiers is not (ModifierKeys.Control or ModifierKeys.Shift)) return;
            ShiftTimeline(e.GetPosition(performanceChart).X / performanceChart.ActualWidth,
                Math.Sign(e.Delta), Keyboard.Modifiers == ModifierKeys.Shift);
            e.Handled = true;
        };
        var menu = new ContextMenu();
        int? pointerEvent = null;
        performanceChart.PreviewMouseRightButtonDown += (_, e) =>
            pointerEvent = performanceChart.EventAt(e.GetPosition(performanceChart)) ?? -1;
        var hide = MenuAction("Hide function", (view, index) => view.HideFunction(index));
        var collapse = MenuAction("Hide children", (view, index) => view.HideChildren(index, repeatsOnly: false));
        var repeat = MenuAction("Hide repeating children", (view, index) => view.HideChildren(index, repeatsOnly: true));
        var restore = MenuAction("Reset children", (view, index) => view.ResetChildren(index));
        var reset = MenuAction("Reset trace", (view, _) => view.Reset(), needsEntry: false);
        menu.Opened += (_, _) =>
        {
            if (performanceProfile is not { } profile) return;
            var index = EntryIndex(profile);
            var view = profile.Hides;
            hide.IsEnabled = index >= 0 && view.CanHideFunction(index);
            collapse.IsEnabled = index >= 0 && view.CanHideChildren(index);
            repeat.IsEnabled = index >= 0 && view.CanHideRepeating(index);
            restore.IsEnabled = index >= 0 && view.CanResetChildren(index);
            reset.IsEnabled = !view.IsEmpty;
        };
        menu.Closed += (_, _) => pointerEvent = null;
        performanceChart.ContextMenu = menu;

        int EntryIndex(DeveloperPerformanceProfile profile) => pointerEvent ??
            (performanceList.SelectedItem is DeveloperPerformanceEvent item ? Array.IndexOf(profile.Events, item) : -1);

        MenuItem MenuAction(string title, Action<DeveloperPerformanceHides, int> action, bool needsEntry = true)
        {
            var entry = new MenuItem { Header = title };
            entry.Click += (_, _) =>
            {
                if (performanceProfile is not { } profile) return;
                var index = EntryIndex(profile);
                if (needsEntry && (index < 0 || profile.Hides.Hidden.Contains(index))) return;
                var selected = performanceList.SelectedItem;
                action(profile.Hides, index);
                RenderPerformanceList();
                if (selected is DeveloperPerformanceEvent && performanceList.Items.Contains(selected))
                    performanceList.SelectedItem = selected;
                SearchPerformance();
            };
            menu.Items.Add(entry);
            return entry;
        }
    }

    private void ShiftTimeline(double fraction, int direction, bool pan)
    {
        if (performanceProfile is not { } profile) return;
        var range = performanceWindow.Current;
        var span = pan ? range.Span : Math.Clamp(range.Span * (direction > 0 ? .8 : 1.25), .001, profile.Duration);
        var delta = pan ? -direction * span / 5 : Math.Clamp(fraction, 0, 1) * (range.Span - span);
        var start = Math.Clamp(range.Start + delta, 0, Math.Max(0, profile.Duration - span));
        performanceWindow.Push(new(start, start + span));
        ShowPerformanceWindow();
    }

    private IEnumerable<object> ExtraPerformanceRows(DeveloperPerformanceProfile profile, PerformanceRange range, int mode)
    {
        var events = profile.Events.Where(item => item.Start <= range.End && item.End >= range.Start).ToArray();
        if (mode == 9)
        {
            foreach (var item in events.Where(item => item.Type == "Mark" && item.Detail == "Marker" ||
                item.Type == "Measure" && item.Detail.StartsWith("Track: ", StringComparison.Ordinal))) yield return item;
            yield break;
        }
        if (mode is 7 or 8)
        {
            string Group(DeveloperPerformanceEvent item) => mode == 8 ? item.Category :
                DeveloperPerformanceThirdParties.Site(item.Source?.Url ?? item.Detail) ?? "Unattributed";
            foreach (var group in events.GroupBy(Group).OrderByDescending(group => group.Count()))
            {
                var elapsed = group.Sum(item => Math.Min(range.End, item.End) - Math.Max(range.Start, item.Start));
                yield return $"{group.Key}    {group.Count():N0} events    {elapsed:N1} ms inclusive";
            }
            yield break;
        }
        var navigation = profile.Events.FirstOrDefault(e => e.Type == "Navigation");
        var paint = profile.Events.FirstOrDefault(e => e.Type == "Paint" && e.Title == "first-contentful-paint");
        if (paint != null && navigation != null && profile.Screenshots.Frames.Count > 0)
        {
            var frames = new List<(double, int[])>();
            foreach (var shot in profile.Screenshots.Frames)
                if (ImageFor(shot) is BitmapSource image)
                    frames.Add((shot.Time - navigation.Start, InspectorSpeedIndex.Histogram(image)));
            if (InspectorSpeedIndex.Measure(frames, paint.Start - navigation.Start) is { } speed)
                yield return $"Speed Index (estimated)    {speed:N0} ms";
        }
        foreach (var timing in events.Where(item => item.Type is "PageInfo" or "PageTiming" || item == paint))
            yield return timing;
        var requests = events.Where(item => item.Type is "NetworkRequest" or "Resource").OrderByDescending(r => r.Duration).ToArray();
        yield return $"Slowest requests    {requests.Length:N0} in range";
        foreach (var request in requests.Take(5)) yield return request;
        var longFrames = events.Where(item => item.Category == "Scripting" && item.Duration > 50)
            .OrderByDescending(item => item.Duration).Take(5).ToArray();
        if (longFrames.Length > 0) yield return "Longest scripting frames over 50 ms";
        foreach (var item in longFrames) yield return item;
    }

    private async Task ReadLiveMetrics()
    {
        if (dead || !Target.CanUseInspector || inspectedCore is not { } core) return;
        var document = Target.InspectorDocument;
        const string expression = """
            (() => {
                function buffered(type) {
                    if (!PerformanceObserver.supportedEntryTypes.includes(type)) return [];
                    const obs = new PerformanceObserver(() => {});
                    obs.observe({type, buffered: true});
                    const rows = obs.takeRecords();
                    obs.disconnect();
                    return rows;
                }
                const lcp = buffered('largest-contentful-paint').at(-1)?.startTime;
                let score = 0, sum = 0, start = 0, last = 0;
                for (const shift of buffered('layout-shift')) {
                    if (shift.hadRecentInput) continue;
                    if (!sum || shift.startTime - last >= 1000 || shift.startTime - start >= 5000) {
                        start = shift.startTime;
                        sum = 0;
                    }
                    last = shift.startTime;
                    score = Math.max(score, sum += shift.value);
                }
                return {lcp, cls: score, fcp: performance.getEntriesByName('first-contentful-paint')[0]?.startTime};
            })()
            """;
        try
        {
            var answer = await InspectorProtocol.Call(core, "Runtime.evaluate", new
            { expression, silent = true, returnByValue = true, userGesture = false, timeout = 1000 }).WaitAsync(TimeSpan.FromSeconds(2));
            if (!CurrentDocument(document)) return;
            var result = answer.GetProperty("result").GetProperty("value");
            string Metric(string name, double good, double poor)
            {
                if (!result.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number ||
                    !item.TryGetDouble(out var value) || !double.IsFinite(value)) return "pending";
                var display = name == "cls" ? $"{value:N3}" : $"{value:N0} ms";
                return display + (value <= good ? " (good)" : value <= poor ? " (needs improvement)" : " (poor)");
            }
            PerformanceMessage($"Local metrics · LCP {Metric("lcp", 2500, 4000)} · CLS {Metric("cls", .1, .25)} · FCP {Metric("fcp", 1800, 3000)}");
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) || error is TimeoutException)
        { if (CurrentDocument(document)) PerformanceMessage("Local metrics unavailable."); }
    }
}
