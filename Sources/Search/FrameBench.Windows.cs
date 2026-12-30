using System.Diagnostics;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

// --smoke-test --data-dir <scratch> with SEARCH_PERF=1. The dedicated process
// uses its own test profile, a fixed page and a real, off-screen browser window.
// SEARCH_PERF_INPUT=1 adds held Ctrl+Tab, glide and native wheel measurements.
// Combine with SEARCH_PERF_PAGES=1 for quick switches and glide on ten live tabs.
// Wheel timings measure scroll events in the document, not display scanout.
internal static class FrameBench
{
    private static readonly Dictionary<string, double> Marks = [];
    private static readonly List<double[]> LongPasses = [];
    private static readonly Stopwatch Clock = new();
    private static double launchMs;
    private static int passes;
    private static double busy;
    private static double Now => launchMs + Clock.Elapsed.TotalMilliseconds;

    internal static void Install(App app)
    {
        if (Clock.IsRunning) return;
        using var process = Process.GetCurrentProcess();
        launchMs = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds;
        Clock.Start();
        Mark("installed");
        // Dispatcher operations can be nested (e.g. modal UI). Count the outer
        // operation once. Do not count time asleep between operations.
        var hooks = app.Dispatcher.Hooks;
        DispatcherOperation? outer = null;
        double start = 0;
        hooks.OperationStarted += (_, args) =>
        {
            if (outer != null) return;
            outer = args.Operation;
            start = Now;
        };
        hooks.OperationCompleted += (_, args) =>
        {
            if (outer != args.Operation) return;
            outer = null;
            var ms = Now - start;
            passes++;
            busy += ms;
            if (ms > 16) LongPasses.Add([Math.Round(start), Math.Round(ms, 1)]);
        };
    }

    private static void Mark(string name) => Marks.TryAdd(name, Math.Round(Now, 1));

