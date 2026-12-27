using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // FindStageTests.swift and the document fixtures in Tests/PageFindHarness.swift.
    private static async Task ExerciseFind(BrowserWindow window, string origin, CancellationToken token)
    {
        var before = window.Active;
        var centers = window.Prefs.FindCenters;
        var splits = window.Prefs.AltClickSplits;
        var tab = window.OpenTab(origin + "/find-fixture");
        var page = window.GetPage(tab);
        Tab? beside = null;
        Button Step(string label) => VisualChildren(window).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == label);
        TextBox? Field() => VisualChildren(window).OfType<TextBox>().SingleOrDefault(box =>
            AutomationProperties.GetName(box) == "Find on page");
        TextBlock Status() => VisualChildren(window).OfType<TextBlock>().Single(label =>
            AutomationProperties.GetAutomationId(label) == "Find result status");

        async Task Expect(string text)
        {
            for (var n = 0; n < 100; n++)
            {
                if (Status().Text == text) return;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException($"Find on Page for {Field()?.Text} expected {text}, found {Status().Text}.");
        }
        async Task CheckPage(string expression, string description)
        {
            for (var n = 0; n < 75; n++)
            {
                if (await page.Execute(expression) == "true") return;
                await Task.Delay(20, token);
            }
            throw new InvalidOperationException(description);
        }
        void Toggle(string header)
        {
            var menu = Step("Search options").ContextMenu!;
            var item = menu.Items.OfType<MenuItem>().Single(choice => (string)choice.Header == header);
            item.IsChecked = !item.IsChecked;
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        }

        try
        {
            window.Prefs.FindCenters = false;
            await WaitFor(page, "/find-fixture", token);
            await page.Execute("""
                document.body.innerHTML = '<p id="kept">Earlier</p><p>orchid orchid <b>or</b>chid</p>' +
                  '<p>cat scatter concatenate Cat</p><p>café CAFÉ cafe\u0301</p>' +
                  '<input id="field" value="a this.word b"><textarea id="area">a this.word b</textarea>' +
                  '<input type="password" value="secretword"><div hidden>secretword</div>' +
                  '<p>clippedword</p><span style="position:absolute;width:1px;height:1px;overflow:hidden">clippedword</span>' +
                  '<span style="position:absolute;width:24px;height:1px;overflow:hidden;clip-path:inset(50%);transform:scale(2)">clippedword</span>' +
                  '<span style="position:absolute;clip:rect(0,0,0,0)">clippedword</span>' +
                  '<span style="display:inline-block;width:160px;height:20px;overflow:hidden;white-space:nowrap">shortboxword and trailing text</span>' +
                  '<div style="visibility:hidden"><p style="visibility:visible">shownword</p></div>' +
                  '<div id="host"><span>slottedword</span></div><p>docu&shy;mentation zero&#8203;width</p>' +
                  '<iframe id="sub" srcdoc="&lt;p&gt;frameword&lt;/p&gt;"></iframe>' +
                  '<div id="wide" style="overflow:auto;width:180px;white-space:nowrap">' +
                  'side filler '.repeat(70) + 'horizontalword</div><p id="far" style="margin:2500px 0">farendword</p>';
                document.querySelector('#host').attachShadow({mode:'open'}).innerHTML = '<p>shadowword <slot></slot></p>';
                window.pageClicks = 0;
                document.body.onclick = () => ++window.pageClicks;
                window.getSelection().selectAllChildren(document.getElementById('kept'));
                """);
            await CheckPage("document.getElementById('sub').contentDocument?.body?.textContent === 'frameword'",
                "The local frame fixture loaded.");
            window.ExecuteCommand("find");
            await Idle(window, token);
            var field = Field()!;
            var pill = VisualChildren(window).OfType<Border>().Single(item =>
                AutomationProperties.GetName(item) == "Find bar");
            // Dispatcher idle can run before the first frame of the slide from above the pane.
            for (var n = 0; n < 100 && !pill.RenderTransform.Value.IsIdentity; n++)
                await Task.Delay(20, token);
            Check(pill.RenderTransform.Value.IsIdentity && pill.Opacity == 1, "The Find bar settles after opening.");
            var viewport = page.FindView.TranslatePoint(new Point(), window);
            var close = Step("Close Find on Page");
            Check(close.TranslatePoint(new Point(), window).Y >= viewport.Y &&
                close.TranslatePoint(new Point(close.ActualWidth, 0), window).X <= viewport.X + page.FindView.ActualWidth,
                "The find pill floats inside the active WebView2 pane.");

            field.Text = "orchid";
            await Expect("1 of 3");
            await CheckPage("getSelection().toString() === 'orchid' && !('__searchPageFindState_v2' in window) && !('__searchFind' in window)",
                "The active range is selected while the query and engine stay isolated from the page.");
            window.ExecuteCommand("edit.findPrevious");
            await Expect("3 of 3");
            Check(window.RunShortcut(Key.F3, ModifierKeys.None), "F3 invokes Next.");
            await Expect("1 of 3");
            window.ExecuteCommand("edit.findNext");
            window.ExecuteCommand("edit.findNext");
            await Expect("3 of 3");
            field.Text = "   ";
            await Expect("");
            await CheckPage("getSelection().toString() === 'Earlier'", "Clearing Find restores the earlier page selection.");

            field.Text = "cat";
            await Expect("1 of 4");
            Toggle("Whole words");
            await Expect("1 of 2");
            Toggle("Match case");
            await Expect("1 of 1");
            Toggle("Whole words");
            await Expect("1 of 3");
            Toggle("Match case");
            await Expect("1 of 4");
            field.Text = "café";
            await Expect("1 of 3");
            field.Text = "secretword";
            await Expect("No matches");
            field.Text = "clippedword";
            await Expect("1 of 1");
            field.Text = "shortboxword";
            await Expect("1 of 1");
            field.Text = "shownword";
            await Expect("1 of 1");
            field.Text = "shadowword";
            await Expect("1 of 1");
            foreach (var literal in new[] { "slottedword", "documentation", "zerowidth", "frameword", "horizontalword" })
            {
                field.Text = literal;
                await Expect("1 of 1");
            }
            await CheckPage("document.getElementById('wide').scrollLeft > 0",
                "Find reveals off-screen text inside a horizontal scroller.");
            field.Text = ".word";
            await Expect("1 of 2");
            field.Select(2, 1);
            Step("Next match").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Expect("2 of 2");
            Check(field.SelectionStart == 2 && field.SelectionLength == 1, "Selecting a control match preserves the find caret.");
            await CheckPage("document.activeElement !== area && area.selectionStart === 6 && area.selectionEnd === 11 && area.value === 'a this.word b'",
                "Find marks a textarea without focusing or rewriting it.");
            await page.Execute("document.getElementById('field').value = 'changed'");
            window.ExecuteCommand("edit.findNext");
            await Expect("1 of 1");

            await page.Execute("""
                const tally = document.createElement('p');
                tally.textContent = ' frequentword'.repeat(1002);
                document.body.appendChild(tally);
                """);
            field.Text = "frequentword";
            await Expect("1 of 1000+");
            window.ExecuteCommand("edit.findPrevious");
            await Expect("1002 of 1002");

            window.Prefs.FindCenters = true;
            field.Text = "or";
            field.Text = "missing";
            field.Text = "farendword";
            await Expect("1 of 1");
            await CheckPage("Math.abs(document.getElementById('far').getBoundingClientRect().top + 9 - innerHeight / 2) < 14",
                "The latest query wins and an off-screen match glides to the viewport center.");
            await Idle(window, token);
            var point = close.TranslatePoint(new Point(close.ActualWidth / 2, close.ActualHeight / 2), window);
            var hit = window.InputHitTest(point);
            Check(hit == close || hit is DependencyObject child && close.IsAncestorOf(child),
                "The close button wins hit testing after the status and highlight change.");
            close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(Field() == null, "Closing Find removes the floating field.");
            await CheckPage("window.pageClicks === 0 && (CSS.highlights.get('search-find-match')?.size ?? 0) === 0",
                "Closing Find clears all highlights without clicking the page.");

            window.Prefs.FindCenters = false;
            window.Prefs.AltClickSplits = true;
            window.FollowAltLink(tab, new Uri(origin + "/find-other"));
            beside = window.Active;
            Check(beside != null && beside != tab, "The fixture opened a second pane.");
            var other = window.GetPage(beside!);
            await WaitFor(other, "/find-other", token);
            await other.Execute("document.body.innerHTML = '<p>orchid</p>'");
            window.ExecuteCommand("find");
            await Idle(window, token);
            field = Field()!;
            field.Text = "orchid";
            await Expect("1 of 1");
            var right = field.TranslatePoint(new Point(), window).X;
            window.PageFocused(page);
            await Expect("1 of 3");
            await Idle(window, token);
            Check(Field() == field && field.Text == "orchid" && field.TranslatePoint(new Point(), window).X < right,
                "The same field follows a newly focused pane and reruns the query there.");
            Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && Field() == null,
                "Esc dismisses the pill after a pane switch.");

            await page.Execute("""
                document.body.style.cssText = 'background:white;color:black';
                document.body.innerHTML = `<p id="kept">Earlier</p><p>paintword</p>
                    <input id="paint" value="paintword gap paintword" style="position:absolute;left:8px;top:76px;
                      box-sizing:border-box;width:300px;height:40px;font:16px/20px monospace;padding:4px;color:black;background:white">
                    <iframe id="paintframe" style="margin-top:54px" srcdoc="<p id='original'>Earlier frame</p><p>paintword</p>"></iframe>`;
                scrollTo(0, 0);
                """);
            await CheckPage("!!paintframe.contentDocument?.getElementById('original')", "The selection fixture loaded.");
            await page.Execute("""
                getSelection().selectAllChildren(kept);
                paint.setSelectionRange(2, 4);
                paintframe.contentWindow.getSelection().selectAllChildren(paintframe.contentDocument.getElementById('original'));
                """);
            window.ExecuteCommand("find");
            await Idle(window, token);
            field = Field()!;
            field.Text = "paintword";
            await Expect("1 of 4");
            var input = await page.ElementAt(new Point(20, 85)) ?? throw new InvalidOperationException("The Find input fixture is not visible.");
            await CheckFieldPaint(page, input.View, expectYellow: true, expectOrange: false, token);
            window.ExecuteCommand("edit.findNext");
            await Expect("2 of 4");
            await CheckPage("getSelection().toString() === 'Earlier' && paint.selectionStart === 0 && paint.selectionEnd === 9",
                "Moving into an input restores the original main selection and selects its first hit.");
            await CheckFieldPaint(page, input.View, expectYellow: true, expectOrange: true, token);
            window.ExecuteCommand("edit.findNext");
            window.ExecuteCommand("edit.findNext");
            await Expect("4 of 4");
            await CheckPage("paint.selectionStart === 2 && paint.selectionEnd === 4 && paintframe.contentWindow.getSelection().toString() === 'paintword'",
                "Moving into a frame restores the original input selection and selects the frame hit.");
            field.Text = "";
            await Expect("");
            await CheckPage("getSelection().toString() === 'Earlier' && paintframe.contentWindow.getSelection().toString() === 'Earlier frame' && !document.querySelector('search-find-fields')",
                "Clearing Find restores both documents' original selections and removes the field painter.");
            await CheckFieldPaint(page, input.View, expectYellow: false, expectOrange: false, token);
        }
        finally
        {
            window.Prefs.FindCenters = centers;
            window.Prefs.AltClickSplits = splits;
            if (Field() != null) window.RunShortcut(Key.Escape, ModifierKeys.None);
            if (beside != null && beside != tab)
            {
                window.Select(beside, focus: false);
                window.ExecuteCommand("split");
                window.ExecuteCommand("closeTab");
                window.Select(tab, focus: false);
            }
            if (window.Active == tab) window.ExecuteCommand("closeTab");
            if (before != null) window.Select(before);
        }
    }

    private static async Task CheckFieldPaint(TabPage page, CaptureRect area, bool expectYellow, bool expectOrange, CancellationToken token)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var capture = await page.CapturePage(CaptureKind.Area, area, token)
                ?? throw new InvalidOperationException("Find could not capture the controlled input fixture.");
            using var png = new MemoryStream(capture.Png);
            var frame = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, frame.PixelWidth * 4, 0);
            var yellow = 0;
            var orange = 0;
            for (var at = 0; at < pixels.Length; at += 4)
            {
                if (pixels[at + 2] < 235 || pixels[at] > 80) continue;
                if (pixels[at + 1] > 235) yellow++;
                if (pixels[at + 1] is > 125 and < 175) orange++;
            }
            if ((expectYellow ? yellow > 20 : yellow == 0) && (expectOrange ? orange > 20 : orange == 0)) return;
            await Task.Delay(50, token);
        }
        throw new InvalidOperationException($"The input fixture did not paint the expected Find highlights (yellow {expectYellow}, orange {expectOrange}).");
    }
}
