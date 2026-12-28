using System.Text;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DeveloperPerformanceTests
{
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private static DeveloperPerformanceProfile Load(string input) =>
        DeveloperPerformanceTrace.Import(Encoding.UTF8.GetBytes(input), "fixture");

    [Fact]
    public void ScreenshotStripChoosesLatestFrameBySlotAndPreservesEmptyPrefix()
    {
        var frames = new DeveloperPerformanceScreenshots();
        var data = DeveloperPerformanceScreenshots.Decode("data:image/png;base64," + Pixel);
        Assert.NotNull(data);
        Assert.Equal(data, DeveloperPerformanceScreenshots.Decode(Pixel));
        Assert.Null(DeveloperPerformanceScreenshots.Decode("not an image"));
        Assert.Null(DeveloperPerformanceScreenshots.Decode(Convert.ToBase64String("plain text"u8)));
        Assert.True(frames.Add(80, data));
        Assert.True(frames.Add(30, data));
        Assert.True(frames.Add(50, data));
        Assert.Null(frames.At(25));
        Assert.Equal(30, frames.At(29.5)!.Time);
        Assert.Equal(50, frames.At(76)!.Time);
        Assert.Equal(80, frames.At(80)!.Time);
        Assert.Empty(frames.Strip(100, 0, 20));
        Assert.Empty(frames.Strip(100, 100, -1));
        Assert.Equal([(20d, 30d), (40d, 50d), (60d, 80d), (80d, 80d)],
            frames.Strip(100, 100, 20).Select(row => (row.X, row.Shot.Time)));
        Assert.False(frames.Add(-1, data));
        Assert.False(frames.Add(double.NaN, data));
        Assert.False(frames.Add(100, new byte[DeveloperPerformanceScreenshots.FrameBytes + 1]));
        while (frames.Frames.Count < DeveloperPerformanceScreenshots.Limit)
            Assert.True(frames.Add(120, data));
        Assert.False(frames.Add(120, data));
    }

    [Fact]
    public void OffThreadChromeAndWebKitScreenshotsStayOutOfEventLogAndRoundTrip()
    {
        var profile = Load("""
            [{"pid":4,"tid":3,"ph":"M","name":"thread_name","args":{"name":"CrRendererMain"}},
             {"pid":4,"tid":3,"ph":"X","name":"Layout","ts":20000,"dur":5000},
             {"pid":9,"tid":2,"ph":"O","name":"Screenshot","ts":23000,"args":{"snapshot":"PIXEL"}},
             {"pid":9,"tid":2,"ph":"O","name":"Screenshot","ts":24000,"args":{"snapshot":"invalid"}}]
            """.Replace("PIXEL", Pixel));
        Assert.Single(profile.Events);
        Assert.Equal(3, Assert.Single(profile.Screenshots.Frames).Time);
        var bytes = DeveloperPerformanceTrace.Export(profile);
        using var doc = JsonDocument.Parse(bytes);
        var shot = doc.RootElement.EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == "Screenshot");
        Assert.Equal("O", shot.GetProperty("ph").GetString());
        Assert.Equal(Pixel, shot.GetProperty("args").GetProperty("snapshot").GetString());
        var copy = DeveloperPerformanceTrace.Import(bytes, "copy");
        Assert.Equal(3, Assert.Single(copy.Screenshots.Frames).Time);
        var safari = Load("""
            [{"type":"Screenshot","startTime":12,"data":{"imageData":"data:image/png;base64,PIXEL"}}]
            """.Replace("PIXEL", Pixel));
        Assert.Empty(safari.Events);
        Assert.Equal(0, Assert.Single(safari.Screenshots.Frames).Time);
    }

    [Fact]
    public void DimmingInheritsScriptSiteWhileExplicitFirstPartyChildrenStayBright()
    {
        var profile = new DeveloperPerformanceProfile([
            new("JavaScriptFrame", "vendor", 0, 40, "https://cdn.third.test/script.js:2"),
            new("Layout", "nested", 1, 2, Depth: 1),
            new("FunctionCall", "inline", 3, 5, "about:blank", 1),
            new("FunctionCall", "ours", 9, 10, "https://app.example.co.uk/main.js", 1),
            new("Paint", "nested", 10, 4, Depth: 2),
            new("NetworkRequest", "Script", 12, 4, "https://cdn.third.test/asset.js"),
            new("FunctionCall", "idle", 42, 4)
        ], 50, "test", pageAddress: "https://shop.example.co.uk/account?private=1");
        Assert.Equal("example.co.uk", profile.PageSite);
        Assert.Equal("127.0.0.1", DeveloperPerformanceThirdParties.Site("http://127.0.0.1:8123"));
        Assert.Null(DeveloperPerformanceThirdParties.Site("data:text/javascript,test"));
        Assert.Equal([0, 1, 2], DeveloperPerformanceThirdParties.Dimmed(profile).Order());
        var copy = DeveloperPerformanceTrace.Import(DeveloperPerformanceTrace.Export(profile), "loaded");
        Assert.Equal(profile.PageSite, copy.PageSite);
        Assert.Equal([0, 1, 2], DeveloperPerformanceThirdParties.Dimmed(copy).Order());
        Assert.Empty(DeveloperPerformanceThirdParties.Dimmed(new DeveloperPerformanceProfile(profile.Events, 50, "unknown")));
    }

    [Fact]
    public void CpuProfileCoalescesSamplesAndAccountsForDirectChildren()
    {
        var profile = Load("""
            {"startTime":0,"endTime":5000,"timeDeltas":[1000,1000,1000],"samples":[3,3,2],"nodes":[
                {"id":1,"callFrame":{"functionName":"(root)"},"children":[2]},
                {"id":2,"callFrame":{"functionName":"caller"},"children":[3]},
                {"id":3,"callFrame":{"functionName":"leaf","url":"https://me:password@fixture.test/a.js?token=redacted#fragment","lineNumber":3}}
            ]}
            """);
        Assert.Equal(5, profile.Duration);
        Assert.Collection(profile.Events,
            caller => Assert.Equal(new DeveloperPerformanceEvent("JavaScriptFrame", "caller", 1, 4), caller),
            leaf => Assert.Equal(new DeveloperPerformanceEvent("JavaScriptFrame", "leaf", 1, 2, "https://fixture.test/a.js:4", 1)
                { Source = new("https://fixture.test/a.js", 4, null) }, leaf));
        Assert.Contains(new DeveloperPerformanceProfile.Activity("caller", 2, 4, 1), profile.Activities(true));
        Assert.Contains(new DeveloperPerformanceProfile.Activity("caller › leaf", 2, 2, 1), profile.Activities(false));
        Assert.Contains(new DeveloperPerformanceProfile.Activity("caller", 1, 2, 1),
            profile.Activities(true, new PerformanceRange(2, 4)));
        Assert.Equal("script.js", DeveloperPerformanceProfile.Url("file:///private/project/script.js?token=a"));
        Assert.Empty(DeveloperPerformanceProfile.Url("data:text/javascript,secret"));
    }

    [Fact]
    public void IndependentNetworkTimingKeepsRedirectsAndOmitsHeadersAndQueries()
    {
        var traffic = new DeveloperPerformanceTraffic();
        void Apply(string method, string json, double elapsed)
        {
            using var doc = JsonDocument.Parse(json);
            traffic.Apply("Network." + method, doc.RootElement, elapsed);
        }
        Apply("requestWillBeSent", """
            {"requestId":"1","timestamp":2,"request":{"url":"https://test.invalid/start?token=hidden","headers":{"Authorization":"private"}}}
            """, 50);
        Apply("requestWillBeSent", """
            {"requestId":"1","timestamp":2.5,"type":"Document","request":{"url":"https://test.invalid/next#secret"}}
            """, 550);
        Apply("responseReceived", """{"requestId":"1","timestamp":3,"response":{"status":200}}""", 1050);
        Apply("loadingFinished", """{"requestId":"1","timestamp":3.5}""", 1550);
        Assert.Collection(traffic.Events(2000),
            first => Assert.Equal(new DeveloperPerformanceEvent("NetworkRequest","Resource · redirect",50,500,"https://test.invalid/start"), first),
            next => Assert.Equal(new DeveloperPerformanceEvent("NetworkRequest","Document · 200",550,1000,"https://test.invalid/next"), next));
    }

    [Fact]
    public void ChromeTraceSelectsRendererAndConvertsMicroseconds()
    {
        var profile = Load("""
            {"traceEvents":[
                {"pid":4,"tid":3,"ph":"M","name":"thread_name","args":{"name":"CrRendererMain"}},
                {"pid":4,"tid":4,"ph":"X","name":"Background","ts":1,"dur":10},
                {"pid":4,"tid":3,"ph":"B","name":"EvaluateScript","ts":20000},
                {"pid":4,"tid":3,"ph":"i","name":"TimeStamp","ts":21000,"args":{"data":{"message":"user timing"}}},
                {"pid":4,"tid":3,"ph":"E","ts":23000},
                {"pid":4,"tid":3,"ph":"X","name":"Layout","ts":26000,"dur":1500}
            ]}
            """);
        Assert.Equal(7.5, profile.Duration);
        Assert.Collection(profile.Events,
            script => Assert.Equal(new DeveloperPerformanceEvent("EvaluateScript", "EvaluateScript", 0, 3), script),
            mark => Assert.Equal(new DeveloperPerformanceEvent("TimeStamp", "TimeStamp", 1, 0, "user timing", 1), mark),
            layout => Assert.Equal(new DeveloperPerformanceEvent("Layout", "Layout", 6, 1.5), layout));
    }

    [Fact]
    public void NestedWebKitRecordsAndTraceRoundTripRetainTimingAndMetrics()
    {
        var profile = Load("""
            {"records":[{"type":"RenderingFrame","startTime":10,"endTime":11,
                "children":[{"type":"Paint","startTime":10.25,"endTime":10.5,"data":{"name":"Page"}}]}]}
            """);
        Assert.Equal(1000, profile.Duration);
        Assert.Equal(new DeveloperPerformanceEvent("Paint", "Page", 250, 250, "", 1), profile.Events[1]);
        var recording = new DeveloperPerformanceProfile(profile.Events, 1200, "fixture", new() { ["JSHeapUsedSize"] = 1024 });
        recording.Annotations.Add(new(Guid.NewGuid(), "Page render", new PerformanceRange(0, 1000)));
        recording.Annotations.Add(DeveloperPerformanceAnnotation.Link(profile.Events[0], profile.Events[1]));
        var bytes = DeveloperPerformanceTrace.Export(recording);
        using var document = JsonDocument.Parse(bytes);
        Assert.Equal("CrRendererMain", document.RootElement[1].GetProperty("args").GetProperty("name").GetString());
        var copy = DeveloperPerformanceTrace.Import(bytes, "copy");
        Assert.Equal(recording.Events, copy.Events);
        Assert.Equal(1200, copy.Duration);
        Assert.Equal(1024, copy.Metrics["JSHeapUsedSize"]);
        Assert.Equal(recording.Annotations, copy.Annotations);
        Assert.Equal(1, copy.Annotations[1].To!.Find(copy.Events));
    }

    [Fact]
    public void TraceChoosesBusiestMainAndKeepsSeparateThreadStacksWithoutMetadata()
    {
        var renderer = Load("""
            [{"pid":1,"tid":1,"ph":"M","name":"thread_name","args":{"name":"CrRendererMain"}},
             {"pid":2,"tid":1,"ph":"M","name":"thread_name","args":{"name":"CrRendererMain"}},
             {"pid":1,"tid":1,"ph":"X","name":"Preload","ts":10},
             {"pid":2,"tid":1,"ph":"R","name":"MarkDOMContent","ts":150},
             {"pid":2,"tid":1,"ph":"R","name":"from-page","cat":"blink.user_timing","ts":152}]
            """);
        Assert.Collection(renderer.Events,
            entry => Assert.Equal("PageTiming", entry.Type),
            entry => Assert.Equal("Mark", entry.Type));
        var mixed = Load("""
            [{"tid":1,"ph":"B","name":"Layout","ts":2000},
             {"tid":2,"ph":"B","name":"Paint","ts":3000},
             {"tid":1,"ph":"E","ts":4500},
             {"tid":2,"ph":"E","ts":5000}]
            """);
        Assert.Equal(2.5, mixed.Events[0].Duration);
        Assert.Equal(2, mixed.Events[1].Duration);
    }

    [Fact]
    public void FlameChartWheelModesRouteBothAxesAndKeepControlZoom()
    {
        Assert.Equal((0, 0, -30), DeveloperFlameChartNavigation.Move(false, 0, -30, false, false));
        Assert.Equal((0, -30, 0), DeveloperFlameChartNavigation.Move(false, 0, -30, false, true));
        Assert.Equal((0, 12, 8), DeveloperFlameChartNavigation.Move(false, 12, 8, false, false));
        Assert.Equal((-30, 12, 0), DeveloperFlameChartNavigation.Move(true, 12, -30, false, false));
        Assert.Equal((0, 0, -30), DeveloperFlameChartNavigation.Move(true, 0, -30, false, true));
        Assert.Equal((0, 0, 12), DeveloperFlameChartNavigation.Move(true, 12, 0, false, true));
        Assert.Equal((-30, 0, 0), DeveloperFlameChartNavigation.Move(true, 12, -30, true, true));
        Assert.Equal((-30, 0, 0), DeveloperFlameChartNavigation.Move(false, 12, -30, true, false));
    }

    [Fact]
    public void FlameHidesMergeIntoTheNearestVisibleCallerAndResetWithinOneBranch()
    {
        var trace = new DeveloperPerformanceProfile([
            new("JavaScriptFrame", "parent", 0, 10),
            new("JavaScriptFrame", "repeat", 1, 8, Depth: 1),
            new("Mark", "timing", 2, 0),
            new("JavaScriptFrame", "repeat", 2, 5, Depth: 2),
            new("JavaScriptFrame", "leaf", 3, 2, Depth: 3),
            new("JavaScriptFrame", "repeat", 11, 3)
        ], 14, "Flame chart");
        var hides = trace.Hides;
        var original = DeveloperPerformanceTrace.Export(trace);

        Assert.True(hides.CanHideRepeating(1));
        hides.HideChildren(1, repeatsOnly: true);
        Assert.Equal([3], hides.Hidden.Order());
        Assert.Equal(2, hides.Depths[4]);
        Assert.Contains(trace.Activities(false), row => row.Name == "parent › repeat › leaf");
        Assert.Equal([1, 5], DeveloperPerformanceFind.Matches("repeat", trace.Events, hides.Hidden));
        Assert.False(hides.CanHideRepeating(1));
        Assert.True(hides.CanResetChildren(1));

        hides.HideFunction(1);
        Assert.Equal([1, 3, 5], hides.Hidden.Order());
        Assert.Equal(1, hides.Depths[4]);
        Assert.Contains(trace.Activities(false), row => row.Name == "parent › leaf");
        Assert.Contains(trace.Activities(true), row => row.Name == "parent" && row.Self == 8);

        hides.ResetChildren(0);
        Assert.Equal([5], hides.Hidden.Order());
        Assert.Equal(3, hides.Depths[4]);
        hides.HideChildren(0, repeatsOnly: false);
        Assert.Equal([1, 3, 4, 5], hides.Hidden.Order());
        Assert.DoesNotContain(2, hides.Hidden);

        hides.Reset();
        Assert.True(hides.IsEmpty);
        Assert.Empty(hides.Hidden);
        Assert.Equal(original, DeveloperPerformanceTrace.Export(trace));
    }

    [Fact]
    public void FindMatchesDetailsAndTypeCapsAndWraps()
    {
        DeveloperPerformanceEvent[] events =
            [new("Mark","Café",0,0), new("Layout","Frame",1,2,"cafe.js"),new("Measure","Init",4,1)];
        Assert.Equal([0,1], DeveloperPerformanceFind.Matches("  CAFE ", events));
        Assert.Equal([2], DeveloperPerformanceFind.Matches("measure", events));
        Assert.Empty(DeveloperPerformanceFind.Matches("  ", events));
        var many = Enumerable.Repeat(events[0], 11_000).ToArray();
        Assert.Equal(10_000, DeveloperPerformanceFind.Matches("mark", many).Count());
        var visible = DeveloperPerformanceFind.Matches("mark", many, Enumerable.Range(0, 10_000).ToHashSet());
        Assert.Equal(Enumerable.Range(10_000, 1_000), visible);
        Assert.Equal(-1, DeveloperPerformanceFind.Step(-1,0,false));
        Assert.Equal(1, DeveloperPerformanceFind.Step(-1,2,true));
        Assert.Equal(0, DeveloperPerformanceFind.Step(1,2,false));
        Assert.Equal(1, DeveloperPerformanceFind.Step(0,2,true));
        Assert.Equal("2 of 2", DeveloperPerformanceFind.Status(1,2));
        Assert.Equal("No matches", DeveloperPerformanceFind.Status(-1,0));
    }

    [Fact]
    public void FindSearchesAdditionalImportedFieldsAndRetainsOnlySanitizedAddresses()
    {
        var trace = Load("""
            [{"ph":"X","name":"FunctionCall","ts":1000,"dur":10,"args":{"data":{
                "name":"callback","detail":"event listener","functionName":"caféHandler","type":"DOMContentLoaded",
                "scriptName":"bundle.js","url":"https://user:pass@example.test/page?private-query#private-fragment","message":"from fixture"}}},
             {"type":"Paint","startTime":0.001,"data":{"url":"file:///W:/private-folder/paint.js","scriptName":"painting.js"}}]
            """);
        foreach (var profile in new[] { trace, DeveloperPerformanceTrace.Import(DeveloperPerformanceTrace.Export(trace), "Saved") })
        {
            foreach (var query in new[] { "CAFEHANDLER", "DOMContentLoaded", "bundle.js", "example.test/page", "from fixture" })
                Assert.Single(DeveloperPerformanceFind.Matches(query, profile.Events));
            foreach (var query in new[] { "paint.js", "painting.js" })
                Assert.Single(DeveloperPerformanceFind.Matches(query, profile.Events));
            foreach (var query in new[] { "private-query", "private-fragment", "user:pass", "private-folder" })
                Assert.Empty(DeveloperPerformanceFind.Matches(query, profile.Events));
        }
    }

    [Fact]
    public void FindKeepsTheZoomForAnOffscreenMatchAndExpandsForALongMatch()
    {
        var window = new PerformanceRange(20, 40);
        Assert.Equal(window, DeveloperPerformanceFind.Reveal(window, 100, new("Mark", "visible", 22, 0)));
        Assert.Equal(new PerformanceRange(60, 80),
            DeveloperPerformanceFind.Reveal(window, 100, new("Layout", "later", 68, 4)));
        Assert.Equal(new PerformanceRange(80, 100),
            DeveloperPerformanceFind.Reveal(window, 100, new("Mark", "last", 100, 0)));
        Assert.Equal(new PerformanceRange(38, 100),
            DeveloperPerformanceFind.Reveal(window, 100, new("Measure", "long", 50, 40)));
    }

    [Fact]
    public void ZoomReplacesDescendantsAtNearestContainingBreadcrumb()
    {
        var path = new DeveloperPerformanceBreadcrumbs(100);
        path.Push(new(5,95));
        path.Push(new(20,40));
        path.Push(new(10,30));
        Assert.Equal(3, path.Ranges.Count);
        Assert.Equal(new PerformanceRange(10,30), path.Current);
        path.Select(0);
        path.Push(new(55,80));
        path.Push(new(55,80));
        path.Push(new(75,70));
        Assert.Equal(2, path.Ranges.Count);
        Assert.Equal(new PerformanceRange(55,80), path.Current);
        Assert.Equal("Full range (100 ms)", path.Label(0));
        Assert.Equal("25 ms", path.Label(1));
        path.Select(0);
        Assert.Equal(2, path.Ranges.Count);
        path.Reset(1250);
        Assert.Single(path.Ranges);
        Assert.Equal("Full range (1.25 s)", path.Label(0));
        Assert.Equal("", path.Label(1));
        Assert.Equal("120 µs", DeveloperPerformanceRuler.Label(.12));
        Assert.Equal(20, DeveloperPerformanceRuler.Step(100, 400));
        Assert.Equal([20d, 40d, 60d, 80d], DeveloperPerformanceRuler.Ticks(new(5, 95), 400));
    }

    [Fact]
    public void HistoryKeepsFiveMostRecentSessionsAndCaptureSettingsRoundTrip()
    {
        var history = new DeveloperPerformanceHistory();
        for (var index = 0; index < 6; index++)
            history.Add(new DeveloperPerformanceProfile([new("Mark","Start",0,0)], 5, "recording " + index));
        history.Add(history.Entries[2]);
        Assert.Equal(5, history.Entries.Count);
        Assert.Equal("recording 5",history.Entries[0].Label);
        Assert.Equal("recording 1",history.Entries[^1].Label);
        history.Clear();
        Assert.Empty(history.Entries);
        var prefs = new Preferences { InspectorPerformanceMemory = true, InspectorDisableJavaScriptSamples = true,
            InspectorDimThirdParties = true, InspectorPerformanceSidebar = false };
        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs));
        Assert.True(restored!.InspectorPerformanceMemory);
        Assert.True(restored.InspectorDisableJavaScriptSamples);
        Assert.True(restored.InspectorDimThirdParties);
        Assert.False(restored.InspectorPerformanceSidebar);
        Assert.True(JsonSerializer.Deserialize<Preferences>("{}")!.InspectorPerformanceSidebar);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"traceEvents":[{"ph":"E","ts":30}]}""")]
    [InlineData("""{"nodes":[],"samples":[],"timeDeltas":[]}""")]
    public void RejectsEmptyOrUnrecognizedTraces(string text) => Assert.Throws<InvalidDataException>(() => Load(text));
}