    internal static async Task<bool> RunIfRequested(App app)
    {
        if (!app.IsTest || !Clock.IsRunning) return false;
        Mark("runtime");
        var measureInput = Environment.GetEnvironmentVariable("SEARCH_PERF_INPUT") == "1";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(measureInput ? 75 : 45));
        var token = timeout.Token;
        var prefs = app.Prefs;
        prefs.Welcomed = true;
        var icons = Environment.GetEnvironmentVariable("SEARCH_PERF_ICONS") == "1";
        prefs.ChooseTabPlacement(TabLayout.Sidebar, icons ? SidebarState.Icons : SidebarState.Full, right: false);
        prefs.HideSidebarUntilHover = prefs.FoldToIcons = prefs.InstantMotion = false;
        prefs.SlidesColumn = true;
        var tabs = Enumerable.Range(1, 100).Select(n => new Tab { Title = $"Row {n}" }).ToList();
        var space = new Workspace { Tabs = tabs, ActiveId = tabs[0].Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.ShowActivated = window.ShowInTaskbar = false;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 2000;
        window.Top = SystemParameters.VirtualScreenTop - window.Height - 2000;
        window.Opacity = 0;
        window.Show();
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (screen.IntersectsWith(new Rect(window.Left, window.Top, window.Width, window.Height)))
        {
            window.Hide();
            throw new InvalidOperationException("The frame probe could not be staged off screen.");
        }
        window.Opacity = 1;
        Mark("window");
        if (Environment.GetEnvironmentVariable("SEARCH_PERF_PAGES") == "1")
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var server = SmokeTest.Serve(listener, token);
            try
            {
                var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                var report = await window.MeasureLoadedPages($"http://127.0.0.1:{port}", token);
                await File.WriteAllTextAsync(Path.Combine(app.DataPath, "pages.json"),
                    JsonSerializer.Serialize(new { marks = Marks, report }, new JsonSerializerOptions { WriteIndented = true }), token);
            }
            finally
            {
                timeout.Cancel();
                try { await server; } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
            app.Shutdown();
            return true;
        }
        // Keep local media inside a dedicated read root, never the profile root.
        var fixtureFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, $"frames-{Guid.NewGuid():N}"));
        var fixture = Path.Combine(fixtureFolder.FullName, "index.html");
        await File.WriteAllTextAsync(fixture, "<!doctype html><title>Frame probe</title>" +
            string.Concat(Enumerable.Range(1, 600).Select(n => $"<p>Offline scroll row {n}</p>")), token);
        try
        {
            var url = new Uri(fixture).AbsoluteUri;
            var loaded = Stopwatch.StartNew();
            var page = window.GetPage(window.OpenTab(url));
            await page.StartAsync().WaitAsync(token);
            while (page.Loading || page.Core?.Source != url || await page.Execute("document.readyState").WaitAsync(token) != "\"complete\"")
                await Task.Delay(20, token);
            var wallMs = loaded.Elapsed.TotalMilliseconds;
            Mark("loaded");
            var timing = await page.Execute("""
                (() => {
                  const n = performance.getEntriesByType('navigation')[0];
                  return {ttfb:n.responseStart, dcl:n.domContentLoadedEventEnd, load:n.loadEventEnd,
                    fcp:performance.getEntriesByName('first-contentful-paint')[0]?.startTime ?? 0,
                    res:performance.getEntriesByType('resource').length};
                })()
                """).WaitAsync(token);
            await Task.Delay(500, token);
            // Off-screen WebView2 runtimes can suspend animation frames. Preserve
            // earlier measurements and still fail the run if a probe stalls.
            var report = new Dictionary<string, object>
            {
                ["pageload"] = new { wallMs, navigation = JsonSerializer.Deserialize<JsonElement>(timing ?? "null") }
            };
            try
            {
                if (Environment.GetEnvironmentVariable("SEARCH_PERF_VIDEO") is { Length: > 0 } clip)
                    report["video"] = await MeasureVideo(page, fixture, clip, token);
                report["foldframes"] = await window.MeasureFolds(token);
                Mark("folded");
                report["paceframes"] = await window.MeasureColumnScroll(token);
                Mark("column");
                report["scrollframes"] = await MeasurePageScroll(page, token);
                Mark("scrolled");
                report["tabs"] = await MeasureTabs(window, space, tabs[0], page.Tab, token);
                if (measureInput)
                {
                    report["held"] = await MeasureHeldSwitcher(window, token);
                    report["wheel"] = await MeasureWheel(page, prefs, token);
                    report["nativeWheel"] = await MeasureWheel(page, prefs, token, native: true);
                }
                await window.VerifyLongColumn(token);
                window.ShowSettingsCategory("General");
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
                report["settings"] = await window.MeasureSettingsSearch(token);
            }
            finally
            {
                using var process = Process.GetCurrentProcess();
                report["perf"] = new { marks = Marks, @long = LongPasses, passes, busyMs = Math.Round(busy, 1),
                    now = Now, cpuMs = process.TotalProcessorTime.TotalMilliseconds };
                await File.WriteAllTextAsync(Path.Combine(app.DataPath, "frames.json"),
                    JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }
            await File.WriteAllTextAsync(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS frame probes. See frames.json.", token);
        }
        finally { File.Delete(fixture); fixtureFolder.Delete(); }
        app.Shutdown();
        return true;
    }

    // Optional local, silent MP4 fixture. Renderer counters measure decoded video
    // delivery, not physical scanout or the WPF capture surface.
    private static async Task<object> MeasureVideo(TabPage page, string fixture, string clip, CancellationToken token)
    {
        var path = Path.ChangeExtension(fixture, "mp4");
        File.Copy(clip, path);
        try
        {
            await page.Execute($$"""
                (() => {
                    const v = document.createElement('video');
                    v.id = 'searchPerfVideo';
                    v.style = 'position:fixed;inset:0;width:100%;height:100%;background:black';
                    v.muted = true;
                    document.body.append(v);
                    let start, baseline, first, last, worst = 0, callbacks = 0;
                    function tick(t, frame) {
                        if (!start && v.currentTime >= 1) {
                            start = last = t;
                            first = frame.presentedFrames;
                            baseline = v.getVideoPlaybackQuality();
                        }
                        if (start) {
                            worst = Math.max(worst, t - last);
                            last = t;
                            callbacks++;
                            if (t - start >= 5000) {
                                const q = v.getVideoPlaybackQuality();
                                window.videoReport = {width:v.videoWidth, height:v.videoHeight,
                                    fps:(frame.presentedFrames-first)*1000/(t-start), callbacks,
                                    total:q.totalVideoFrames-baseline.totalVideoFrames,
                                    dropped:q.droppedVideoFrames-baseline.droppedVideoFrames, worstGapMs:worst};
                                v.pause();
                                return;
                            }
                        }
                        v.requestVideoFrameCallback(tick);
                    }
                    v.requestVideoFrameCallback(tick);
                    v.src = {{JsonSerializer.Serialize(Path.GetFileName(path))}};
                    v.play().catch(e => window.videoReport = {error:e.name});
                })()
                """).WaitAsync(token);
            for (int attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(250, token);
                var result = await page.Execute("window.videoReport ?? null").WaitAsync(token);
                if (result is null or "null") continue;
                var report = JsonSerializer.Deserialize<JsonElement>(result);
                if (!report.TryGetProperty("total", out var total) || total.GetInt32() <= 0)
                    throw new InvalidOperationException($"Video probe failed: {result}");
                return report;
            }
            throw new TimeoutException("Video probe needs at least seven seconds of playable MP4.");
        }
        finally
        {
            await page.Execute("(() => { const v=document.getElementById('searchPerfVideo'); if(v){v.removeAttribute('src'); v.load(); v.remove()} delete window.videoReport })()");
            File.Delete(path);
        }
    }

    private static async Task<object> MeasureTabs(BrowserWindow window, Workspace space, Tab home, Tab loaded, CancellationToken token)
    {
        var switches = new List<double>();
        var quick = new List<double>();
        var steps = new List<double>();
        var opens = new List<double>();
        var opensFromPage = new List<double>();
        var closes = new List<double>();
        var opened = new List<Tab>();
        for (var index = 0; index < 12; index++)
        {
            var target = index % 2 == 0 ? home : loaded;
            switches.Add(await Measure(() => window.Select(target, focus: false)));
            if (window.Active != target) throw new InvalidOperationException("The selected tab did not change.");
        }
        for (var index = 0; index < 12; index++)
        {
            var before = window.Active;
            quick.Add(await Measure(() =>
            {
                window.RunShortcut(Key.Tab, ModifierKeys.Control);
                window.AcceptSwitcher();
            }));
            if (window.Active == before) throw new InvalidOperationException("Ctrl+Tab did not switch pages.");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
        }
        var reveal = await Measure(() =>
        {
            window.RunShortcut(Key.Tab, ModifierKeys.Control);
            window.RunShortcut(Key.Tab, ModifierKeys.Control);
        });
        if (!window.SwitcherShown) throw new InvalidOperationException("Ctrl+Tab did not reveal the switcher.");
        await Task.Delay(250, token);
        for (var index = 0; index < 12; index++)
        {
            var before = window.PickedCard;
            steps.Add(await Measure(() => window.RunShortcut(Key.Tab, ModifierKeys.Control)));
            if (window.PickedCard == before) throw new InvalidOperationException("The switcher did not advance.");
            await Task.Delay(25, token);
        }
        window.RunShortcut(Key.Escape, ModifierKeys.None);
        for (var index = 0; index < 8; index++)
            opens.Add(await Measure(() => window.OpenTab()));
        for (var index = 0; index < 8; index++)
        {
            window.Select(loaded, focus: false);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            opensFromPage.Add(await Measure(() => opened.Add(window.OpenTab())));
            if (window.Active?.Url != Address.Blank) throw new InvalidOperationException("The new tab did not become active.");
        }
        window.Select(loaded, focus: false);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
        foreach (var closing in opened)
        {
            closes.Add(await Measure(() => window.ClosePreparedTab(closing)));
            if (window.Active != loaded || space.Tabs.Contains(closing))
                throw new InvalidOperationException("Closing a background tab changed the selection or kept its row.");
        }
        return new { closeMedianMs = Median(closes), switchMedianMs = Median(switches), ctrlTabMedianMs = Median(quick),
            ctrlTabToHomeMs = Median(quick.Where((_, i) => i % 2 == 0).ToList()),
            ctrlTabToPageMs = Median(quick.Where((_, i) => i % 2 != 0).ToList()), revealMs = Math.Round(reveal, 1),
            stepMedianMs = Median(steps), newTabMedianMs = Median(opens), newTabFromPageMedianMs = Median(opensFromPage) };

        async Task<double> Measure(Action action)
        {
            var started = Stopwatch.GetTimestamp();
            action();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        static double Median(List<double> values) => Math.Round(values.Order().ElementAt(values.Count / 2), 1);
    }

    private static async Task<object> MeasureHeldSwitcher(BrowserWindow window, CancellationToken token)
    {
        var times = new List<double>();
        for (var i = 0; i < 7; i++)
        {
            await Task.Delay(100, token);
            var start = Stopwatch.GetTimestamp();
            window.RunShortcut(Key.Tab, ModifierKeys.Control);
            while (!window.SwitcherShown) await Task.Delay(5, token);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            times.Add(Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1));
            window.RunShortcut(Key.Escape, ModifierKeys.None);
        }
        return new { medianMs = times.Order().ElementAt(times.Count / 2), samples = times };
    }

    // Exercise the real pixel-wheel dispatch path with a renderer that has
    // cancellable wheel work. The separate rAF probe only exercises scrollBy.
    internal static async Task<object> MeasureWheel(TabPage page, Preferences prefs, CancellationToken token, bool native = false)
    {
        var saved = prefs.WheelGlides;
        prefs.WheelGlides = !native;
        var bursts = new List<object>();
        try
        {
            // Start both input modes at the same offset and establish the
            // pointer over this offscreen controller before timing wheel input.
            await page.Execute("window.scrollTo(0, 0)").WaitAsync(token);
            if (native) page.SendProbeWheel(positionOnly: true);
            await Task.Delay(50, token);
            for (var i = 0; i < 4; i++)
            {
                // Chromium uses the live keyboard state for native wheel
                // input. Wait outside the timed burst to avoid Shift-scroll
                // or Ctrl-zoom, and report any modifier seen during it.
                while (native && Keyboard.Modifiers != ModifierKeys.None)
                    await Task.Delay(50, token);
                if (await page.Execute("""
                    window.wheelAbort?.abort();
                    window.wheelAbort = new AbortController();
                    window.wheelPositions = [];
                    window.wheelCount = 0;
                    window.wheelReceived = 0;
                    window.wheelModified = false;
                    addEventListener('wheel', e => {
                      ++window.wheelCount;
                      window.wheelReceived += e.deltaY;
                      window.wheelModified ||= e.shiftKey || e.ctrlKey || e.altKey || e.metaKey;
                      const end = performance.now() + 4;
                      while (performance.now() < end) {}
                    }, { passive: false, signal: wheelAbort.signal });
                    addEventListener('scroll', () => wheelPositions.push([Date.now(), scrollY]),
                      { passive: true, signal: wheelAbort.signal });
                    scrollY
                    """).WaitAsync(token) is not { } initial)
                    throw new InvalidOperationException("The wheel input fixture failed.");
                var start = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var lastInput = start;
                for (var n = 0; n < 8; n++)
                {
                    lastInput = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    if (native) page.SendProbeWheel();
                    else if (!page.StartWheelGlide(-120, 3, new Point(100, 100), ModifierKeys.None, false, false))
                        throw new InvalidOperationException("The wheel input was rejected.");
                    await Task.Delay(45, token);
                }
                var released = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await Task.Delay(600, token);
                var json = await page.Execute("wheelAbort.abort(); wheelPositions").WaitAsync(token);
                var positions = JsonSerializer.Deserialize<double[][]>(json ?? "null") ?? [];
                var origin = JsonSerializer.Deserialize<double>(initial);
                var travel = positions.Length == 0 ? 0 : positions[^1][1] - origin;
                // Native travel honours this machine's Windows wheel settings.
                if (positions.Length < 2 || travel <= 0 || !native && Math.Abs(travel - 8 * 3 * WheelGlide.Line) > 1)
                {
                    var queued = page.WheelQueueState;
                    var state = await page.Execute("[wheelCount, wheelReceived, wheelModified, document.visibilityState, scrollY, innerHeight, document.documentElement.scrollHeight]").WaitAsync(token);
                    await Task.Delay(500, token);
                    var later = await page.Execute("scrollY").WaitAsync(token);
                    throw new InvalidOperationException($"Unexpected wheel travel: {travel} (native={native}, burst={i}, start={origin}, state={state}, queue={queued}, later={later}).");
                }
                // Exclude the spring's subpixel tail from active-frame gaps.
                var moving = positions.TakeWhile(p => p[0] <= released).ToArray();
                if (moving.Length < 2) throw new InvalidOperationException("The wheel stalled.");
                var gaps = moving.Zip(moving.Skip(1), (a, b) => b[0] - a[0]).Order().ToArray();
                bursts.Add(new { firstMs = positions[0][0] - start, moves = moving.Length, travel,
                    firstPixels = positions[0][1] - origin,
                    tailMs = positions[^1][0] - lastInput,
                    p95Ms = gaps[(int)((gaps.Length - 1) * .95)], worstMs = gaps[^1] });
            }
        }
        finally { prefs.WheelGlides = saved; }
        return bursts;
    }

    private static async Task<object> MeasurePageScroll(TabPage page, CancellationToken token)
    {
        // Collect timestamps in the renderer so host scheduling and interprocess
        // round trips do not become part of the measured frame intervals.
        const string script = """
            (() => {
              scrollTo(0, 0);
              const frames = window.searchScrollFrames = [];
              function frame(t) {
                frames.push([t, scrollY]);
                const index = frames.length - 1, n = index % 70;
                if (index >= 210) return;
                const delta = n < 10 ? 28 : n < 55 ? 28 * 1.3 * .94 ** (n - 10) : 0;
                if (delta) scrollBy(0, index < 140 ? delta : -delta);
                requestAnimationFrame(frame);
              }
              requestAnimationFrame(frame);
              return true;
            })()
            """;
        if (await page.Execute(script).WaitAsync(token) != "true")
            throw new InvalidOperationException("The scroll fixture could not start.");
        while (await page.Execute("window.searchScrollFrames?.length >= 211").WaitAsync(token) != "true")
            await Task.Delay(100, token);
        var json = await page.Execute("window.searchScrollFrames").WaitAsync(token);
        var frames = JsonSerializer.Deserialize<double[][]>(json ?? "null") ?? [];
        if (frames.Length != 211 || frames.Any(row => row.Length != 2) || frames.Max(row => row[1]) <= 0)
            throw new InvalidOperationException("The page did not scroll.");
        return Summary(frames.Select(row => (row[0], row[1])).ToList(), scroll: true);
    }

    internal static object Summary(List<(double Time, double Position)> frames, bool scroll)
    {
        if (frames.Count < 2) throw new InvalidOperationException("Too few rendering events for frame measurements.");
        var ticks = frames.Select(frame => frame.Time).ToArray();
        var positions = frames.Select(frame => frame.Position).ToArray();
        var moves = ticks.Where((_, i) => i > 0 && Math.Abs(positions[i] - positions[i - 1]) > .01 &&
            (scroll || Math.Abs(positions[i - 1] - positions[^1]) > 1)).ToArray();
        var gaps = moves.Zip(moves.Skip(1), (a, b) => b - a).Where(gap => !scroll || gap < 150).Order().ToArray();
        var intervals = ticks.Zip(ticks.Skip(1), (a, b) => b - a).Order().ToArray();
        var median = Percentile(gaps, .5);
        return new
        {
            ticks = frames.Count, gapMedian = Percentile(intervals, .5), gapP95 = Percentile(intervals, .95),
            gapMax = intervals[^1], late = intervals.Count(gap => gap > 13),
            moves = moves.Length, median, p95 = Percentile(gaps, .95), worst = Percentile(gaps, 1),
            @long = gaps.Count(gap => gap > median * 1.5),
            offsetFrom = positions[0], offsetTo = positions[^1], travel = positions.Max() - positions.Min()
        };

        static double Percentile(double[] sorted, double p) => sorted.Length == 0 ? 0 :
            Math.Round(sorted[(int)((sorted.Length - 1) * p + .5)], 1);
    }
}

