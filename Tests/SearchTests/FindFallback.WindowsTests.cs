using System.Text;
using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseFindFallback(BrowserWindow window, string origin, CancellationToken token)
    {
        var before = window.Active;
        var tab = window.OpenTab(origin + "/find-fallback");
        var page = window.GetPage(tab);
        TextBox? Field() => VisualChildren(window).OfType<TextBox>().SingleOrDefault(box =>
            AutomationProperties.GetName(box) == "Find on page");
        string? Status() => VisualChildren(window).OfType<TextBlock>().SingleOrDefault(label =>
            AutomationProperties.GetAutomationId(label) == "Find result status")?.Text;

        async Task Expect(string text)
        {
            for (var n = 0; n < 500; n++)
            {
                if (Status() == text) return;
                await Task.Delay(20, token);
            }
            var core = page.Core!;
            throw new InvalidOperationException($"Find fallback for {Field()?.Text} expected {text}, found {Status()}. " +
                $"Native count {core.Find.MatchCount}; MIME {await page.Execute("document.contentType")}; " +
                await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
        }

        MenuItem Option(string option)
        {
            var menu = VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Search options").ContextMenu!;
            return menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, option));
        }

        void SetOption(string option, bool enabled)
        {
            var choice = Option(option);
            Check(choice.IsEnabled, $"The {option} switch can be changed.");
            choice.IsChecked = enabled;
            choice.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, choice));
        }

        try
        {
            await WaitFor(page, "/find-fallback", token);
            await page.Execute("""
                document.body.innerHTML = '<p>outsideword</p><iframe sandbox="allow-scripts" title="Sealed frame" ' +
                  'onload="window.sealedLoaded = this.contentDocument === null" ' +
                  'srcdoc="<p>outsideword sealedword</p><p>sealedword</p><p>Sealedword</p>"></iframe>';
                """);
            while (await page.Execute("window.sealedLoaded === true") != "true") await Task.Delay(20, token);
            window.ExecuteCommand("find");
            await Idle(window, token);
            var field = Field()!;
            field.Text = "outsideword";
            await Expect("1 of 1");
            field.Text = "sealedword";
            await Expect("Match found");
            var native = page.Core!.Find;
            Check(native.MatchCount == 3 && native.ActiveMatchIndex == 1,
                "Native Find includes the three matches in the sandboxed frame.");
            window.ExecuteCommand("edit.findPrevious");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 3; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 3, "Previous wraps around the native results.");
            field.Text = "Sealedword";
            SetOption("Match case", true);
            await Expect("Match found");
            Check(native.MatchCount == 1, "Native Find honors match case.");
            field.Text = "absentword";
            await Expect("No matches");
            field.Text = "outsideword";
            await Expect("1 of 1");
            SetOption("Whole words", true);
            field.Text = "sealedword";
            await Expect("Whole words unavailable");
            SetOption("Whole words", false);
            SetOption("Match case", false);

            var crossOrigin = new UriBuilder(origin) { Host = "localhost", Path = "/find-cross-origin" }.Uri;
            await page.Execute($$"""
                document.body.innerHTML = '<p>outsideword</p><div id="frame-container" style="opacity:0"></div>';
                const frame = document.createElement('iframe');
                frame.onload = () => window.crossOriginLoaded = frame.contentDocument === null;
                frame.src = {{JsonSerializer.Serialize(crossOrigin.AbsoluteUri)}};
                document.getElementById('frame-container').append(frame);
                """);
            while (await page.Execute("window.crossOriginLoaded === true") != "true") await Task.Delay(20, token);
            SetOption("Whole words", true);
            field.Text = "foreignword";
            await Expect("No matches");
            Check(Option("Whole words").IsEnabled, "An invisible cross-origin frame leaves whole-word Find available.");

            await page.Execute("document.getElementById('frame-container').style.opacity = '1'");
            field.Text = "outsideword";
            await Expect("1 of 1");
            field.Text = "foreignword";
            await Expect("Whole words unavailable");
            SetOption("Whole words", false);
            await Expect("Match found");
            Check(native.MatchCount == 2 && native.ActiveMatchIndex == 1,
                "Native Find reaches the visible cross-origin frame and starts at its first result.");
            window.ExecuteCommand("edit.findNext");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 2; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 2, "Next advances inside the cross-origin frame.");

            await page.Execute("document.getElementById('frame-container').remove()");
            window.ExecuteCommand("edit.findNext");
            await Expect("No matches");
            Check(Option("Whole words").IsEnabled, "Removing the frame restores whole-word Find for the page.");

            await page.Execute("""
                document.body.innerHTML = '<p>startword</p>' + '<div><span>row</span></div>'.repeat(35000) +
                  '<p>pastbudgetword</p>';
                """);
            field.Text = "startword";
            await Expect("1 of 1+");
            field.Text = "pastbudgetword";
            await Expect("Match found");
            Check(native.MatchCount == 1, "Native Find reaches text beyond the scripted walk budget.");
            field.Text = "   ";
            await Expect("");
            await Idle(window, token);
            field.Text = "pastbudgetword";
            await Expect("Match found");
            Check(native.ActiveMatchIndex == 1, "A new search starts at the first native match after clearing the field.");

            window.Navigate(origin + "/find-pdf");
            while (page.Loading || !page.Core!.Source.EndsWith("/find-pdf", StringComparison.Ordinal))
                await Task.Delay(20, token);
            field.Text = "pdfneedle";
            await Expect("Match found");
            Check(native.MatchCount == 3 && native.ActiveMatchIndex == 1,
                "Native Find searches PDF text immediately after navigation, including URLs without a PDF suffix.");
            window.ExecuteCommand("edit.findNext");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 2; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 2, "Next advances the active PDF match.");
            window.ExecuteCommand("edit.findPrevious");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 1; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 1, "Previous returns to the first PDF match.");
            window.ExecuteCommand("edit.findPrevious");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 3; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 3, "Previous wraps to the last PDF match.");
            window.ExecuteCommand("edit.findNext");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 1; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 1, "Next wraps to the first PDF match.");
            Check(Option("Match case").IsEnabled && !Option("Whole words").IsEnabled,
                "The PDF Find menu offers exact case while keeping whole words unavailable.");
            field.Text = "absentword";
            await Expect("No matches");

            window.Navigate(origin + "/after-pdf-find");
            await WaitFor(page, "/after-pdf-find", token);
            field.Text = "loopback";
            await Expect("1 of 1");
            SetOption("Match case", true);
            SetOption("Whole words", true);
            window.Navigate(origin + "/find-pdf");
            while (page.Loading || !page.Core!.Source.EndsWith("/find-pdf", StringComparison.Ordinal))
                await Task.Delay(20, token);
            field.Text = "1030";
            await Expect("Whole words unavailable");
            Check(Option("Whole words").IsChecked && Option("Match case").IsChecked,
                "Both Find preferences survive navigation into a PDF.");
            SetOption("Whole words", false);
            await Expect("Match found");
            Check(native.MatchCount == 2 && native.ActiveMatchIndex == 1 && Option("Match case").IsChecked,
                "Match case permits numeric PDF searches without resetting the preference.");
            window.ExecuteCommand("edit.findNext");
            for (var n = 0; n < 100 && native.ActiveMatchIndex != 2; n++) await Task.Delay(20, token);
            Check(native.ActiveMatchIndex == 2, "Numeric Find moves the viewer's active PDF match.");
            field.Text = "1040";
            await Expect("No matches");
            field.Text = "Pdfneedle";
            await Expect("Match found");
            await ExpectPosition(2);
            Check(Option("Match case").IsChecked, "Find retains the case preference on navigation into a PDF.");
            field.Text = "PDFNEEDLE";
            await Expect("No matches");
            field.Text = "pdfneedle";
            await Expect("Match found");
            await ExpectPosition(1);
            window.ExecuteCommand("edit.findNext");
            await ExpectPosition(3);
            window.ExecuteCommand("edit.findNext");
            await ExpectPosition(1);
            window.ExecuteCommand("edit.findPrevious");
            await ExpectPosition(3);
            SetOption("Match case", false);
            await Expect("Match found");
            await ExpectPosition(1);
            window.ExecuteCommand("edit.findNext");
            await ExpectPosition(2);
            Check(native.MatchCount == 3 && Option("Match case").IsEnabled,
                "Clearing Match case restores navigation through every casing.");
            Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && Field() == null,
                "Escape dismisses Find in a PDF.");

            // A viewer with no trustworthy resource size must not use a case-blind
            // match as evidence for exact case, even if the native count is positive.
            var unbounded = new PageFindSession(page.Core!, page.Core!.Environment);
            try
            {
                unbounded.Requests.Set(new("PDFNEEDLE", MatchCase: true));
                var answer = await unbounded.Update(unbounded.Requests.Take()!, center: false, reduceMotion: true);
                Check(!answer.Found && answer.Status("PDFNEEDLE", false, true) == "Match case unavailable",
                    "Unsupported PDF case mapping cannot claim an exact hit or miss.");
            }
            finally { await unbounded.Clear(); }

            async Task ExpectPosition(int expected)
            {
                for (var n = 0; n < 100 && native.ActiveMatchIndex != expected; n++) await Task.Delay(20, token);
                Check(native.ActiveMatchIndex == expected,
                    $"Expected PDF match {expected} for {field.Text}, found {native.ActiveMatchIndex} of {native.MatchCount}. {Status()}");
            }
        }
        finally
        {
            if (Field() != null) window.RunShortcut(Key.Escape, ModifierKeys.None);
            if (window.Active == tab) window.ExecuteCommand("closeTab");
            if (before != null) window.Select(before);
        }
    }

    private static byte[] FindPdfFixture()
    {
        const string fill = "0 g 0 0 720 405 re f";
        const string text = fill + " 1 g BT /F1 24 Tf 30 300 Td (pdfneedle Pdfneedle pdfneedle) Tj 0 -40 Td (1030 1030) Tj ET";
        const string plain = "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 720 405] /Resources << >> /Contents 8 0 R >>";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 6 0 R 7 0 R] /Count 3 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 720 405] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {text.Length} >>\nstream\n{text}\nendstream",
            plain,
            plain,
            $"<< /Length {fill.Length} >>\nstream\n{fill}\nendstream"
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (var item in objects)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{offsets.Count} 0 obj\n{item}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }
}
