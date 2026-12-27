using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageFindHarness(BrowserWindow window, string origin, CancellationToken token)
    {
        var previous = window.Active;
        var centers = window.Prefs.FindCenters;
        var tab = window.OpenTab(origin + "/page-find-harness");
        var page = window.GetPage(tab);
        try
        {
            window.Prefs.FindCenters = false;
            await WaitFor(page, "/page-find-harness", token);
            window.ExecuteCommand("find");
            await Idle(window, token);
            await new PageFindHarness(window, page, token).Run();
        }
        finally
        {
            window.Prefs.FindCenters = centers;
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            if (window.Active == tab) window.ExecuteCommand("closeTab");
            if (previous != null) window.Select(previous);
        }
    }

    // The WPF Find bar drives the same WebView2 session as a normal tab. The
    // page scripts supply fixtures and read the actual selections and layout.
    private sealed class PageFindHarness(BrowserWindow window, TabPage page, CancellationToken token)
    {
        private readonly TextBox field = VisualChildren(window).OfType<TextBox>().Single(box =>
            AutomationProperties.GetName(box) == "Find on page");
        private readonly TextBlock status = VisualChildren(window).OfType<TextBlock>().Single(label =>
            AutomationProperties.GetAutomationId(label) == "Find result status");

        internal async Task Run()
        {
            await FrameSelections();
            await TextAndVisibility();
            await Controls();
            await LiveMatches();
            await ScrollMatches();
            await StaleRequests();
            await CutWalk();
        }

        private async Task FrameSelections()
        {
            await SetPage("""
                <p id="prior">earlier main</p><p id="main">sharedneedle</p>
                <input id="control" value="a sharedneedle b">
                <iframe id="sub" srcdoc="<p id='prior'>earlier frame</p><p>sharedneedle frameneedle</p>"></iframe>
                """);
            await InPage("sub.contentDocument?.querySelector('#prior')?.textContent === 'earlier frame'",
                "The same-origin iframe loaded.");
            await page.Execute("""
                getSelection().selectAllChildren(prior);
                control.setSelectionRange(2, 4, 'backward');
                sub.contentWindow.getSelection().selectAllChildren(sub.contentDocument.querySelector('#prior'));
                """);
            await Query("sharedneedle", "1 of 3");
            await InPage("getSelection().toString() === 'sharedneedle' && sub.contentWindow.getSelection().toString() === 'earlier frame'",
                "The main hit leaves the frame's selection alone.");
            await Move("2 of 3");
            await InPage("getSelection().toString() === 'earlier main' && control.selectionStart === 2 && control.selectionEnd === 14",
                "Moving into the input restores the original main range and selects the substring.");
            await Move("3 of 3");
            await InPage("""
                control.selectionStart === 2 && control.selectionEnd === 4 && control.selectionDirection === 'backward' &&
                sub.contentWindow.getSelection().toString() === 'sharedneedle'
                """, "Moving into the frame restores the input's backward selection and selects the frame hit.");
            await Move("1 of 3");
            await InPage("getSelection().toString() === 'sharedneedle' && sub.contentWindow.getSelection().toString() === 'earlier frame'",
                "Wrapping back to the main document restores the frame selection.");
            await Query("frameneedle", "1 of 1");
            await InPage("getSelection().toString() === 'earlier main' && sub.contentWindow.getSelection().toString() === 'frameneedle'",
                "A fresh iframe-only query restores the main selection.");
            await Query("sharedneedle", "1 of 3");
            await InPage("getSelection().toString() === 'sharedneedle' && sub.contentWindow.getSelection().toString() === 'earlier frame'",
                "A fresh query in the main document also restores the frame selection.");
            await Clear();
            await InPage("getSelection().toString() === 'earlier main' && sub.contentWindow.getSelection().toString() === 'earlier frame'",
                "Clearing Find preserves the original ranges in both documents.");
        }

        private async Task TextAndVisibility()
        {
            await SetPage("""
                <p>ÄÖÜ äöü café CAFÉ cafe&#x301; cafeine</p>
                <p>A "quote" and path\segment</p>
                <div hidden>ghostneedle</div><div style="display:none">ghostneedle</div>
                <div style="opacity:0">ghostneedle</div><div style="content-visibility:hidden">ghostneedle</div>
                <div style="visibility:hidden">ghostneedle <span style="visibility:visible" id="visible">ghostneedle</span></div>
                <input style="visibility:hidden" value="hiddencontrol">
                <textarea style="visibility:hidden">hiddencontrol</textarea>
                <input type="password" value="hiddencontrol"><input aria-hidden="true" value="hiddencontrol">
                <div style="visibility:hidden"><input style="visibility:visible" value="visiblecontrol"></div>
                <div id="shadowhost"><span>slottedneedle</span><span slot="absent">unslottedneedle</span></div>
                """);
            await page.Execute("""
                shadowhost.attachShadow({mode:'open'}).innerHTML = '<p>shadowneedle <slot></slot> shadowneedle</p>';
                """);
            await Query("äöü", "1 of 2");
            await Query("café", "1 of 3");
            await Query("cafe", "1 of 4");
            var options = VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Search options").ContextMenu!;
            var matchCase = options.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Match case"));
            matchCase.IsChecked = true;
            matchCase.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, matchCase));
            await Expect("1 of 1");
            matchCase.IsChecked = false;
            matchCase.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, matchCase));
            await Expect("1 of 4");
            await Query("""A "quote" and path\segment""", "1 of 1");
            await Query("ghostneedle", "1 of 1");
            await InPage("getSelection().anchorNode.parentElement.id === 'visible'",
                "Only the visible child of the hidden parent is selected.");
            await Query("hiddencontrol", "No matches");
            await Query("visiblecontrol", "1 of 1");
            await Query("slottedneedle", "1 of 1");
            await Query("unslottedneedle", "No matches");
            await Query("shadowneedle", "1 of 2");
            await page.Execute("shadowhost.shadowRoot.firstElementChild.append(' shadowneedle')");
            await Move("2 of 3");
            await Clear();
        }

        private async Task Controls()
        {
            await SetPage("""
                <style>
                body { background: white; color: black; }
                input,textarea { display:block; box-sizing:border-box; width:300px; height:40px;
                  margin:8px; padding:4px; font:16px/20px monospace; background:white; color:black; }
                </style>
                <p>paintneedle</p>
                <input id="input" value="paintneedle gap paintneedle">
                <textarea id="area">paintneedle gap paintneedle</textarea>
                """);
            await page.Execute("""
                input.setSelectionRange(2, 4);
                area.setSelectionRange(3, 5);
                window.controlFocuses = 0;
                for (const control of [input, area]) control.addEventListener('focus', () => ++controlFocuses);
                """);
            await Until(() => Task.FromResult(field.IsKeyboardFocused), "The Find field receives WPF keyboard focus.");
            await Query("paintneedle", "1 of 5");
            await CheckFieldPaint(page, await ControlArea("area"), expectYellow: true, expectOrange: false, token);
            field.Select(2, 1);
            await Move("2 of 5");
            await InPage("input.selectionStart === 0 && input.selectionEnd === 11 && input.value === 'paintneedle gap paintneedle'",
                "Find selects exactly the first input substring.");
            await Move("3 of 5");
            await InPage("input.selectionStart === 16 && input.selectionEnd === 27", "Next selects the second input substring.");
            await Move("4 of 5");
            await InPage("input.selectionStart === 2 && input.selectionEnd === 4 && area.selectionStart === 0 && area.selectionEnd === 11",
                "Leaving the input restores its selection and selects the first textarea substring.");
            Check(field.IsKeyboardFocused && field.SelectionStart == 2 && field.SelectionLength == 1,
                "Find keeps WPF keyboard focus and the selected query characters.");
            await InPage("controlFocuses === 0 && document.activeElement !== area && document.activeElement !== input",
                "The document receives no focus event for either control.");
            var area = await ControlArea("area");
            await CheckFieldPaint(page, area, expectYellow: true, expectOrange: true, token);
            await page.Execute("""
                const cover = document.createElement('div');
                cover.style.cssText = 'position:fixed;inset:0;background:white;z-index:999999';
                document.body.append(cover);
                """);
            await CheckFieldPaint(page, area, expectYellow: false, expectOrange: false, token);
            await page.Execute("cover.remove()");
            await CheckFieldPaint(page, area, expectYellow: true, expectOrange: true, token);
            await Clear();
            await InPage("area.selectionStart === 3 && area.selectionEnd === 5 && !document.querySelector('search-find-fields')",
                "Clear restores the textarea selection and removes the field painter.");
            await CheckFieldPaint(page, area, expectYellow: false, expectOrange: false, token);

            await page.Execute("""
                area.value = 'paintneedle\n' + 'filler\n'.repeat(12) + 'paintneedle';
                area.scrollTop = 0;
                """);
            await Query("paintneedle", "1 of 5");
            for (var n = 0; n < 3; n++) window.ExecuteCommand("edit.findNext");
            await Expect("4 of 5");
            await CheckFieldPaint(page, area, expectYellow: false, expectOrange: true, token);
            await page.Execute("area.scrollTop = area.scrollHeight");
            await InPage("area.scrollTop > 0", "The textarea scrolled to its last line.");
            await CheckFieldPaint(page, area, expectYellow: true, expectOrange: false, token);
            await Move("5 of 5");
            await CheckFieldPaint(page, area, expectYellow: false, expectOrange: true, token);
            await Clear();
        }

        private async Task LiveMatches()
        {
            await SetPage("""
                <p id="dynamic">dynamicneedle</p><p id="other">page selection</p>
                <input id="input" value="oldneedle">
                """);
            await Query("oldneedle", "1 of 1");
            await page.Execute("input.value = 'newneedle'");
            await Move("No matches");
            await Query("newneedle", "1 of 1");
            await Query("dynamicneedle", "1 of 1");
            await page.Execute("dynamic.append(' dynamicneedle')");
            await Move("2 of 2");
            await page.Execute("getSelection().selectAllChildren(other)");
            await Clear();
            await InPage("getSelection().toString() === 'page selection'", "Clear preserves a selection the page made during Find.");
        }

        private async Task ScrollMatches()
        {
            await SetPage("""
                <div id="wide" style="width:180px;height:48px;overflow:auto;white-space:nowrap"></div>
                <div id="box" style="width:260px;height:100px;overflow:auto">
                    <div style="width:1600px;height:1500px;position:relative">
                        <span style="position:absolute;top:800px;left:1000px">boxneedle</span>
                    </div>
                </div>
                <div style="height:300vh"></div>
                <p>farneedle centerneedle</p><div style="height:100vh"></div>
                """);
            await page.Execute("wide.textContent = 'side filler '.repeat(70) + 'sideneedle'; scrollTo(0, 0)");
            await Query("sideneedle", "1 of 1");
            await InPage("""
                (() => {
                    const target = getSelection().getRangeAt(0).getBoundingClientRect();
                    const port = wide.getBoundingClientRect();
                    return wide.scrollLeft > 0 && target.left >= port.left - 1 && target.right <= port.right + 1;
                })()
                """, "The horizontal scroller reveals the selected range within one CSS pixel.");
            await Query("farneedle", "1 of 1");
            await InPage("""
                (() => {
                    const r = getSelection().getRangeAt(0).getBoundingClientRect();
                    return scrollY > 0 && r.top >= 0 && r.bottom <= innerHeight;
                })()
                """, "Ordinary Find scrolls the off-screen text range into the viewport.");
            await page.Execute("scrollTo(0, 0)");
            window.Prefs.FindCenters = true;
            await Query("centerneedle", "1 of 1");
            await InPage("""
                (() => {
                    const r = getSelection().getRangeAt(0).getBoundingClientRect();
                    return scrollY > 0 && Math.abs((r.top + r.bottom - innerHeight) / 2) <= 2;
                })()
                """, "Centering moves the distant text range to the middle of the WebView2 viewport.");
            await page.Execute("scrollTo(0, 0)");
            await Query("boxneedle", "1 of 1");
            await InPage("""
                (() => {
                    const r = getSelection().getRangeAt(0).getBoundingClientRect();
                    const port = box.getBoundingClientRect();
                    return scrollY === 0 && box.scrollLeft > 0 && box.scrollTop > 0 &&
                      Math.abs((r.left + r.right - box.clientWidth) / 2 - port.left) <= 2 &&
                      Math.abs((r.top + r.bottom - box.clientHeight) / 2 - port.top) <= 2;
                })()
                """, "Centering scrolls both axes of the overflow box without moving the page.");
            window.Prefs.FindCenters = false;
            await Clear();
        }

        private async Task StaleRequests()
        {
            await SetPage("""
                <p id="prior">earlier selection</p><p>firstneedle</p>
                <iframe id="sub" srcdoc="<p>framerace</p>"></iframe>
                """);
            await InPage("sub.contentDocument?.body?.textContent === 'framerace'", "The stale request fixture loaded.");
            await page.Execute("getSelection().selectAllChildren(prior)");
            var core = page.Core!;
            var session = new PageFindSession(core, core.Environment);
            Task<PageFind.Result> Start(string query)
            {
                session.Requests.Set(new(query));
                return session.Update(session.Requests.Take()!, center: false, reduceMotion: true).WaitAsync(token);
            }

            try
            {
                Check(await Start("warmup") is { Available: true, Count: 0 }, "The direct Find session initializes.");
                var previous = Start("firstneedle");
                var latest = Start("framerace");
                Check((await previous).Stale, "The older renderer response is stale.");
                Check(await latest is { Found: true, Count: 1, Index: 1 }, "The latest query reaches the iframe.");
                await InPage("getSelection().toString() === 'earlier selection' && sub.contentWindow.getSelection().toString() === 'framerace'",
                    "The stale query cannot replace the original main selection or the latest iframe match.");

                var pending = Start("firstneedle");
                await session.Clear().WaitAsync(token);
                Check((await pending).Stale, "Clear invalidates the in-flight renderer response.");
                await InPage("""
                    getSelection().toString() === 'earlier selection' && sub.contentWindow.getSelection().rangeCount === 0 &&
                    [window, sub.contentWindow].every(win => ['search-find-match', 'search-find-current'].every(
                        name => !win.CSS.highlights.get(name)?.size))
                    """, "An interrupted query leaves no stale selections or highlights in either document.");
            }
            finally { await session.Clear(); }
        }

        private async Task CutWalk()
        {
            await page.Execute("""
                document.body.innerHTML = '<p>startneedle</p>' + '<div><span>row</span></div>'.repeat(35000) +
                    '<p>pastneedle pastneedle</p>';
                """);
            await Query("startneedle", "1 of 1+");
            var native = page.Core!.Find;
            await Query("pastneedle", "Match found");
            Check(native.MatchCount == 2 && native.ActiveMatchIndex == 1,
                "Native Find reaches both matches beyond the walk budget.");
            window.ExecuteCommand("edit.findPrevious");
            await Until(() => Task.FromResult(native.ActiveMatchIndex == 2), "Previous wraps to the last native match.");
            await Query("missingneedle", "No matches");
            Check(native.MatchCount == 0, "A miss on a cut walk also returns zero native matches.");
            await Clear();
        }

        private async Task<CaptureRect> ControlArea(string id)
        {
            var result = await page.Execute($$"""
                (() => {
                    const r = document.getElementById('{{id}}').getBoundingClientRect();
                    return r.top >= 0 && r.bottom <= innerHeight ? [r.left, r.top, r.width, r.height] : null;
                })()
                """);
            var rect = JsonSerializer.Deserialize<double[]>(result ?? "null")
                ?? throw new InvalidOperationException($"The {id} fixture must fit in the viewport.");
            var zoom = page.CaptureZoom;
            return new(rect[0] * zoom, rect[1] * zoom, rect[2] * zoom, rect[3] * zoom);
        }

        private async Task SetPage(string html) => await page.Execute(
            $"document.body.innerHTML = {JsonSerializer.Serialize(html)}; scrollTo(0, 0)");

        private async Task Query(string query, string expected)
        {
            field.Text = query;
            await Expect(expected);
        }

        private async Task Move(string expected)
        {
            window.ExecuteCommand("edit.findNext");
            await Expect(expected);
        }

        private Task Clear() => Query("", "");

        private Task Expect(string expected) => Until(() => Task.FromResult(status.Text == expected),
            $"Find for '{field.Text}' reaches '{expected}'.", () => $" Status was '{status.Text}'.");

        private Task InPage(string expression, string description) =>
            Until(async () => await page.Execute(expression) == "true", description);

        private async Task Until(Func<Task<bool>> condition, string description, Func<string>? details = null)
        {
            for (var attempt = 0; attempt < 150; attempt++)
            {
                if (await condition()) return;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException(description + details?.Invoke());
        }
    }
}
