using System.Windows.Automation;
using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSiteStyles(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback) throw new InvalidOperationException("Site style tests require local pages.");
        var prefs = app.Prefs;
        var saved = (prefs.SitesStyles, prefs.PrivateTabsInSeparateWindow, prefs.StyleWidth, prefs.StyleHeight);
        prefs.SitesStyles = true;
        prefs.PrivateTabsInSeparateWindow = false;
        prefs.StyleWidth = prefs.StyleHeight = 0;
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 });
        var host = SiteStyles.Host(new Uri(origin))!;
        var profile = window.CurrentProfile;
        var old = app.Styles.Written(host, window.Library);
        var label = "CSS for " + host;
        TextBox? Editor() => VisualChildren(window).OfType<TextBox>()
            .FirstOrDefault(box => box.IsVisible && AutomationProperties.GetName(box) == label);
        const string style = "body { --search-style: applied; }\n/* </style><script>window.styleEscaped = true</script> */";
        const string styled = "getComputedStyle(document.body).getPropertyValue('--search-style').trim() === 'applied'";
        try
        {
            var tab = window.OpenTab(origin + "/style-editor");
            var page = window.GetPage(tab);
            await WaitFor(page, "/style-editor", token);
            await page.Execute("window.styleProbe = 'not reloaded'");
            window.ExecuteCommand("site");
            await Idle(window, token);
            Invoke(window, "Edit Site Style…");
            await Idle(window, token);
            var editor = Editor() ?? throw new InvalidOperationException("The CSS editor is missing.");
            Check(editor.AcceptsReturn && editor.Height == StylePanelSize.First.Height, "The editor starts at the release size.");
            var card = VisualChildren(window).OfType<Border>().Single(border =>
                AutomationProperties.GetAutomationId(border) == "SiteStyleEditor");
            Check(card.HorizontalAlignment == HorizontalAlignment.Right && card.CornerRadius == new CornerRadius(16) &&
                card.IsAncestorOf(editor) && editor.FontFamily == ChromeFonts.Mono &&
                VisualChildren(card).OfType<TextBlock>().Any(label => label.Text == host) &&
                VisualChildren(card).OfType<TextBlock>().Any(label => label.Text == "CSS for every page of this site"),
                "The site card opens a rounded editor inside the browser with the host and CSS scope.");
            editor.Text = style;
            await WaitForDocumentCheck(page, styled, "Live CSS should appear while typing.", token);
            Check(await page.Execute("window.styleProbe === 'not reloaded' && !window.styleEscaped") == "true",
                "Site styling never reloads the document or treats CSS as markup.");
            Check(await page.Execute("document.getElementById('office-style').textContent === " + JsonSerializer.Serialize(style)) == "true",
                "The sheet keeps the user's exact text.");
            var actions = VisualChildren(card).OfType<Button>().Where(button => button.IsVisible).ToArray();
            Check(actions.Select(AutomationProperties.GetName).SequenceEqual(["Done editing site style", "Clear site style"]) &&
                actions[0].TranslatePoint(new Point(), card).X < actions[1].TranslatePoint(new Point(), card).X,
                "Done and Clear are left-aligned below the editor in that order.");
            Invoke(window, "Done editing site style");
            await Idle(window, token);
            Check(Editor() == null, "Done dismisses the in-app editor.");
            window.ExecuteCommand("view.style");
            await Idle(window, token);
            window.ExecuteCommand("view.style");
            await Idle(window, token);
            Check(Editor() == null, "Running the command again dismisses the editor.");

            var privateTab = window.OpenTab(origin + "/style-private", isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await WaitFor(privatePage, "/style-private", token);
            await WaitForDocumentCheck(privatePage, styled, "An existing style is visible in private browsing.", token);
            window.ExecuteCommand("view.style");
            await Idle(window, token);
            Check(Editor() == null, "Private browsing cannot edit styles.");
            window.Select(tab);
            window.ExecuteCommand("view.style");
            await Idle(window, token);
            Check(Editor()?.Text == style, "Reopening the editor restores the sheet.");
            prefs.SitesStyles = false;
            await app.Restyle();
            await Idle(window, token);
            Check(Editor() == null && !window.Shortcuts.Any(command => command.Id == "view.style") &&
                app.Styles.Written(host) == style && await page.Execute(styled) == "false",
                "Turning styles off closes the editor, hides the command, and keeps the text.");
            prefs.SitesStyles = true;
            await app.Restyle();
            Check(await page.Execute(styled) == "true", "The page immediately regains its style.");
            foreach (var literal in new[] { "'quoted'", "\"double quoted\"", "line\u2028paragraph\u2029end\0", "</script><script>window.styleEscaped = 1</script>" })
            {
                await app.SetSiteStyle(host, literal, profile);
                Check(await page.Execute("!window.styleEscaped && document.getElementById('office-style').textContent === " +
                    JsonSerializer.Serialize(literal)) == "true", "CSS is set as plain text.");
            }
            window.ExecuteCommand("view.style");
            await Idle(window, token);
            Invoke(window, "Clear site style");
            await WaitForDocumentCheck(page, "document.getElementById('office-style').textContent === ''",
                "Clear removes the live CSS from the current site.", token);
            Check(Editor()?.Text == "", "Clear empties the editor while keeping it open.");
            await app.SetSiteStyle(host, style, profile);
            await app.SetSiteStyle(host, "  \n", profile);
            Check(await page.Execute("document.getElementById('office-style').textContent === ''") == "true" &&
                !app.Styles.All().ContainsKey(host), "Whitespace removes the style and empties the live sheet.");
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            (prefs.SitesStyles, prefs.PrivateTabsInSeparateWindow, prefs.StyleWidth, prefs.StyleHeight) = saved;
            await app.SetSiteStyle(host, old, profile);
        }
    }

    private static async Task WaitForDocumentCheck(TabPage page, string expression, string failure, CancellationToken token)
    {
        for (var attempt = 0; attempt < 80; attempt++)
        {
            if (await page.Execute(expression) == "true") return;
            await Task.Delay(35, token);
        }
        throw new InvalidOperationException(failure);
    }
}
