using System.Windows.Automation;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void CheckSourceTools()
    {
        CheckStorageValuePreview();
        const string foldSource = "function f() {\n  const value = 2;\n  return value;\n}\n";
        var projection = DeveloperSourcesFoldProjection.Create(foldSource, "js", new HashSet<int> { 0 });
        var closeOffset = foldSource.IndexOf('}');
        Check(projection.Text == "function f() {\u2026}\n" && projection.ToSource(projection.ToDisplay(closeOffset)) == closeOffset,
            $"Main Sources folding hides the body while preserving visible source offsets. Rendered: {projection.Text}; close mapping: {projection.ToSource(projection.ToDisplay(closeOffset))} != {closeOffset}.");
        var identity = DeveloperSourcesFoldProjection.Create(foldSource, "js", new HashSet<int>());
        Check(ReferenceEquals(identity.Text, foldSource) && identity.ToSource(7) == 7 && identity.ToDisplay(7) == 7,
            "Unfolded Sources reuses its text and identity coordinate map.");
        Check(DeveloperSourcesFoldProjection.Create("const x = '{';\n// }\n", "js", new HashSet<int> { 0 }).Folds.Count == 0,
            "Quoted and commented delimiters are not eligible fold tokens.");
        Check(DeveloperSourcesFoldProjection.Create(".x (\n  red\n)\n.x {\n  color: red;\n}\n", "css", new HashSet<int>()).Folds.Count == 1,
            "CSS folding recognizes multiline blocks and excludes parentheses.");
        Check(DeveloperSourcesFoldProjection.Create("<script>\nif (ready) {\n  run();\n}\n</script>\n", "html", new HashSet<int>()).Folds.Count == 2,
            "HTML folding recognizes the script element and its embedded JavaScript block.");
        const string js = "const a = {\n  s: '}', // }\n  v: [1,2]\n};";
        var normal = DeveloperSourcesFormatting.Preview(js, "js", false).ToArray();
        Check(string.Concat(normal.Select(part => part.Text)) == js && normal.Any(part => part.Kind == "string") &&
            normal.Any(part => part.Kind == "comment"), "Quick source preserves offsets and recognizes strings and comments.");
        Check(string.Concat(DeveloperSourcesFormatting.Preview(js, "js", true).Select(part => part.Text)) == "const a = {\u2026};",
            "A folded block skips delimiters inside strings and comments and retains its trailing semicolon.");
        Check(DeveloperSourcesFormatting.Indentation(js, "    ") == "  " &&
            DeveloperSourcesFormatting.Indentation("\tx\n    y", "  ") == "\t" &&
            DeveloperSourcesFormatting.Indentation("x", "    ") == "    ", "Tab detection, ties and fallback indentation.");
        foreach (var language in new[] { "js", "html", "css" })
        {
            const string sample = "  a\r\n\r\n    b";
            var edited = DeveloperSourcesFormatting.ToggleComment(sample, language);
            Check(edited != sample && DeveloperSourcesFormatting.ToggleComment(edited, language) == sample,
                "Toggling comments twice restores indentation, blank lines and CRLF in " + language);
        }
        var original = new List<DeveloperSourceOverride.Header>
        {
            new("X-Debug-A", "old"), new("x-debug-a", "other"), new("Content-Security-Policy", "default-src 'none'")
        };
        var edits = DeveloperSourceOverride.ParseMetadata("x-debug-A: one\r\nX-Debug-A: two\nContent-Language:")!;
        DeveloperSourceOverride.MergeMetadata(original, edits);
        Check(original.Select(header => header.Value).SequenceEqual(new[] { "default-src 'none'", "one", "two", "" }) &&
            DeveloperSourceOverride.ParseMetadata("Set-Cookie: x=1") == null &&
            DeveloperSourceOverride.ParseMetadata("X-Debug-A: ok\nCache-Control: public") == null &&
            DeveloperSourceOverride.ParseMetadata("X-Debug-A: \0") == null,
            "Header edits replace every same-name value, preserve policies and reject forbidden or malformed fields.");
        string Format(string header) => DeveloperConsoleObjects.Describe(JsonSerializer.SerializeToElement(
            new { type = "object", description = "ordinary", customPreview = new { header } }));
        Check(Format("""["div",{"style":"color:red"},"count ",["span",3]]""") == "count 3" &&
            Format("""["script","bad"]""") == "ordinary" && Format("[") == "ordinary",
            "Custom console headers render text and fall back for unsupported or malformed JsonML.");
        var copy = InspectorView.StyledConsoleCopy(["[warning] check", "> 2 + 2"]);
        Check(copy.GetText() == "[warning] check" + Environment.NewLine + "> 2 + 2" &&
            copy.GetData(DataFormats.Rtf) is string rtf && rtf.StartsWith(@"{\rtf", StringComparison.Ordinal),
            "Styled copy carries both rich and plain text.");
    }

    private static void CheckStorageValuePreview()
    {
        var json = DeveloperStorageValuePreview.Json("  {\"name\":\"value\",\"items\":[1,2]}  ");
        Check(json?.Children().SingleOrDefault(row => row.Name == "items") is { Expandable: true } items &&
            items.Children().Select(row => row.CopyValue()).SequenceEqual(["1", "2"]),
            "Storage object and array values expose nested tree nodes.");
        Check(DeveloperStorageValuePreview.Json("\"text\"") is null &&
            DeveloperStorageValuePreview.Json("{broken") is null &&
            DeveloperStorageValuePreview.Json(new string(' ', DeveloperStorageValuePreview.MaximumJsonCharacters + 1) + "{}") is null,
            "Storage JSON preview skips scalar, malformed and oversized values.");
        Check(DeveloperStorageValuePreview.UrlDecoded("a+b%20caf%C3%A9") == "a+b café" &&
            DeveloperStorageValuePreview.UrlDecoded("bad%2") == "bad%2" &&
            DeveloperStorageValuePreview.UrlDecoded("bad%FF") == "bad%FF",
            "Storage URL decoding preserves plus signs and malformed or invalid UTF-8 escapes.");
        Check(DeveloperStorageValuePreview.ShouldPersist(false) && !DeveloperStorageValuePreview.ShouldPersist(true),
            "Storage URL decode choice is saved for regular windows and remains private in private windows.");
        var preferences = new Search.Core.Preferences { DeveloperStorageShowURLDecoded = true };
        var restored = System.Text.Json.JsonSerializer.Deserialize<Search.Core.Preferences>(
            System.Text.Json.JsonSerializer.Serialize(preferences));
        Check(restored?.DeveloperStorageShowURLDecoded == true,
            "Storage URL decode preference survives settings serialization.");
    }

    private static async Task ExerciseDeveloperSources(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest, "Sources smoke requires an isolated test profile.");
        CheckSourceTools();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(90));
        token = lifetime.Token;
        var fixture = Directory.CreateDirectory(Path.Combine(app.DataPath, "sources"));
        Directory.CreateDirectory(Path.Combine(fixture.FullName, "assets"));
        Directory.CreateDirectory(Path.Combine(fixture.FullName, "assets", "deep", "nested"));
        const string minified = "function compact(x){const value=x*2;window.mini=value;}";
        await File.WriteAllTextAsync(Fixture("assets/deep/nested/mini.js").LocalPath, minified, token);
        const string map = """{"version":3,"sourceRoot":"webpack://fixture/","sources":["src/models/run.ts"],"sourcesContent":["const authoredMarker: number = 4;"],"names":[],"mappings":"AAAM"}""";
        await File.WriteAllTextAsync(Fixture("assets/mapped.js").LocalPath, "window.mapped = 4; function mappedWork(){const until=performance.now()+120;while(performance.now()<until){}}\n//# sourceMappingURL=data:application/json;base64," +
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(map)), token);
        var script = Fixture("assets/app.js");
        await File.WriteAllTextAsync(script.LocalPath, "const marker = 'Needle';\r\n\r\n//" + new string(' ', 220) + "second needle\r\n", token);
        await File.WriteAllTextAsync(Fixture("assets/site.css").LocalPath, "/* fixture-style */\nbody { color: teal; }", token);
        await File.WriteAllTextAsync(Fixture("assets/late.js").LocalPath, """
            function compute(x) {
                const doubled = x * 2;
                window.debuggerResult = doubled;
            }
            """, token);
        await File.WriteAllTextAsync(Fixture("frame.html").LocalPath, "<script src='assets/app.js'></script>Frame", token);
        await File.WriteAllTextAsync(Fixture("first.html").LocalPath, """
            <!doctype html><link rel="stylesheet" href="assets/site.css">
            <script src="assets/app.js"></script><script src="assets/deep/nested/mini.js"></script>
            <script src="assets/mapped.js"></script>
            <iframe name="child" src="frame.html"></iframe>
            """, token);
        await File.WriteAllTextAsync(Fixture("second.html").LocalPath, "<!doctype html><title>Second target</title>", token);

        var prefs = app.Prefs;
        var saved = (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.InspectorWatches, prefs.GroupSourcesByAuthored,
            prefs.DeveloperJavaScriptSourceMaps, prefs.DeveloperCSSSourceMaps, prefs.InspectorAutoRevealSources,
            prefs.InspectorSourceScrollPastEnd, prefs.InspectorSearchContentScripts, prefs.DeveloperToolsLite);
        var fixtureFolder = Path.Combine(app.DataPath, "devtools-content-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtureFolder);
        File.WriteAllText(Path.Combine(fixtureFolder, "manifest.json"), """
            {"manifest_version":3,"name":"Disposable Sources search fixture","version":"1",
             "host_permissions":["http://127.0.0.1/*"],
             "content_scripts":[{"matches":["http://127.0.0.1/*"],"run_at":"document_start","js":["content.js"]}]}
            """);
        File.WriteAllText(Path.Combine(fixtureFolder, "content.js"),
            "document.documentElement.dataset.searchContentMarker = 'SearchContentMarker731';");
        CoreWebView2BrowserExtension? contentFixture = null;
        prefs.InspectorAutoRevealSources = prefs.InspectorSourceScrollPastEnd = true;
        prefs.InspectorSearchContentScripts = false;
        prefs.DeveloperJavaScriptSourceMaps = prefs.DeveloperCSSSourceMaps = true;
        prefs.GroupSourcesByAuthored = false;
        prefs.InspectorWatches = [];
        prefs.EnableDeveloperTools = prefs.Welcomed = prefs.DeveloperToolsLite = true;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1080, Height = 720, SpaceId = space.Id, Spaces = [space] }, show: false);
        try
        {
            window.ShowActivated = false;
            window.Show();
            var first = window.OpenTab(Fixture("first.html").AbsoluteUri);
            var page = window.GetPage(first);
            await WaitFor(page, Fixture("first.html").AbsolutePath, token);
            window.ShowWebInspector(page);
            var inspector = page.Inspector!;
            await Idle(window, token);
            contentFixture = await page.Core!.Profile.AddBrowserExtensionAsync(fixtureFolder).WaitAsync(token);
            var loopback = window.OpenTab(origin + "/devtools-script-search");
            var loopbackPage = window.GetPage(loopback);
            await WaitFor(loopbackPage, "/devtools-script-search", token);
            Check(await loopbackPage.Execute("document.documentElement.dataset.searchContentMarker") == "\"SearchContentMarker731\"",
                "The disposable local content script ran on the loopback fixture.");
            window.ShowWebInspector(loopbackPage);
            var searchInspector = loopbackPage.Inspector!;
            await Idle(window, token);
            async Task Render(string command)
            {
                Check(searchInspector.TryInspectorKey(Key.P, ModifierKeys.Control | ModifierKeys.Shift),
                    "The rendering command menu opens for the inspected page.");
                Find<TextBox>(searchInspector, "WebInspectorQuickInput").Text = ">" + command;
                Check(searchInspector.TryInspectorKey(Key.Enter, ModifierKeys.None), "Run the rendering command.");
                Check(loopbackPage.DeveloperLite is { Toolbar: null }, "Rendering keeps the desktop viewport.");
                await loopbackPage.DeveloperLite!.PreviewIdle.WaitAsync(token);
            }
            const string colorMatch = "matchMedia('(prefers-color-scheme: dark)').matches";
            var originalDark = await loopbackPage.Execute(colorMatch);
            var originalTouch = await loopbackPage.Execute("navigator.maxTouchPoints");
            await Render("Emulate CSS prefers-color-scheme: " + (originalDark == "true" ? "light" : "dark"));
            await Render("Emulate CSS prefers-reduced-motion: reduce");
            Check(await loopbackPage.Execute(colorMatch) != originalDark &&
                await loopbackPage.Execute("matchMedia('(prefers-reduced-motion: reduce)').matches") == "true" &&
                await loopbackPage.Execute("navigator.maxTouchPoints") == originalTouch,
                "Color and motion emulation coexist without switching the desktop page to touch emulation.");
            await Render("Do not emulate CSS prefers-color-scheme");
            await Render("Do not emulate CSS prefers-reduced-motion");
            Check(await loopbackPage.Execute(colorMatch) == originalDark, "Rendering releases the color override.");
            ClickInspectorTab(searchInspector, "Sources");
            var searchAll = Find<CheckBox>(searchInspector, "WebInspectorSourcesSearchAll");
            var searchTree = Find<TreeView>(searchInspector, "WebInspectorSourcesTree");
            var searchQuery = Find<TextBox>(searchInspector, "WebInspectorSourcesSearch");
            var searchResults = Find<ListBox>(searchInspector, "WebInspectorSourcesResults");
            var searchStatus = Find<TextBlock>(searchInspector, "WebInspectorSourcesSearchStatus");
            Check(await loopbackPage.Execute("eval('globalThis.searchEvalMarker = \\\"SearchEvalMarker731\\\"'); globalThis.searchEvalMarker") == "\"SearchEvalMarker731\"",
                "An inert eval completes on the loopback page before script searching is enabled.");
            searchAll.IsChecked = true;
            async Task SearchMarker(string marker, bool present)
            {
                searchQuery.Text = marker;
                searchInspector.Find(InspectorFind.Next);
                await Until(() => present ? searchResults.Items.Count > 0 : searchStatus.Text == "No matches.",
                    $"Sources search did not report the expected {marker} result with the preference {(present ? "on" : "off")}.");
            }
            await SearchMarker("SearchEvalMarker731", present: false);
            await SearchMarker("SearchContentMarker731", present: false);
            Check(searchInspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open Sources preferences for script search.");
            await ShowInspectorPreferences(searchInspector, window, token);
            SetInspectorPreference(searchInspector, "SearchContentScripts", true);
            Check(prefs.InspectorSearchContentScripts, "The Sources script search preference is saved.");
            Check(searchInspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to loopback Sources search.");
            await Until(() => Items(searchTree, "content.js").Any() || Items(searchTree, "(anonymous script").Any(),
                "Enabling script search did not add the loopback content script to Sources.");
            await SearchMarker("SearchEvalMarker731", present: true);
            await SearchMarker("SearchContentMarker731", present: true);
            var debuggerStatus = Find<TextBlock>(searchInspector, "WebInspectorDebuggerStatus");
            Check(await loopbackPage.Execute("eval('debugger; globalThis.searchEvalAfterEnable = 9'); globalThis.searchEvalAfterEnable")
                    .WaitAsync(TimeSpan.FromSeconds(3), token) == "9" &&
                debuggerStatus.Text != "Paused on breakpoint",
                "Enabling script search does not pause the inspected page and later eval still completes.");
            await loopbackPage.Execute("""
                window.searchPauseTicker = setInterval(() => window.searchPauseTicks = (window.searchPauseTicks ?? 0) + 1, 25);
                void 0;
                """);
            var debuggerPause = Find<Button>(searchInspector, "WebInspectorDebuggerPause");
            debuggerPause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Equals(debuggerPause.Content, "Resume"),
                "An explicit debugger pause was suppressed while script search was enabled.");
            debuggerPause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Equals(debuggerPause.Content, "Pause"),
                "The explicit debugger resume did not resume the loopback page.");
            await loopbackPage.Execute("clearInterval(window.searchPauseTicker); void 0;");
            await ExerciseDOMStops(searchInspector, loopbackPage, token);
            Check(searchInspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Reopen Sources preferences to disable script search.");
            await ShowInspectorPreferences(searchInspector, window, token);
            SetInspectorPreference(searchInspector, "SearchContentScripts", false);
            Check(searchInspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return after disabling script search.");
            async Task OpenDrawer(string key)
            {
                if (!Find<DockPanel>(searchInspector, "WebInspectorDrawer").IsVisible)
                {
                    Check(searchInspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Open the Tools drawer.");
                    await Idle(window, token);
                }
                Find<Button>(searchInspector, "WebInspector" + key).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
            }
            await OpenDrawer("Sensors");
            var locationOverride = Find<ComboBox>(searchInspector, "WebInspectorEmulateLocation");
            var orientationOverride = Find<ComboBox>(searchInspector, "WebInspectorEmulateOrientation");
            Check(locationOverride.IsVisible && orientationOverride.IsVisible, "Sensors are in the drawer.");
            locationOverride.SelectedIndex = 2;
            orientationOverride.SelectedIndex = 1;
            await loopbackPage.DeveloperLite!.PreviewIdle.WaitAsync(token);
            Check(loopbackPage.DeveloperLite.RenderingState is { Location.Name: "Berlin", Orientation.Name: "Portrait" },
                "Both sensor overrides target the desktop page.");
            locationOverride.SelectedIndex = orientationOverride.SelectedIndex = 0;
            await loopbackPage.DeveloperLite.PreviewIdle.WaitAsync(token);
            Check(loopbackPage.DeveloperLite.RenderingState is { Location: null, Orientation: null }, "Clear sensor overrides.");
            await OpenDrawer("Conditions");
            await ExerciseNetworkConditions(searchInspector, loopbackPage, token);
            await OpenDrawer("Blocking");
            await ExerciseRequestBlocking(searchInspector, loopbackPage, token);
            await OpenDrawer("Conditions");
            var preset = Find<ComboBox>(searchInspector, "WebInspectorNetworkPreset");
            preset.SelectedValue = "offline";
            await Until(() => preset.IsEnabled && preset.SelectedValue as string == "offline",
                "Both blocking and offline mode are active before closing the inspector.");
            window.ToggleWebInspector();
            Check(!loopbackPage.WebInspectorOpen, "Close the inspector with a blocking rule in effect.");
            window.ShowWebInspector(loopbackPage);
            await Idle(window, token);
            await AssertBlockingCleared(loopbackPage, token);
            Check(await loopbackPage.Execute("navigator.onLine") == "true", "Closing DevTools restores network availability.");
            window.Select(first);
            await Idle(window, token);
            ClickInspectorTab(inspector, "Sources");
            var tree = Find<TreeView>(inspector, "WebInspectorSourcesTree");
            var source = Find<TextBox>(inspector, "WebInspectorSourceText");
            await Until(() => Items(tree, "app.js").Count() == 2 && Items(tree, "site.css").Any(), "Sources did not list the loaded files by frame.");
            Check(Items(tree, "top").Count() == 1 && Items(tree, "child").Any() && Items(tree, "assets").Any() &&
                Items(tree, "first.html").Any() && Items(tree, "frame.html").Any(),
                "The Page tree contains the main and child documents and groups their resources in folders.");
            Items(tree, "frame.html").Single().IsSelected = true;
            await Until(() => source.Text.Contains("<script src='assets/app.js'></script>Frame", StringComparison.Ordinal),
                "The frame document did not open.");
            Items(tree, "app.js").First().IsSelected = true;
            await Until(() => source.Text.Contains("const marker = 'Needle';", StringComparison.Ordinal), "The script body did not open.");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            var gutter = Find<SourceLineNumbers>(inspector, "WebInspectorSourceLineNumbers");
            Check(source.IsReadOnly && source.FontFamily.Source == "Segoe UI" && source.LineCount == 4 &&
                VisualTreeHelper.GetDrawing(gutter)?.Children.Count == 4, "Sources renders the read-only text and numbers each line, including blank lines.");

            var query = Find<TextBox>(inspector, "WebInspectorSourcesSearch");
            query.ApplyTemplate();
            Check(SystemParameters.HighContrast || query.Template.FindName("Field", query) is Border { CornerRadius.TopLeft: 7 },
                "Sources uses the same rounded search field as Settings.");
            query.Text = "needle";
            Check(source.SelectedText == "Needle", "Find selects the first match without regard to case.");
            inspector.Find(InspectorFind.Next);
            Check(source.SelectedText == "needle" && source.GetLineIndexFromCharacterIndex(source.SelectionStart) == 2,
                "Find advances to the next matching line.");
            await Until(() => source.HorizontalOffset > 0, "Find did not scroll to the match on a long line.");
            inspector.Find(InspectorFind.Previous);
            Check(source.SelectedText == "Needle", "Previous match goes back to the first line.");
            var matchCase = Find<CheckBox>(inspector, "WebInspectorSourcesMatchCase");
            var regex = Find<CheckBox>(inspector, "WebInspectorSourcesRegex");
            matchCase.IsChecked = true;
            Check(source.SelectedText == "needle", "Match case skips the uppercase occurrence.");
            regex.IsChecked = true;
            query.Text = "[";
            Check(Find<TextBlock>(inspector, "WebInspectorSourcesSearchStatus").Text == "Invalid regular expression.",
                "An invalid pattern is reported inside the dock.");
            query.Text = @"second\s+n\w+";
            Check(source.SelectedText == "second needle", "Regular expressions select the full match.");

            var allFiles = Find<CheckBox>(inspector, "WebInspectorSourcesSearchAll");
            Check(inspector.TrySourceKey(Key.F, ModifierKeys.Control | ModifierKeys.Shift) && allFiles.IsChecked == true,
                "The Sources search shortcut targets all files.");
            query.Text = @"fixture-\w+";
            inspector.Find(InspectorFind.Next);
            var results = Find<ListBox>(inspector, "WebInspectorSourcesResults");
            await Until(() => results.Items.Count == 1 && source.SelectedText == "fixture-style",
                "Search across files did not open the stylesheet at its match.");
            Check(!gutter.IsHitTestVisible && !Find<Button>(inspector, "WebInspectorDebuggerToggle").IsEnabled,
                "The stylesheet has no script breakpoint actions.");
            allFiles.IsChecked = false;
            query.Clear();
            matchCase.IsChecked = regex.IsChecked = false;

            await page.Execute("const late = document.createElement('script'); late.src = 'assets/late.js'; document.head.append(late); void 0;");
            await Until(() => Items(tree, "late.js").Any(), "Sources did not discover a script loaded after opening the panel.");
            Items(tree, "late.js").Single().IsSelected = true;
            await Until(() => source.Text.Contains("function compute", StringComparison.Ordinal) && source.LineCount == 4,
                "The debugger fixture did not open.");
            var status = Find<TextBlock>(inspector, "WebInspectorDebuggerStatus");
            Check(gutter.IsHitTestVisible && Find<Button>(inspector, "WebInspectorDebuggerToggle").IsEnabled,
                "The script exposes breakpoint actions in the gutter and toolbar.");
            void Command(string id) => Find<Button>(inspector, "WebInspectorDebugger" + id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            source.CaretIndex = source.GetCharacterIndexFromLineIndex(1);
            Command("Toggle");
            await Until(() => status.Text == "1 breakpoint", "Line two did not register a URL breakpoint.");
            Check(inspector.TryInspectorKey(Key.F8, ModifierKeys.Control), "Ctrl+F8 controls breakpoint activation.");
            await Until(() => status.Text == "Breakpoints disabled", "The debugger did not disable its breakpoints.");
            Check(await page.Execute("compute(3); window.debuggerResult").WaitAsync(TimeSpan.FromSeconds(4), token) == "6",
                "A deactivated breakpoint lets the script complete.");
            await page.Execute("delete window.debuggerResult");
            inspector.TryInspectorKey(Key.F8, ModifierKeys.Control);
            await Until(() => status.Text == "1 breakpoint", "Reactivating breakpoints preserves existing locations.");
            Command("Condition");
            var condition = Find<TextBox>(inspector, "WebInspectorDebuggerConditionInput");
            Check(condition.IsVisible && condition.Text.Length == 0, "A regular breakpoint starts without a condition.");
            condition.Text = "x === 3";
            Command("ApplyCondition");
            var clear = Find<Button>(inspector, "WebInspectorDebuggerClear");
            await Until(() => clear.ToolTip?.ToString()?.EndsWith("if x === 3", StringComparison.Ordinal) == true,
                "The condition did not replace the original breakpoint.");
            Command("Condition");
            Check(condition.Text == "x === 3", "The condition editor restores an existing condition.");
            condition.Text = "false";
            Command("CancelCondition");
            Command("Watch");
            var watchInput = Find<TextBox>(inspector, "WebInspectorDebuggerWatchInput");
            var watches = Find<ListBox>(inspector, "WebInspectorDebuggerWatches");
            void SaveWatch(string expression)
            {
                watchInput.Text = expression;
                Command("WatchSave");
            }
            SaveWatch("window.debuggerResult");
            await Until(() => watches.Items.Contains("window.debuggerResult = undefined"), "The running page watch did not evaluate.");
            await page.Execute("setTimeout(() => { compute(1); compute(3); }, 100); void 0;");
            await Until(() => status.Text == "Paused on breakpoint", "The page did not pause on the requested line.");
            var stack = Find<ComboBox>(inspector, "WebInspectorDebuggerFrames");
            var locals = Find<ListBox>(inspector, "WebInspectorDebuggerProperties");
            Check(stack.SelectedItem is DeveloperDebugger.Frame { Function: "compute", Location.Line: 2 } paused &&
                source.SelectionStart == source.GetCharacterIndexFromLineIndex(1) + paused.Column - 1 &&
                source.SelectedText.EndsWith("x * 2;", StringComparison.Ordinal),
                $"The dock reveals the top call frame at its paused statement. Frame {stack.SelectedItem}, selection '{source.SelectedText}'.");
            await Until(() => locals.Items.Contains("x = 3"), "The local scope did not expose the argument.");
            Check(inspector.SourceValueAt(source.Text.IndexOf("x *", StringComparison.Ordinal)) == "x = 3",
                "Hover resolves the selected frame argument without evaluating page code.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens DevTools settings while paused.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "InlineValues", false);
            tree.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            var inline = tree.ContextMenu.Items.OfType<MenuItem>().Single(item =>
                Equals(item.Header, "Display variable values inline while debugging"));
            Check(!inline.IsChecked && !prefs.InspectorInlineValues, "The Sources menu and saved preference agree.");
            SetInspectorPreference(inspector, "InlineValues", true);
            Check(prefs.InspectorInlineValues, "The shared setting restores inline values.");
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Closing Preferences returns to the paused source.");
            await Until(() => watches.Items.Contains("window.debuggerResult = 2"),
                "The false condition did not let the first call complete before the second call paused.");
            SaveWatch("x * 4");
            await Until(() => watches.Items.Contains("x * 4 = 12"), "A watch did not evaluate in the selected paused frame.");
            Check(stack.Items.Count > 1, "The fixture has a caller frame.");
            stack.SelectedIndex = 1;
            await Until(() => watches.Items.Contains("x * 4 = <not available>"), "A watch leaked the callee's local variable to its caller.");
            stack.SelectedIndex = 0;
            await Until(() => watches.Items.Contains("x * 4 = 12"), "Reselecting a frame did not refresh its watch values.");
            watches.SelectedIndex = 1;
            Command("WatchEdit");
            Check(watchInput.Text == "x * 4", "Editing a watch restores its expression.");
            SaveWatch("doubled + 1");
            Check(inspector.TrySourceKey(Key.F10, ModifierKeys.None), "F10 steps over while paused.");
            await Until(() => stack.SelectedItem is DeveloperDebugger.Frame { Function: "compute", Location.Line: 3 } &&
                locals.Items.Contains("doubled = 6"), "Stepping failed to refresh the call frame and local scope.");
            await Until(() => watches.Items.Contains("doubled + 1 = 7"), "Stepping did not refresh the edited expression.");
            Command("Clear");
            await Until(() => !Find<Button>(inspector, "WebInspectorDebuggerClear").IsEnabled, "The breakpoint was not removed.");
            Command("Pause");
            await Until(() => stack.Items.Count == 0 && locals.Items.Count == 0 && status.Text.Length == 0,
                "Resuming left stale call frames or local variables in the dock.");
            Check(inspector.SourceValueAt(source.Text.IndexOf("x *", StringComparison.Ordinal)) == null,
                "Resuming clears source annotations.");
            Check(await page.Execute("window.debuggerResult") == "6", "Resuming did not complete the paused function.");
            await Until(() => watches.Items.Contains("window.debuggerResult = 6") &&
                watches.Items.Contains("doubled + 1 = <not available>"), "Resuming did not restore the page watch context.");
            watches.SelectedIndex = 1;
            Command("WatchRemove");
            await page.Execute("window.debuggerResult = 8");
            Command("WatchRefresh");
            await Until(() => watches.Items.Count == 1 && watches.Items.Contains("window.debuggerResult = 8"),
                "Removing and refreshing a watch did not update its value.");
            Check(prefs.InspectorWatches.SequenceEqual(["window.debuggerResult"]), "Only the watch expression is saved.");
            Command("Watch");
            Check(!inspector.TrySourceKey(Key.F10, ModifierKeys.None) && !inspector.TrySourceKey(Key.F11, ModifierKeys.None),
                "Stepping shortcuts return to the browser while JavaScript is running.");
            var quick = Find<TextBox>(inspector, "WebInspectorQuickInput");
            var choices = Find<ListBox>(inspector, "WebInspectorQuickResults");
            var tabs = Find<StackPanel>(inspector, "WebInspectorSourceTabs");
            var tabCount = tabs.Children.Count;
            void EditorKey(Key key, ModifierKeys mods = ModifierKeys.None) =>
                Check(inspector.TrySourceKey(key, mods), $"The Sources editor did not handle {key}.");
            EditorKey(Key.P, ModifierKeys.Control);
            Check(choices.Items.Count > 1, "Quick open initially lists multiple loaded resources.");
            EditorKey(Key.Down);
            Check(choices.SelectedIndex == 1, "Down selects the next quick-open result.");
            EditorKey(Key.Up);
            Check(choices.SelectedIndex == 0, "Up selects the previous quick-open result.");
            EditorKey(Key.Escape);
            Check(!quick.IsVisible && tabs.Children.Count == tabCount, "Escape dismisses quick open without changing files.");
            EditorKey(Key.O, ModifierKeys.Control);
            quick.Text = "mni.js:1:10";
            Check(choices.SelectedIndex == 0 && choices.SelectedItem?.ToString()?.StartsWith("mini.js", StringComparison.Ordinal) == true,
                $"Quick open should prioritize the partial filename over path matches. First result was {choices.SelectedItem}.");
            EditorKey(Key.Enter);
            await Until(() => source.Text == minified && source.SelectionStart == 9, "The file did not open on the requested column.");
            Check(tabs.Children.Count == tabCount + 1, "Opening a file adds a source tab.");
            Check(Items(tree, "deep/nested").Single().IsExpanded &&
                tree.SelectedItem == Items(tree, "mini.js").Single(),
                "Quick open reveals the nested file in the Sources navigator by default.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open DevTools preferences from Sources.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "AutoRevealSources", false);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to Sources.");
            EditorKey(Key.PageUp, ModifierKeys.Control);
            await Until(() => source.Text.Contains("function compute", StringComparison.Ordinal),
                "The neighboring source did not open with automatic reveal disabled.");
            Items(tree, "deep/nested").Single().IsExpanded = false;
            EditorKey(Key.PageDown, ModifierKeys.Control);
            await Until(() => source.Text == minified, "Disabling automatic reveal prevented the source from opening.");
            Check(!Items(tree, "deep/nested").Single().IsExpanded && !Items(tree, "mini.js").Single().IsSelected,
                "Switching source tabs leaves the closed navigator folder alone when automatic reveal is off.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Reopen DevTools preferences from Sources.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "AutoRevealSources", true);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to the active source.");
            Check(Items(tree, "deep/nested").Single().IsExpanded &&
                tree.SelectedItem == Items(tree, "mini.js").Single(),
                "Re-enabling automatic reveal locates the active file.");
            var format = Find<Button>(inspector, "WebInspectorSourceFormat");
            format.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => source.LineCount == 4 && source.Text.Contains("    window.mini = value;", StringComparison.Ordinal),
                "The script was not pretty-printed in the editor.");
            var prettyText = source.Text;
            var lastLineStart = source.GetCharacterIndexFromLineIndex(source.LineCount - 1);
            source.ScrollToEnd();
            await Until(() => source.VerticalOffset > 0, "Allow scrolling past end extends the visible Sources viewport.");
            var end = source.GetRectFromCharacterIndex(lastLineStart);
            Check(!end.IsEmpty && end.Top < source.ViewportHeight / 3 && source.Text == prettyText,
                "The last line can scroll near the top without adding empty lines to the source.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Open the scroll preference.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "SourceScrollPastEnd", false);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to the editor after disabling past-end scrolling.");
            source.ScrollToEnd();
            await Until(() => source.VerticalOffset == 0, "Disabling past-end scrolling removes the extra space for a short file.");
            Check(source.Text == prettyText && source.LineCount == 4, "Switching scroll modes preserves the editor text and line numbers.");
            Check(inspector.TryInspectorKey(Key.F1, ModifierKeys.None), "Reopen the scroll preference.");
            await ShowInspectorPreferences(inspector, window, token);
            SetInspectorPreference(inspector, "SourceScrollPastEnd", true);
            Check(inspector.TryInspectorKey(Key.Escape, ModifierKeys.None), "Return to the editor with past-end scrolling restored.");
            source.ScrollToHome();
            EditorKey(Key.O, ModifierKeys.Control | ModifierKeys.Shift);
            quick.Text = "@cpt";
            Check(choices.SelectedItem?.ToString() == "compact(x)", "Quick open displays function parameters.");
            EditorKey(Key.Enter);
            Check(source.SelectionStart == 9, "The symbol opens at its identifier.");
            EditorKey(Key.G, ModifierKeys.Control);
            quick.Text = ":3:5";
            EditorKey(Key.Enter);
            Check(source.SelectionStart == source.GetCharacterIndexFromLineIndex(2) + 4, "Go to line honors the requested column.");
            EditorKey(Key.PageUp, ModifierKeys.Control);
            await Until(() => source.Text.Contains("function compute", StringComparison.Ordinal), "Previous file did not restore the previous tab.");
            EditorKey(Key.PageDown, ModifierKeys.Control);
            await Until(() => source.Text.Contains("window.mini = value", StringComparison.Ordinal) &&
                source.SelectionStart == source.GetCharacterIndexFromLineIndex(2) + 4, "The tab lost its formatting or caret.");
            Command("Toggle");
            await Until(() => status.Text == "1 breakpoint", "The formatted line did not register a breakpoint.");
            await page.Execute("setTimeout(() => compact(5), 100); void 0;");
            await Until(() => status.Text == "Paused on breakpoint" && source.SelectedText.Contains("window.mini", StringComparison.Ordinal),
                "A formatted breakpoint did not map to the original script column.",
                () => $" Status: {status.Text}; frame: {stack.SelectedItem}; selection: '{source.SelectedText}' at {source.SelectionStart}.");
            await Until(() => locals.Items.Contains("value = 10"), "The formatted breakpoint stopped at the wrong statement.");
            Command("Clear");
            await Until(() => !clear.IsEnabled, "The formatted breakpoint was not removed.");
            Command("Pause");
            await Until(() => status.Text.Length == 0, "The formatted script did not resume.");
            format.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(source.Text == minified, "The raw view restores the original text verbatim.");
            EditorKey(Key.W, ModifierKeys.Alt);
            await Until(() => tabs.Children.Count == tabCount && source.Text.Contains("function compute", StringComparison.Ordinal),
                "Closing the selected source did not activate its neighbor.");
            Check(Items(tree, "deep/nested").Any() && !Items(tree, "Deployed").Any(), "Single-child folder chains collapse under the origin.");
            var group = tree.ContextMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "Group by Authored/Deployed"));
            group.IsChecked = true;
            group.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(prefs.GroupSourcesByAuthored && Items(tree, "Deployed").Any() && !Items(tree, "Authored").Any(),
                "The empty Authored group stays hidden.");
            Items(tree, "mapped.js").Single().IsSelected = true;
            await Until(() => Items(tree, "run.ts").Any(), "The inline map did not add its authored file.");
            var authored = Items(tree, "Authored").Single();
            Check(Items(authored, "webpack://fixture").Any() && Items(authored, "src/models").Any() &&
                Items(Items(tree, "Deployed").Single(), "mapped.js").Any(), "Authored files group separately by origin and path.");
            Items(authored, "run.ts").Single().IsSelected = true;
            await Until(() => source.Text == "const authoredMarker: number = 4;", "The authored source text did not open.");
            group.IsChecked = false;
            group.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(!Items(tree, "Authored").Any() && Items(Items(tree, "top").Single(), "run.ts").Any(),
                "Turning grouping off returns authored sources to the main frame.");
            EditorKey(Key.F, ModifierKeys.Control | ModifierKeys.Shift);
            query.Text = "authoredMarker";
            inspector.Find(InspectorFind.Next);
            await Until(() => results.Items.Count == 1 && source.SelectedText == "authoredMarker",
                "The all-files search did not find the original TypeScript source.");
            EditorKey(Key.F, ModifierKeys.Control);
            Check(allFiles.IsChecked == false && source.SelectedText == "authoredMarker",
                "Ctrl+F returns to in-file find on the authored document.");
            query.Clear();
            void DockKey(Key key, ModifierKeys mods = ModifierKeys.None) =>
                Check(inspector.TryInspectorKey(key, mods), $"The dock did not handle {key} with {mods}.");
            void Menu(string text)
            {
                DockKey(Key.P, ModifierKeys.Control | ModifierKeys.Shift);
                Check(quick.IsVisible && quick.Text == ">", "Run command opens across the entire dock.");
                quick.Text = text;
                DockKey(Key.Enter);
            }
            Menu(">show performance");
            var profileButton = Find<Button>(inspector, "WebInspectorPerformanceRecord");
            var profileEvents = Find<ListBox>(inspector, "WebInspectorPerformanceEvents");
            DockKey(Key.E, ModifierKeys.Control);
            await Until(() => profileButton.IsEnabled && AutomationProperties.GetName(profileButton) == "Stop recording",
                "Could not start sampling the mapped script.");
            await page.Execute("mappedWork(); void 0;");
            DockKey(Key.E, ModifierKeys.Control);
            await Until(() => profileButton.IsEnabled, "Could not stop sampling the mapped script.");
            profileEvents.SelectedItem = profileEvents.Items.OfType<DeveloperPerformanceEvent>().First(row => row.Title == "mappedWork");
            var location = Find<Button>(inspector, "WebInspectorPerformanceSource");
            Check(location.IsVisible && AutomationProperties.GetName(location) == "Open run.ts:1 in Sources",
                "The sampled script must link to its authored TypeScript location.");

            location.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => source.IsVisible && source.Text.Contains("authoredMarker") && source.SelectionStart == 6,
                "A Performance source link did not open the authored column.");
            Menu(">show performance");
            Find<Button>(inspector, "WebInspectorPerformanceClear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Menu(">show network");
            await Until(() => Find<ListView>(inspector, "WebInspectorNetworkRequests").IsVisible,
                "The command menu did not switch from Sources to Network.");
            Menu(">no such command zz");
            Check(quick.IsVisible && choices.SelectedItem?.ToString() == "No results found",
                "Pressing Enter on an empty result keeps the command field open.");
            quick.Text = "?";
            Check(choices.Items.Count == 5, "Command help lists five available modes.");
            DockKey(Key.Down);
            DockKey(Key.Enter);
            Check(quick.IsVisible && quick.Text == ">", "Choosing Run command in help changes mode in place.");
            DockKey(Key.Escape);
            DockKey(Key.Escape);
            var drawer = Find<DockPanel>(inspector, "WebInspectorDrawer");
            var console = Find<ListBox>(inspector, "WebInspectorConsole");
            Check(drawer.IsVisible && console.IsDescendantOf(drawer) &&
                Find<ListView>(inspector, "WebInspectorNetworkRequests").IsVisible,
                "Escape opens the same console beneath Network without switching the panel.");
            if (inspector.FullToolsEnabled)
            {
                await Idle(window, token);
                var rendering = Find<Button>(inspector, "WebInspectorRendering");
                rendering.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
                foreach (var diagnostic in new[] { "PaintRects", "LayoutShiftRegions", "FPSCounter", "DebugBorders", "ScrollBottleneckRects" })
                {
                    var option = Find<CheckBox>(inspector, "WebInspectorRendering" + diagnostic);
                    Check(option.IsVisible && option.IsChecked == false, "Rendering starts disabled for " + diagnostic);
                    foreach (var enabled in new[] { true, false })
                    {
                        option.IsChecked = enabled;
                        option.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Until(() => option.IsEnabled, "Rendering command stalled for " + diagnostic);
                        Check(option.IsChecked == enabled, "WebView2 accepted the Rendering command for " + diagnostic);
                    }
                }
                Check(!console.IsDescendantOf(drawer), "Rendering releases the drawer console.");
            }
            DockKey(Key.F, ModifierKeys.Control | ModifierKeys.Shift);
            Check(query.IsDescendantOf(drawer) && allFiles.IsChecked == true,
                "Search across all files uses the drawer from another panel.");
            query.Text = "fixture-style";
            query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await Until(() => source.IsVisible && source.SelectedText == "fixture-style" && results.IsDescendantOf(drawer),
                "Drawer results reveal the selected source while the search stays open.");
            query.Text = "needle";
            query.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
            await Until(() => results.Items.Count >= 2, "Drawer search missed the second matching source line.");
            var totalHits = results.Items.Count;
            const ModifierKeys grouping = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
            DockKey(Key.OemOpenBrackets, grouping);
            Check(results.Items.Count < totalHits && results.Items[0].ToString()!.Contains("(2)"),
                "Collapse all lists a file and count for each group of search results.");
            DockKey(Key.OemCloseBrackets, grouping);
            Check(results.Items.Count == totalHits, "Expand all restores each matching line.");
            DockKey(Key.Escape);
            Check(!drawer.IsVisible && query.IsVisible && !query.IsDescendantOf(drawer),
                "Closing drawer search returns the field to Sources.");
            query.Clear();
            await Until(() => source.Text.Contains("'Needle'"), "The matching script was not loaded.");
            await ExerciseLocalCopies();
            Menu(">create new snippet");
            var snippetName = Find<TextBox>(inspector, "WebInspectorSnippetTitle");
            var snippet = Find<TextBox>(inspector, "WebInspectorSnippetText");
            Check(snippet.IsVisible && snippetName.Text == "Script snippet #1", "New snippet opens the editable source.");
            snippetName.Text = "Fixture arithmetic";
            snippet.Text = "window.fixtureArithmetic = 21 * 2";
            Menu("!fxarith");
            await Until(() => drawer.IsVisible && ConsoleText(console).Contains("42"),
                "Run snippet shows the actual evaluation result in the console drawer.");
            Check(await page.Execute("window.fixtureArithmetic") == "42", "The chosen snippet ran in the inspected target.");
            Menu(">clear console");
            Check(console.Items.Count == 0, "Clear console works while the main panel is Sources.");
            DockKey(Key.Escape);
            Menu("app.js");
            Check(!snippet.IsVisible && !drawer.IsVisible, "Open file leaves the snippet editor.");
            Items(tree, "app.js").First().IsSelected = true;
            await Until(() => source.Text.Contains("'Needle'", StringComparison.Ordinal), "The original source did not reopen.");

            var second = window.OpenTab(Fixture("second.html").AbsoluteUri);
            var other = window.GetPage(second);
            await WaitFor(other, Fixture("second.html").AbsolutePath, token);
            window.ShowWebInspector(other);
            other.Inspector!.ShowTool(InspectorTool.Sources);
            Find<Button>(other.Inspector, "WebInspectorDebuggerWatch").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var otherWatches = Find<ListBox>(other.Inspector, "WebInspectorDebuggerWatches");
            await Until(() => otherWatches.Items.Contains("window.debuggerResult = undefined"),
                "A new inspector should restore expressions and evaluate them against its own document.");
            Find<Button>(other.Inspector, "WebInspectorDebuggerWatchClear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(otherWatches.Items.Count == 0 && prefs.InspectorWatches.Length == 0, "Clear all removes saved watches.");
            var otherTree = Find<TreeView>(other.Inspector, "WebInspectorSourcesTree");
            await Until(() => Items(otherTree, "second.html").Any(), "The other target's Sources tree did not load.");
            other.Inspector.TryInspectorKey(Key.P, ModifierKeys.Control);
            Find<TextBox>(other.Inspector, "WebInspectorQuickInput").Text = "fxarith";
            other.Inspector.TryInspectorKey(Key.Enter, ModifierKeys.None);
            Check(Find<TextBox>(other.Inspector, "WebInspectorSnippetText").Text == snippet.Text &&
                await other.Execute("typeof window.fixtureArithmetic") == "\"undefined\"",
                "Snippets are shared by profile and opening a file never executes it.");
            Check(!Items(otherTree, "app.js").Any() && !inspector.IsVisible &&
                Find<TextBox>(other.Inspector, "WebInspectorSourceText").Text.Length == 0,
                "Sources contents and selection are isolated per tab.");
            window.Select(first, focus: false);
            Check(inspector.IsVisible && source.Text.Contains("'Needle'", StringComparison.Ordinal),
                "Returning to the first target restores its open source.");

            await File.WriteAllTextAsync(script.LocalPath, "const marker = 'reloaded source';\n", token);
            page.Core!.Reload();
            await Until(() => source.Text.Contains("'reloaded source'", StringComparison.Ordinal) && !Items(tree, "late.js").Any(),
                "Reload did not replace the old resource tree and reread the selected file.");
            page.Navigate(Fixture("second.html"));
            await Until(() => Items(tree, "second.html").Any() && source.Text.Length == 0 && !Items(tree, "app.js").Any(),
                "Navigation left the previous document's source visible.");
            Check(!page.Core!.Settings.AreDevToolsEnabled && ExternalInspector(page.Core.BrowserProcessId, "second.html") == 0,
                "Sources stays inside Search's dock.");
            await ExercisePerformance();
            await page.Execute("setTimeout(() => { debugger; window.afterDetach = true; }, 100); void 0;");
            await Until(() => stack.Items.Count > 0, "The debugger did not pause after navigation.");
            var beforeStep = stack.SelectedItem;
            DockKey(Key.F9);
            await Until(() => stack.SelectedItem != null && !Equals(stack.SelectedItem, beforeStep),
                "F9 did not advance to the next synchronous statement.");
            Check(window.CloseWebInspector(), "The paused inspector did not close.");
            Check(await page.Execute("window.afterDetach").WaitAsync(TimeSpan.FromSeconds(5), token) == "true",
                "Closing a paused debugger resumes the inspected document.");
            await ExerciseSourceMapStall();

            async Task ExerciseSourceMapStall()
            {
                lifetime.CancelAfter(TimeSpan.FromSeconds(120));
                using var serverLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                var serverToken = serverLifetime.Token;
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
                var responses = await Task.Run(BuildMapFixtures, token);
                var project = Directory.CreateDirectory(Path.Combine(fixture.FullName, "project")).FullName;
                var projectScript = Path.Combine(project, "project.js");
                await File.WriteAllTextAsync(projectScript, "window.project = 1;", token);
                responses["/workspace"] = "<!doctype html><script src='/project.js'></script>"u8.ToArray();
                using var secondListener = new TcpListener(IPAddress.Loopback, 0);
                secondListener.Start();
                var otherOrigin = $"http://127.0.0.1:{((IPEndPoint)secondListener.LocalEndpoint).Port}";
                responses["/ov.js?v=1"] = responses["/ov.js?v=2"] = "window.marker = 7;"u8.ToArray();
                responses["/ov.css?theme=a"] = responses["/ov.css?theme=b"] = ":root{--fixture:21}"u8.ToArray();
                static byte[] OverridePage(string site = "", bool otherQuery = false, bool child = false) =>
                    Encoding.UTF8.GetBytes($"<!doctype html><link rel='stylesheet' href='{site}/ov.css?theme={(otherQuery ? "b" : "a")}'>" +
                        $"<script src='{site}/ov.js?v={(otherQuery ? 2 : 1)}'></script>" + (child ? "<iframe src='/inner'></iframe>" : ""));
                responses["/override"] = OverridePage(child: true);
                responses["/inner"] = OverridePage();
                responses["/different"] = OverridePage(otherQuery: true);
                responses["/foreign"] = OverridePage(origin);
                var secondServer = Task.Run(() => ServeMapFixtures(secondListener, responses, projectScript, serverToken), serverToken);
                var inlineRequests = 0;
                var serving = Task.Run(() => ServeMapFixtures(listener, responses, projectScript, serverToken,
                    path => { if (path == "/inline.js") Interlocked.Increment(ref inlineRequests); }), serverToken);
                var measurements = new List<string>();
                try
                {
                    var target = window.GetPage(window.OpenTab(origin + "/blank"));
                    await WaitFor(target, "/blank", token);
                    window.ShowWebInspector(target);
                    var dock = target.Inspector!;
                    dock.ShowTool(InspectorTool.Sources);
                    var navigator = Find<TreeView>(dock, "WebInspectorSourcesTree");
                    await ExerciseSourceMapPreferences();
                    await ExerciseWorkspace();

                    async Task ExerciseSourceMapPreferences()
                    {
                        const string jsMap = "{\"version\":3,\"sources\":[\"webpack://fixture/js-source.ts\"],\"sourcesContent\":[\"const fromJavaScriptMap = 1;\"],\"mappings\":\"AAAA\"}";
                        const string cssMap = "{\"version\":3,\"sources\":[\"webpack://fixture/styles.scss\"],\"sourcesContent\":[\"$tone: teal;\"],\"mappings\":\"AAAA\"}";
                        responses["/maps.js"] = Encoding.UTF8.GetBytes("window.mapsReady = true;\n//# sourceMappingURL=data:application/json;base64," +
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(jsMap)));
                        responses["/maps.css"] = Encoding.UTF8.GetBytes(".fixture { color: teal; }\n/*# sourceMappingURL=data:application/json;base64," +
                            Convert.ToBase64String(Encoding.UTF8.GetBytes(cssMap)) + " */");
                        responses["/maps"] = "<!doctype html><link rel='stylesheet' href='/maps.css'><script src='/maps.js'></script>"u8.ToArray();
                        target.Navigate(new Uri(origin + "/maps"));
                        await Until(() => Items(navigator, "maps.js").Any() && Items(navigator, "maps.css").Any(),
                            "The loopback source map fixture did not load its deployed resources.");
                        await Until(() => Items(navigator, "js-source.ts").Any() && Items(navigator, "styles.scss").Any(),
                            "Both enabled source map languages should add authored files.");
                        Check(prefs.DeveloperJavaScriptSourceMaps && prefs.DeveloperCSSSourceMaps,
                            "JavaScript and CSS source maps default to the pinned enabled values.");

                        Check(dock.TryInspectorKey(Key.F1, ModifierKeys.None), "F1 opens the loopback inspector preferences.");
                        await ShowInspectorPreferences(dock, window, token);
                        SetInspectorPreference(dock, "JavaScriptSourceMaps", false);
                        await Until(() => !Items(navigator, "js-source.ts").Any() && Items(navigator, "styles.scss").Any(),
                            "Disabling JavaScript maps must clear only JavaScript authored files.");
                        Check(Items(navigator, "maps.js").Any() && Items(navigator, "maps.css").Any(),
                            "Disabling a map language keeps both deployed resources navigable.");
                        Items(navigator, "maps.js").Single().IsSelected = true;
                        await Until(() => Find<TextBox>(dock, "WebInspectorSourceText").Text.Contains("mapsReady", StringComparison.Ordinal),
                            "The deployed JavaScript source stopped opening after disabling its map.");
                        SetInspectorPreference(dock, "JavaScriptSourceMaps", true);
                        await Until(() => Items(navigator, "js-source.ts").Any(), "Re-enabling JavaScript maps did not rescan the deployed script.");
                        SetInspectorPreference(dock, "CSSSourceMaps", false);
                        await Until(() => !Items(navigator, "styles.scss").Any() && Items(navigator, "js-source.ts").Any(),
                            "Disabling CSS maps must clear only CSS authored files.");
                        SetInspectorPreference(dock, "CSSSourceMaps", true);
                        await Until(() => Items(navigator, "styles.scss").Any(), "Re-enabling CSS maps did not rescan the stylesheet.");
                        Check(dock.TryInspectorKey(Key.Escape, ModifierKeys.None), "Escape closes the loopback inspector preferences.");
                    }
                    async Task ExerciseWorkspace()
                    {
                        target.Navigate(new Uri(origin + "/workspace"));
                        await Until(() => Items(navigator, "project.js").Any(), "The workspace script did not load.");
                        var workspace = Find<Button>(dock, "WebInspectorWorkspace");
                        var editor = Find<TextBox>(dock, "WebInspectorSourceCopyText");
                        var status = Find<TextBlock>(dock, "WebInspectorSourceCopyStatus");
                        var chooser = dock.ChooseWorkspace;
                        dock.ChooseWorkspace = site => site == origin ? project : null;
                        void Choose(string command)
                        {
                            workspace.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var menu = workspace.ContextMenu!;
                            var choice = menu.Items.OfType<MenuItem>().Single(item =>
                                AutomationProperties.GetAutomationId(item) == "WebInspectorWorkspace" + command);
                            menu.IsOpen = false;
                            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        }
                        try
                        {
                            Choose("Add");
                            await Until(() => Items(navigator, "project.js").Any(item => item.ContextMenu != null),
                                "The folder did not map the loaded script.");
                            Choose("File");
                            await Until(() => editor.IsVisible && editor.Text == "window.project = 1;", "Workspace did not open the disk file.");
                            editor.Text = "window.project = 2;";
                            Check(dock.TryInspectorKey(Key.S, ModifierKeys.Control), "Workspace accepts Ctrl+S.");
                            await Until(() => status.Text.StartsWith("Saved "), "Ctrl+S did not save the workspace file.");
                            Check(await File.ReadAllTextAsync(projectScript, token) == editor.Text && await target.Execute("window.project") == "1",
                                "Workspace edits update the disk file and leave the running script intact.");
                            dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                            target.Core!.Reload();
                            await Until(() => Items(navigator, "project.js").Any(item => item.ContextMenu != null),
                                "A page reload lost the workspace.");
                            for (var attempt = 0; attempt < 50 && await target.Execute("window.project") != "2"; attempt++)
                                await Task.Delay(50, token);
                            Check(await target.Execute("window.project") == "2", "The development server did not deliver the saved script.");
                            Choose("File");
                            await Until(() => editor.IsVisible, "Could not reopen the workspace file.");
                            await File.WriteAllTextAsync(projectScript, "window.project = 3;", token);
                            editor.Text = "window.project = 4;";
                            dock.TryInspectorKey(Key.S, ModifierKeys.Control);
                            await Until(() => status.Text.StartsWith("Workspace file changed"), "The workspace missed an external edit.");
                            Check(await File.ReadAllTextAsync(projectScript, token) == "window.project = 3;", "A workspace conflict overwrote the file.");
                            dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                            Choose("Remove");
                            Check(Items(navigator, "project.js").Single().ContextMenu == null && File.Exists(projectScript),
                                "Removing a folder revokes mappings and keeps the original files.");
                        }
                        finally { dock.ChooseWorkspace = chooser; }
                    }

                    foreach (var route in new[] { "nomap", "hostile", "missing", "fetched", "inline" })
                    {
                        var clock = Stopwatch.StartNew();
                        var last = TimeSpan.Zero;
                        var longest = TimeSpan.Zero;
                        var ticker = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(2) };
                        ticker.Tick += Tick;
                        ticker.Start();
                        try
                        {
                            target.Navigate(new Uri(origin + "/" + route));
                            await WaitFor(target, "/" + route, token);
                            await Until(() => Items(navigator, route + ".js").Any(), "The source map fixture did not load " + route);
                            if (route is "fetched" or "inline")
                            {
                                while (clock.Elapsed.TotalSeconds < 50 && dock.AuthoredSourceCount != 5000)
                                    await Task.Delay(50, token);
                                Check(dock.AuthoredSourceCount == 5000 && Items(navigator, "module0.js").Any(item =>
                                    item.ToolTip?.ToString() == origin + "/src/" + route + "/module0.js"),
                                    $"The {route} map did not index its 5,000 sources. Found {dock.AuthoredSourceCount}.");
                                if (route == "inline")
                                {
                                    Check(dock.SourceMapTransport == "WebView response",
                                        $"The inline map must read the already loaded script response without a CDP byte fallback; observed {dock.SourceMapTransport ?? "unknown"}.");
                                    Check(Volatile.Read(ref inlineRequests) == 1,
                                        "Indexing an inline map must not request the page's script again.");
                                }
                                Check(dock.TryInspectorKey(Key.P, ModifierKeys.Control), "Open the full authored file list.");
                                Find<TextBox>(dock, "WebInspectorQuickInput").Text = "module4999.js";
                                var lastChoice = Find<ListBox>(dock, "WebInspectorQuickResults").SelectedItem?.ToString();
                                Check(lastChoice?.Contains("/src/" + route + "/module4999.js") == true,
                                    "Quick open must index originals beyond the first navigator page.");
                                dock.TryInspectorKey(Key.Enter, ModifierKeys.None);
                                await Until(() => Items(navigator, "module4999.js").Any(item => item.IsSelected && item.IsVisible),
                                    "The selected original was not revealed.");
                            }
                            else
                            {
                                await Task.Delay(300, token);
                                Check(dock.AuthoredSourceCount == 0, "A missing or invalid map must not publish files.");
                            }
                            await Idle(window, token);
                            Tick(null, EventArgs.Empty);
                            measurements.Add($"{route}: loaded in {clock.Elapsed.TotalMilliseconds:N0} ms, longest dispatcher gap {longest.TotalMilliseconds:N1} ms, {dock.SourceMapTransport}");
                        }
                        finally { ticker.Stop(); ticker.Tick -= Tick; }

                        void Tick(object? sender, EventArgs args)
                        {
                            var now = clock.Elapsed;
                            if (now - last > longest) longest = now - last;
                            last = now;
                        }
                    }
                    await File.WriteAllLinesAsync(Path.Combine(app.DataPath, "source-map-stalls.txt"), measurements, token);
                    await ExerciseOverrides();
                    async Task ExerciseOverrides()
                    {
                        var sourceBox = Find<TextBox>(dock, "WebInspectorSourceText");
                        var button = Find<Button>(dock, "WebInspectorOverrides");
                        var editor = Find<TextBox>(dock, "WebInspectorSourceCopyText");
                        var status = Find<TextBlock>(dock, "WebInspectorSourceCopyStatus");
                        var toggle = Find<CheckBox>(dock, "WebInspectorOverrideEnabled");
                        void Choose(string command, string file = "/ov.js?v=1")
                        {
                            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            var menu = button.ContextMenu!;
                            var choice = menu.Items.OfType<MenuItem>().Single(item =>
                                AutomationProperties.GetAutomationId(item) == "WebInspectorOverrides" + command &&
                                item.ToolTip?.ToString() == origin + file);
                            menu.IsOpen = false;
                            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        }
                        const string style = "Number(getComputedStyle(document.documentElement).getPropertyValue('--fixture'))";
                        async Task Visit(string route, string expected, string purpose, string expectedStyle = "21")
                        {
                            target.Navigate(new Uri(route));
                            await WaitFor(target, new Uri(route).PathAndQuery, token).WaitAsync(TimeSpan.FromSeconds(8), token);
                            var result = await target.Execute("window.marker");
                            Check(result == expected, $"{purpose} Expected {expected}, got {result}.");
                            var value = await target.Execute(style);
                            Check(value == expectedStyle, $"{purpose} Expected CSS value {expectedStyle}, got {value}.");
                        }
                        await Visit(origin + "/override", "7", "Initial script is delivered normally.");
                        await Until(() => Items(navigator, "ov.js?v=1").Any(), "The override script was not listed.");
                        Items(navigator, "ov.js?v=1").First().IsSelected = true;
                        await Until(() => sourceBox.Text == "window.marker = 7;", "The override script did not open.");
                        Choose("Add");
                        await Until(() => editor.IsVisible && editor.Text == sourceBox.Text, "The override editor did not open.");
                        Check(!toggle.IsEnabled && Find<TextBlock>(dock, "WebInspectorOverrideAddress").Text == origin + "/ov.js?v=1",
                            "A new draft shows the exact resource and starts inactive.");
                        Find<Button>(dock, "WebInspectorOverrideHeadersButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var headers = Find<TextBox>(dock, "WebInspectorOverrideHeaders");
                        headers.Text = "Set-Cookie: denied";
                        dock.TryInspectorKey(Key.S, ModifierKeys.Control);
                        Check(headers.IsVisible && !toggle.IsEnabled && status.Text.Contains("X-Debug-"),
                            "A rejected metadata draft must not enable an override.");
                        headers.Text = "Server-Timing: local";
                        editor.Text = "window.marker = 9;";
                        var pick = dock.ChooseSourceDestination;
                        dock.ChooseSourceDestination = _ => null;
                        try { dock.TryInspectorKey(Key.S, ModifierKeys.Control | ModifierKeys.Alt); }
                        finally { dock.ChooseSourceDestination = pick; }
                        Check(!toggle.IsEnabled, "Bulk saves cannot activate an override.");
                        dock.TryInspectorKey(Key.S, ModifierKeys.Control);
                        await Until(() => status.Text.StartsWith("Override saved") && toggle.IsChecked == true,
                            "Saving the explicit override did not enable it.");
                        dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                        await Visit(origin + "/override?on", "9", "The inspected tab receives the edited script.");
                        Check(await target.Execute("frames[0].marker") == "7", "The override does not reach child frames.");
                        await Until(() => Items(navigator, "ov.css?theme=a").Any(), "The stylesheet was not listed.");
                        Items(navigator, "ov.css?theme=a").First().IsSelected = true;
                        await Until(() => sourceBox.Text == ":root{--fixture:21}", "The stylesheet did not open.");
                        Choose("Add", "/ov.css?theme=a");
                        await Until(() => editor.IsVisible && editor.Text == sourceBox.Text, "The CSS draft did not open.");
                        editor.Text = ":root{--fixture:29}";
                        dock.TryInspectorKey(Key.S, ModifierKeys.Control);
                        await Until(() => status.Text.StartsWith("Override saved") && button.Content?.ToString() == "Overrides (2)",
                            "Saving the CSS override alongside JavaScript failed.");
                        dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                        await Visit(origin + "/override?both", "9", "Both active overrides apply independently.", "29");
                        Check(await target.Execute("frames[0].marker === 7 && Number(getComputedStyle(frames[0].document.documentElement).getPropertyValue('--fixture')) === 21") == "true",
                            "Neither script nor stylesheet overrides apply inside a same-origin child frame.");
                        dock.ShowTool(InspectorTool.Network);
                        var requests = Find<ListView>(dock, "WebInspectorNetworkRequests");
                        var networkFilter = Find<TextBox>(dock, "WebInspectorNetworkFilter");
                        networkFilter.Text = "has-overrides:content";
                        await Until(() => requests.Items.Count == 2, "Network must mark only the two fulfilled main-frame overrides.");
                        networkFilter.Text = "has-overrides:headers";
                        await Until(() => requests.Items.Count == 1, "Only the script has an explicit metadata override.");
                        requests.SelectedIndex = 0;
                        Check(Find<TextBox>(dock, "WebInspectorNetworkDetails").Text.Contains("Local overrides: content, headers"),
                            "Network details identify modified headers and content.");
                        networkFilter.Text = "has-overrides:no ov.js?v=1";
                        Check(requests.Items.Count == 1, "The child script with the same URL is an unmodified response.");
                        networkFilter.Clear();
                        dock.ShowTool(InspectorTool.Sources);
                        await Visit(origin + "/different", "7", "The original URL query is required.");
                        await Visit(otherOrigin + "/foreign", "7", "A different top-level origin cannot receive the edited script.");
                        var separate = window.OpenTab(origin + "/override?other");
                        var otherPage = window.GetPage(separate);
                        await WaitFor(otherPage, "/override?other", token);
                        Check(await otherPage.Execute("window.marker") == "7" && await otherPage.Execute(style) == "21",
                            "Another tab gets the original script and stylesheet.");
                        window.Select(target.Tab, focus: false);
                        await Visit(origin + "/override?again", "9", "The same inspector still owns the overrides.", "29");
                        await Until(() => Items(navigator, "ov.js?v=1").Any(), "Sources did not return to the original page.");
                        Choose("File");
                        toggle.IsChecked = false;
                        toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        await Until(() => toggle.IsEnabled && toggle.IsChecked == false, "The override did not turn off.");
                        dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                        await Visit(origin + "/override?off", "7", "Disabling one override preserves the other.", "29");
                        await Until(() => Items(navigator, "ov.js?v=1").Any(), "Sources did not reload.");
                        Choose("File");
                        toggle.IsChecked = true;
                        toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                        await Until(() => toggle.IsEnabled && toggle.IsChecked == true, "The override did not turn back on.");
                        await Visit(origin + "/override?enabled", "9", "Enabling reuses only explicitly saved content.", "29");
                        dock.TryInspectorKey(Key.Escape, ModifierKeys.None);
                        Choose("File", "/ov.css?theme=a");
                        Find<Button>(dock, "WebInspectorSourceCopyClose").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Until(() => button.Content?.ToString() == "Overrides (1)", "Removing CSS did not update active overrides.");
                        await Visit(origin + "/override?removed", "9", "Removing CSS restores its original response and preserves JavaScript.");
                        Check(window.CloseWebInspector(), "Close the inspector with an override enabled.");
                        await Visit(origin + "/override?closed", "7", "Closing the inspector releases response interception.");
                    }
                }
                finally
                {
                    serverLifetime.Cancel();
                    await Task.WhenAll(serving, secondServer);
                }
            }

            async Task ExerciseLocalCopies()
            {
                var editor = Find<TextBox>(inspector, "WebInspectorSourceCopyText");
                var copies = Find<ComboBox>(inspector, "WebInspectorSourceCopies");
                var message = Find<TextBlock>(inspector, "WebInspectorSourceCopyStatus");
                var paths = new[] { Path.Combine(fixture.FullName, "copy-1.txt"), Path.Combine(fixture.FullName, "copy-2.txt") };
                var pick = inspector.ChooseSourceDestination;
                var choicesMade = 0;
                try
                {
                    inspector.ChooseSourceDestination = _ => choicesMade < paths.Length ? paths[choicesMade++] : null;
                    Menu(">edit local copy");
                    Check(editor.IsVisible && editor.Text == source.Text && !editor.IsReadOnly,
                        "Edit local copy starts with the selected source.");
                    DockKey(Key.F1);
                    await ShowInspectorPreferences(inspector, window, token);
                    SetInspectorPreference(inspector, "TabMovesFocus", true);
                    Check(!editor.AcceptsTab, "Tab moves focus applies to the live Sources editor.");
                    SetInspectorPreference(inspector, "TabMovesFocus", false);
                    SetInspectorPreference(inspector, "DetectIndentation", false);
                    var indentation = Find<ComboBox>(inspector, "WebInspectorPreferenceIndentation");
                    indentation.SelectedItem = "2 spaces";
                    DockKey(Key.Escape);
                    editor.Text = "line";
                    editor.CaretIndex = 0;
                    editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
                        Environment.TickCount, Key.Tab) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Check(editor.Text == "  line", "Tab uses the default indentation selected in Preferences.");
                    DockKey(Key.F1);
                    await ShowInspectorPreferences(inspector, window, token);
                    SetInspectorPreference(inspector, "DetectIndentation", true);
                    Find<ComboBox>(inspector, "WebInspectorPreferenceIndentation").SelectedItem = "4 spaces";
                    DockKey(Key.Escape);
                    editor.Text = "first copy";
                    Menu(">edit local copy");
                    editor.Text = "second copy";
                    DockKey(Key.S, ModifierKeys.Control | ModifierKeys.Alt);
                    await Until(() => message.Text.StartsWith("Saved 2"), "Save all did not save both edited copies.");
                    Check(await File.ReadAllTextAsync(paths[0], token) == "first copy" &&
                        await File.ReadAllTextAsync(paths[1], token) == "second copy" &&
                        (await File.ReadAllTextAsync(script.LocalPath, token)).Contains("'Needle'"),
                        "Save all writes to the selected paths and preserves the inspected files.");
                    copies.SelectedIndex = 0;
                    editor.Text = "revised";
                    DockKey(Key.S, ModifierKeys.Control | ModifierKeys.Alt);
                    await Until(() => message.Text.StartsWith("Saved ") && !message.Text.StartsWith("Saved 2"),
                        "A subsequent Save all did not reuse the selected destination.");
                    Check(choicesMade == 2 && await File.ReadAllTextAsync(paths[0], token) == "revised",
                        "A subsequent Save all writes only the edited copy.");
                    DockKey(Key.Escape);
                    Check(source.IsVisible && source.IsReadOnly && source.Text.Contains("'Needle'"),
                        "Exiting the editor returns to the original source.");
                }
                finally { inspector.ChooseSourceDestination = pick; }
            }

            async Task ExercisePerformance()
            {
                CheckDeveloperExtras();
                Menu(">show performance");
                var button = Find<Button>(inspector, "WebInspectorPerformanceRecord");
                var log = Find<ListBox>(inspector, "WebInspectorPerformanceEvents");
                var history = Find<ComboBox>(inspector, "WebInspectorPerformanceHistory");
                var mode = Find<ComboBox>(inspector, "WebInspectorPerformanceMode");
                var memory = Find<CheckBox>(inspector, "WebInspectorPerformanceMemory");
                var disable = Find<CheckBox>(inspector, "WebInspectorPerformanceDisableSamples");
                var screenshots = Find<CheckBox>(inspector, "WebInspectorPerformanceScreenshots");
                var strip = Find<Canvas>(inspector, "WebInspectorPerformanceFilmstrip");
                var dim = Find<CheckBox>(inspector, "WebInspectorPerformanceDimThirdParties");
                var report = Find<TextBlock>(inspector, "WebInspectorPerformanceStatus");
                var search = Find<TextBox>(inspector, "WebInspectorPerformanceQuery");
                var count = Find<TextBlock>(inspector, "WebInspectorPerformanceCount");
                Check(button.IsVisible && log.IsVisible, "Show Performance opens the embedded panel.");
                Find<Button>(inspector, "WebInspectorPerformanceMetrics").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => report.Text.StartsWith("Local metrics") && report.Text.Contains("CLS"),
                    "Reading buffered page metrics did not return a local CLS reading.");
                Check(screenshots.IsChecked == false && !strip.IsVisible, "Screenshots require opt-in in each inspector.");
                var savedOptions = (prefs.InspectorPerformanceMemory, prefs.InspectorDisableJavaScriptSamples,
                    prefs.InspectorDimThirdParties);
                try
                {
                    dim.IsChecked = !prefs.InspectorDimThirdParties;
                    dim.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(prefs.InspectorDimThirdParties == dim.IsChecked, "Third-party dimming persists as a display preference.");
                }
                finally
                {
                    (prefs.InspectorPerformanceMemory, prefs.InspectorDisableJavaScriptSamples, prefs.InspectorDimThirdParties) = savedOptions;
                    dim.IsChecked = prefs.InspectorDimThirdParties;
                }
                memory.IsChecked = true;
                disable.IsChecked = false;
                DockKey(Key.E, ModifierKeys.Control);
                await Until(() => button.IsEnabled && AutomationProperties.GetName(button) == "Stop recording",
                    "Ctrl+E did not start performance recording.");
                await other.Execute("performance.mark('fixture-private'); void 0;");
                await page.Execute("""
                    setTimeout(() => {
                        performance.mark('fixture-begin');
                        performance.mark('custom-marker', {detail:{devtools:{dataType:'marker'}}});
                        performance.measure('custom-bar', {start:'fixture-begin', detail:{devtools:{dataType:'track-entry',track:'local'}}});
                        function fixtureWork() {
                            const until = performance.now() + 90;
                            while (performance.now() < until) { }
                        }
                        fixtureWork();
                        performance.measure('fixture-measure', 'fixture-begin');
                    }, 0);
                    void 0;
                    """);
                const string measured = "performance.getEntriesByName('fixture-measure').length > 0";
                for (var attempt = 0; attempt < 100 && await page.Execute(measured) != "true"; attempt++)
                    await Task.Delay(35, token);
                Check(await page.Execute(measured) == "true", "The page timer completed during the recording.");
                DockKey(Key.E, ModifierKeys.Control);
                await Until(() => button.IsEnabled, "Ctrl+E did not stop performance recording.");
                var entries = log.Items.OfType<DeveloperPerformanceEvent>().ToArray();
                Check(entries.Any(entry => entry.Title == "fixture-measure" && entry.Duration >= 80) &&
                    entries.All(entry => entry.Title != "fixture-private") && report.Text.Contains("JS heap"),
                    "Performance timings and heap metrics must describe only the current tab. " + report.Text);
                Check(entries.Any(entry => entry.Type == "JavaScriptFrame" && entry.Title == "fixtureWork" && entry.Duration > 0),
                    "The recording must contain sampled JavaScript from the inspected controller.");
                Check(history.SelectedItem is DeveloperPerformanceProfile { Screenshots.Frames.Count: 0 } && !strip.IsVisible,
                    "A recording with screenshots disabled retains no images.");
                var chart = Find<DeveloperPerformanceChart>(inspector, "WebInspectorPerformanceChart");
                mode.SelectedIndex = 6;
                Check(log.Items.OfType<DeveloperPerformanceEvent>().Any(row => row.Type == "PageInfo" && row.Title == "Viewport"),
                    "Insights should describe the recorded page viewport.");
                var sidebar = Find<DockPanel>(inspector, "WebInspectorPerformanceSidebar");
                var toggle = Find<Button>(inspector, "WebInspectorPerformanceSidebarToggle");
                await Idle(window, token);
                Check(sidebar.IsVisible && sidebar.ActualWidth > 100 && chart.ActualWidth > 100,
                    "The Insight cards and the timeline share the dock.");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
                Check(!sidebar.IsVisible && !prefs.InspectorPerformanceSidebar, "The sidebar can be hidden and remembers that choice.");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
                var card = Find<Button>(inspector, "WebInspectorPerformanceInsightViewport");
                var cardFrame = VisualChildren(sidebar).OfType<Border>().Single(border => Equals(border.Tag, "Viewport"));
                log.SelectedIndex = -1;
                cardFrame.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
                await Idle(window, token);
                if (!SystemParameters.HighContrast)
                    Check(VisualTreeHelper.GetDrawing(chart)?.Children.OfType<GeometryDrawing>().Any(drawing =>
                        drawing.Pen?.Brush is SolidColorBrush fill && fill.Color == Colors.MediumTurquoise &&
                        drawing.Geometry.Bounds.Right > 0 && drawing.Geometry.Bounds.Left < chart.ActualWidth) == true,
                        "The timeline draws the hovered point highlight inside the chart.");
                Check(AutomationProperties.GetHelpText(chart).Contains("Insight highlights 1 event."),
                    "Hovering over the viewport insight highlights its event without selecting it.");
                cardFrame.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
                Check(!AutomationProperties.GetHelpText(chart).Contains("Insight highlights"),
                    "Leaving a collapsed card clears its temporary highlight.");
                if (((DeveloperPerformanceProfile)history.SelectedItem).Metrics.ContainsKey("SearchLongTaskTiming"))
                    Check(entries.Any(entry => entry.Type == "LongTask" && entry.Duration >= 80) &&
                        Find<Button>(inspector, "WebInspectorPerformanceInsightLongTasks").IsVisible,
                        "Buffered long-task timings from the live page appear in an insight card. " +
                        string.Join(", ", entries.Where(entry => entry.Type == "LongTask").Select(entry => entry.Duration)));
                card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Idle(window, token);
                Check(AutomationProperties.GetItemStatus(card) == "Expanded", "The viewport insight expands.");
                var viewportEvent = VisualChildren(sidebar).OfType<Button>().Single(row =>
                    AutomationProperties.GetAutomationId(row) == "WebInspectorPerformanceInsightEvent" &&
                    AutomationProperties.GetName(row) == "Viewport");
                viewportEvent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(log.SelectedItem is DeveloperPerformanceEvent { Type: "PageInfo", Title: "Viewport" },
                    "Choosing an insight event reveals and selects it on the timeline.");
                card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var fullRange = VisualChildren(inspector).OfType<Button>().Single(row =>
                    AutomationProperties.GetName(row).StartsWith("Full range (", StringComparison.Ordinal));
                fullRange.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                mode.SelectedIndex = 8;
                Check(log.Items.OfType<string>().Any(row => row.StartsWith("Scripting")), "Group by category includes scripts.");
                mode.SelectedIndex = 9;
                Check(log.Items.OfType<DeveloperPerformanceEvent>().Any(row => row.Title == "custom-bar" && row.Detail == "Track: local") &&
                    log.Items.OfType<DeveloperPerformanceEvent>().Any(row => row.Title == "custom-marker" && row.Detail == "Marker"),
                    "The page's custom track and marker should appear in the recording.");
                mode.SelectedIndex = 0;
                await Until(() => chart.ActualHeight >= 32 && log.ActualHeight >= 28 && VisualTreeHelper.GetDrawing(chart)?.Children.Count > 0,
                    "The chart and events list must share the dock at the default size.");
                mode.SelectedIndex = 5;
                Check(log.Items.Count >= 2 && log.Items.OfType<DeveloperPerformanceEvent>().All(row => row.HeapBytes > 0),
                    "The Memory view contains actual heap measurements from both ends of the recording.");
                mode.SelectedIndex = 0;
                var findBar = Find<WrapPanel>(inspector, "WebInspectorPerformanceFindBar");
                var searchNext = Find<Button>(inspector, "WebInspectorPerformanceNext");
                var searchPrevious = Find<Button>(inspector, "WebInspectorPerformancePrevious");
                Check(!findBar.IsVisible, "The timeline starts without the Find bar.");
                card.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                viewportEvent.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var beforeSearch = AutomationProperties.GetHelpText(chart);
                DockKey(Key.F, ModifierKeys.Control);
                await Idle(window, token);
                Check(findBar.IsVisible && search.IsKeyboardFocusWithin && !searchNext.IsEnabled && !searchPrevious.IsEnabled,
                    "Ctrl+F opens and focuses the bar, with stepping unavailable until a match exists.");
                search.Text = "made-up-timeline-entry";
                Check(count.Text == "No matches" && !searchNext.IsEnabled, "An unmatched term disables stepping.");
                search.Text = "FIXTURE-";
                Check(count.Text == "1 of 2" && log.SelectedItem is DeveloperPerformanceEvent { Title: "fixture-begin" } &&
                    AutomationProperties.GetHelpText(chart) != beforeSearch, "Typing reveals the first match outside the old zoom.");
                DockKey(Key.Enter);
                Check(count.Text == "2 of 2" && log.SelectedItem is DeveloperPerformanceEvent { Title: "fixture-measure" },
                    "Enter reveals the next match.");
                DockKey(Key.Enter);
                Check(count.Text == "1 of 2", "Enter wraps at the end of the matches.");
                DockKey(Key.Enter, ModifierKeys.Shift);
                Check(count.Text == "2 of 2", "Shift+Enter wraps backwards.");
                DockKey(Key.Escape);
                await Idle(window, token);
                Check(!findBar.IsVisible && chart.IsKeyboardFocusWithin && count.Text.Length == 0,
                    "Escape closes Find and returns focus to the timeline.");
                DockKey(Key.F, ModifierKeys.Control);
                await Idle(window, token);
                Check(search.Text == "FIXTURE-" && count.Text == "0 of 2" && search.SelectedText == "FIXTURE-",
                    "Reopening Find keeps the query and resets the current match.");
                Find<Button>(inspector, "WebInspectorPerformanceFindCancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!findBar.IsVisible, "Cancel closes the Find bar.");
                DockKey(Key.F, ModifierKeys.Control);
                await Idle(window, token);
                searchPrevious.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(log.SelectedItem is DeveloperPerformanceEvent { Title: "fixture-measure" },
                    "The previous-match button reveals the last result from a fresh search position.");
                void ProfileCommand(string id) =>
                    Find<Button>(inspector, "WebInspectorPerformance" + id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                ProfileCommand("Annotate");
                Find<TextBox>(inspector, "WebInspectorPerformanceNote").Text = "Fixture measurement";
                ProfileCommand("AddNote");
                Check(log.SelectedItem is DeveloperPerformanceAnnotation { Label: "Fixture measurement" },
                    "The annotation belongs to the selected recording.");
                inspector.Find(InspectorFind.Next);
                ProfileCommand("Link");
                inspector.Find(InspectorFind.Next);
                ProfileCommand("Link");
                Check(log.SelectedItem is DeveloperPerformanceAnnotation { From.Name: "fixture-begin", To.Name: "fixture-measure" },
                    "Link connects two timeline events.");
                mode.SelectedIndex = 1;
                Check(log.Items.OfType<DeveloperPerformanceProfile.Activity>().Any(row => row.Name.Contains("fixtureWork") && row.Self > 0),
                    "Bottom-up lists sampled work by self time.");
                mode.SelectedIndex = 2;
                Check(log.Items.OfType<DeveloperPerformanceProfile.Activity>().Any(row => row.Name.Contains("fixtureWork")),
                    "Call tree shows the sampled function.");
                DockKey(Key.Escape);
                var resetRange = VisualChildren(inspector).OfType<Button>().Single(row =>
                    AutomationProperties.GetName(row).StartsWith("Full range (", StringComparison.Ordinal));
                resetRange.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                mode.SelectedIndex = 0;
                var work = log.Items.OfType<DeveloperPerformanceEvent>().First(row =>
                    row.Type == "JavaScriptFrame" && row.Title.Contains("fixtureWork"));
                log.SelectedItem = work;
                var flameMenu = chart.ContextMenu.Items.OfType<MenuItem>().ToArray();
                flameMenu.Single(x => Equals(x.Header, "Hide function")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(log.Items.OfType<DeveloperPerformanceEvent>().All(row => row.Activity != work.Activity),
                    "The chart's Hide function action removes each call from the event log.");
                mode.SelectedIndex = 1;
                Check(log.Items.OfType<DeveloperPerformanceProfile.Activity>().All(row => row.Name != work.Activity),
                    "Bottom-up excludes the hidden function.");
                flameMenu.Single(x => Equals(x.Header, "Reset trace")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(log.Items.OfType<DeveloperPerformanceProfile.Activity>().Any(row => row.Name == work.Activity),
                    "Reset trace puts the function back without replacing the recording.");
                mode.SelectedIndex = 0;
                var path = Path.Combine(fixture.FullName, "recording.json");
                Check(await inspector.TransferPerformance(false, path) && await inspector.TransferPerformance(true, path) &&
                    history.Items.Count == 2 && entries.Length == log.Items.Count &&
                    entries.Zip(log.Items.OfType<DeveloperPerformanceEvent>()).All(pair =>
                        pair.First.Title == pair.Second.Title && Math.Abs(pair.First.Duration - pair.Second.Duration) < 0.001),
                    "A saved trace must restore the events in a separate history entry.");
                mode.SelectedIndex = 3;
                Check(log.Items.Count == 2, "Both annotations survive export and import.");
                await Idle(window, token);
                var notes = VisualChildren(sidebar).OfType<Button>().Where(row =>
                    AutomationProperties.GetAutomationId(row) == "WebInspectorPerformanceSidebarNote").ToArray();
                Check(notes.Length == 2, "Both imported annotations appear in the sidebar.");
                var link = notes.Single(row => AutomationProperties.GetName(row).StartsWith("↗", StringComparison.Ordinal));
                link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(log.SelectedItem is DeveloperPerformanceAnnotation { From.Name: "fixture-begin", To.Name: "fixture-measure" },
                    "Selecting a sidebar annotation reveals and selects its link.");
                ((MenuItem)link.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Idle(window, token);
                Check(log.Items.Count == 1 && VisualChildren(sidebar).OfType<Button>().Count(row =>
                    AutomationProperties.GetAutomationId(row) == "WebInspectorPerformanceSidebarNote") == 1,
                    "Removing an annotation in the sidebar also removes it from the timeline.");
                disable.IsChecked = true;
                DockKey(Key.E, ModifierKeys.Control | ModifierKeys.Shift);
                await Until(() => history.Items.Count == 3 && button.IsEnabled, "Reload profiling did not stop at load.");
                Check(log.Items.OfType<DeveloperPerformanceEvent>().Any(row => row.Title == "Load") &&
                    log.Items.OfType<DeveloperPerformanceEvent>().All(row => row.Type != "JavaScriptFrame"),
                    "Reload records navigation milestones with optional JavaScript sampling disabled.");
                history.SelectedIndex = 2;
                Check(log.Items.OfType<DeveloperPerformanceEvent>().Any(row => row.Title == "fixture-measure"),
                    "Choosing an earlier recording restores it.");
                mode.SelectedIndex = 3;
                Check(log.Items.Count == 2, "Editing a loaded trace leaves earlier annotations intact.");
                await other.Execute("document.body.style.background = 'red'; void 0;");
                await page.Execute("document.documentElement.style.background = document.body.style.background = 'rgb(15,210,40)'; void 0;");
                await Task.Delay(150, token);
                screenshots.IsChecked = true;
                Check(Find<CheckBox>(other.Inspector!, "WebInspectorPerformanceScreenshots").IsChecked == false,
                    "The other tab must not inherit screenshot opt-in.");
                DockKey(Key.E, ModifierKeys.Control);
                await Until(() => button.IsEnabled && AutomationProperties.GetName(button) == "Stop recording",
                    "Screenshot capture did not start.");
                Check(!screenshots.IsEnabled, "Screenshot preferences stay fixed during recording.");
                await Until(() => report.Text.Contains(" screenshot") && !report.Text.Contains("· 0 screenshots"),
                    "The recorder did not capture a WebView2 viewport.");
                await page.Execute("document.documentElement.style.background = document.body.style.background = 'rgb(10,30,200)'; void 0;");
                await Task.Delay(250, token);
                DockKey(Key.E, ModifierKeys.Control);
                await Until(() => button.IsEnabled && strip.IsVisible && strip.Children.Count > 0,
                    "The finished recording did not show a screenshot filmstrip.");
                var captured = (DeveloperPerformanceProfile)history.SelectedItem;
                Check(captured.Screenshots.Frames.Count >= 2 && ColorMatches(captured.Screenshots.Frames[0], 1) &&
                    ColorMatches(captured.Screenshots.Frames[^1], 0), "The filmstrip must follow green and blue on this page only.");
                var shotPath = Path.Combine(fixture.FullName, "screenshots.json");
                Check(await inspector.TransferPerformance(false, shotPath) && await inspector.TransferPerformance(true, shotPath) &&
                    history.SelectedItem is DeveloperPerformanceProfile imported &&
                    imported.Screenshots.Frames.Count == captured.Screenshots.Frames.Count &&
                    imported.Screenshots.Frames[0].Data.SequenceEqual(captured.Screenshots.Frames[0].Data),
                    "The trace must preserve the viewport frames.");
                await Until(() => strip.Children.Count > 0, "Imported screenshot thumbnails were not displayed.");
                ((Button)strip.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Find<TextBlock>(inspector, "WebInspectorPerformanceDetail").Text.StartsWith("Screenshot at "),
                    "Choosing a thumbnail must reveal its recording time.");
                history.SelectedIndex = 4;
                Check(!strip.IsVisible && strip.Children.Count == 0, "A different recording must never inherit the previous filmstrip.");
                Find<Button>(inspector, "WebInspectorPerformanceClear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(history.Items.Count == 0 && log.Items.Count == 0, "Clear removes the dock recording history.");
                inspector.ShowTool(InspectorTool.Memory);
                var take = Find<Button>(inspector, "WebInspectorMemoryCapture");
                var rows = Find<ListBox>(inspector, "WebInspectorMemoryRows");
                var filter = Find<TextBox>(inspector, "WebInspectorMemoryFilter");
                var memoryMode = Find<ComboBox>(inspector, "WebInspectorMemoryMode");
                Check(take.IsVisible && rows.Items.Count == 0, "Memory waits for a manual snapshot.");
                take.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => take.IsEnabled, "Capturing the V8 heap snapshot timed out.");
                Check(rows.Items.Count > 0, "A live V8 snapshot must show heap classes. " +
                    Find<TextBlock>(inspector, "WebInspectorMemoryStatus").Text);
                memoryMode.SelectedIndex = 1;
                filter.Text = "strings";
                Check(rows.Items.Count == 1, "Statistics groups the heap by category before filtering.");
                filter.Clear();
                Find<Button>(inspector, "WebInspectorMemoryClear").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(rows.Items.Count == 0, "Clear releases the loaded snapshot.");
                inspector.ShowTool(InspectorTool.Sources);

                static bool ColorMatches(DeveloperPerformanceScreenshot shot, int channel)
                {
                    if (DeveloperPerformanceCapture.Preview(shot.Data) is not { } image) return false;
                    var pixels = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
                    var value = new byte[4];
                    pixels.CopyPixels(new Int32Rect(pixels.PixelWidth / 2, pixels.PixelHeight / 2, 1, 1), value, 4, 0);
                    return value[channel] > 150 && value[2] < 60 && value[1 - channel] < 100;
                }
            }
        }
        finally
        {
            if (contentFixture is { } extension)
                try { await extension.RemoveAsync().WaitAsync(token); }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            try { Directory.Delete(fixtureFolder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!window.IsClosed) window.Close();
            (prefs.EnableDeveloperTools, prefs.Welcomed, prefs.InspectorWatches, prefs.GroupSourcesByAuthored,
                prefs.DeveloperJavaScriptSourceMaps, prefs.DeveloperCSSSourceMaps, prefs.InspectorAutoRevealSources,
                prefs.InspectorSourceScrollPastEnd, prefs.InspectorSearchContentScripts, prefs.DeveloperToolsLite) = saved;
        }

        Uri Fixture(string path) => new(Path.Combine(fixture.FullName, path));

        async Task Until(Func<bool> done, string reason, Func<string>? details = null)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (done()) return;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException(reason + details?.Invoke());
        }

        static T Find<T>(InspectorView inspector, string id) where T : FrameworkElement =>
            VisualChildren(inspector).OfType<T>().Single(element => AutomationProperties.GetAutomationId(element) == id);

        static IEnumerable<TreeViewItem> Items(ItemsControl root, string name)
        {
            foreach (var item in root.Items.OfType<TreeViewItem>())
            {
                if (Equals(item.Header, name)) yield return item;
                foreach (var child in Items(item, name)) yield return child;
            }
        }
    }

    private static Dictionary<string, byte[]> BuildMapFixtures()
    {
        var rest = string.Concat(Enumerable.Repeat(",CAAC", 599));
        var mappings = string.Join(";", Enumerable.Range(0, 5000).Select(i => (i == 0 ? "AAAA" : "ACAA") + rest));
        byte[] Map(string folder) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 3, sources = Enumerable.Range(0, 5000).Select(i => $"src/{folder}/module{i}.js"),
            mappings, ignoreList = Enumerable.Range(0, 50)
        });
        const string script = "window.ready=true;\n";
        var files = new Dictionary<string, byte[]>
        {
            ["/nomap.js"] = Encoding.UTF8.GetBytes(script),
            ["/hostile.js"] = Encoding.UTF8.GetBytes(script + "//# sourceMappingURL=hostile.js.map"),
            ["/hostile.js.map"] = Encoding.UTF8.GetBytes("""{"version":3,"sources":["bad.js"],"mappings":"gggggggA"}"""),
            ["/missing.js"] = Encoding.UTF8.GetBytes(script + "//# sourceMappingURL=missing.js.map"),
            ["/fetched.js"] = Encoding.UTF8.GetBytes(script + "//# sourceMappingURL=fetched.js.map"),
            ["/fetched.js.map"] = Map("fetched"),
            ["/inline.js"] = Encoding.UTF8.GetBytes(script + "//# sourceMappingURL=data:application/json;base64," +
                Convert.ToBase64String(Map("inline"))),
            ["/blank"] = "<!doctype html><title>blank</title>"u8.ToArray()
        };
        foreach (var name in new[] { "nomap", "hostile", "missing", "fetched", "inline" })
            files["/" + name] = Encoding.UTF8.GetBytes($"<!doctype html><title>maps</title><script src='/{name}.js'></script>");
        return files;
    }

    private static async Task ServeMapFixtures(TcpListener listener, Dictionary<string, byte[]> files, string projectScript,
        CancellationToken token, Action<string>? requested = null)
    {
        var pending = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
                pending.Add(Reply(await listener.AcceptTcpClientAsync(token)));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { await Task.WhenAll(pending); }

        async Task Reply(TcpClient client)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.ASCII))
            {
                try
                {
                    var line = await reader.ReadLineAsync(token);
                    if (line?.Split(' ') is not ["GET", var path, _]) return;
                    requested?.Invoke(path);
                    while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
                    var content = path == "/project.js" ? await File.ReadAllBytesAsync(projectScript, token) : files.GetValueOrDefault(path) ?? [];
                    if (path.StartsWith("/override?", StringComparison.Ordinal)) content = files["/override"];
                    var type = Path.GetExtension(path.Split('?')[0]) switch
                    {
                        ".js" => "text/javascript", ".css" => "text/css", ".map" => "application/json", _ => "text/html"
                    };
                    var status = path == "/missing.js.map" ? "404 Not Found" : "200 OK";
                    var header = $"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                    await stream.WriteAsync(content, token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or SocketException) { }
            }
        }
    }
}