internal sealed partial class WpfSettings
{
    internal async Task<object> MeasureSearch(CancellationToken token)
    {
        var samples = new List<object>();
        foreach (var query in new[] { "a", "ap", "app", "appearance", "tabs", "privacy.gpc", "sidebar" })
        {
            var start = Stopwatch.GetTimestamp();
            search.Text = query;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            // A category scan can yield before finding anything. An empty
            // results area isn't a first result, even if the input has painted.
            var checkpoint = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            while (!searchComplete && (renderedQuery != query || contentRows.Children.Count == 0))
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            var first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            if (!searchComplete || renderedQuery != query || contentRows.Children.Count == 0)
                throw new InvalidOperationException($"Incomplete settings results for {query}.");
            samples.Add(new { query, checkpointMs = Math.Round(checkpoint, 1), firstMs = Math.Round(first, 1),
                completeMs = Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1),
                groups = contentRows.Children.Count });
        }
        return samples;
    }
}

internal sealed partial class TabPage
{
    internal string WheelQueueState => $"rendering={wheelRendering}, outstanding={wheelInFlight}, due={wheelFrameDue}";

    internal void SendProbeWheel(bool positionOnly = false)
    {
        // Feed WebView2 directly, without moving the user's mouse or
        // delivering input to whichever program is in the foreground.
        if (WebViewBase?.GetValue(control) is not { } basis ||
            WebViewController?.GetValue(basis) is not CoreWebView2CompositionController controller)
            throw new InvalidOperationException("The wheel probe requires a live composition controller.");
        if (positionOnly) controller.SendMouseInput(CoreWebView2MouseEventKind.Move, 0, 0, new(100, 100));
        else controller.SendMouseInput(CoreWebView2MouseEventKind.Wheel, 0, unchecked((uint)-120), new(100, 100));
    }
}

