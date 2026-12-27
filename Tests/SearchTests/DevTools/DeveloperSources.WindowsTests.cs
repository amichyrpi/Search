using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseDeveloperSources(App app, CancellationToken token)
    {
        Check(app.IsTest, "Sources smoke requires an isolated test profile.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(45));
        token = lifetime.Token;
        var fixture = Directory.CreateDirectory(Path.Combine(app.DataPath, "sources"));
        Directory.CreateDirectory(Path.Combine(fixture.FullName, "assets"));
        var script = Fixture("assets/app.js");
        await File.WriteAllTextAsync(script.LocalPath, "const marker = 'Needle';\r\n\r\n//" + new string(' ', 220) + "second needle\r\n", token);
        await File.WriteAllTextAsync(Fixture("assets/site.css").LocalPath, "/* fixture-style */\nbody { color: teal; }", token);
        await File.WriteAllTextAsync(Fixture("assets/late.js").LocalPath, "// dynamically loaded fixture", token);
        await File.WriteAllTextAsync(Fixture("frame.html").LocalPath, "<script src='assets/app.js'></script>Frame", token);
        await File.WriteAllTextAsync(Fixture("first.html").LocalPath, """
            <!doctype html><link rel="stylesheet" href="assets/site.css">
            <script src="assets/app.js"></script><iframe name="child" src="frame.html"></iframe>
            """, token);
        await File.WriteAllTextAsync(Fixture("second.html").LocalPath, "<!doctype html><title>Second target</title>", token);

        var prefs = app.Prefs;
        var saved = (prefs.EnableDeveloperTools, prefs.Welcomed);
        prefs.EnableDeveloperTools = prefs.Welcomed = true;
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

            var allFiles = Find<CheckBox>(inspector, "WebInspectorSourcesSearchAll");
            allFiles.IsChecked = true;
            query.Text = "fixture-style";
            inspector.Find(InspectorFind.Next);
            var results = Find<ListBox>(inspector, "WebInspectorSourcesResults");
            await Until(() => results.Items.Count == 1 && source.SelectedText == "fixture-style",
                "Search across files did not open the stylesheet at its match.");
            allFiles.IsChecked = false;
            query.Clear();

            await page.Execute("const late = document.createElement('script'); late.src = 'assets/late.js'; document.head.append(late); void 0;");
            await Until(() => Items(tree, "late.js").Any(), "Sources did not discover a script loaded after opening the panel.");
            Items(tree, "app.js").First().IsSelected = true;
            await Until(() => source.Text.Contains("'Needle'", StringComparison.Ordinal), "The original source did not reopen.");

            var second = window.OpenTab(Fixture("second.html").AbsoluteUri);
            var other = window.GetPage(second);
            await WaitFor(other, Fixture("second.html").AbsolutePath, token);
            window.ShowWebInspector(other);
            other.Inspector!.ShowTool(InspectorTool.Sources);
            var otherTree = Find<TreeView>(other.Inspector, "WebInspectorSourcesTree");
            await Until(() => Items(otherTree, "second.html").Any(), "The other target's Sources tree did not load.");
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
        }
        finally
        {
            if (!window.IsClosed) window.Close();
            (prefs.EnableDeveloperTools, prefs.Welcomed) = saved;
        }

        Uri Fixture(string path) => new(Path.Combine(fixture.FullName, path));

        async Task Until(Func<bool> done, string reason)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (done()) return;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException(reason);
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
}
