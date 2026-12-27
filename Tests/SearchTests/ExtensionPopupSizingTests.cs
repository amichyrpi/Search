using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionPopup(App app, BrowserWindow window, CoreWebView2Profile profile,
        CancellationToken token)
    {
        const string name = "Search smoke fixture";
        var fixture = Path.Combine(app.DataPath, "extension-" + Guid.NewGuid().ToString("N"));
        var folder = Directory.CreateDirectory(Path.Combine(fixture, "primary")).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), """
            {"manifest_version":3,"name":"Search smoke fixture","version":"1",
             "action":{"default_popup":"popup.html","default_title":"Violet Toggle","default_icon":"icon.png"},"permissions":["sidePanel"],
             "side_panel":{"default_path":"side.html"},"options_ui":{"page":"options.html","open_in_tab":true}}
            """);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 180, 90, 130, 255 }, 4)));
        using (var stream = File.Create(Path.Combine(folder, "icon.png"))) png.Save(stream);
        File.WriteAllText(Path.Combine(folder, "popup.html"),
            "<!doctype html><style>body{margin:0}html{width:326px;height:176px}</style><b>Popup</b>");
        File.WriteAllText(Path.Combine(folder, "side.html"), "<!doctype html><b>Panel</b>");
        File.WriteAllText(Path.Combine(folder, "options.html"), "<!doctype html><b>Options</b>");
        var extension = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
        var id = extension.Id;
        var library = window.Library;
        var prefs = app.Prefs;
        var prior = (prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.ExtensionsAtAddress,
            prefs.ExtensionsAtTop, prefs.SidebarWidth, prefs.HideExtensionsButton);
        var oldButtons = (prefs.HideNewTabButton, prefs.HideProfileButton, prefs.HideBookmarksButton,
            prefs.AlwaysShowDownloads, prefs.ButtonsAtTop);
        var oldSidebar = (prefs.Sidebar, prefs.Narrowed);
        var extraPins = new List<CoreWebView2BrowserExtension>();
        Button? Find(string title) => VisualChildren(window).OfType<Button>()
            .FirstOrDefault(button => button.IsVisible && AutomationProperties.GetName(button) == title);
        const string puzzleTitle = "Extensions (Ctrl+Alt+E)";
        async Task Until(Func<bool> ready, string failure)
        {
            var start = Environment.TickCount64;
            while (!ready() && Environment.TickCount64 - start < 5000) await Task.Delay(30, token);
            Check(ready(), failure + $" Last saved size {library.ExtensionPages.GetValueOrDefault(id)?.Size}.");
        }
        try
        {
            Check((await profile.GetBrowserExtensionsAsync()).Any(item => item.Id == id),
                "WebView2 loads an unpacked extension into the current profile.");
            if (library.ExtensionPages.Count == 0)
                Check(Find(puzzleTitle) != null, "A fresh profile can open the extension store before it has any pins.");
            app.RegisterExtension(library, extension, folder);
            await Idle(window, token);
            window.FocusAddress(true);
            await Idle(window, token);
            AddressEditor(window).Text = "viol fixt";
            await Idle(window, token);
            var offers = Suggestions(window);
            await Until(() => offers.Items.Cast<ListBoxItem>().Any(row => AutomationProperties.GetName(row) == "Open " + name),
                "The address field finds the installed extension.");
            var offered = offers.Items.Cast<ListBoxItem>().Single(row => AutomationProperties.GetName(row) == "Open " + name);
            Check(offers.Items.IndexOf(offered) > 0 && !offered.IsSelected,
                "The action title and extension name match together below the web search.");
            AddressEditor(window).Text = "> viol fixt";
            await Until(() => offers.Items.Cast<ListBoxItem>().Any(row => AutomationProperties.GetName(row) == "Open " + name),
                "The address palette finds the installed extension.");
            var command = offers.Items.Cast<ListBoxItem>().Single(row => AutomationProperties.GetName(row) == "Open " + name);
            Check(command.IsSelected, "The explicit address command palette selects the installed extension action.");
            window.AddressKey(Key.Enter);
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/popup.html") == true,
                "The selected command runs the extension before its button is pinned.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await Until(() => window.OpenExtensionPopup == null, "Escape closes the extension opened from the address field.");
            Invoke(window, puzzleTitle);
            await Until(() => Find("Pin " + name) != null, "A loaded extension appears in the extensions menu.");
            Invoke(window, puzzleTitle);
            await Until(() => Find("Pin " + name) == null, "Pressing the same puzzle dismisses its menu.");
            Invoke(window, puzzleTitle);
            await Until(() => Find("Pin " + name) != null, "The puzzle reopens its menu.");
            Invoke(window, "Pin " + name);
            await Idle(window, token);
            Check(library.ExtensionPages[id].Pinned && Find("Open " + name)?.Content is Image { Source: BitmapSource },
                "Pinning places the extension's manifest icon on the sidebar.");
            prefs.AlwaysShowAddress = prefs.ExtensionsAtAddress = prefs.ExtensionsAtTop = true;
            prefs.AddressAbovePage = false;
            prefs.SidebarWidth = 350;
            window.RefreshPreferences();
            await Idle(window, token);
            var field = Find("Address (Ctrl+L)")!;
            var pin = Find("Open " + name)!;
            var puzzle = Find(puzzleTitle)!;
            double Y(FrameworkElement element) => element.TranslatePoint(new Point(), window).Y;
            Check(Math.Abs(Y(pin) - Y(field)) < 9 && Y(puzzle) < Y(pin), "Pinned extension and puzzle follow the address and header preferences.");
            Check(VisualChildren(window).OfType<Button>().Count(button => button.IsVisible && AutomationProperties.GetName(button) == puzzleTitle) == 1,
                "Only the visible header puzzle supplies a menu anchor.");
            prefs.ButtonsAtTop = prefs.AlwaysShowDownloads = true;
            window.RefreshPreferences();
            await Idle(window, token);
            foreach (var label in new[] { "Bookmarks", "Extensions (Ctrl+Alt+E)", "Downloads (Ctrl+Shift+J)" })
                Check(Y(Find(label)!) < Y(Find("Address (Ctrl+L)")!), label + " fits beside the navigation controls.");
            prefs.SidebarWidth = 165;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(Y(Find("Open " + name)!) > Y(Find("Address (Ctrl+L)")!) + 15 &&
                Y(Find("Bookmarks")!) > Y(Find("Open " + name)!) &&
                Y(Find("Back (Ctrl+[)")!) > Y(Find("Close")!) + 15,
                "Pins wrap below the field and toolbar buttons move down in a narrow sidebar.");
            prefs.HideExtensionsButton = prefs.HideProfileButton = prefs.HideNewTabButton = prefs.HideBookmarksButton = true;
            prefs.SidebarWidth = 350;
            window.RefreshPreferences();
            await Idle(window, token);
            Check(Find(puzzleTitle) == null && Find("Open " + name) != null &&
                Find("Profiles") == null && Find("Bookmarks") == null && Find("New tab (Ctrl+T)") == null,
                "Hiding all four controls preserves extension pins.");
            window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt);
            await Until(() => Find("Unpin " + name) != null, "The extension menu shortcut works with its button hidden.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            Invoke(window, "Open " + name);
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/popup.html") == true,
                "The action opens a real extension page in WebView2.");
            var core = window.OpenExtensionPopup!.Control.CoreWebView2!;
            Check(!core.Settings.AreHostObjectsAllowed && !core.Settings.IsWebMessageEnabled,
                "The extension popup has no browser host bridge.");
            await Until(() => library.ExtensionPages[id].Size is { Width: 326, Height: 176 },
                "The translated script measures the popup's explicit dimensions.");
            Check(await core.ExecuteScriptAsync("chrome.runtime.id") == "\"" + id + "\"", "The popup is in its own extension context.");
            await core.ExecuteScriptAsync("document.documentElement.style.width='460px'");
            await Until(() => library.ExtensionPages[id].Size?.Width == 460, "The popup reacts to content growth.");
            await core.ExecuteScriptAsync("document.documentElement.style.width='265px'");
            await Until(() => library.ExtensionPages[id].Size?.Width == 265, "The popup reacts to content shrinking.");
            async Task Resize(string update, double width, double? height = null)
            {
                await core.ExecuteScriptAsync(update);
                await Until(() => library.ExtensionPages[id].Size is { } size &&
                    size.Width == width && (!height.HasValue || height == size.Height),
                    $"Extension popup should resize to {width} x {height} after {update}. First measurement " +
                    await core.ExecuteScriptAsync("(" + ExtensionPopup.Script + ")()"));
            }
            await Resize("""
                document.documentElement.removeAttribute('style');
                document.querySelector('style').textContent =
                    'body{margin:0} html{overflow-y:scroll} ::-webkit-scrollbar{width:15px} footer{width:400px;padding:10px}';
                document.body.innerHTML='<footer>Translation options</footer>';
                """, 435);
            Check(await core.ExecuteScriptAsync(ExtensionPopup.Reach + "('width')") == "435" &&
                await core.ExecuteScriptAsync("document.documentElement.style.cssText") == "\"\"",
                "The scrollbar reserves space and measurement restores the page style.");
            await core.ExecuteScriptAsync("document.body.innerHTML='<p>Vault</p>'");
            foreach (var width in new[] { 360, 280, 480, 280 })
                await Resize($"document.documentElement.style.width='{width}px'", width + 15);
            await Resize("""
                document.documentElement.removeAttribute('style');
                delete window.__searchSizing;
                document.querySelector('style').textContent='body{margin:0} #content{display:flex}';
                document.body.innerHTML='<div id="content"><div style="width:240px;flex:none;height:80px">Loading</div></div>';
                """, 240, 80);
            await Resize("document.querySelector('#content div').style.cssText='width:460px;flex:none;height:200px'", 460, 200);
            await Resize("document.querySelector('#content div').style.cssText='width:1000px;flex:none;height:900px'", 800, 600);
            await core.ExecuteScriptAsync("document.querySelector('#content div').style.cssText='width:300px;flex:none;height:1500px'");
            var gutter = int.Parse(await core.ExecuteScriptAsync("innerWidth - document.documentElement.clientWidth"));
            await Resize("void 0", 300 + gutter, 600);
            await Task.Delay(100, token);
            Check(await core.ExecuteScriptAsync("document.documentElement.scrollWidth <= document.documentElement.clientWidth") == "true",
                "The vertical scrollbar does not cause sideways overflow.");
            Invoke(window, "Open " + name);
            await Until(() => window.OpenExtensionPopup == null, "Pressing the same action dismisses its popup.");
            await window.ShowExtension(id, true).WaitAsync(token);
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source?.EndsWith("/side.html") == true,
                "The extension's side panel is docked in the window.");
            Invoke(window, "Close extension panel");
            await Idle(window, token);
            Check(window.OpenExtensionPanel == null, "The extension panel closes independently.");
            await window.ShowExtension(id, true, options: true).WaitAsync(token);
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source?.EndsWith("/options.html") == true,
                "The extension options open in the current profile.");
            await extension.EnableAsync(false).WaitAsync(token);
            library.ExtensionPages[id].Enabled = false;
            app.ExtensionsChanged(library);
            await Idle(window, token);
            Check(window.OpenExtensionPanel == null && Find("Open " + name) == null && library.ExtensionPages[id].Pinned,
                "Disabling an extension closes its panel and hides its pin while preserving the saved order.");
            await extension.EnableAsync(true).WaitAsync(token);
            library.ExtensionPages[id].Enabled = true;
            app.ExtensionsChanged(library);

            for (var index = 2; index <= 4; index++)
            {
                var extra = Directory.CreateDirectory(Path.Combine(fixture, "pin-" + index)).FullName;
                File.WriteAllText(Path.Combine(extra, "manifest.json"), $$"""
                    {"manifest_version":3,"name":"Search smoke pin {{index}}","version":"1"}
                    """);
                var installed = await profile.AddBrowserExtensionAsync(extra).WaitAsync(token);
                extraPins.Add(installed);
                app.RegisterExtension(library, installed, extra);
                library.PinExtension(installed.Id, true);
            }
            prefs.SidebarWidth = 178;
            window.RefreshPreferences();
            await Idle(window, token);
            var pins = PinButtons();
            double X(FrameworkElement element) => element.TranslatePoint(new Point(), window).X;
            Check(Math.Abs(Y(pins[0]) - Y(pins[1])) < 1 && Math.Abs(Y(pins[2]) - Y(pins[3])) < 1 &&
                Math.Abs(Y(pins[2]) - Y(pins[0]) - ExtensionsAtAddress.Height - ExtensionsAtAddress.Gap) < 1 &&
                Math.Abs(X(pins[0]) - X(pins[2])) < 1 && Math.Abs(X(pins[1]) - X(pins[3])) < 1,
                "Overflowing pins form two balanced rows under the address.");
            prefs.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            await Idle(window, token);
            pins = PinButtons();
            Check(pins.All(button => Math.Abs(X(button) - X(pins[0])) < 1) &&
                pins.Zip(pins.Skip(1), (above, below) => Math.Abs(Y(below) - Y(above) - ExtensionSlot.Step)).All(gap => gap < 1),
                "The icon column stacks all pinned actions in saved order.");

            Button[] PinButtons() => new[] { name, "Search smoke pin 2", "Search smoke pin 3", "Search smoke pin 4" }
                .Select(title => Find("Open " + title) ?? throw new InvalidOperationException("Missing extension pin: " + title)).ToArray();
        }
        finally
        {
            (prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.ExtensionsAtAddress,
                prefs.ExtensionsAtTop, prefs.SidebarWidth, prefs.HideExtensionsButton) = prior;
            (prefs.HideNewTabButton, prefs.HideProfileButton, prefs.HideBookmarksButton,
                prefs.AlwaysShowDownloads, prefs.ButtonsAtTop) = oldButtons;
            (prefs.Sidebar, prefs.Narrowed) = oldSidebar;
            foreach (var extra in extraPins)
            {
                var extraId = extra.Id;
                await extra.RemoveAsync();
                library.ForgetExtension(extraId);
                library.ExtensionFolders.Remove(extraId);
            }
            await extension.RemoveAsync();
            library.ForgetExtension(id);
            library.ExtensionFolders.Remove(id);
            app.ExtensionsChanged(library);
            window.RefreshPreferences();
        }
        Check(window.OpenExtensionPanel == null && !library.ExtensionPages.ContainsKey(id) &&
            !library.ExtensionPinOrder.Contains(id), "Removal closes the panel and forgets the saved size and pin.");
    }
}