internal sealed partial class BrowserWindow
{
    // SEARCH_PERF_PAGES=1 measures live renderer costs as well as native UI.
    // Keep a different draft and scroll offset on each page through two passes.
    internal async Task<object> MeasureLoadedPages(string origin, CancellationToken token)
    {
        var tabs = new List<TabPage>();
        var loads = new List<double>();
        var switches = new List<double>();
        var home = Active!;
        for (var n = 0; n < 10; n++)
        {
            var url = $"{origin}/page-{n}";
            var start = Stopwatch.GetTimestamp();
            var page = GetPage(OpenTab(url));
            await page.StartAsync().WaitAsync(token);
            while (page.Loading || page.Core?.Source != url || await page.Execute("document.readyState").WaitAsync(token) != "\"complete\"")
                await Task.Delay(10, token);
            loads.Add(Elapsed(start));
            tabs.Add(page);
            await page.Execute($$"""
                (() => {
                    document.title = "Article {{n}}";
                    const input = document.createElement('textarea');
                    document.body.prepend(input);
                    input.value = 'draft-{{n}}';
                    const article = document.querySelector('article');
                    for (let i = 0; i < 80; i++) document.body.append(article.cloneNode(true));
                    scrollTo(0, {{100 + n * 10}});
                })()
                """).WaitAsync(token);
            await Task.Delay(140, token);
        }
        var loaded = await Snapshot();
        // Measure the time from the page changing its title to the mounted
        // sidebar button reflecting it. Include a layout pass in the timing.
        var titles = new List<double>();
        foreach (var page in tabs.Where(p => p.Tab != Active && shortcutRows.ContainsKey(p.Tab.Id)).Take(3))
        {
            var title = $"Changed article {titles.Count}";
            var start = Stopwatch.GetTimestamp();
            await page.Execute($"document.title = '{title}'").WaitAsync(token);
            while (!shortcutRows.TryGetValue(page.Tab.Id, out var button) ||
                System.Windows.Automation.AutomationProperties.GetName(button) != title)
                await Task.Delay(1, token);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            titles.Add(Elapsed(start));
        }
        if (titles.Count == 0) throw new InvalidOperationException("Missing visible background tab.");
        await VisitAll(switches);
        await VisitAll(switches);
        var switched = await Snapshot();
        // Advance the same idle sweep the window runs each minute. This is well
        // before the default sleep deadline. Each page must still answer in place.
        await CheckInactive(DateTimeOffset.UtcNow.AddMinutes(2), false, MemoryPressure.Normal);
        var idle = await Snapshot();
        var returns = new List<double>();
        await VisitAll(returns);

        var navigations = new List<double>();
        var dispatch = new List<double>();
        for (var n = 0; n < 6; n++)
        {
            var url = $"{origin}/address-{n}";
            var start = Stopwatch.GetTimestamp();
            Navigate(url, typed: true);
            dispatch.Add(Elapsed(start));
            var current = ActivePage ?? throw new InvalidOperationException("Lost the active WebView.");
            while (current.Loading || current.Core?.Source != url ||
                await current.Execute("location.href + ' ' + document.readyState").WaitAsync(token) != $"\"{url} complete\"")
                await Task.Delay(5, token);
            navigations.Add(Elapsed(start));
            await Task.Delay(140, token);
        }
        object? input = null;
        if (Environment.GetEnvironmentVariable("SEARCH_PERF_INPUT") == "1")
        {
            var taps = new List<double>();
            for (var n = 0; n < 16; n++)
            {
                var before = Active;
                var start = Stopwatch.GetTimestamp();
                RunShortcut(Key.Tab, ModifierKeys.Control);
                AcceptSwitcher();
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                if (Active == before || ActivePage == null) throw new InvalidOperationException("Ctrl+Tab lost the live page.");
                taps.Add(Elapsed(start));
                await Task.Delay(65, token);
            }
            var live = ActivePage!;
            await live.Execute("document.body.style.minHeight = '18000px'").WaitAsync(token);
            input = new { taps, wheel = await FrameBench.MeasureWheel(live, Prefs, token) };
        }
        Select(home, focus: false);
        foreach (var page in tabs) CloseTab(page.Tab, single: true, remember: false);
        tabs.Clear();
        var closed = await Snapshot();
        return new { loads, titles, switches, returns, navigations, dispatch, loaded, switched, idle, closed, input };

        async Task VisitAll(List<double> timings)
        {
            for (var n = 0; n < tabs.Count; n++)
            {
                var page = tabs[n];
                var start = Stopwatch.GetTimestamp();
                Select(page.Tab, focus: false);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
                if (Active != page.Tab || await page.Execute(
                    $"document.querySelector('textarea').value === 'draft-{n}' && Math.abs(scrollY - {100 + n * 10}) <= 1").WaitAsync(token) != "true")
                    throw new InvalidOperationException($"Page {n} lost state after switching.");
                timings.Add(Elapsed(start));
                await Task.Delay(65, token);
            }
        }

        static double Elapsed(long start) => Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2);

