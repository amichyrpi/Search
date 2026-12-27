namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseDataPages(App app, CancellationToken token)
    {
        Check(app.IsTest, "Data-page fixtures require the test profile.");
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "data-pages"));
        Uri Fixture(string name, string text)
        {
            var file = Path.Combine(folder.FullName, name);
            File.WriteAllText(file, text);
            return new Uri(file);
        }
        var feed = Fixture("feed.xml", """
            <?xml version="1.0"?>
            <rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/"><channel>
            <title><![CDATA[ A blog ]]></title><link>https://example.com/</link>
            <item><title>One &amp; two</title><dc:creator>Someone</dc:creator></item>
            </channel></rss>
            """);
        var tab = new Tab { Url = feed.AbsoluteUri };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        var savedSection = app.Prefs.SettingsPage;
        try
        {
            PresentTwinWindow(window);
            var page = window.GetPage(tab);
            async Task Expect(string expression, string message)
            {
                for (var n = 0; n < 100; n++)
                {
                    if (await page.Execute(expression) == "true") return;
                    await Task.Delay(25, token);
                }
                var state = await page.Execute("[document.contentType,document.documentElement.outerHTML.slice(0,800)]");
                throw new InvalidOperationException(message + " " + state);
            }
            async Task Open(string name, string text)
            {
                var uri = Fixture(name, text);
                page.Navigate(uri);
                await WaitFor(page, uri.AbsoluteUri, token);
            }

            await WaitFor(page, feed.AbsoluteUri, token);
            await Expect("""
                !!document.querySelector('.note') && document.querySelectorAll('.dp .fold').length === 4 &&
                document.querySelector('.dp .cdata')?.textContent === '<![CDATA[ A blog ]]>' &&
                document.querySelector('.dp').textContent.includes('<title>One & two</title>') &&
                document.querySelector('.dp').textContent.includes('dc:creator') &&
                document.querySelectorAll('.dp .attr').length === 2 && !document.querySelector('.truncated')
                """, "Bare XML did not render as a foldable tree.");
            Check(await page.Execute("""
                (() => {
                    const fold = document.querySelectorAll('.dp .fold')[1], box = fold.closest('.box');
                    fold.click();
                    if (getComputedStyle(box.querySelector('.kids')).display !== 'none') return false;
                    fold.click();
                    fold.dispatchEvent(new MouseEvent('click', { altKey: true }));
                    return [...box.querySelectorAll('.box')].every(x => x.classList.contains('shut'));
                })()
                """) == "true", "Click folds an XML element and Alt-click folds its descendants.");
            await Open("data.json", """
                {"name":"<img src=x onerror=alert()>","tags":["a","b"],"site":"https://example.org/x","n":12345678901234567890,"bad":"javascript:alert()","empty":{}}
                """);
            await Expect("!!document.querySelector('.bar input')", "The JSON toggle did not appear.");
            Check(await page.Execute("""
                (() => {
                    const toggle = document.querySelector('.bar input'), raw = document.querySelector('pre');
                    if (document.querySelector('.dp') || raw.hidden || toggle.checked) return false;
                    toggle.click();
                    const tree = document.querySelector('.dp');
                    if (!tree || tree.hidden || !raw.hidden || tree.querySelectorAll('.fold').length !== 2 ||
                        tree.querySelector('img,.truncated') || tree.querySelectorAll('a').length !== 1 ||
                        tree.querySelector('a').href !== 'https://example.org/x' ||
                        tree.querySelector('.number').textContent !== '12345678901234567890') return false;
                    toggle.click();
                    if (!tree.hidden || raw.hidden) return false;
                    toggle.click();
                    return document.querySelector('.dp') === tree && document.querySelectorAll('.dp').length === 1;
                })()
                """) == "true", "JSON preserves digits and literal text, links only web URLs and reuses its tree.");

            Fixture("empty.css", "rss { color: green }");
            await Open("styled.xml", """<?xml-stylesheet type="text/css" href="empty.css"?><rss><channel/></rss>""");
            await Task.Delay(120, token);
            Check(await page.Execute("!document.querySelector('.dp')") == "true", "Styled feeds retain their own presentation.");
            await Open("picture.svg", """<svg xmlns="http://www.w3.org/2000/svg"><rect width="8" height="8"/></svg>""");
            Check(await page.Execute("document.documentElement.localName === 'svg'") == "true", "An SVG stays an image.");
            await Open("broken.json", "{nope");
            await Task.Delay(120, token);
            Check(await page.Execute("!document.querySelector('.bar,.dp')") == "true", "Malformed JSON stays raw.");

            const string truncated = """
                document.querySelectorAll('.dp .box').length === 200000 &&
                document.querySelector('.dp .truncated')?.textContent === 'Truncated: only the first 200,000 nodes are shown.'
                """;
            await Open("large.json", "[" + string.Join(",", Enumerable.Range(0, 200_100)) + "]");
            await Expect("!!document.querySelector('.bar input')", "The large JSON document has no formatter.");
            await page.Execute("document.querySelector('.bar input').click()");
            await Expect(truncated, "JSON should stop at the release limit and show the truncation notice.");
            await Open("large.xml", "<list>" + string.Concat(Enumerable.Repeat("<i/>", 200_100)) + "</list>");
            await Expect(truncated, "XML should stop at the release limit and show the truncation notice.");

            foreach (var url in new[] { "search://settings/privacy", Address.ArchivedTabs,
                "search://import/Arc", Address.ReleaseNotes })
            {
                Check(Address.TryNavigate(url, out var own) && !Address.IsWebContent(own), "Only Search handles " + url);
                var opened = window.OpenTab(url);
                await Idle(window, token);
                Check(opened == window.Active && opened.Url == url && !window.HasLivePage(opened) &&
                    window.OpenTab(url) == opened, "An internal address reuses its native tab without WebView2.");
                if (url == "search://settings/privacy")
                    Check(app.Prefs.SettingsPage == "Privacy", "The internal section selects Privacy in Settings.");
            }
            foreach (var unsupported in new[] { "search://user@settings/privacy", "search://settings:9000/",
                "search://import/%2Foutside", "search://history/foreign", "search://other/" })
                Check(!Address.TryNavigate(unsupported, out _), "Rejected unsupported internal route " + unsupported);
        }
        finally
        {
            window.CloseRequested();
            app.Prefs.SettingsPage = savedSection;
        }
    }
}
