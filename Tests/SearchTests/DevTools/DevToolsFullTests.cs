using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DevToolsFullTests
{
    [Fact]
    public void NetworkPreferencesRoundTripAndRejectUnsafeOrDuplicateChoices()
    {
        var profile = new DeveloperNetworkProfile(Guid.NewGuid().ToString("N"), "Commute", 120, 450, 300);
        var header = new DeveloperNetworkHeaderColumn("x-example", true);
        var preferences = new Preferences
        {
            InspectorThrottleProfiles =
            [
                null!, profile with { Id = "offline" }, profile with { DownKbps = -1 }, profile with { UpKbps = 10_000_001 },
                profile with { Label = "Offline" }, profile with { Label = " " }, profile with { Latency = 5001 },
                profile, profile with { Label = "Duplicate ID" }, profile with { Label = "commute", Id = Guid.NewGuid().ToString("N") }
            ],
            InspectorNetworkColumns = new([DeveloperNetworkColumn.Size], [DeveloperNetworkColumn.Domain],
                [null!, header, new("X-Example", true), new("x-example", false), new("invalid: value", false), new("", true)],
                new() { ["Domain"] = 173 }, true)
        };
        var loaded = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(preferences))!;
        Assert.Equal(profile, Assert.Single(DeveloperNetworkProfile.Valid(loaded.InspectorThrottleProfiles, ["Offline"])));
        var columns = loaded.InspectorNetworkColumns!;
        Assert.Equal(DeveloperNetworkColumn.Size, Assert.Single(columns.Hidden));
        Assert.Equal(DeveloperNetworkColumn.Domain, Assert.Single(columns.Fields));
        Assert.Equal([header, header with { IsRequest = false }], columns.HeaderColumns());
        Assert.Equal(173, columns.Widths["Domain"]);
        Assert.True(columns.GroupByFrame);
    }

    [Fact]
    public async Task ScriptReadsRetryMissingBytesButNeverAnEmptyOrCompletedScript()
    {
        var reads = new DeveloperSourcesGrouping.ScriptReads();
        int calls = 0;
        var bytes = await reads.Read(() => Task.FromResult<Memory<byte>?>(++calls < 2 ? (Memory<byte>?)null :
            new Memory<byte>(new byte[] { 12 })), CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal(new byte[] { 12 }, bytes.ToArray());

        calls = 0;
        var empty = await reads.Read(() =>
        {
            calls++;
            return Task.FromResult<Memory<byte>?>(Memory<byte>.Empty);
        }, CancellationToken.None);
        Assert.True(empty.IsEmpty);
        Assert.Equal(1, calls);

        calls = 0;
        var missing = await reads.Read(() => { calls++; return Task.FromResult<Memory<byte>?>(null); }, CancellationToken.None);
        Assert.True(missing.IsEmpty);
        Assert.Equal(3, calls);

        using var stop = new CancellationTokenSource();
        calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reads.Read(() =>
        {
            calls++;
            stop.Cancel();
            return Task.FromResult<Memory<byte>?>(null);
        }, stop.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void OverridesAreBoundToOneSuccessfulTopFrameScriptAndItsExactQuery()
    {
        const string page = "https://example.test/page";
        const string url = "https://example.test/app*.js?v=123";
        var entry = Assert.IsType<DeveloperSourceOverride>(DeveloperSourceOverride.Create(page, url, "js"));
        Assert.Equal(@"https://example.test/app\*.js\?v=123", entry.Pattern);
        Assert.Null(DeveloperSourceOverride.Create("file:///local", url, "js"));
        Assert.Null(DeveloperSourceOverride.Create("https://example.test:8443", url, "js"));
        Assert.Null(DeveloperSourceOverride.Create(page, "https://person@example.test/app.js", "js"));
        Assert.Null(DeveloperSourceOverride.Create(page, "http://example.test/app.js", "js"));
        Assert.Null(DeveloperSourceOverride.Create(page, url + "#fragment", "js"));
        Assert.Null(DeveloperSourceOverride.Create(page, url, "html"));
        var root = JsonSerializer.SerializeToElement(new { id = "top", url = page, securityOrigin = "https://example.test" });
        static JsonElement Reply(string address = url, string frameId = "top", string method = "GET",
            string resourceType = "Script", int responseStatusCode = 200) =>
            JsonSerializer.SerializeToElement(new { request = new { url = address, method }, frameId, resourceType, responseStatusCode });
        Assert.True(entry.Matches(Reply(), root));
        Assert.False(entry.Matches(Reply(address: url + "4"), root));
        Assert.False(entry.Matches(Reply(frameId: "child"), root));
        Assert.False(entry.Matches(Reply(method: "POST"), root));
        Assert.False(entry.Matches(Reply(resourceType: "Fetch"), root));
        Assert.False(entry.Matches(Reply(responseStatusCode: 302), root));
        Assert.False(entry.Matches(Reply(responseStatusCode: 403), root));
        Assert.False(entry.Matches(Reply(), JsonSerializer.SerializeToElement(new { id = "top", url = page, securityOrigin = "null" })));
        Assert.False(entry.Matches(Reply(), JsonSerializer.SerializeToElement(new
            { id = "top", url = "https://other.test/", securityOrigin = "https://other.test" })));
    }

    [Fact]
    public void OverrideHeadersPreservePoliciesAndRefuseUnexpectedTypesOrSignedBodies()
    {
        const string url = "https://example.test/style.css";
        var entry = Assert.IsType<DeveloperSourceOverride>(DeveloperSourceOverride.Create(url, url, "css"));
        static JsonElement Response(string type, string key = "Cache-Control", string val = "public") =>
            JsonSerializer.SerializeToElement(new
            {
                responseHeaders = new[]
                {
                    new { name = "content-type", value = type },
                    new { name = "Content-Security-Policy", value = "default-src 'self'" },
                    new { name = "Cross-Origin-Resource-Policy", value = "same-origin" },
                    new { name = "Content-Encoding", value = "gzip" },
                    new { name = "Content-Length", value = "998" },
                    new { name = key, value = val }
                }
            });
        var headers = Assert.IsType<List<DeveloperSourceOverride.Header>>(entry.Headers(Response("text/css")));
        Assert.Equal(4, headers.Count);
        Assert.Contains(new DeveloperSourceOverride.Header("Cache-Control", "no-store"), headers);
        Assert.Contains(new DeveloperSourceOverride.Header("content-type", "text/css; charset=utf-8"), headers);
        Assert.Contains(new DeveloperSourceOverride.Header("Content-Security-Policy", "default-src 'self'"), headers);
        Assert.Contains(new DeveloperSourceOverride.Header("Cross-Origin-Resource-Policy", "same-origin"), headers);
        Assert.Null(entry.Headers(Response("text/html")));
        Assert.Null(entry.Headers(Response("text/javascript")));
        Assert.Null(entry.Headers(Response("text/css", "Content-Type", "text/css")));
        Assert.Null(entry.Headers(Response("text/css", "Content-Digest")));
        Assert.Null(entry.Headers(Response("text/css", "X-Test", "a\r\nb")));
    }

    [Fact]
    public void WorkspaceMapsKnownFilesByOriginAndLongestSharedSuffix()
    {
        var root = Directory.CreateTempSubdirectory("Search-DevTools-");
        try
        {
            foreach (var file in new[] { "main.ts", "client/src/main.ts", "server/src/main.ts", "index.html",
                "node_modules/vendor.js", ".git/config", "deep/a b.css", "nested/main.ts", "src/main.js" })
            {
                var full = Path.Combine(root.FullName, file);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, file);
            }
            var folder = DeveloperSourcesWorkspace.Scan(root.FullName, "https://EXAMPLE.test:8888/page");
            Assert.Equal("https://example.test:8888", folder.Origin);
            Assert.Equal("index.html", folder.Match(folder.Origin + "/"));
            Assert.Equal("deep/a b.css", folder.Match(folder.Origin + "/css/a%20b.css?v=1#hash"));
            Assert.Equal("main.ts", folder.Match(folder.Origin + "/dist/main.ts"));
            Assert.Equal("server/src/main.ts", folder.Match(folder.Origin + "/dist/server/src/main.ts"));
            Assert.Equal("client/src/main.ts", folder.Match("webpack://app/./src/main.ts", authored: true));
            Assert.Null(folder.Match("webpack://app/./src/main.ts"));
            Assert.Null(folder.Match("file:///src/main.ts", authored: true));
            Assert.Null(folder.Match("http://example.test:8888/main.ts"));
            Assert.Null(folder.Match("https://example.test/main.ts"));
            Assert.Null(folder.Match("https://other.test:8888/main.ts", authored: true));
            Assert.Null(folder.Match(folder.Origin + "/vendor.js"));
            Assert.Null(folder.Match(folder.Origin + "/.git/config"));
            Assert.Throws<IOException>(() => folder.Read("../main.ts"));
            Assert.Throws<ArgumentException>(() => DeveloperSourcesWorkspace.Scan(root.FullName, "file:///test"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void WorkspacePreservesBomAndRefusesChangedMissingOversizedOrBinaryFiles()
    {
        var root = Directory.CreateTempSubdirectory("Search-DevTools-");
        try
        {
            var path = Path.Combine(root.FullName, "app.js");
            File.WriteAllText(path, "old", System.Text.Encoding.UTF8);
            var folder = DeveloperSourcesWorkspace.Scan(root.FullName, "http://localhost:9000/");
            var original = folder.Read("app.js");
            var saved = folder.Save(original, "edited\n");
            Assert.Equal(saved, folder.Read("app.js"));
            Assert.True(saved.Bom);
            Assert.Throws<IOException>(() => folder.Save(original, "stale"));
            Assert.Equal(saved, folder.Read("app.js"));
            File.WriteAllText(path, "binary\0");
            Assert.Throws<IOException>(() => folder.Read("app.js"));
            File.WriteAllBytes(path, new byte[512 * 1024 + 1]);
            Assert.Throws<IOException>(() => folder.Read("app.js"));
            File.Delete(path);
            Assert.ThrowsAny<IOException>(() => folder.Save(saved, "deleted"));
            Assert.False(File.Exists(path));
            Assert.Empty(root.EnumerateFiles());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("ignoreList")]
    [InlineData("x_google_ignoreList")]
    public void SourceLinksResolveAuthoredColumnsAndIgnoredFrames(string ignoreKey)
    {
        const string address = "https://example.test/compiled.js";
        var json = """
            {"version":3,"sources":["app.ts","vendor.ts"],"sourcesContent":["app","vendor"],
            "ignored":[1],"mappings":"EAAM,ECCA,E;ADAL"}
            """.Replace("ignored", ignoreKey);
        var map = new DeveloperSourceLinks();
        DeveloperSourcesGrouping.ReadMap(System.Text.Encoding.UTF8.GetBytes(json), address, links: map);
        Assert.Equal(4, map.Count);
        Assert.Equal(new DeveloperSourceLocation("https://example.test/app.ts", 1, 7), map.Linked(new(address, 1, 1)));
        Assert.Equal(new DeveloperSourceLocation("https://example.test/app.ts", 1, 7), map.Linked(new(address, 1, 4)));
        Assert.Equal(new DeveloperSourceLocation("https://example.test/vendor.ts", 2, 7, true), map.Linked(new(address, 1, 5)));
        Assert.Equal(new DeveloperSourceLocation(address, 1, 8), map.Linked(new(address, 1, 8)));
        Assert.Equal(new DeveloperSourceLocation(address, 3, 1), map.Linked(new(address, 3, 1)));
        Assert.Equal(new DeveloperSourceLocation(address, null, null), map.Linked(new(address, null, null)));
        var bounded = new DeveloperSourceLinks(2);
        DeveloperSourcesGrouping.ReadMap(System.Text.Encoding.UTF8.GetBytes(json), address, links: bounded);
        Assert.Equal(0, bounded.Count);
        Assert.Equal(new DeveloperSourceLocation(address, 1, 5), bounded.Linked(new(address, 1, 5)));
    }

    [Fact]
    public void IgnoreListedFramesPreserveOnlyInteriorBoundariesAndNeverHideEntireStacks()
    {
        var filtered = DeveloperIgnoredFrames.Filter<string>(["async", "lib", "app", "async", "lib", "await", "main", "async", "lib"],
            text => text == "lib", text => text is "async" or "await");
        Assert.Equal(["app", "await", "main"], filtered.Frames);
        Assert.Equal(3, filtered.Hidden);
        Assert.Equal("Show 3 more frames", DeveloperIgnoredFrames.ToggleTitle(filtered.Hidden, false));
        Assert.Equal("Show 1 more frame", DeveloperIgnoredFrames.ToggleTitle(1, false));
        Assert.Equal("Show less", DeveloperIgnoredFrames.ToggleTitle(1, true));
        var only = DeveloperIgnoredFrames.Filter<string>(["lib", "async", "lib"], _ => true, text => text == "async");
        Assert.Equal(0, only.Hidden);
        Assert.Equal(["lib", "async", "lib"], only.Frames);
        Assert.False(DeveloperSourceLocation.HasSource("[native code]"));
        Assert.False(DeveloperSourceLocation.HasSource("undefined"));
        Assert.False(DeveloperSourceLocation.HasSource(""));
    }

    [Fact]
    public void PerformanceLocationsSurviveTraceRoundTripWithoutCredentialsOrQuery()
    {
        using var entry = JsonDocument.Parse("""
            {"scriptName":"https://u:pass@fixture.test/script.js?token=hidden","scriptLine":"21","scriptColumn":"12",
             "url":"https://fixture.test/alt.js","lineNumber":3,"columnNumber":0}
            """);
        var call = DeveloperSourceLocation.FromEvent("FunctionCall", entry.RootElement);
        Assert.Equal(new DeveloperSourceLocation("https://fixture.test/script.js", 21, 12), call);
        Assert.Equal(new DeveloperSourceLocation("https://fixture.test/alt.js", 3, null),
            DeveloperSourceLocation.FromEvent("EvaluateScript", entry.RootElement));
        Assert.Equal(new DeveloperSourceLocation("https://fixture.test/alt.js", 4, 1),
            DeveloperSourceLocation.FromEvent("JavaScriptFrame", entry.RootElement, zeroBased: true));
        Assert.Null(DeveloperSourceLocation.FromEvent("Layout", entry.RootElement));
        var profile = new DeveloperPerformanceProfile([new("FunctionCall", "test", 0, 5) { Source = call }], 10, "example");
        var bytes = DeveloperPerformanceTrace.Export(profile);
        Assert.DoesNotContain("token", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Equal(call, Assert.Single(DeveloperPerformanceTrace.Import(bytes, "copy").Events).Source);
    }

    private static string Vlq(long value)
    {
        const string digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        var bits = value < 0 ? ((-value) << 1) | 1 : value << 1;
        var text = "";
        do
        {
            var digit = (int)(bits & 31);
            bits >>= 5;
            text += digits[bits == 0 ? digit : digit | 32];
        } while (bits > 0);
        return text;
    }

    [Fact]
    public void SourceMapHostileOffsetsAndCumulativeFieldsAreRejected()
    {
        const string address = "https://fixture.test/script.map";
        static byte[] Map(string mappings, long line = 0, long column = 0) =>
            JsonSerializer.SerializeToUtf8Bytes(new { version = 3, sections = new[] {
                new { offset = new { line, column }, map = new { version = 3, sources = new[] { "a.js" }, mappings } } } });
        var huge = Vlq(1L << 58);
        foreach (var mappings in new[] { string.Join(",", Enumerable.Repeat(huge, 64)),
            string.Join(",", Enumerable.Repeat("AA" + huge + "A", 64)), Vlq(int.MaxValue) + ",C",
            "AA" + Vlq(int.MaxValue) + "A,AACA", "g", "!", "AAAAAA" })
            Assert.Throws<InvalidDataException>(() => DeveloperSourcesGrouping.ReadMap(Map(mappings), address));
        foreach (var invalid in new[] { long.MaxValue, -1 })
        {
            Assert.Throws<InvalidDataException>(() => DeveloperSourcesGrouping.ReadMap(Map("AAAA", invalid), address));
            Assert.Throws<InvalidDataException>(() => DeveloperSourcesGrouping.ReadMap(Map("AAAA", 0, invalid), address));
        }
        Assert.Throws<InvalidDataException>(() => DeveloperSourcesGrouping.ReadMap(Map("AAAA;AAAA", int.MaxValue), address));
        Assert.Throws<InvalidDataException>(() => DeveloperSourcesGrouping.ReadMap(Map("CAAA", 0, int.MaxValue), address));
        var positions = new List<DeveloperSourcesGrouping.Position>();
        var files = DeveloperSourcesGrouping.ReadMap(Map("AAAA,CAAC;AACA", 3), address, positions.Add);
        Assert.Equal("https://fixture.test/a.js", Assert.Single(files).Url);
        Assert.Equal([3,3,4], positions.Select(item => item.Line));
        Assert.Equal([0,1,0], positions.Select(item => item.Column));
        Assert.Equal([0,0,1], positions.Select(item => item.OriginalLine));
    }

    [Fact]
    public void LargeInlineMapsDecodeInTheOriginalResponseAndIgnoreScriptLiterals()
    {
        var map = JsonSerializer.SerializeToUtf8Bytes(new { version = 3, sources = new[] { "module0.js" },
            mappings = "AAAA" + string.Concat(Enumerable.Repeat(",CAAC", 150000)) });
        var body = "sourceMappingURL=data:application/json;base64," + Convert.ToBase64String(map);
        var bytes = System.Text.Encoding.UTF8.GetBytes("/*# " + body + "*/\r\n");
        var decoded = DeveloperSourcesGrouping.InlineMapBytes(bytes);
        Assert.True(decoded.Span.SequenceEqual(map));
        Assert.Single(DeveloperSourcesGrouping.ReadMap(decoded, "https://fixture.test/script.js"));
        Assert.True(DeveloperSourcesGrouping.InlineMapBytes(System.Text.Encoding.UTF8.GetBytes("let a='" + body + "';")).IsEmpty);
    }

    [Fact]
    public void SourceMapReferencesAreCommentOnlyAndRestrictedToTheInspectedOrigin()
    {
        const string page = "https://fixture.test/app";
        const string source = "https://fixture.test/js/app.js";
        Assert.Null(DeveloperSourcesGrouping.Reference("let s = 'sourceMappingURL=a.map';"));
        Assert.Equal("a.map", DeveloperSourcesGrouping.Reference("/*# sourceMappingURL=a.map */"));
        Assert.Equal("b.map", DeveloperSourcesGrouping.Reference("//# sourceMappingURL=a.map\n//@ sourceMappingURL=b.map\n"));
        Assert.Equal("https://fixture.test/js/app.js.map", DeveloperSourcesGrouping.ExternalMap(page,source,"app.js.map")!.AbsoluteUri);
        foreach (var invalid in new[] { "file:///test.map", "https://other.test/script.map", "https://u:p@fixture.test/script.map",
            "http://fixture.test/script.map", "//localhost:9000/private.map", "/account" })
            Assert.Null(DeveloperSourcesGrouping.ExternalMap(page, source, invalid));
        Assert.Null(DeveloperSourcesGrouping.ExternalMap("https://other.test/",source,"app.map"));
    }

    [Fact]
    public void EmbeddedSourceMapsResolveOriginalsAndSkipMissingOrDuplicateContent()
    {
        const string script = "https://example.test/assets/index.js";
        const string map = """{"version":3,"sourceRoot":"../src","sources":["file.ts","./file.ts","missing.ts","a/b.ts"],"sourcesContent":["first","second",null,"other"]}""";
        var originals = DeveloperSourcesGrouping.InlineSources("//# sourceMappingURL=data:application/json," + Uri.EscapeDataString(map), script);
        Assert.Equal([new DeveloperSourcesGrouping.Original("https://example.test/src/file.ts", "first"),
            new DeveloperSourcesGrouping.Original("https://example.test/src/a/b.ts", "other")], originals);
        Assert.Empty(DeveloperSourcesGrouping.InlineSources("//# sourceMappingURL=not-loaded.map", script));
        Assert.Empty(DeveloperSourcesGrouping.InlineSources("//# sourceMappingURL=data:application/json;base64,???", script));
        var prefs = new Preferences();
        Assert.False(prefs.GroupSourcesByAuthored);
        prefs.GroupSourcesByAuthored = true;
        Assert.True(JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!.GroupSourcesByAuthored);
    }

    [Theory]
    [InlineData("bundle.js:24:7", "bundle.js", 24, 7)]
    [InlineData("bundle.js:24:", "bundle.js", 24, null)]
    [InlineData("bundle.js:", "bundle.js", null, null)]
    [InlineData("http://localhost:9000/app.js:7", "http://localhost:9000/app.js", 7, null)]
    [InlineData("file.js:xyz", "file.js:xyz", null, null)]
    public void QuickOpenDecodesFileLocations(string query, string file, int? line, int? column) =>
        Assert.Equal((file, line, column), DeveloperSourcesQuickOpen.Location(query));

    [Fact]
    public void QuickOpenRanksOrderedMatchesAndClampsLocations()
    {
        Assert.True(DeveloperSourcesQuickOpen.Score("ab", "AppBundle.js") > DeveloperSourcesQuickOpen.Score("ab", "xabc.js"));
        Assert.Null(DeveloperSourcesQuickOpen.Score("xyz", "zyx.js"));
        Assert.Equal(0, DeveloperSourcesQuickOpen.Score("", "app.js"));
        Assert.Equal(5, DeveloperSourcesQuickOpen.Offset("a\n😀b\nc", 2, 100));
        Assert.Equal(6, DeveloperSourcesQuickOpen.Offset("a\n😀b\nc", 100, -1));
    }

    [Fact]
    public void QuickOpenListsSymbolsAcrossScriptsAndStylesWithUtf16Offsets()
    {
        const string html = """
            <script>// function hidden() {}
            class Row { get count(){return 3;} }
            function* build(a, b = [0,1]) {}
            tools.start = async (x,y) => x;
            const x = "function skip() {}"; const run = a => a; const re = /function ignore()/;
            </script><style>/*note*/ .target, body { content: '{'; }</style>
            """;
        var symbols = DeveloperSourcesQuickOpen.Outline(html, "html");
        Assert.Equal(["class Row", "count()", "build(a, b=[0, 1])", "tools.start(x, y)", "run(a)", ".target, body"],
            symbols.Select(item => item.Name));
        Assert.Equal(html.IndexOf("tools.start", StringComparison.Ordinal), symbols[3].Offset);
    }

    [Theory]
    [InlineData("js", "function sum(a,b){const re=/[};]/;return a*b;}", "    const re = /[};]/;")]
    [InlineData("js", "for(let i=0;i<5;i++){log(`row ${i}`);}", "    log(`row ${i}`);")]
    [InlineData("css", "body{content:'}';color:red;}", "    content: '}';")]
    [InlineData("json", "{\"a\":[1,2],\"b\":true}", "        2")]
    [InlineData("html", "<body><script>const text='</span>';</script></body>", "        const text = '</span>';")]
    public void FormattingPreservesTokensAndMapsBackToTheOriginal(string language, string input, string expectedLine)
    {
        var formatted = new DeveloperSourcesFormatting(input, language);
        Assert.Contains(expectedLine, formatted.Text.Split('\n'));
        for (var i = 0; i < input.Length; i++)
        {
            if (char.IsWhiteSpace(input[i])) continue;
            var position = formatted.ToFormatted(i);
            Assert.Equal(input[i], formatted.Text[position]);
            Assert.Equal(i, formatted.ToOriginal(position));
        }
    }

    [Fact]
    public async Task ReplacingConditionalBreakpointsRestoresThePreviousOneOnFailure()
    {
        var debugger = new DeveloperDebugger();
        var location = new DeveloperDebugger.Location("https://example.test/script.js", 42);
        var commands = new List<string>();
        Task<JsonElement> Send(string method, object args)
        {
            var payload = JsonSerializer.SerializeToElement(args);
            if (method == "Debugger.removeBreakpoint")
                commands.Add("remove " + payload.GetProperty("breakpointId").GetString());
            else
            {
                Assert.Equal("Debugger.setBreakpointByUrl", method);
                Assert.Equal(41, payload.GetProperty("lineNumber").GetInt32());
                var test = payload.GetProperty("condition").GetString();
                commands.Add("set " + test);
                if (test == "invalid") throw new InvalidOperationException();
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { breakpointId = "bp" + commands.Count }));
        }
        await debugger.SetBreakpoint(location, "  x > 2 ", Send);
        await debugger.SetBreakpoint(location, "x > 2", Send);
        Assert.Equal("x > 2", debugger.ConditionAt(location));
        await Assert.ThrowsAsync<InvalidOperationException>(() => debugger.SetBreakpoint(location, "invalid", Send));
        Assert.Equal("x > 2", debugger.ConditionAt(location));
        await debugger.SetBreakpoint(location, "  ", Send);
        Assert.Equal("", debugger.ConditionAt(location));
        await debugger.ToggleBreakpoint(location, Send);
        Assert.Null(debugger.ConditionAt(location));
        Assert.Equal(["set x > 2", "remove bp1", "set invalid", "set x > 2", "remove bp4", "set ", "remove bp6"], commands);
    }

    [Fact]
    public void WatchesPersistOnlyExpressionsAndPrivateInspectorsStartEmpty()
    {
        var prefs = new Preferences { InspectorWatches = ["", " ", .. Enumerable.Range(1, 60).Select(i => "value" + i)] };
        var json = JsonSerializer.Serialize(prefs);
        var restored = JsonSerializer.Deserialize<Preferences>(json)!;
        var values = DeveloperDebugger.LoadWatches(restored, false);
        Assert.Equal(50, values.Length);
        Assert.Equal("value1", values.First());
        Assert.Equal("value50", values.Last());
        Assert.Empty(DeveloperDebugger.LoadWatches(restored, true));
    }

    [Theory]
    [InlineData(null, "Runtime.evaluate")]
    [InlineData("frame-id", "Debugger.evaluateOnCallFrame")]
    public async Task WatchEvaluationUsesTheSelectedContextWithoutInvokingPageSideEffects(string? frameId, string method)
    {
        var value = await DeveloperDebugger.EvaluateWatch("total + 1", frameId, "group", (command, args) =>
        {
            Assert.Equal(method, command);
            var payload = JsonSerializer.SerializeToElement(args);
            Assert.Equal("total + 1", payload.GetProperty("expression").GetString());
            Assert.Equal("group", payload.GetProperty("objectGroup").GetString());
            Assert.True(payload.GetProperty("silent").GetBoolean());
            Assert.True(payload.GetProperty("throwOnSideEffect").GetBoolean());
            if (frameId is null) Assert.False(payload.TryGetProperty("callFrameId", out _));
            else Assert.Equal(frameId, payload.GetProperty("callFrameId").GetString());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { result = new { type = "number", value = 42 } }));
        });
        Assert.Equal("42", value);
        var unavailable = await DeveloperDebugger.EvaluateWatch("missing", frameId, "group", (_, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { exceptionDetails = new { text = "ReferenceError" } })));
        Assert.Equal("<not available>", unavailable);
    }

    [Fact]
    public void SourceSearchRespectsCaseAndRegularExpressionMatchLengths()
    {
        var source = "    Dog DOGs\ncat dog\n";
        var literal = new DeveloperSourcesSearch("dog", matchCase: true, regex: false);
        Assert.Equal(new DeveloperSourcesSearch.Hit(17, 3), Assert.Single(literal.Matches(source)));
        Assert.Empty(new DeveloperSourcesSearch("dog.", false, false).Matches(source));
        var expression = new DeveloperSourcesSearch("dogs?", matchCase: false, regex: true);
        Assert.Equal([3, 4, 3], expression.Matches(source).Select(match => match.Length));
        var lines = expression.MatchingLines(source, 100);
        Assert.Equal(2, lines.Count);
        Assert.Equal((1, 5, "Dog DOGs"), (lines[0].Number, lines[0].Column, lines[0].Preview));
        Assert.Equal([new DeveloperSourcesSearch.Hit(0, 3), new DeveloperSourcesSearch.Hit(4, 4)], lines[0].Highlights);
        Assert.Equal((2, 5, "cat dog"), (lines[1].Number, lines[1].Column, lines[1].Preview));
        Assert.Single(expression.MatchingLines(source, 1));
        Assert.Empty(new DeveloperSourcesSearch(@"(?=dog)", false, true).MatchingLines(source, 10));
        Assert.ThrowsAny<ArgumentException>(() => new DeveloperSourcesSearch("[", false, true));
    }

    [Fact]
    public void SourceSearchShowsLongLineAndMultilineMatchesAtTheirUtf16Offsets()
    {
        var text = "\n\n😀" + new string('a', 500) + "start\nend" + new string('b', 500);
        var expression = new DeveloperSourcesSearch(@"start\s+end", false, true);
        var line = Assert.Single(expression.MatchingLines(text, 100));
        Assert.Equal((3, 503), (line.Number, line.Column));
        Assert.Equal("start\nend", text.Substring(line.First.Offset, line.First.Length));
        Assert.StartsWith("…", line.Preview);
        Assert.Equal(251, line.Preview.Length);
        var highlight = Assert.Single(line.Highlights);
        Assert.Equal("start", line.Preview.Substring(highlight.Offset, highlight.Length));
    }

    [Fact]
    public async Task UrlBreakpointsSurviveReloadAndRemoveByProtocolId()
    {
        var debugger = new DeveloperDebugger();
        var location = new DeveloperDebugger.Location("https://example.test/app.js?v=1", 2);
        var sent = new List<(string Method, JsonElement Params)>();
        var reply = new TaskCompletionSource<JsonElement>();
        Task<JsonElement> Send(string method, object args)
        {
            sent.Add((method, JsonSerializer.SerializeToElement(args)));
            return reply.Task;
        }

        var installation = debugger.ToggleBreakpoint(location, Send);
        await debugger.ToggleBreakpoint(location, Send);
        Assert.Empty(debugger.Breakpoints);
        var command = Assert.Single(sent);
        Assert.Equal("Debugger.setBreakpointByUrl", command.Method);
        Assert.Equal(1, command.Params.GetProperty("lineNumber").GetInt32());
        Assert.Equal(location.Url, command.Params.GetProperty("url").GetString());
        reply.SetResult(JsonSerializer.SerializeToElement(new { breakpointId = "bp-17" }));
        await installation;
        debugger.ResetDocument();
        Assert.Equal(location, Assert.Single(debugger.Breakpoints));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            debugger.ToggleBreakpoint(location, (_, _) => throw new InvalidOperationException()));
        Assert.Equal(location, Assert.Single(debugger.Breakpoints));
        await debugger.ToggleBreakpoint(location, Send);
        Assert.Equal("Debugger.removeBreakpoint", sent.Last().Method);
        Assert.Equal("bp-17", sent.Last().Params.GetProperty("breakpointId").GetString());
        Assert.Empty(debugger.Breakpoints);
    }

    [Fact]
    public void PausesResolveScriptIdsAndDiscardStaleScopeHandles()
    {
        var debugger = new DeveloperDebugger();
        debugger.ScriptParsed(JsonSerializer.SerializeToElement(new { scriptId = "7", url = "https://example.test/main.js" }));
        using var pause = JsonDocument.Parse("""
            {"reason":"other","hitBreakpoints":["bp-17"],"callFrames":[
                {"functionName":"compute","callFrameId":"f1","url":"","location":{"scriptId":"7","lineNumber":1,"columnNumber":3},
                 "scopeChain":[{"type":"local","name":"compute","object":{"objectId":"s1"}},{"type":"global","object":{"objectId":"s2"}}]},
                {"functionName":"","callFrameId":"f2","url":"https://example.test/index.html","location":{"lineNumber":5,"columnNumber":0}}
            ]}
            """);
        debugger.Paused(pause.RootElement);
        Assert.Equal("Paused on breakpoint", debugger.PauseReason);
        Assert.Equal(2, debugger.Frames.Count);
        var frame = debugger.Frames[0];
        Assert.Equal("compute  main.js:2:4", frame.ToString());
        Assert.Equal("https://example.test/main.js", frame.Location.Url);
        Assert.Equal("s1", frame.Scopes[0].ObjectId);
        Assert.Equal("local (compute)", frame.Scopes[0].Name);
        Assert.Equal("(anonymous)  index.html:6:1", debugger.Frames[1].ToString());
        using var properties = JsonDocument.Parse("""
            {"result":[{"name":"x","value":{"type":"number","value":3}},{"name":"computed","get":{"type":"function"}}]}
            """);
        Assert.Equal(["x = 3", "computed = (accessor)"], DeveloperDebugger.Properties(properties.RootElement));
        debugger.Resumed();
        Assert.Empty(debugger.Frames);
        Assert.Null(debugger.PauseReason);
        debugger.ResetDocument();
        debugger.Paused(pause.RootElement);
        Assert.Empty(debugger.Frames[0].Location.Url);
    }

    [Theory]
    [InlineData("""{"type":"number","value":1e20}""", "100000000000000000000")]
    [InlineData("""{"type":"number","value":-1e20}""", "-100000000000000000000")]
    [InlineData("""{"type":"number","value":123456789012345678901}""", "123456789012345680000")]
    [InlineData("""{"type":"number","value":1e21}""", "1e+21")]
    [InlineData("""{"type":"number","value":1.25e-6}""", "0.00000125")]
    [InlineData("""{"type":"number","value":1e-7}""", "1e-7")]
    [InlineData("""{"type":"number","unserializableValue":"-0","description":"-0"}""", "-0")]
    [InlineData("""{"type":"number","unserializableValue":"NaN"}""", "NaN")]
    [InlineData("""{"type":"number","unserializableValue":"Infinity"}""", "Infinity")]
    [InlineData("""{"type":"bigint","unserializableValue":"123n"}""", "123n")]
    [InlineData("""{"type":"number","value":42}""", "42")]
    [InlineData("""{"type":"string","value":"hello from the page"}""", "hello from the page")]
    public void ConsoleShowsRemoteValuesAsJavaScriptDoes(string json, string expected)
    {
        using var remote = JsonDocument.Parse(json);
        Assert.Equal(expected, DeveloperConsoleObjects.Describe(remote.RootElement));
    }

    [Fact]
    public void ConsolePreviewsObjectsAndKeepsExceptionDescriptions()
    {
        using var remote = JsonDocument.Parse("""
            {"type":"object","description":"Object","objectId":"12.1.1","preview":
              {"type":"object","description":"Object","overflow":true,"properties":
                [{"name":"score","type":"number","value":"27"},{"name":"message","type":"string","value":"ok"}]}}
            """);
        using var exception = JsonDocument.Parse("""
            {"text":"Uncaught","exception":{"type":"object","subtype":"error","description":"TypeError: test"}}
            """);
        Assert.Equal("{score: 27, message: \"ok\", …}", DeveloperConsoleObjects.Describe(remote.RootElement));
        Assert.Equal("TypeError: test", DeveloperConsoleObjects.ExceptionText(exception.RootElement));
        Assert.Equal("({score: 27})", DeveloperConsoleObjects.ObjectExpression(" {score: 27}; "));
        Assert.Null(DeveloperConsoleObjects.ObjectExpression("await Promise.resolve(64)"));
    }

    [Fact]
    public void ConsoleHistoryRestoresDraftAndKeepsEditsUntilSubmission()
    {
        var history = new DeveloperConsoleHistory();
        var cursor = new DeveloperConsoleHistoryCursor();
        Assert.Null(cursor.Move(-1, "draft", history));
        history.Remember("first");
        history.Remember("second");
        history.Remember("second");
        history.Remember(" ");

        Assert.Equal("second", cursor.Move(-1, "draft", history));
        Assert.Equal("first", cursor.Move(-1, "edited second", history));
        Assert.Equal("edited second", cursor.Move(1, "first", history));
        Assert.Equal("draft", cursor.Move(1, "edited second", history));
        Assert.Equal("edited second", cursor.Move(-1, "new draft", history));

        history.Remember("executed");
        cursor.Reset();
        Assert.Equal("executed", cursor.Move(-1, "", history));
        Assert.Equal("second", cursor.Move(-1, "executed", history));
    }

    [Fact]
    public void ConsoleHistoryIsBoundedAndSeparateStoresDoNotShareEntries()
    {
        var history = new DeveloperConsoleHistory();
        for (var index = 0; index <= 300; index++) history.Remember("command " + index);
        var cursor = new DeveloperConsoleHistoryCursor();
        Assert.Equal("command 1", cursor.Move(-300, "", history));
        Assert.Null(new DeveloperConsoleHistoryCursor().Move(-1, "", new DeveloperConsoleHistory()));
    }

    [Fact]
    public void NetworkCaptureShowsStatusReferrerPolicyAndHeadersInBothDirections()
    {
        var log = new DeveloperNetworkLog();
        Assert.False(Event(log, "requestWillBeSentExtraInfo", """
            {"requestId":"css","headers":{"X-Parity-Fixture":"column-value","Cookie":"session=sample"},
             "associatedCookies":[{"blockedReasons":[],"cookie":{"name":"session","value":"sample","domain":".example.test","path":"/"}},
                                  {"blockedReasons":["SecureOnly"],"cookie":{"name":"blocked"}}]}
            """));
        Assert.True(Event(log, "requestWillBeSent", """
            {"requestId":"css","type":"Fetch","timestamp":10,"documentURL":"https://example.test/",
             "request":{"url":"https://example.test/app.css?network-parity","method":"GET","referrerPolicy":"no-referrer",
                        "initialPriority":"High","headers":{"X-Parity-Fixture":"provisional"}}}
            """));
        Assert.True(Event(log, "responseReceived", """
            {"requestId":"css","type":"Fetch","timestamp":10.15,"hasExtraInfo":true,
             "response":{"status":200,"statusText":"OK","mimeType":"text/css","protocol":"h2","headers":{"Content-Type":"text/css"}}}
            """));
        Assert.True(Event(log, "loadingFinished", """{"requestId":"css","timestamp":10.25,"encodedDataLength":2000}"""));
        Assert.True(Event(log, "responseReceivedExtraInfo", """
            {"requestId":"css","statusCode":200,"headers":{"Content-Type":"text/css",
              "Set-Cookie":"token=one; Expires=Wed, 21 Oct 2015 07:28:00 GMT; Domain=.example.test, folded=yes\nflag=two; Secure"}}
            """));

        var request = Assert.Single(log.Requests);
        Assert.Equal(1, request.Number);
        Assert.Equal("app.css", request.Name);
        Assert.Equal(200, request.Status);
        Assert.Equal("no-referrer", request.ReferrerPolicy);
        Assert.Equal(250, request.Duration);
        Assert.Equal(150, DeveloperNetworkColumns.Latency(request)!.Value, precision: 6);
        Assert.Equal("example.test", DeveloperNetworkColumns.Folder(request));
        Assert.Equal(2000, request.Bytes);
        Assert.Contains(new DeveloperNetworkHeader("X-Parity-Fixture", "column-value"), request.RequestHeaders);
        Assert.Contains(new DeveloperNetworkHeader("Content-Type", "text/css"), request.ResponseHeaders);
        Assert.Equal(2, request.ResponseHeaders.Count(header => header.Name == "Set-Cookie"));
        var requestColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: true),
            column => column.Name == "x-parity-fixture");
        Assert.Equal("column-value", requestColumn.Value(request));
        Assert.Equal("/app.css?network-parity", DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.Path));
        Assert.Equal("example.test", DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.Domain));
        Assert.Equal("h2", DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.Protocol));
        Assert.Equal("1", DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.Cookies));
        Assert.Equal("3", DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.SetCookies));
        Assert.Empty(DeveloperNetworkColumns.Value(request, DeveloperNetworkColumn.RenderBlocking));
        Assert.Contains("X-Parity-Fixture: column-value", DeveloperNetworkDetails.Describe(request));
        Assert.Contains("Referrer policy: no-referrer", DeveloperNetworkDetails.Describe(request));
        Assert.Same(request, Assert.Single(Query(log, """
            network-parity /app\.css/ domain:*.test status-code:200 method:GET mime-type:text/css priority:high
            """)));
        Assert.Same(request, Assert.Single(Query(log, """
            has-request-header:x-parity-fixture has-response-header:CONTENT-TYPE larger-than:2k -is:running
            cookie-domain:.example.test cookie-path:/ cookie-value:sample -cookie-name:blocked
            set-cookie-name:folded set-cookie-name:flag set-cookie-domain:.example.test set-cookie-value:one
            """)));
        Assert.Empty(Query(log, "larger-than:2.1k"));
        Assert.Empty(Query(log, "status-code:200 -method:POST", invert: true));
        Assert.Same(request, Assert.Single(Query(log, "status-code:404 -method:GET", invert: true)));
        string[] Choices(string query) => DeveloperNetworkFilter.Suggestions(query, log.Requests);
        Assert.Equal(["method:GET"], Choices("method:g"));
        Assert.Equal(["-has-request-header:x-parity-fixture"], Choices("method:GET -has-request-header:x-"));
        Assert.Equal(["has-response-header:content-type"], Choices("has-response-header:cont"));
        Assert.Equal(["cookie-domain:.example.test"], Choices("cookie-domain:"));
        Assert.Equal(["cookie-name:session"], Choices("cookie-name:"));
        Assert.Equal(["cookie-path:/"], Choices("cookie-path:"));
        Assert.Equal(["cookie-value:sample"], Choices("cookie-value:"));
        Assert.Equal(["set-cookie-value:one"], Choices("set-cookie-value:o"));
        Assert.Equal(["set-cookie-name:flag", "set-cookie-name:folded"], Choices("set-cookie-name:f"));
        Assert.Equal(["set-cookie-domain:.example.test"], Choices("set-cookie-domain:"));
        Assert.Equal(["resource-type:fetch"], Choices("resource-type:"));
        Assert.Equal(["mime-type:text/css"], Choices("mime-type:t"));
        Assert.Equal(["priority:High"], Choices("priority:h"));
        Assert.Equal(["status-code:200"], Choices("status-code:2"));
        Assert.Equal(["scheme:https"], Choices("scheme:"));
    }

    [Fact]
    public void NetworkSuggestionsReplaceOnlyTheLastWordAndSkipRegexAndUnknownFields()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "1", "https://cdn.site.test:8443/path%20items/file?name=value");
        Start(log, "2", "http://127.0.0.1:8123/");
        Start(log, "3", "https://cdn.site.test/other");
        Assert.Equal("cdn.site.test:8443/path%20items", DeveloperNetworkColumns.Folder(log.Requests.First()));
        Assert.Null(DeveloperNetworkColumns.Latency(log.Requests.First()));
        string[] Choices(string query) => DeveloperNetworkFilter.Suggestions(query, log.Requests);
        Assert.Equal(["-method:", "-mime-type:", "-mixed-content:"], Choices("text -m"));
        Assert.Equal(["domain:*.site.test"], Choices("domain:*"));
        Assert.Equal(["domain:cdn.site.test"], Choices("domain:cdn"));
        Assert.Equal(["is:from-cache", "is:running", "is:service-worker-intercepted"], Choices("is:"));
        Assert.Equal(["larger-than:100", "larger-than:10k", "larger-than:1M"], Choices("larger-than:"));
        Assert.Equal(["has-overrides:headers"], Choices("has-overrides:h"));
        Assert.Equal(["mixed-content:displayed"], Choices("mixed-content:d"));
        Assert.Equal(["domain:127.0.0.1"], Choices("domain:127"));
        Assert.Single(DeveloperNetworkFilter.Suggestions("domain:", log.Requests, 1));
        foreach (var query in new[] { "method:GET", "a ", "-", "/method", "unknown:", "url:" })
            Assert.Empty(Choices(query));
        Assert.Equal("text  -method:GET", DeveloperNetworkFilter.Complete("text  -meth", "-method:GET"));
        Assert.Equal("text method:", DeveloperNetworkFilter.Complete("text ", "method:"));
    }

    [Fact]
    public void NetworkCustomHeaderChoicesSurviveColumnResetsWithoutDuplicatingDefaults()
    {
        var layout = new DeveloperNetworkLayout([], [], [], new(), false,
            [" X-Trace ", "x-trace", "ETag", "No Spaces", "missing:", "", "X-Next"]);
        var loaded = JsonSerializer.Deserialize<DeveloperNetworkLayout>(JsonSerializer.Serialize(layout))!;
        Assert.Equal(["x-trace", "x-next"], loaded.CustomHeaderNames());
        Assert.Empty(loaded.HeaderColumns());
        Assert.Equal("x-trace", DeveloperNetworkHeaderColumn.HeaderName("  X-Trace\n"));
        Assert.Null(DeveloperNetworkHeaderColumn.HeaderName("bad name"));
        Assert.Null(DeveloperNetworkHeaderColumn.HeaderName(":method"));
    }

    [Fact]
    public void NetworkOverridesFollowOnlyTheFulfilledRequestAndNeverALaterCapture()
    {
        var log = new DeveloperNetworkLog();
        const string url = "https://example.test/script.js";
        Event(log, "requestWillBeSent", """
            {"requestId":"main","request":{"url":"https://example.test/script.js","method":"GET"},
             "type":"Script","initiator":{"type":"parser"}}
            """);
        Start(log, "subframe", url);
        log.MarkOverride("main", url + "?other", headers: true);
        Assert.Empty(Query(log, "has-overrides:yes"));
        log.MarkOverride("main", url, headers: true);
        var changed = Assert.Single(Query(log, "has-overrides:headers has-overrides:content"));
        Assert.Equal(1, changed.Number);
        Assert.Equal("Potentially blocking", DeveloperNetworkColumns.Value(changed, DeveloperNetworkColumn.RenderBlocking));
        Assert.Equal("content, headers", DeveloperNetworkColumns.Value(changed, DeveloperNetworkColumn.HasOverrides));
        Assert.Equal(2, Assert.Single(Query(log, "has-overrides:no")).Number);
        Assert.Equal(2, Assert.Single(Query(log, "-has-overrides:yes")).Number);
        log.Clear();
        Start(log, "next", url);
        log.MarkOverride("main", url, headers: true);
        Assert.Empty(Query(log, "has-overrides:yes"));
        Event(log, "loadingFailed", """{"requestId":"next","blockedReason":"inspector","errorText":"blocked"}""");
        Assert.Equal("(blocked:devtools)", DeveloperNetworkColumns.Status(Assert.Single(log.Requests)));
    }

    [Fact]
    public void NetworkCaptureKeepsRedirectHopsAndRevalidatedResponseDistinct()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "r", "https://example.test/start");
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":true,"redirectResponse":{"status":302,"headers":{"Location":"/end"}}}
            """);
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Hop":"first"}}""");
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Hop":"second"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":302,"headers":{"Location":"/end"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":304,"headers":{"ETag":"sample"}}""");
        Event(log, "requestServedFromCache", """{"requestId":"r"}""");
        Event(log, "responseReceived", """
            {"requestId":"r","type":"Document","hasExtraInfo":true,"response":{"status":200,"statusText":"OK","headers":{"ETag":"old"}}}
            """);
        Event(log, "loadingFinished", """{"requestId":"r","timestamp":3,"encodedDataLength":200}""");

        Assert.Collection(log.Requests, redirect =>
        {
            Assert.Equal(1, redirect.Number);
            Assert.Equal(302, redirect.Status);
            Assert.Equal("first", Assert.Single(redirect.RequestHeaders).Value);
            Assert.False(redirect.IsRunning);
        }, final =>
        {
            Assert.Equal(2, final.Number);
            Assert.Equal(304, final.Status);
            Assert.Equal("second", Assert.Single(final.RequestHeaders).Value);
            Assert.Contains(new DeveloperNetworkHeader("ETag", "sample"), final.ResponseHeaders);
            Assert.DoesNotContain("304 OK", DeveloperNetworkDetails.Describe(final));
            Assert.True(final.Cached);
        });
        Assert.Equal(2, Assert.Single(Query(log, "is:from-cache status-code:304")).Number);
    }

    [Fact]
    public void NetworkExtrasSkipRedirectsThatHaveNoneAndPreserveWireStatusOnFailure()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "r", "https://example.test/start");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":403,"headers":{"X-Final":"value"}}""");
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":false,"redirectResponse":{"status":307,"headers":{"Location":"/end"}}}
            """);
        Assert.Single(Query(log, "is:running"));
        Event(log, "loadingFailed", """{"requestId":"r","type":"Fetch","timestamp":3,"errorText":"net::ERR_FAILED"}""");

        Assert.Empty(Query(log, "is:running"));
        Assert.Equal(1, Assert.Single(Query(log, "status-code:307 -has-response-header:x-final")).Number);
        var failure = Assert.Single(Query(log, "status-code:403 has-response-header:x-final resource-type:fetch"));
        Assert.Equal(2, failure.Number);
        Assert.Contains("net::ERR_FAILED", DeveloperNetworkDetails.Describe(failure));
    }

    [Fact]
    public void NetworkClearKeepsLateRedirectHeadersOffTheNewHopAndBoundsVisibleRows()
    {
        var log = new DeveloperNetworkLog(capacity: 2);
        Start(log, "r", "https://example.test/start");
        var oldHop = Assert.Single(log.Requests);
        log.Clear();
        Event(log, "requestWillBeSent", """
            {"requestId":"r","timestamp":2,"request":{"url":"https://example.test/end","method":"GET"},
             "redirectHasExtraInfo":true,"redirectResponse":{"status":302}}
            """);
        Event(log, "requestWillBeSentExtraInfo", """{"requestId":"r","headers":{"X-Old-Hop":"hidden"}}""");
        Event(log, "responseReceivedExtraInfo", """{"requestId":"r","statusCode":302,"headers":{"X-Old-Hop":"hidden"}}""");

        var newHop = Assert.Single(log.Requests);
        Assert.Equal(1, newHop.Number);
        Assert.Empty(newHop.RequestHeaders);
        Assert.Empty(newHop.ResponseHeaders);
        Assert.Empty(oldHop.RequestHeaders);
        Assert.Empty(oldHop.ResponseHeaders);
        Start(log, "s", "https://example.test/second");
        Start(log, "t", "https://example.test/third");
        Assert.Equal(new long[] { 2, 3 }, log.Requests.Select(request => request.Number));
    }

    [Fact]
    public void NetworkCommitKeepsTheIncomingNavigationAndDropsPreviousDocumentDetails()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "old-request", "https://example.test/old");
        Event(log, "requestWillBeSent", """
            {"requestId":"navigation","loaderId":"new-document","type":"Document",
             "request":{"url":"https://example.test/start","method":"GET"}}
            """);
        Event(log, "requestWillBeSent", """
            {"requestId":"navigation","loaderId":"new-document","type":"Document",
             "request":{"url":"https://example.test/end","method":"GET"},
             "redirectResponse":{"status":302}}
            """);
        log.KeepDocument("new-document");
        Assert.False(Event(log, "responseReceived", """
            {"requestId":"old-request","hasExtraInfo":true,"response":{"status":200}}
            """));
        Assert.False(Event(log, "responseReceivedExtraInfo", """
            {"requestId":"old-request","statusCode":200,"headers":{"Set-Cookie":"retired=value"}}
            """));
        Assert.Equal(new[] { "start", "end" }, log.Requests.Select(request => request.Name));
        Assert.Empty(Query(log, "has-response-header:set-cookie"));
    }

    [Fact]
    public void NetworkColumnsSortNumbersAndKeepTiesInCaptureOrder()
    {
        var log = new DeveloperNetworkLog();
        for (var number = 1; number <= 3; number++) Start(log, number.ToString(), "https://example.test/item" + number);
        Event(log, "loadingFinished", """{"requestId":"1","timestamp":2,"encodedDataLength":90}""");
        Event(log, "loadingFinished", """{"requestId":"2","timestamp":3,"encodedDataLength":100}""");
        Event(log, "loadingFinished", """{"requestId":"3","timestamp":2,"encodedDataLength":90}""");

        Assert.Equal(new long[] { 1, 3, 2 }, Sorted(DeveloperNetworkColumn.Size, true));
        Assert.Equal(new long[] { 2, 1, 3 }, Sorted(DeveloperNetworkColumn.Size, false));
        Assert.Equal(new long[] { 2, 1, 3 }, Sorted(DeveloperNetworkColumn.Time, false));
        IEnumerable<long> Sorted(DeveloperNetworkColumn column, bool ascending) =>
            DeveloperNetworkColumns.Sort(log.Requests, column, ascending).Select(request => request.Number);
    }

    [Fact]
    public void NetworkHeaderColumnsUseObservedNamesAndSortTheirValues()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"one","request":{"url":"https://example.test/one","method":"GET",
              "headers":{"X-Test":"zulu",":authority":"example.test"}}}
            """);
        Event(log, "requestWillBeSent", """
            {"requestId":"two","request":{"url":"https://example.test/two","method":"GET","headers":{"x-test":"alpha"}}}
            """);
        Event(log, "responseReceived", """
            {"requestId":"two","response":{"status":200,"fromServiceWorker":true,"headers":{"X-Test":"server\nworker"}}}
            """);
        var requestColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: true));
        var responseColumn = Assert.Single(DeveloperNetworkHeaderColumn.Choices(log.Requests, isRequest: false));
        Assert.Equal("x-test", requestColumn.Name);
        Assert.NotEqual(requestColumn, responseColumn);
        Assert.Equal(new long[] { 2, 1 }, requestColumn.Sort(log.Requests, ascending: true).Select(request => request.Number));
        var intercepted = Assert.Single(Query(log, "is:service-worker-intercepted"));
        Assert.Equal("server, worker", responseColumn.Value(intercepted));
    }

    [Fact]
    public void NetworkTimingUsesProtocolOffsetsAndParsesQuotedServerMetrics()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "one", "https://example.test/a");
        Event(log, "responseReceived", """
            {"requestId":"one","timestamp":1.5,"response":{"status":200,"timing":{
             "requestTime":1.01,"dnsStart":10,"dnsEnd":20,"connectStart":21,"connectEnd":60,
             "sslStart":25,"sslEnd":58,"sendStart":61,"sendEnd":62,"receiveHeadersEnd":90},
             "headers":{"server-Timing":"db;dur=12.3;desc=\"sql, cache; hit\", cdn\nedge;DuR=bad"}}}
            """);
        Event(log, "loadingFinished", """{"requestId":"one","timestamp":1.2}""");
        var request = Assert.Single(log.Requests);
        var phases = DeveloperNetworkTiming.Phases(request);
        Assert.Equal(new[] { "Queueing", "Stalled", "DNS lookup", "Initial connection", "SSL", "Request sent",
            "Waiting for server response", "Content download" }, phases.Select(p => p.Label));
        Assert.Equal(10, phases[0].End, 5);
        Assert.Equal(35, phases[4].Start, 5);
        Assert.Equal(68, phases[4].End, 5);
        Assert.Equal(72, phases[6].Start, 5);
        Assert.Equal(100, phases[7].Start, 5);
        Assert.Equal(200, phases[7].End, 5);
        Assert.Equal(new[] { NetworkPhase.BeforeSend, NetworkPhase.Waiting, NetworkPhase.Receiving },
            DeveloperNetworkTiming.Segments(request).Select(s => s.Phase));
        Assert.Equal(new NetworkServerMetric[] { new("db", "sql, cache; hit", 12.3), new("cdn", "", null),
            new("edge", "", null) }, DeveloperNetworkTiming.ServerTiming(request.ResponseHeaders));
        var details = DeveloperNetworkDetails.Describe(request);
        Assert.Contains("Server timing: db", details);
        Assert.Contains("Content download: 100 ms", details);
    }

    [Fact]
    public void NetworkTimingFallsBackOnCachedAndIncompleteRequestsAndKeepsOneScale()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "a", "https://example.test/a");
        Event(log, "responseReceived", """
            {"requestId":"a","timestamp":1.2,"response":{"fromDiskCache":true,"timing":{"requestTime":1,"sendStart":-1}}}
            """);
        Event(log, "loadingFinished", """{"requestId":"a","timestamp":2}""");
        Start(log, "b", "https://example.test/b");
        var rows = log.Requests.ToArray();
        Assert.Equal(new[] { "Waiting for server response", "Content download" },
            DeveloperNetworkTiming.Phases(rows[0]).Select(p => p.Label));
        Assert.Equal(NetworkPhase.Total, Assert.Single(DeveloperNetworkTiming.Segments(rows[1])).Phase);
        Assert.Empty(DeveloperNetworkTiming.Phases(rows[1]));
        var scale = new DeveloperNetworkTiming(rows, double.NaN, 0, 3, 601);
        Assert.Equal(1, scale.Origin);
        Assert.Equal(2, scale.Span);
        Assert.Equal(1, scale.Time(-1));
        Assert.Equal(3, scale.Time(2));
        Assert.Equal(.5, scale.Fraction(2));
        Assert.Equal(0, scale.Fraction(double.NaN));
        Assert.Equal(new double[] { 0, .5, 1, 1.5, 2 }, scale.Ticks(268).Select(t => t.Offset));
        Assert.Equal(.1, new DeveloperNetworkTiming(Array.Empty<DeveloperNetworkRequest>()).Span);
        Assert.True(new DeveloperNetworkTiming(2, .5).Overlaps(rows[0]));
        Assert.False(new DeveloperNetworkTiming(2.1, .5).Overlaps(rows[0]));
        Assert.True(new DeveloperNetworkTiming(2.1, .5).Overlaps(rows[1]));
    }

    [Fact]
    public void NetworkWaterfallSortsByEachTimestampAndPutsMissingValuesLast()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "one", "https://example.test/one");
        Event(log, "requestWillBeSent", """
            {"requestId":"two","timestamp":2,"request":{"url":"https://example.test/two","method":"GET"}}
            """);
        Event(log, "requestWillBeSent", """
            {"requestId":"three","request":{"url":"https://example.test/three","method":"GET"}}
            """);
        Event(log, "responseReceived", """{"requestId":"one","timestamp":2.5,"response":{}}""");
        Event(log, "responseReceived", """{"requestId":"two","timestamp":3,"response":{}}""");
        Event(log, "loadingFinished", """{"requestId":"one","timestamp":5}""");
        Event(log, "loadingFinished", """{"requestId":"two","timestamp":4}""");
        IEnumerable<long> Order(DeveloperNetworkColumn column) =>
            DeveloperNetworkColumns.Sort(log.Requests, column, true).Select(request => request.Number);
        Assert.Equal(new long[] { 1, 2, 3 }, Order(DeveloperNetworkColumn.StartTime));
        Assert.Equal(new long[] { 1, 2, 3 }, Order(DeveloperNetworkColumn.ResponseTime));
        Assert.Equal(new long[] { 2, 1, 3 }, Order(DeveloperNetworkColumn.EndTime));
        Assert.Equal(new long[] { 2, 1, 3 }, Order(DeveloperNetworkColumn.TotalDuration));
        Assert.Equal(new long[] { 2, 1, 3 }, Order(DeveloperNetworkColumn.Latency));
    }

    [Fact]
    public void NetworkOverviewSelectsSlidesAndResizesAcrossEitherEdge()
    {
        var scale = new DeveloperNetworkTiming(10, 10);
        var range = new DeveloperNetworkTiming(12, 4);
        NetworkOverviewDrag Drag(double x) => new(scale, range, 100, x);
        Assert.Null(new NetworkOverviewDrag(scale, null, 100, 5).Move(7));
        Assert.Equal(range, new NetworkOverviewDrag(scale, null, 100, 60).Move(20));
        Assert.Equal(NetworkDrag.Lower, Drag(25).Mode);
        Assert.Equal(NetworkDrag.Upper, Drag(55).Mode);
        Assert.Equal(NetworkDrag.Slide, Drag(40).Mode);
        Assert.Equal(NetworkDrag.Choose, Drag(10).Mode);
        Assert.Equal(new DeveloperNetworkTiming(16, 2), Drag(20).Move(80));
        Assert.Equal(new DeveloperNetworkTiming(11, 1), Drag(60).Move(10));
        Assert.Equal(new DeveloperNetworkTiming(10, 4), Drag(40).Move(-30));
        Assert.Equal(new DeveloperNetworkTiming(16, 4), Drag(40).Move(150));
        Assert.Equal(.1, Drag(20).Move(60)!.Value.Span);
        Assert.Equal(NetworkDrag.Upper, new NetworkOverviewDrag(scale, new(12, .5), 100, 24).Mode);
    }

    [Theory]
    [InlineData("Document", "", "a", 0x99c4ff)]
    [InlineData("Stylesheet", "", "a", 0xceabed)]
    [InlineData("Script", "", "a", 0xffce99)]
    [InlineData("XHR", "", "a", 0xfff399)]
    [InlineData("Fetch", "", "a", 0xfff399)]
    [InlineData("Media", "", "a", 0xcce6b3)]
    [InlineData("Image", "", "a", 0xcce6b3)]
    [InlineData("Font", "", "a", 0xffa799)]
    [InlineData("Fetch", "application/WASM", "a", 0x8cd9d2)]
    [InlineData("Fetch", "application/manifest+json", "a", 0xb3b3b3)]
    [InlineData("Fetch", "", "a.webmanifest?q=1", 0xb3b3b3)]
    [InlineData("WebSocket", "", "a", 0xb3b3b3)]
    public void NetworkResourcePaletteHonorsMimeOverrides(string type, string mimeType, string path, int expected)
    {
        var log = new DeveloperNetworkLog();
        Start(log, "a", "https://example.test/" + path);
        Event(log, "responseReceived", JsonSerializer.Serialize(new { requestId = "a", type, response = new { mimeType } }));
        Assert.Equal(expected, DeveloperNetworkTiming.ResourceColor(Assert.Single(log.Requests)));
    }

    [Fact]
    public void NetworkFrameRowsRespectCaptureOrderCollapseAndFrameTitleFallbacks()
    {
        var log = new DeveloperNetworkLog();
        void Add(string id, string frameId, string type) =>
            Event(log, "requestWillBeSent", JsonSerializer.Serialize(new
            {
                requestId = id, type, frameId, request = new { url = "https://example.test/" + id, method = "GET" }
            }));
        Add("one", "child", "Fetch");
        Add("two", "top", "Document");
        Add("three", "nested", "Document");
        Add("four", "child", "Script");
        Add("five", "unknown", "Document");
        var requests = log.Requests.ToArray();
        using var tree = JsonDocument.Parse("""
            {"frame":{"id":"top"},"childFrames":[{"frame":{"id":"child","name":"video","url":"https://other.test"},
             "childFrames":[{"frame":{"id":"nested","url":"https://nested.test"}}]}]}
            """);
        var frames = DeveloperNetworkFrameGroups.Read(tree.RootElement);
        Assert.Equal("child", frames[2].Parent);
        Assert.Equal("top", DeveloperNetworkFrameGroups.Main([], requests));
        Assert.Equal("top", DeveloperNetworkFrameGroups.Main(frames, requests.Reverse()));
        var entries = DeveloperNetworkFrameGroups.Entries(requests, frames, "top", new HashSet<string> { "child" }).ToList();
        Assert.Equal(new NetworkGroup("child", "video", 2, true), entries[0].Group);
        Assert.Equal(new long[] { 1, 4, 2 }, entries.Where(e => e.Group == null).Select(e => e.Request.Number));
        Assert.Equal(new NetworkGroup("nested", "https://nested.test", 1, false), entries[4].Group);
        Assert.Equal("https://example.test/five", entries[5].Group?.Title);
    }

    [Fact]
    public void NetworkInitiatorChainReadsScriptStacksAndStopsAtCyclesAndDepthLimits()
    {
        var log = new DeveloperNetworkLog();
        void Add(int id, int parent) => Event(log, "requestWillBeSent", JsonSerializer.Serialize(new
        {
            requestId = id.ToString(), request = new { url = "https://example.test/" + id, method = "GET" },
            initiator = new { type = "script", stack = new { callFrames = new[] { new { url = "https://example.test/" + parent } } } }
        }));
        Add(1, 3);
        for (var i = 2; i < 16; i++) Add(i, i - 1);
        var rows = log.Requests.ToArray();
        var initiators = new DeveloperNetworkInitiators(rows);
        Assert.Equal(new[] { rows[0].Url, rows[1].Url, rows[2].Url, rows[0].Url, rows[3].Url },
            initiators.Chain(rows[2]).Select(step => step.Url));
        Assert.Equal(10, Assert.Single(initiators.Chain(rows[^1]), step => step.Current).Depth);
        var graph = initiators.Graph(rows[2]);
        Assert.Contains(rows[0], graph.Ancestors);
        Assert.DoesNotContain(rows[0], graph.Descendants);
        Assert.Contains(rows[5], graph.Descendants);
        Assert.DoesNotContain(rows[^1], graph.Descendants);
        Assert.Contains("> https://example.test/3", DeveloperNetworkDetails.Describe(rows[2], rows));
    }

    [Theory]
    [InlineData(NetworkMove.Up, -1, 9)]
    [InlineData(NetworkMove.Down, -1, 0)]
    [InlineData(NetworkMove.PageUp, -1, 9)]
    [InlineData(NetworkMove.PageDown, -1, 0)]
    [InlineData(NetworkMove.PageUp, 2, 0)]
    [InlineData(NetworkMove.PageDown, 6, 9)]
    [InlineData(NetworkMove.PageUp, 7, 3)]
    [InlineData(NetworkMove.PageDown, 1, 5)]
    [InlineData(NetworkMove.End, 4, 9)]
    [InlineData(NetworkMove.Home, 4, 0)]
    [InlineData(NetworkMove.Up, 0, 0)]
    [InlineData(NetworkMove.Down, 9, 9)]
    public void NetworkKeyboardClampsAndStartsFromTheIndicatedEnd(NetworkMove move, int current, int expected)
    {
        Assert.Equal(expected, DeveloperNetworkKeyboard.Index(move, current, 10, 4));
        Assert.Equal(-1, DeveloperNetworkKeyboard.Index(move, current, 0, 4));
    }

    [Fact]
    public void NetworkBinaryModesKeepOffsetsPaddingPrefixesAndMalformedUtf8()
    {
        var body = new DeveloperNetworkBody("0123456789ABCDEFz", false);
        var lines = body.Format(DeveloperBinaryMode.Hex).Split('\n');
        Assert.Equal("00000000  30 31 32 33 34 35 36 37  38 39 41 42 43 44 45 46  0123456789ABCDEF", lines[0]);
        Assert.Equal("00000010  7a".PadRight(60) + "z", lines[1]);
        Assert.Equal("MDEy", body.Format(DeveloperBinaryMode.Base64, 3));
        Assert.Equal("", body.Format(DeveloperBinaryMode.Hex, -1));
        var binary = new DeveloperNetworkBody("AP9B", true);
        Assert.Equal("\0\uFFFDA", binary.Format(DeveloperBinaryMode.Utf8));
        Assert.EndsWith("..A", binary.Format(DeveloperBinaryMode.Hex));
        var large = new DeveloperNetworkBody(new string('x', 1_048_579), false);
        Assert.Equal(1_048_576, large.Format(DeveloperBinaryMode.Utf8, DeveloperNetworkBody.RenderLimit).Length);
        Assert.Equal(1_048_579, large.Format(DeveloperBinaryMode.Utf8, 2 * DeveloperNetworkBody.RenderLimit).Length);
        Assert.Throws<FormatException>(() => new DeveloperNetworkBody("not-encoded", true));
    }

    [Theory]
    [InlineData("application/javascript", "Script")]
    [InlineData("text/ECMAScript", "Script")]
    [InlineData("text/css", "Stylesheet")]
    [InlineData("image/svg+xml", "Document")]
    [InlineData("text/html", "Document")]
    [InlineData("application/json", "")]
    public void NetworkResponseTypesMatchSourceLanguages(string mime, string expected) =>
        Assert.Equal(expected, DeveloperNetworkBody.ResourceType(mime));

    [Fact]
    public void NetworkResponseIdsBelongToCompletedFinalHopsOnly()
    {
        var log = new DeveloperNetworkLog();
        Start(log, "one", "https://example.test/one");
        Event(log, "requestWillBeSent", """
            {"requestId":"one","timestamp":2,"redirectResponse":{"status":302},
             "request":{"url":"https://example.test/two","method":"GET"}}
            """);
        Assert.All(log.Requests, row => Assert.Null(row.ResponseId));
        Event(log, "loadingFinished", """{"requestId":"one","timestamp":3}""");
        Assert.Null(log.Requests.First().ResponseId);
        Assert.Equal("one", log.Requests.Last().ResponseId);
        Start(log, "failure", "https://example.test/failure");
        Event(log, "loadingFailed", """{"requestId":"failure","timestamp":4}""");
        Assert.Null(log.Requests.Last().ResponseId);
    }

    [Fact]
    public void NetworkJsonUsesJavaScriptOrderingAndPathsAndCopiesTheActualString()
    {
        var root = DeveloperJsonRow.Parse("\uFEFF" + """
            {"data":[{"odd.key":{"a-b":"first","a-b":"a\nb"}}],"01":0,"4294967295":1,"7":1,"2":3,
             "numbers":[1.0,1e3,-0,1e-7],"":{" key ":true}}
            """, null)!;
        var rows = root.Children().ToList();
        Assert.Equal(new[] { "2", "7", "data", "01", "4294967295", "numbers", "" }, rows.Select(r => r.Name));
        Assert.Equal("[2]", rows[0].Path);
        Assert.Equal("[\"01\"]", rows[3].Path);
        var leaf = rows[2].Children().Single().Children().Single().Children().Single();
        Assert.Equal("data[0][\"odd.key\"][\"a-b\"]", leaf.Path);
        Assert.Equal("a\nb", leaf.CopyValue());
        Assert.Equal("a-b: \"a↵b\"", leaf.Label);
        Assert.Equal("[\n  1,\n  1000,\n  0,\n  1e-7\n]", rows[5].Pretty());
        Assert.Equal("\" key \": true", rows[6].Children().Single().Label);
        Assert.Null(DeveloperJsonRow.Parse("1", "text/plain"));
        Assert.Equal("1", DeveloperJsonRow.Parse("1", "application/problem+json")?.CopyValue());
        Assert.Null(DeveloperJsonRow.Parse("[] trailing", null));
        Assert.Equal("�", DeveloperJsonRow.Parse("[\"\\ud800\"]", null)!.Children().Single().CopyValue());
    }

    [Fact]
    public void NetworkJsonPreservesPairsAndLiteralEscapesAndReplacesIsolatedUnits()
    {
        var root = DeveloperJsonRow.Parse("""{"\ud800x":"\ud83d\ude00\udc00\ud800\u0041","raw":"\\ud800"}""", null)!;
        var members = root.Children().ToArray();
        Assert.Equal("�x", members[0].Name);
        Assert.Equal("😀��A", members[0].CopyValue());
        Assert.Equal(@"\ud800", members[1].CopyValue());
        Assert.NotNull(DeveloperJsonRow.Parse(new string('[', 1000) + new string(']', 1000), null));
        Assert.Null(DeveloperJsonRow.Parse(new string('[', 1001) + new string(']', 1001), null));
    }

    [Theory]
    [InlineData("[\"\\ud800\\u12x4\"]")]
    [InlineData("{\"\\u12\":true}")]
    [InlineData("[01]")]
    [InlineData("[1.]")]
    [InlineData("[1e+]")]
    [InlineData("[1,]")]
    [InlineData("[/*ignored*/1]")]
    [InlineData("\uFEFF\uFEFF[]")]
    public void NetworkJsonRejectsMalformedDocuments(string input)
    {
        Assert.Null(DeveloperJsonRow.Parse(input, "application/json"));
    }

    [Fact]
    public void NetworkJsonCopiesUnicodePathsAndTheEntireUntruncatedValue()
    {
        var root = DeveloperJsonRow.Parse("""{"𐐀":{"🧭\u001b\"":"𝄞\t\""}}""", null)!;
        var leaf = root.Children().Single().Children().Single();
        Assert.Equal("𐐀[\"🧭\\u001b\\\"\"]", leaf.Path);
        Assert.Equal("𝄞\t\"", leaf.CopyValue());
        Assert.Equal("{\n  \"🧭\\u001b\\\"\": \"𝄞\\t\\\"\"\n}", root.Children().Single().Pretty());
        var text = new string('a', 9999) + "🙂tail";
        var row = DeveloperJsonRow.Parse(JsonSerializer.Serialize(text), "application/json")!;
        Assert.EndsWith("a…\"", row.Label);
        Assert.Equal(text, row.CopyValue());
    }

    [Fact]
    public void NetworkCopyResponseUsesUtf8OrLosslessBase64()
    {
        Assert.Equal("é", new DeveloperNetworkBody("w6k=", true).CopyResponse());
        Assert.Equal("/w==", new DeveloperNetworkBody("/w==", true).CopyResponse());
        Assert.Equal("QQBC", new DeveloperNetworkBody("A\0B", false).CopyResponse());
    }

    [Fact]
    public void NetworkJsonBucketsNestedArrayRangesAndBoundsItsSummary()
    {
        var root = DeveloperJsonRow.Parse(JsonSerializer.Serialize(Enumerable.Range(0, 10_001)), null)!;
        var ranges = root.Children().ToList();
        Assert.Equal(2, ranges.Count);
        Assert.Equal("[0 … 9999]", ranges[0].Label);
        Assert.Equal("[10000 … 10000]", ranges[1].Label);
        var last = ranges[0].Children().Last();
        Assert.Equal("[9900 … 9999]", last.Label);
        Assert.Equal("[9999]", last.Children().Last().Path);
        Assert.Equal("[10000]", ranges[1].Children().Single().Path);
        Assert.EndsWith(",…]", root.Label);
    }

    [Fact]
    public void NetworkRequestCopiesQuoteShellMetacharactersAndFilterFetchHeaders()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"copy","request":{"method":"POST","url":"https://example.test/data?q=1","headers":{
             "Cookie":"test=ok","Referer":"https://example.test/","Sec-Fetch-Site":"same-origin",
             "X-Test":"alpha\nbeta","X-Quote":"$dollar ' !","X-HTTP-Method-Override":"GET, TRACE"}}}
            """);
        var request = Assert.Single(log.Requests);
        Assert.StartsWith("POST /data?q=1 HTTP/1.1\r\n", DeveloperRequestCopy.Headers(request, false));
        var curl = DeveloperRequestCopy.Curl(request);
        Assert.Contains("-b 'test=ok'", curl);
        Assert.Contains("\\' \\u0021", curl);
        var powershell = DeveloperRequestCopy.PowerShell(request);
        Assert.Contains("$session.Cookies.Add", powershell);
        Assert.Contains("\x60$dollar", powershell);
        var fetch = DeveloperRequestCopy.Fetch(request);
        Assert.Contains("\"credentials\": \"include\"", fetch);
        Assert.Contains("\"x-test\": \"alpha, beta\"", fetch);
        Assert.DoesNotContain("sec-fetch-site", fetch);
        Assert.DoesNotContain("method-override", fetch);
        Assert.DoesNotContain("test=ok", fetch);
        Assert.Contains("test=ok", DeveloperRequestCopy.Fetch(request, true));
    }

    [Fact]
    public void LivePostDataIsTransientEvenWhenTheNetworkLogIsExported()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"body","request":{"method":"POST","url":"https://example.test/",
             "hasPostData":true,"postData":"omitted"}}
            """);
        var request = Assert.Single(log.Requests);
        Assert.True(request.HasPostData);
        var copy = request.ForCopy("body-on-demand");
        Assert.Null(request.ImportedPostData);
        Assert.Contains("body-on-demand", DeveloperRequestCopy.Fetch(copy));
        Assert.DoesNotContain("body-on-demand", System.Text.Encoding.UTF8.GetString(DeveloperHar.Export([copy])));
        Assert.Null(Assert.Single(DeveloperHar.Import(DeveloperHar.Export(log.Requests, sensitive: true))).ImportedPostData);
    }

    [Fact]
    public void ExtensionPanelNetworkLogIsScopedToTheCurrentFrameLoaderAndOrigin()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"x","loaderId":"page","frameId":"top","timestamp":1,
             "request":{"method":"POST","url":"https://example.test/test?q=private#private",
             "headers":{"X-Token":"private"},"hasPostData":true}}
            """);
        var page = new Uri("https://example.test/");
        Assert.Null(log.Finished("x"));
        Event(log, "responseReceived", """
            {"requestId":"x","timestamp":2,"response":{"status":200,"remoteIPAddress":"private",
              "headers":{"X-Private":"private"}}}
            """);
        Event(log, "loadingFinished", """{"requestId":"x","timestamp":3}""");
        var row = Assert.IsType<DeveloperNetworkRequest>(log.Finished("x"));
        Assert.Null(row.PanelMetadata(page, "child", "page"));
        Assert.Null(row.PanelMetadata(page, "top", "old"));
        Assert.Null(row.PanelMetadata(new Uri("http://example.test/"), "top", "page"));
        Assert.Null(row.PanelMetadata(new Uri("https://example.test:444/"), "top", "page"));
        var metadata = Assert.IsType<DeveloperNetworkRequest>(row.ForCopy("private").PanelMetadata(page, "top", "page"));
        Assert.Equal("https://example.test/test", metadata.Url);
        Assert.Equal(200, metadata.Status);
        Assert.Equal(2000, metadata.Duration);
        Assert.DoesNotContain("private", System.Text.Encoding.UTF8.GetString(DeveloperHar.Export([metadata], sensitive: true)));
        log.Clear();
        Assert.Null(log.Finished("x"));
    }

    [Fact]
    public void NetworkHarImportsTimingAndContentAndSanitizesDefaultExports()
    {
        var bytes = """
            {"log":{"entries":[{},{"startedDateTime":"2026-01-03T15:22:05.123Z","time":200,"_fetchType":"memoryCache",
            "timings":{"dns":10,"connect":12,"send":3,"wait":25},"request":{"method":"POST","url":"https://example.test/x?q=1",
            "headers":[{"name":"cookie","value":"session=hidden"},{"name":"AUTHORIZATION","value":"hidden"},
             {"name":"Proxy-Authorization","value":"hidden"}],"postData":{"text":"hidden"}},
            "response":{"status":200,"statusText":"OK","headers":[{"name":"set-cookie","value":"a=hidden"},
             {"name":"x-check","value":"keep"}],"bodySize":12,"headersSize":5,
             "content":{"text":"AP9B","encoding":"base64","mimeType":"image/png; a=b"}}}]}}
            """u8.ToArray();
        var rows = DeveloperHar.Import(bytes);
        var row = Assert.Single(rows);
        Assert.Equal(17, row.Bytes);
        Assert.Equal("Image", row.Type);
        Assert.Equal("image/png", row.MimeType);
        Assert.True(row.Cached);
        Assert.Equal(50, (row.Received!.Value - row.Started!.Value) * 1000, 2);
        Assert.Equal("AP9B", row.ImportedBody?.Format(DeveloperBinaryMode.Base64));
        Assert.Contains("HTTP/1.1 200 OK\r\n", DeveloperRequestCopy.Headers(row, true));
        Assert.Contains("--data-raw 'hidden'", DeveloperRequestCopy.Curl(row));
        var exported = DeveloperHar.Export(rows);
        var text = System.Text.Encoding.UTF8.GetString(exported);
        Assert.DoesNotContain("hidden", text);
        Assert.DoesNotContain("AP9B", text);
        Assert.Contains("keep", text);
        var restored = Assert.Single(DeveloperHar.Import(exported));
        Assert.Equal(row.WallTime, restored.WallTime);
        Assert.Equal(row.Bytes, restored.Bytes);
        Assert.Equal(row.Type, restored.Type);
        var full = Assert.Single(DeveloperHar.Import(DeveloperHar.Export(rows, sensitive: true)));
        Assert.Equal("AP9B", full.ImportedBody?.Format(DeveloperBinaryMode.Base64));
        Assert.Equal("hidden", full.ImportedPostData);
        Assert.Throws<InvalidDataException>(() => DeveloperHar.Import("{}"u8.ToArray()));
    }

    [Fact]
    public void NetworkSocketHandshakeAndFramesStayWithTheirInspectedConnection()
    {
        var log = new DeveloperNetworkLog();
        Assert.False(Event(log, "webSocketFrameReceived", """{"requestId":"other","response":{"payloadData":"unrelated"}}"""));
        Event(log, "webSocketCreated", """
            {"requestId":"socket","url":"wss://example.test/stream","initiator":{"url":"https://example.test/script.js"}}
            """);
        Event(log, "webSocketWillSendHandshakeRequest", """
            {"requestId":"socket","timestamp":5,"wallTime":1700000000,"request":{"headers":{"X-Request":"hello"}}}
            """);
        Event(log, "webSocketHandshakeResponseReceived", """
            {"requestId":"socket","timestamp":5.2,"response":{"status":101,"headers":{"X-Reply":"world"}}}
            """);
        var request = Assert.Single(Query(log, "resource-type:websocket status-code:101 has-response-header:x-reply has-request-header:x-request"));
        Assert.Equal("https://example.test/script.js", request.InitiatorUrl);
        Assert.True(request.IsRunning);
        Assert.Equal(5, request.Started);
        Assert.Equal(5.2, request.Received);
        Event(log, "webSocketFrameSent", """
            {"requestId":"socket","timestamp":5.25,"response":{"opcode":1,"payloadData":"{\"client\":true}"}}
            """);
        Event(log, "webSocketFrameReceived", """
            {"requestId":"socket","timestamp":5.5,"response":{"opcode":2,"payloadData":"AP9B"}}
            """);
        Event(log, "webSocketFrameError", """{"requestId":"socket","timestamp":5.75,"errorMessage":"bad [frame"}""");
        Event(log, "webSocketClosed", """{"requestId":"socket","timestamp":6}""");
        Assert.False(request.IsRunning);
        Assert.Equal(1000, request.Duration);
        Assert.False(Event(log, "webSocketFrameReceived", """{"requestId":"socket","response":{"payloadData":"late"}}"""));
        var sent = Assert.Single(request.Messages.Filter("CLI(ENT|ENT2)", DeveloperMessageKind.Sent));
        Assert.Equal(1700000000.25, sent.Time);
        Assert.Equal("{\n  \"client\": true\n}", sent.Preview());
        var binary = Assert.Single(request.Messages.Filter("", DeveloperMessageKind.Received));
        Assert.Equal(3, binary.Length);
        Assert.Equal("Binary Message", binary.Summary);
        Assert.Equal("00000000  00 ff 41", binary.Preview());
        var failure = Assert.Single(request.Messages.Filter("[frame"));
        Assert.Equal(DeveloperMessageKind.Error, failure.Kind);
        Assert.Equal(failure, Assert.Single(request.Messages.Filter("", after: binary.Id)));
        Assert.Empty(request.Messages.Filter("", after: failure.Id));
        Assert.DoesNotContain("bad [frame", DeveloperNetworkDetails.Describe(request));
        log.Clear();
        Assert.Empty(request.Messages.Items);
        Assert.False(Event(log, "webSocketFrameSent", """{"requestId":"socket","response":{"payloadData":"after clear"}}"""));
    }

    [Fact]
    public void NetworkStreamCapsRetainNewestFramesAndTrackDiscardedMessages()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "webSocketCreated", """{"requestId":"socket","url":"ws://example.test/stream"}""");
        for (var i = 0; i < 2002; i++)
            Event(log, "webSocketFrameSent", """{"requestId":"socket","response":{"opcode":1,"payloadData":"sample"}}""");
        var socket = Assert.Single(log.Requests).Messages;
        Assert.Equal(2, socket.Dropped);
        Assert.Equal(3, socket.Items.First().Id);
        Assert.Equal(2002, socket.Items.Last().Id);
        Event(log, "requestWillBeSent", """
            {"requestId":"events","loaderId":"page","timestamp":1,"wallTime":100,"type":"EventSource",
             "request":{"method":"GET","url":"https://example.test/events"}}
            """);
        for (var i = 0; i < 513; i++)
            Event(log, "eventSourceMessageReceived", JsonSerializer.Serialize(new
            {
                requestId = "events", timestamp = 2, eventId = i.ToString(), eventName = "greeting", data = "hello"
            }));
        var stream = Assert.Single(Query(log, "resource-type:eventsource"));
        Assert.True(stream.IsEventSource);
        Assert.Equal(1, stream.Messages.Dropped);
        Assert.Equal("1", stream.Messages.Items.First().EventId);
        var last = Assert.Single(stream.Messages.Filter("^GREETING 512 hello$"));
        Assert.Equal(101, last.Time);
        Assert.Equal("hello", last.Data);
        Assert.Null(last.Opcode);
        Assert.Empty(stream.Messages.Filter("greeting 0 "));
        log.KeepDocument("page");
        Assert.Empty(socket.Items);
        Assert.Equal(stream, Assert.Single(log.Requests));
        Event(log, "eventSourceMessageReceived", JsonSerializer.Serialize(new
        {
            requestId = "events", eventId = "large", eventName = "body", data = new string('a', 65_535) + "🌍"
        }));
        var large = stream.Messages.Items.Last();
        Assert.Equal(65_535, large.Data.Length);
        Assert.Equal(65_539, large.Length);
        Assert.True(large.Truncated);
        Assert.Equal(2, stream.Messages.Dropped);
    }

    [Fact]
    public void NetworkHarCarriesOptionalStreamMessagesAndSanitizedExportOmitsThem()
    {
        var rows = DeveloperHar.Import("""
            {"log":{"entries":[
            {"request":{"url":"wss://example.test/socket"},"response":{"status":101},
             "_webSocketMessages":[{"type":"send","time":10,"data":"client-secret"},{"opcode":2,"data":"AP9B"}]},
            {"request":{"url":"https://example.test/events"},"response":{"status":200},
             "_eventSourceMessages":[{"eventId":"42","eventName":"update","time":12.5,"data":"event-secret"}]}]}}
            """u8.ToArray());
        var safe = System.Text.Encoding.UTF8.GetString(DeveloperHar.Export(rows));
        Assert.DoesNotContain("_webSocketMessages", safe);
        Assert.DoesNotContain("_eventSourceMessages", safe);
        Assert.DoesNotContain("secret", safe);
        var restored = DeveloperHar.Import(DeveloperHar.Export(rows, sensitive: true));
        Assert.Equal("WebSocket", restored[0].Type);
        Assert.Equal(DeveloperMessageKind.Sent, restored[0].Messages.Items.First().Kind);
        Assert.Equal("client-secret", restored[0].Messages.Items.First().Data);
        Assert.Equal("00000000  00 ff 41", restored[0].Messages.Items.Last().Preview());
        Assert.True(restored[1].IsEventSource);
        var frame = Assert.Single(restored[1].Messages.Items);
        Assert.Equal("update", frame.EventName);
        Assert.Equal("42", frame.EventId);
        Assert.Equal(12.5, frame.Time);
        Assert.Equal("event-secret", frame.Data);
        Assert.Null(frame.Opcode);
    }

    [Theory]
    [InlineData(2, "Binary Message")]
    [InlineData(8, "Connection Close Message")]
    [InlineData(9, "Ping Message")]
    [InlineData(10, "Pong Message")]
    public void NetworkMessageOpcodesHaveReadableLabels(int opcode, string summary)
    {
        var frame = new DeveloperNetworkMessage(1, DeveloperMessageKind.Received, opcode, "?", 1, null, null, null, false);
        Assert.Equal(summary, frame.Summary);
        Assert.Equal("?", frame.Preview());
    }

    [Fact]
    public void NetworkPayloadKeepsRepeatedEmptyAndMalformedQueryFields()
    {
        const string query = "a=one+two&a=%2B&bare&&b=x=y&bad=%ff&escaped=%ZZ&unicode=%F0%9F%8C%8D&";
        Assert.Null(DeveloperNetworkPayload.Query("https://example.test/x#fragment?ignored"));
        Assert.Null(DeveloperNetworkPayload.Query("https://example.test/x?#empty"));
        Assert.Equal(query, DeveloperNetworkPayload.Query("https://example.test/?" + query + "#fragment"));
        var parsed = DeveloperNetworkPayload.Parameters(query, true);
        Assert.Equal(new[] { "a", "a", "bare", "", "b", "bad", "escaped", "unicode", "" }, parsed.Select(f => f.Name));
        Assert.Equal(new[] { "one two", "+", "", "", "x=y", "(unable to decode value)", "(unable to decode value)", "🌍", "" },
            parsed.Select(f => f.Value));
        Assert.Equal("%2B", DeveloperNetworkPayload.Parameters(query, false)[1].Value);
        Assert.Empty(DeveloperNetworkPayload.Parameters("", true));
    }

    [Fact]
    public void NetworkMultipartRecognizesOnlyBoundaryLinesAndOmitsFileBytes()
    {
        const string mime = "multipart/form-data; boundary=\"a-b\"";
        const string body = "preamble\r\n--a-b\r\nContent-Disposition: form-data; name=\"user\"\r\n\r\n" +
            "value --a-b\r\n--a-b-suffix\r\n--a-b\r\nContent-Disposition: form-data; name=\"user\"\r\n\r\n\r\n" +
            "--a-b\r\nContent-Disposition: form-data; name=\"upload\"; filename=\"notes;1.txt\"\r\n" +
            "Content-Type: text/plain\r\n\r\nprivate file\r\n--a-b--\r\nepilogue";
        var fields = DeveloperNetworkPayload.Multipart(mime, body)!;
        Assert.Equal(3, fields.Count);
        Assert.Equal(new DeveloperFormField("user", "value --a-b\r\n--a-b-suffix"), fields[0]);
        Assert.Equal(new DeveloperFormField("user", ""), fields[1]);
        Assert.Equal(new DeveloperFormField("upload", "", "notes;1.txt", "text/plain"), fields[2]);
        Assert.DoesNotContain("private file", fields[2].Display);
        Assert.Equal("notes;1.txt", DeveloperNetworkPayload.Multipart(mime, body.Replace("\r\n", "\n"))![2].FileName);
        Assert.Null(DeveloperNetworkPayload.Multipart("multipart/form-data", body));
        Assert.Null(DeveloperNetworkPayload.Multipart(mime, body[..body.IndexOf("--a-b--", StringComparison.Ordinal)]));
        Assert.Null(DeveloperNetworkPayload.Multipart("application/json", body));
    }

    [Fact]
    public void NetworkImportedPayloadSupportsHarParametersWithoutRawPostData()
    {
        var row = Assert.Single(DeveloperHar.Import("""
            {"log":{"entries":[{"request":{"url":"https://example.test/upload","method":"POST",
             "postData":{"mimeType":"multipart/form-data","params":[{"name":"field","value":"hello"},
             {"name":"upload","fileName":"test.txt","contentType":"text/plain","value":"omitted"}]}}}]}}
            """u8.ToArray()));
        Assert.True(row.Multipart);
        Assert.Null(row.ImportedPostData);
        Assert.Equal(new DeveloperFormField("field", "hello"), row.ImportedFields[0]);
        Assert.Equal(new DeveloperFormField("upload", "", "test.txt", "text/plain"), row.ImportedFields[1]);
        Assert.Empty(Assert.Single(DeveloperHar.Import(DeveloperHar.Export([row]))).ImportedFields);
    }

    [Fact]
    public void NetworkCookieRowsPreserveWireSizeExpiryFlagsAndDuplicateNames()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"one","request":{"method":"GET","url":"https://example.test/",
             "headers":{"Cookie":"id=1; id=2; flag; text=😀"}}}
            """);
        Event(log, "responseReceived", """
            {"requestId":"one","response":{"status":200,"headers":{"Set-Cookie":"id=3; Path=/p; Domain=.test; HttpOnly; Secure; Partitioned; SameSite=sTrIcT; Priority=HIGH; Max-Age=3600, d=1; Expires=Wed, 21 Oct 2015 07:28:00 GMT\nsession=1; SameSite=LAX\nnone=1; SameSite=none; Expires=not-a-date"}}}
            """);
        var rows = DeveloperNetworkCookie.ForDisplay(Assert.Single(log.Requests));
        Assert.Equal(8, rows.Count);
        Assert.Equal(new[] { "1", "2", "", "😀" }, rows.Take(4).Select(row => row.Value));
        Assert.Equal(4, rows[2].Size);
        Assert.Equal(7, rows[3].Size);
        Assert.Equal("N/A", rows[0].ExpiresText);
        Assert.True(rows[4].Received && rows[4].Secure && rows[4].HttpOnly && rows[4].Partitioned);
        Assert.Equal(".test", rows[4].Domain);
        Assert.Equal("/p", rows[4].Path);
        Assert.Equal("Strict", rows[4].SameSite);
        Assert.Equal("High", rows[4].Priority);
        Assert.Equal("1.0 hrs", rows[4].ExpiresText);
        Assert.Equal("2015-10-21T07:28:00.000Z", rows[5].ExpiresText);
        Assert.Equal("Session", rows[6].ExpiresText);
        Assert.Equal("Medium", rows[6].Priority);
        Assert.Equal("Lax", rows[6].SameSite);
        Assert.Equal("None", rows[7].SameSite);
        Assert.Equal("not-a-date", rows[7].ExpiresText);
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(125, "125 ms")]
    [InlineData(1230, "1.23 s")]
    [InlineData(150000, "2.5 min")]
    [InlineData(3600000, "1.0 hrs")]
    [InlineData(259200000, "3.0 days")]
    public void NetworkLifetimeAndTimingUnits(double ms, string expected) =>
        Assert.Equal(expected, DeveloperNetworkCookie.Duration(ms));

    [Fact]
    public void NetworkInitiatorSkipsNativeFramesAndMapsProtocolCoordinates()
    {
        var log = new DeveloperNetworkLog();
        Event(log, "requestWillBeSent", """
            {"requestId":"script","timestamp":2,"request":{"url":"https://example.test/api","method":"GET"},
             "initiator":{"type":"script","stack":{"callFrames":[{"functionName":"fetch","url":"[native code]"},
             {"url":"https://example.test/a.js","functionName":"send","lineNumber":3,"columnNumber":0}],
             "parent":{"callFrames":[{"url":"https://example.test/b.js","lineNumber":1}]}}}}
            """);
        Event(log, "responseReceived", """
            {"requestId":"script","response":{"remoteIPAddress":"127.0.0.1","headers":{"Referrer-Policy":"origin"},
            "timing":{"requestTime":2.25,"sendStart":50,"receiveHeadersEnd":100}}}
            """);
        var request = Assert.Single(log.Requests);
        Assert.Equal("https://example.test/a.js", request.InitiatorUrl);
        Assert.Equal(2, request.CallStack.Count);
        Assert.Equal(1, request.CallStack[0].Column);
        Assert.Equal("send @ https://example.test/a.js:4", request.CallStack[0].Text);
        Assert.Equal("(anonymous) @ https://example.test/b.js:2", request.CallStack[1].Text);
        var details = DeveloperNetworkDetails.Describe(request, log.Requests);
        Assert.Contains("Request call stack", details);
        Assert.Contains("Remote address: 127.0.0.1", details);
        Assert.Contains("Referrer policy: origin", details);
        var timing = DeveloperNetworkDetails.Timing(request, 1);
        Assert.Contains("Queued at 1.00 s", timing);
        Assert.Contains("Started at 1.25 s", timing);
    }

    private static void Start(DeveloperNetworkLog log, string id, string url) =>
        Assert.True(Event(log, "requestWillBeSent", JsonSerializer.Serialize(new
        {
            requestId = id, timestamp = 1, request = new { url, method = "GET" }
        })));

    private static bool Event(DeveloperNetworkLog log, string name, string json)
    {
        var protocolEvent = "Network." + name;
        Assert.Contains(protocolEvent, DeveloperNetworkLog.Events);
        using var message = JsonDocument.Parse(json);
        return log.Apply(protocolEvent, message.RootElement);
    }

    private static IEnumerable<DeveloperNetworkRequest> Query(DeveloperNetworkLog log, string text, bool invert = false) =>
        new DeveloperNetworkFilter(text, invert).Apply(log.Requests);
}