        async Task<object> Snapshot()
        {
            await Task.Delay(1500, token);
            using var host = Process.GetCurrentProcess();
            // Committed bytes include paged-out memory. Report resident bytes
            // separately by process kind, as shared pages can appear in several.
            var privateBytes = new Dictionary<string, long> { ["Host"] = host.PrivateMemorySize64 };
            var workingSet = new Dictionary<string, long> { ["Host"] = host.WorkingSet64 };
            foreach (var info in app.Runtime.GetProcessInfos())
            {
                try
                {
                    using var child = Process.GetProcessById(info.ProcessId);
                    var kind = info.Kind.ToString();
                    privateBytes[kind] = privateBytes.GetValueOrDefault(kind) + child.PrivateMemorySize64;
                    workingSet[kind] = workingSet.GetValueOrDefault(kind) + child.WorkingSet64;
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException) { }
            }
            return new { privateBytes, workingSet,
                managedBytes = GC.GetTotalMemory(false), committedHeapBytes = GC.GetGCMemoryInfo().TotalCommittedBytes,
                collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) },
                elapsedMs = Math.Round((DateTime.UtcNow - host.StartTime.ToUniversalTime()).TotalMilliseconds),
                hostCpuMs = host.TotalProcessorTime.TotalMilliseconds, allocatedMiB = GC.GetTotalAllocatedBytes() >> 20 };
        }
    }

    internal Task<object> MeasureSettingsSearch(CancellationToken token) => settings!.MeasureSearch(token);

    internal async Task VerifyLongColumn(CancellationToken token)
    {
        var scroller = tabScroller ?? throw new InvalidOperationException("Missing tab list.");
        scroller.ScrollToBottom();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
        var last = browser.Space.Tabs[^1];
        if (Active is not { } active || scroller.ScrollableHeight <= 0 ||
            scroller.ScrollableHeight - scroller.VerticalOffset > 1 ||
            !shortcutRows.ContainsKey(active.Id) || !shortcutRows.ContainsKey(last.Id))
            throw new InvalidOperationException("A long tab list must reach its last row and retain the selected row.");
        var index = browser.Space.Tabs.IndexOf(active);
        if (index >= 0 && index + 1 < browser.Space.Tabs.Count &&
            shortcutRows[active.Id].TranslatePoint(default, scroller).Y < -scroller.ViewportHeight &&
            shortcutRows.ContainsKey(browser.Space.Tabs[index + 1].Id))
            throw new InvalidOperationException("Keeping a distant active tab mounted also built its offscreen neighbor.");
    }

    internal async Task<List<object>> MeasureFolds(CancellationToken token)
    {
        var presses = new List<object>();
        for (var n = 0; n < 4; n++)
        {
            var was = Prefs.Sidebar == SidebarState.Hidden;
            var widths = new List<double>();
            var frames = await SampleFrames(() =>
            {
                if (widths.Count == 0 || widths[^1] != page.ActualWidth) widths.Add(page.ActualWidth);
                var column = foldingAway ? (FrameworkElement)edgeColumn : sidebar;
                return column.IsVisible ? column.RenderTransform.Value.OffsetX : -Prefs.SidebarWidth;
            }, async () =>
            {
                Fold();
                await Task.Delay(600, token);
            }, scroll: false);
            var folded = Prefs.Sidebar == SidebarState.Hidden;
            if (was == folded) throw new InvalidOperationException("The sidebar did not toggle.");
            presses.Add(new { was, folded, widths, frames });
            await Task.Delay(350, token);
        }
        return presses;
    }

    internal async Task<object> MeasureColumnScroll(CancellationToken token)
    {
        var scroller = tabScroller ?? throw new InvalidOperationException("Missing tab list.");
        scroller.ScrollToTop();
        await Task.Delay(250, token);
        var frames = await SampleFrames(() => scroller.VerticalOffset, async () =>
        {
            double offset = 0;
            for (var i = 0; i < 70; i++)
            {
                offset += i < 20 ? 14 : 14 * Math.Pow(.95, i - 20);
                scroller.ScrollToVerticalOffset(offset);
                await Task.Delay(TimeSpan.FromSeconds(1d / 120), token);
            }
            await Task.Delay(600, token);
        }, scroll: true);
        if (scroller != tabScroller || scroller.VerticalOffset <= 0)
            throw new InvalidOperationException("The sampled tab list did not scroll.");
        return frames;
    }

    private static async Task<object> SampleFrames(Func<double> position, Func<Task> run, bool scroll)
    {
        var frames = new List<(double, double)>();
        TimeSpan? last = null;
        void Tick(object? sender, EventArgs args)
        {
            if (args is not RenderingEventArgs tick || last == tick.RenderingTime) return;
            last = tick.RenderingTime;
            frames.Add((tick.RenderingTime.TotalMilliseconds, position()));
        }
        using var process = Process.GetCurrentProcess();
        var start = process.TotalProcessorTime;
        CompositionTarget.Rendering += Tick;
        try { await run(); }
        finally { CompositionTarget.Rendering -= Tick; }
        process.Refresh();
        var cpuMs = (process.TotalProcessorTime - start).TotalMilliseconds;
        return new { cpuMs, timing = FrameBench.Summary(frames, scroll) };
    }
}
