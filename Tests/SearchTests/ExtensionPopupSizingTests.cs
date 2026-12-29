using System.Windows.Automation;
using System.Windows.Controls.Primitives;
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
             "action":{"default_popup":"popup.html","default_title":"Violet Toggle",
                       "default_icon":{"16":"action-16.png","32":"action-32.png"}},
             "icons":{"32":"package.png"},"permissions":["sidePanel","nativeMessaging"],
             "background":{"service_worker":"worker.js"},
             "sandbox":{"pages":["sandbox.html"]},
             "externally_connectable":{"matches":["http://127.0.0.1/extension-ports"],"ids":["*"]},
             "content_scripts":[{"matches":["http://127.0.0.1/extension-ports"],"js":["ports.js"]}],
             "side_panel":{"default_path":"side.html"},"options_ui":{"page":"options.html","open_in_tab":true}}
            """);
        WriteIcon("action-16.png", 16, 80);
        WriteIcon("action-32.png", 32, 180);
        WriteIcon("package.png", 32, 240);
        void WriteIcon(string file, int size, byte blue)
        {
            var png = new PngBitmapEncoder();
            var pixels = Enumerable.Repeat(new byte[] { blue, 90, 130, 255 }, size * size).SelectMany(pixel => pixel).ToArray();
            png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4)));
            using var stream = File.Create(Path.Combine(folder, file));
            png.Save(stream);
        }

        static byte? IconBlue(Image? image)
        {
            if (image?.Source is not BitmapSource source) return null;
            var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
            return pixel[0];
        }
        File.WriteAllText(Path.Combine(folder, "worker.js"), """
            const echo = port => {
                let count = 0;
                port.onMessage.addListener(message => port.postMessage({
                    name: port.name, from: port.sender.url, count: ++count, message
                }));
            };
            chrome.runtime.onConnect.addListener(echo);
            chrome.runtime.onConnectExternal.addListener(echo);
            chrome.runtime.onMessageExternal.addListener((message, sender, reply) => {
                reply({message, url: sender.url, origin: sender.origin});
            });
            """);
        File.WriteAllText(Path.Combine(folder, "ports.js"), """
            (async () => {
                const exchange = (name, port) => new Promise((resolve, reject) => {
                    let count = 0;
                    port.onDisconnect.addListener(() => reject(chrome.runtime.lastError?.message || 'disconnected'));
                    port.onMessage.addListener(reply => {
                        if (reply.name !== name || reply.count !== ++count || reply.from !== location.href ||
                            reply.message.question !== name || reply.message.index !== count)
                            return reject(JSON.stringify(reply));
                        if (count === 2) { port.disconnect(); resolve(); }
                    });
                    port.postMessage({ question: name, index: 1 });
                    port.postMessage({ question: name, index: 2 });
                });
                await Promise.all([
                    exchange('first', chrome.runtime.connect({name:'first'})),
                    exchange('second', chrome.runtime.connect('', {name:'second'}))
                ]);
                document.documentElement.dataset.ports = 'passed';
            })().catch(error => document.documentElement.dataset.ports = String(error));
            """);
        File.WriteAllText(Path.Combine(folder, "popup.html"),
            "<!doctype html><style>body{margin:0}html{width:326px;height:176px}</style><b>Popup</b><script src='ports.js'></script>");
        File.WriteAllText(Path.Combine(folder, "quirks.html"), "<style>body{margin:0}</style><p>Vault</p>");
        File.WriteAllText(Path.Combine(folder, "side.html"), "<!doctype html><b>Panel</b>");
        File.WriteAllText(Path.Combine(folder, "options.html"), """
            <!doctype html><b>Options</b>
            <script>window.inlineRan = true;</script>
            <script src="policy.js"></script>
            <iframe src="sandbox.html"></iframe>
            """);
        File.WriteAllText(Path.Combine(folder, "policy.js"), """
            let evalBlocked = false;
            try { eval('1'); } catch (error) { evalBlocked = error instanceof EvalError; }
            addEventListener('message', event => {
                if (event.source !== document.querySelector('iframe').contentWindow) return;
                window.policy = { inlineBlocked: !window.inlineRan, evalBlocked, opaque: event.origin === 'null',
                                  unprivileged: event.data === 'sandbox' };
            });
            """);
        File.WriteAllText(Path.Combine(folder, "sandbox.html"), """
            <!doctype html><script>
                parent.postMessage(window.chrome?.runtime?.id ? 'privileged' : 'sandbox', '*');
            </script>
            """);
        var extension = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
        var id = extension.Id;
        var library = window.Library;
        var prefs = app.Prefs;
        var prior = (prefs.AlwaysShowAddress, prefs.AddressAbovePage, prefs.ExtensionsAtAddress,
            prefs.ExtensionsAtTop, prefs.SidebarWidth, prefs.HideExtensionsButton);
        var oldButtons = (prefs.HideNewTabButton, prefs.HideProfileButton, prefs.HideBookmarksButton,
            prefs.AlwaysShowDownloads, prefs.ButtonsAtTop);
        var oldSidebar = (prefs.Sidebar, prefs.Narrowed);
        var oldPanelWidth = prefs.SidePanelWidth;
        var oldWindowWidth = window.Width;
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
            var commandLayout = (prefs.Layout, prefs.Sidebar, prefs.HideExtensionsButton, prefs.InstantMotion);
            try
            {
                prefs.InstantMotion = true;
                var active = window.Active;
                foreach (var layout in new[] { TabLayout.Sidebar, TabLayout.AcrossTop })
                foreach (var hidden in new[] { false, true })
                foreach (var folded in new[] { false, true })
                {
                    var state = $"{layout}, hidden button={hidden}, folded={folded}";
                    prefs.Layout = layout;
                    prefs.Sidebar = folded ? SidebarState.Hidden : SidebarState.Full;
                    prefs.HideExtensionsButton = hidden;
                    window.RefreshPreferences();
                    await Idle(window, token);
                    if (hidden) Check(Find(puzzleTitle) == null, "A hidden puzzle stays hidden in " + state);
                    Check(window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt),
                        "The Extensions shortcut is handled in " + state);
                    await Until(() => Find("Pin " + name) != null, "The shortcut opens the installed list in " + state);
                    Check(VisualChildren(window).OfType<Button>().Count(button => button.IsVisible &&
                        AutomationProperties.GetName(button) == "Manage extensions") == 1,
                        "Exactly one Extensions menu opens in " + state);
                    Check(window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt),
                        "The same Extensions shortcut is handled again in " + state);
                    await Until(() => Find("Manage extensions") == null && Find("Pin " + name) == null,
                        "The same shortcut dismisses the list in " + state);
                    Check(window.Active == active && prefs.Layout == layout && prefs.HideExtensionsButton == hidden &&
                        prefs.Sidebar == (folded ? SidebarState.Hidden : SidebarState.Full),
                        "Opening and closing the menu preserves the tab and layout in " + state);
                }
            }
            finally
            {
                (prefs.Layout, prefs.Sidebar, prefs.HideExtensionsButton, prefs.InstantMotion) = commandLayout;
                window.RefreshPreferences();
                await Idle(window, token);
            }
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
            var actionBlue = 15 * VisualTreeHelper.GetDpi(window).DpiScaleX <= 16 ? 80 : 180;
            Check(Find("Run " + name)?.Content is StackPanel action &&
                IconBlue(action.Children.OfType<Image>().SingleOrDefault()) == actionBlue,
                "The extensions menu uses the action icon for this display scale.");
            Invoke(window, puzzleTitle);
            await Until(() => Find("Pin " + name) == null, "Pressing the same puzzle dismisses its menu.");
            Invoke(window, puzzleTitle);
            await Until(() => Find("Pin " + name) != null, "The puzzle reopens its menu.");
            Invoke(window, "Pin " + name);
            await Idle(window, token);
            Check(library.ExtensionPages[id].Pinned && IconBlue(Find("Open " + name)?.Content as Image) == actionBlue,
                "Pinning places the size-matched action icon on the sidebar.");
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
            await ExerciseExtensionAnchors(app, window, id, name, puzzleTitle, token);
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
            if (Environment.GetEnvironmentVariable("SEARCH_CHECK_POPUP_MONITORS") == "1")
                await CheckPopupMonitors();
            await CheckExtensionPorts(core, token);
            await ExerciseExtensionPopupWindow(window, id, core, token);

            async Task CheckPopupMonitors()
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                Check(screens.Length > 1, "The monitor transfer check requires two displays.");
                var original = (window.Left, window.Top, window.Width, window.Height);
                var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                try
                {
                    foreach (var screen in screens)
                    {
                        var room = screen.WorkingArea;
                        // Move only the disposable fixture, leaving activation and z-order alone.
                        Check(PositionPopupFixture(handle, 0, room.Left + 20, room.Top + 20,
                            Math.Min(960, room.Width - 40), Math.Min(720, room.Height - 40), 0x14),
                            "Move extension fixture to its test display.");
                        await Idle(window, token);
                        var pin = window.ExtensionAnchor(id)!;
                        var view = window.OpenExtensionPopup!.Control;
                        await Until(() => view.IsLoaded && view.ActualWidth >= 326 && view.ActualHeight >= 176,
                            $"The measured extension size must reach the compositor on {screen.DeviceName}.");
                        var start = view.PointToScreen(new Point());
                        var end = view.PointToScreen(new Point(view.ActualWidth, view.ActualHeight));
                        var button = pin.PointToScreen(new Point(pin.ActualWidth / 2, pin.ActualHeight / 2));
                        Check(room.Contains((int)button.X, (int)button.Y) && start.X >= room.Left && end.X <= room.Right &&
                            start.Y >= room.Top && end.Y <= room.Bottom && view.ActualWidth >= 326 && view.ActualHeight >= 176 &&
                            view.CoreWebView2 == core, $"The same extension popup fits the anchor monitor {screen.DeviceName}. Work={room} pin={button} from={start} to={end} size={view.RenderSize} core={view.CoreWebView2 == core}");
                    }
                }
                finally
                {
                    (window.Left, window.Top, window.Width, window.Height) = original;
                    await Idle(window, token);
                }
            }
            await CheckNativePermission(core, "required", token);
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
            // Force both reserved and zero-width gutters independently of the desktop preference.
            foreach (var quirks in new[] { false, true })
            {
                if (quirks)
                {
                    core.Navigate($"chrome-extension://{id}/quirks.html");
                    await Until(() => core.Source.EndsWith("/quirks.html"), "The popup can navigate within its own extension.");
                    while (await core.ExecuteScriptAsync("document.compatMode === 'BackCompat' && document.readyState === 'complete'") != "true")
                        await Task.Delay(20, token);
                }
                foreach (var bar in new[] { 0, 15 })
                {
                    await core.ExecuteScriptAsync($$"""
                        document.documentElement.removeAttribute('style');
                        delete window.__searchSizing;
                        document.querySelector('style').textContent =
                            'body{margin:0}html{overflow-y:scroll}::-webkit-scrollbar{width:{{bar}}px}';
                        document.body.innerHTML='<p>Vault</p>';
                        """);
                    var viewport = quirks ? "document.body" : "document.documentElement";
                    Check(await core.ExecuteScriptAsync($"innerWidth - {viewport}.clientWidth === {bar}") == "true",
                        $"Expected a {bar}px gutter in {(quirks ? "quirks" : "standards")} mode.");
                    foreach (var width in new[] { 360, 280, 480, 280 })
                        await Resize($"document.documentElement.style.width='{width}px'", width + bar);
                }
            }
            Invoke(window, "Open " + name);
            await Until(() => window.OpenExtensionPopup == null, "Pressing the same action dismisses its popup.");
            prefs.SidePanelWidth = 360;
            await OpenPanel();
            Check(Find("Close extension panel")?.Parent is DockPanel header &&
                IconBlue(header.Children.OfType<Image>().SingleOrDefault()) == 240,
                "The docked extension panel header displays the package icon.");
            var panelCore = window.OpenExtensionPanel!.Control.CoreWebView2!;
            Check(!panelCore.Settings.AreHostObjectsAllowed && !panelCore.Settings.IsWebMessageEnabled &&
                await panelCore.ExecuteScriptAsync("chrome.runtime.id") == "\"" + id + "\"",
                "The side panel runs in its native extension context with browser host messaging disabled.");
            var actionApi = await panelCore.ExecuteScriptAsync("""
                ['getPopup','setPopup','getTitle','setTitle','getBadgeText','setBadgeText','disable','enable','isEnabled']
                  .filter(name => typeof chrome.action?.[name] !== 'function')
                """);
            Check(actionApi == "[]", "Missing native action APIs in WebView2's extension page: " + actionApi);
            await panelCore.ExecuteScriptAsync("""
                Promise.all([
                  chrome.action.setPopup({popup:'quirks.html?live=1'}),
                  chrome.action.setTitle({title:'Amethyst status'}),
                  chrome.action.setBadgeText({text:'42'})
                ]).catch(error => window.actionFailure = error.message);
                """);
            await Until(() => library.ExtensionPages[id].LiveAction is { Title: "Amethyst status", Badge: "42" } &&
                Find("Open " + name)?.ToolTip as string == "Amethyst status (42)",
                "The installed extension can change the pin's badge and title through the action API.");
            Check(VisualChildren(Find("Open " + name)!).OfType<TextBlock>().Any(label => label.Text == "42"),
                "The native badge appears over the existing extension pin.");
            await panelCore.ExecuteScriptAsync("chrome.action.disable()");
            await Until(() => Find("Open " + name)?.IsEnabled == false &&
                !AddressCommands.Extensions("ameth stat", library.ExtensionPages, includeDisabled: true).Any(),
                "A disabled native action is unavailable on the toolbar and in the address field.");
            Check(extension.IsEnabled && library.ExtensionPages[id].Enabled && window.OpenExtensionPanel != null,
                "Disabling the button leaves the extension and its own panel running.");
            await panelCore.ExecuteScriptAsync("chrome.action.enable()");
            await Until(() => Find("Open " + name)?.IsEnabled == true, "Re-enabling the native action restores its pin.");
            window.FocusAddress(true);
            await Idle(window, token);
            AddressEditor(window).Text = "> ameth stat";
            await Until(() => Suggestions(window).SelectedItem is ListBoxItem item &&
                AutomationProperties.GetName(item) == "Open " + name,
                "The command field matches the live extension action title.");
            window.AddressKey(Key.Enter);
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/quirks.html?live=1") == true,
                "The selected command uses the live popup in the extension's own origin.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await panelCore.ExecuteScriptAsync("""
                chrome.action.setPopup({popup:'popup.html'});
                chrome.action.setTitle({title:'Violet Toggle'});
                chrome.action.setBadgeText({text:''});
                """);
            await Until(() => library.ExtensionPages[id].LiveAction is { Title: "Violet Toggle", Badge: "" } &&
                Find("Open " + name)?.Content is Image, "Clearing a badge restores the original icon.");

            var normalTab = window.Active!;
            window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt);
            await Until(() => Find("Run " + name) != null, "The extensions menu opens alongside the panel.");
            await panelCore.ExecuteScriptAsync("""
                chrome.action.setIcon({path:'package.png'}, () => window.iconCallback = !chrome.runtime.lastError);
                """);
            await Until(() => IconBlue(Find("Open " + name)?.Content as Image) == 240 &&
                Find("Run " + name)?.Content is StackPanel row && IconBlue(row.Children.OfType<Image>().SingleOrDefault()) == 240,
                "A successful path icon update changes both the toolbar and visible menu.");
            Check(await panelCore.ExecuteScriptAsync("window.iconCallback") == "true", "The native icon callback still runs.");
            await panelCore.ExecuteScriptAsync("""
                (async () => {
                    const self = await chrome.tabs.getCurrent();
                    const peers = (await chrome.tabs.query({})).filter(t => !t.incognito && t.id !== self.id);
                    if (peers.length !== 1) throw Error('Expected one fixture tab');
                    const tabId = window.fixtureTab = peers[0].id;
                    const imageData = new ImageData(32,32);
                    for (let i=0; i<imageData.data.length; i+=4) imageData.data.set([250,140,38,255],i);
                    await chrome.action.setIcon({tabId, imageData});
                    await chrome.action.setTitle({tabId, title:'Peridot tab'});
                    await chrome.action.setBadgeText({tabId, text:'17'});
                    await chrome.action.setPopup({tabId, popup:'quirks.html?peridot'});
                    await chrome.action.disable(tabId);
                })().catch(error => window.actionFailure = error.message);
                """);
            await Until(() => Find("Open " + name) is { IsEnabled: false, ToolTip: "Peridot tab (17)" } &&
                Find("Run " + name) is { IsEnabled: false } run &&
                VisualChildren(run).OfType<TextBlock>().Any(label => label.Text == "Peridot tab"),
                "The active tab overrides the pin and already open menu without changing the manifest.");
            await Until(() => IconBlue(VisualChildren(Find("Open " + name)!).OfType<Image>().SingleOrDefault()) == 38,
                "The per-tab ImageData icon replaces the global icon only for that tab.");
            Check(library.ExtensionPages[id].LiveAction is { Title: "Violet Toggle", Badge: "", Enabled: true },
                "Tab-specific changes do not replace the default action.");
            await panelCore.ExecuteScriptAsync("chrome.action.enable(window.fixtureTab)");
            await Until(() => Find("Run " + name)?.IsEnabled == true, "The open menu re-enables its tab action.");
            Invoke(window, "Run " + name);
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/quirks.html?peridot") == true,
                "The tab-specific popup runs on the correct extension origin.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            var other = window.OpenTab(new Uri(new Uri(normalTab.Url), "/extensions-other").AbsoluteUri, focus: false);
            await WaitFor(window.GetPage(other), "/extensions-other", token);
            await Until(() => window.Active == other && Find("Open " + name)?.ToolTip as string == "Violet Toggle" &&
                IconBlue(Find("Open " + name)?.Content as Image) == 240,
                "An unrelated regular tab uses the global action.");
            window.PageAskedToClose(window.GetPage(other));
            await Until(() => window.Active == normalTab && Find("Open " + name)?.ToolTip as string == "Peridot tab (17)",
                "Returning to the first regular tab restores its own action.");
            window.FocusAddress(true);
            await Idle(window, token);
            AddressEditor(window).Text = "> peridot";
            await Until(() => Suggestions(window).SelectedItem is ListBoxItem item &&
                AutomationProperties.GetName(item) == "Open " + name, "The command field resolves the tab-specific title.");
            window.AddressKey(Key.Enter);
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/quirks.html?peridot") == true,
                "The address command opens its tab-specific popup.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await panelCore.ExecuteScriptAsync("""
                chrome.action.setTitle({tabId:window.fixtureTab, title:'Violet Toggle'});
                chrome.action.setBadgeText({tabId:window.fixtureTab, text:''});
                chrome.action.setPopup({tabId:window.fixtureTab, popup:'popup.html'});
                """);
            await Until(() => Find("Open " + name)?.ToolTip as string == "Violet Toggle", "The tab resets its own action.");
            var separate = prefs.PrivateTabsInSeparateWindow;
            prefs.PrivateTabsInSeparateWindow = false;
            try
            {
                await panelCore.ExecuteScriptAsync("window.panelState = 312");
                var popupEntry = window.CurrentExtensions.ExtensionPages[id];
                await window.ShowExtensionWindow(id, popupEntry, ExtensionEntry.Page(id, "popup.html")!);
                Check(window.ExtensionWindow is { Host.IsVisible: true }, "A regular tab can host an extension window.");
                var shy = window.OpenTab(new Uri(new Uri(normalTab.Url), "/extensions-private").AbsoluteUri,
                    isPrivate: true, focus: false);
                await WaitFor(window.GetPage(shy), "/extensions-private", token);
                await Idle(window, token);
                Check(window.Active == shy && window.ExtensionWindow == null &&
                    window.OpenExtensionPanel?.Control is { IsVisible: false } held &&
                    held.CoreWebView2 == panelCore && Find("Close extension panel") == null && !window.ExtensionsAvailable,
                    "A private tab holds back the regular extension panel without destroying it.");
                await window.ShowExtensionWindow(id, popupEntry, ExtensionEntry.Page(id, "popup.html")!);
                Check(window.ExtensionWindow == null, "A private tab cannot open the regular extension window.");
                window.ExecuteCommand("closeTab");
                await Idle(window, token);
                Check(window.Active == normalTab && window.OpenExtensionPanel?.Control is { IsVisible: true } restored &&
                    restored.CoreWebView2 == panelCore && await panelCore.ExecuteScriptAsync("window.panelState") == "312",
                    "Closing the private tab restores the same regular extension panel with its state intact.");
            }
            finally { prefs.PrivateTabsInSeparateWindow = separate; }

            var grip = ResizeGrip();
            Check(Math.Abs(PanelWidth(grip) - 360) <= 1, "The extension panel opens at the saved side panel width.");
            StartDrag(grip);
            Pull(grip, -38);
            await Idle(window, token);
            Check(Math.Abs(PanelWidth(grip) - 398) <= 1 && prefs.SidePanelWidth == 360 &&
                window.OpenExtensionPanel?.Control.CoreWebView2 == panelCore,
                "Dragging widens the live extension panel before saving the width.");
            Pull(grip, -12);
            await Idle(window, token);
            FinishDrag(grip, -50, canceled: false);
            var resizedWidth = prefs.SidePanelWidth;
            Check(Math.Abs(resizedWidth - 410) <= 1, "Releasing the handle saves the new side panel width.");

            StartDrag(grip);
            Pull(grip, 35);
            await Idle(window, token);
            Check(Math.Abs(PanelWidth(grip) - 375) <= 1, "Dragging the handle to the right narrows the extension panel.");
            FinishDrag(grip, 35, canceled: true);
            await Idle(window, token);
            Check(prefs.SidePanelWidth == resizedWidth && Math.Abs(PanelWidth(grip) - resizedWidth) <= 1,
                "Cancelling a resize restores the saved width.");

            window.Width = window.MinWidth;
            await Idle(window, token);
            Check(PanelWidth(grip) < resizedWidth && prefs.SidePanelWidth == resizedWidth,
                "A narrow window fits the side panel without overwriting its saved width.");
            window.Width = oldWindowWidth;
            await Idle(window, token);
            Check(Math.Abs(PanelWidth(grip) - resizedWidth) <= 1, "Widening the window restores the saved panel width.");

            Invoke(window, "Close extension panel");
            await Idle(window, token);
            Check(window.OpenExtensionPanel == null, "The extension panel closes independently.");
            await OpenPanel();
            grip = ResizeGrip();
            Check(Math.Abs(PanelWidth(grip) - resizedWidth) <= 1, "Reopening an extension panel restores its resized width.");
            grip.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.PreviewMouseDoubleClickEvent });
            await Idle(window, token);
            Check(prefs.SidePanelWidth == WebPanelSites.DefaultWidth &&
                Math.Abs(PanelWidth(grip) - WebPanelSites.DefaultWidth) <= 1,
                "Double-clicking the resize handle restores the default side panel width.");

            var livePanel = window.OpenExtensionPanel!.Control.CoreWebView2!;
            await livePanel.ExecuteScriptAsync("""
                (async () => {
                    const self = await chrome.tabs.getCurrent();
                    const [peer] = (await chrome.tabs.query({})).filter(t => !t.incognito && t.id !== self.id);
                    await chrome.sidePanel.setOptions({tabId:peer.id, path:'side.html?tab-panel', enabled:true});
                    await chrome.sidePanel.setPanelBehavior({openPanelOnActionClick:true});
                    await chrome.action.setPopup({tabId:peer.id, popup:''});
                    await chrome.action.setTitle({tabId:peer.id, title:'Peridot panel'});
                })().catch(error => window.actionFailure = error.message);
                """);
            await Until(() => Find("Open " + name)?.ToolTip as string == "Peridot panel",
                "A panel-only action can replace the popup for the current tab.");
            Invoke(window, "Open " + name);
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source?.EndsWith("/side.html?tab-panel") == true &&
                window.OpenExtensionPopup == null, "A real pin press uses the extension's requested tab panel.");
            var tabPanel = window.OpenExtensionPanel!;
            var adjacent = window.OpenTab(new Uri(new Uri(normalTab.Url), "/extensions-adjacent").AbsoluteUri, focus: false);
            await WaitFor(window.GetPage(adjacent), "/extensions-adjacent", token);
            await Until(() => !tabPanel.Control.IsVisible && Find("Close extension panel") == null,
                "A panel scoped to one tab stays off other regular tabs.");
            window.ExecuteCommand("closeTab");
            await Until(() => window.Active == normalTab && tabPanel.Control.IsVisible && window.OpenExtensionPanel == tabPanel,
                "The tab-specific panel returns with its own tab.");

            async Task OpenPanel()
            {
                window.RunShortcut(Key.E, ModifierKeys.Control | ModifierKeys.Alt);
                await Until(() => Find("Side panel for " + name) != null, "The extensions menu offers the side panel.");
                Invoke(window, "Side panel for " + name);
                await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source?.EndsWith("/side.html") == true,
                    "The extension's side panel is docked in the window.");
                await Idle(window, token);
            }

            Thumb ResizeGrip() => VisualChildren(window).OfType<Thumb>().SingleOrDefault(item =>
                item.IsVisible && AutomationProperties.GetName(item) == "Resize extension side panel")
                ?? throw new InvalidOperationException("The extension side panel needs a resize handle.");
            static double PanelWidth(Thumb item) => ((FrameworkElement)VisualTreeHelper.GetParent(item)).ActualWidth;
            static void StartDrag(Thumb item) => item.RaiseEvent(new DragStartedEventArgs(2, 0)
                { RoutedEvent = Thumb.DragStartedEvent });
            static void Pull(Thumb item, double change) => item.RaiseEvent(new DragDeltaEventArgs(change, 0)
                { RoutedEvent = Thumb.DragDeltaEvent });
            static void FinishDrag(Thumb item, double change, bool canceled) =>
                item.RaiseEvent(new DragCompletedEventArgs(change, 0, canceled) { RoutedEvent = Thumb.DragCompletedEvent });

            await window.ShowExtension(id, true, options: true).WaitAsync(token);
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source?.EndsWith("/options.html") == true,
                "The extension options open in the current profile.");
            var optionsCore = window.OpenExtensionPanel!.Control.CoreWebView2!;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                while (await optionsCore.ExecuteScriptAsync("!!window.policy").WaitAsync(limit.Token) != "true")
                    await Task.Delay(20, limit.Token);
                Check(await optionsCore.ExecuteScriptAsync("Object.values(window.policy).every(Boolean)") == "true",
                    "MV3 blocks inline and evaluated script on options, and sandbox frames have opaque origins and no runtime. " +
                    await optionsCore.ExecuteScriptAsync("window.policy"));
            }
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
                var permission = index switch
                {
                    2 => "\"optional_permissions\":[\"nativeMessaging\"],",
                    4 => "\"background\":{\"service_worker\":\"worker.js\"},\"options_page\":\"popup.html\",",
                    _ => ""
                };
                var button = index == 4 ? "\"default_title\":\"Click only\"" : "\"default_popup\":\"popup.html\"";
                File.WriteAllText(Path.Combine(extra, "manifest.json"), $$"""
                    {"manifest_version":3,"name":"Search smoke pin {{index}}","version":"1",
                     {{permission}}"action":{ {{button}} } }
                    """);
                File.WriteAllText(Path.Combine(extra, "popup.html"), "<!doctype html><title>Permissions</title>");
                if (index == 4)
                    File.WriteAllText(Path.Combine(extra, "worker.js"), """
                        chrome.action.onClicked.addListener(() => chrome.action.setBadgeText({text:'bad'}));
                        chrome.action.setTitle({title:'Click only worker'});
                        """);
                var installed = await profile.AddBrowserExtensionAsync(extra).WaitAsync(token);
                extraPins.Add(installed);
                app.RegisterExtension(library, installed, extra);
                library.PinExtension(installed.Id, true);
                if (index <= 3)
                {
                    await window.ShowExtension(installed.Id, false).WaitAsync(token);
                    await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source?.EndsWith("/popup.html") == true,
                        "A second extension opens its own popup.");
                    await CheckNativePermission(window.OpenExtensionPopup!.Control.CoreWebView2!, index == 2 ? "optional" : "absent", token);
                    window.RunShortcut(Key.Escape, ModifierKeys.None);
                }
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
            Invoke(window, "Open Search smoke pin 4");
            await Until(() => Find("Manage extensions") != null && window.Active == normalTab &&
                window.OpenExtensionPopup == null && window.OpenExtensionPanel == null &&
                VisualChildren(window).OfType<TextBlock>().Any(label => label.Text.Contains("click-only action")),
                "A click-only action explains the WebView2 limitation without opening an unrelated page.");
            var clickId = extraPins[^1].Id;
            Check(library.ExtensionPages[clickId].LiveAction is { Title: "Click only worker", Badge: "" },
                "The native worker was queried without synthesizing a click. Observed " +
                (library.ExtensionPages[clickId].LiveAction?.ToString() ?? "no worker result"));
            Invoke(window, "Options for Search smoke pin 4");
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source ==
                $"chrome-extension://{clickId}/popup.html", "An explicit choice opens the extension's own options page.");
            Invoke(window, "Close extension panel");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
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
            prefs.SidePanelWidth = oldPanelWidth;
            window.Width = oldWindowWidth;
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
        await ExerciseExtensionWorkers(app, window, profile, token);
        await ExerciseExtensionNativeAccess(app, window, profile, token);
    }

    private static async Task ExerciseExtensionAnchors(App app, BrowserWindow window, string id, string name,
        string puzzleTitle, CancellationToken token)
    {
        var savedPage = app.Prefs.SettingsPage;
        var second = app.OpenWindow();
        try
        {
            var origin = new Uri(window.Active!.Url);
            Check(origin.IsLoopback && origin.Host == "127.0.0.1", "Only use the loopback smoke server.");
            var page = second.GetPage(second.OpenTab(new Uri(origin, "/extension-ports").AbsoluteUri));
            await WaitFor(page, "/extension-ports", token);
            await CheckExtensionPorts(page.Core!, token);
            await CheckExternalMessages(page.Core!, id, token);
            await Idle(second, token);
            Check(ReferenceEquals(window.CurrentExtensions, second.CurrentExtensions),
                "Both windows show the same profile's extension.");
            foreach (var owner in new[] { window, second })
            {
                Check(owner.ExtensionAnchor(id) == ButtonIn(owner, "Open " + name),
                    "The extension's pin belongs to its own window.");
                Check(owner.ExtensionAnchor("unpinned") == ButtonIn(owner, puzzleTitle),
                    "An unpinned action uses that window's puzzle.");
            }
            var puzzle = ButtonIn(second, puzzleTitle);
            // AutomationPeer.Invoke queues a click and can reverse the order of the two gestures.
            puzzle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            puzzle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = Control.PreviewMouseDoubleClickEvent });
            await Idle(second, token);
            Check(app.Prefs.SettingsPage == "Extensions" && Address.InternalRoot(second.Active!.Url) == Address.Settings,
                $"Double-click opens Extensions settings. Saw {app.Prefs.SettingsPage} on {second.Active?.Url}.");
            Check(!VisualChildren(second).OfType<Button>().Any(button =>
                button.IsVisible && AutomationProperties.GetName(button) == "Run " + name),
                "Double-click cancels the outstanding dropdown.");
            second.ShowSettingsCategory("General");
            await Idle(second, token);
            puzzle = ButtonIn(second, puzzleTitle);
            puzzle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            bool MenuVisible() => VisualChildren(second).OfType<Button>().Any(button =>
                button.IsVisible && AutomationProperties.GetName(button) == "Run " + name);
            while (!MenuVisible()) await Task.Delay(20, timeout.Token);
            puzzle.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                { RoutedEvent = UIElement.PreviewMouseRightButtonUpEvent });
            await Idle(second, token);
            Check(app.Prefs.SettingsPage == "Extensions" && !MenuVisible(),
                "Right-click closes the open extension menu and switches Settings from General to Extensions.");
        }
        finally
        {
            second.CloseRequested();
            app.Prefs.SettingsPage = savedPage;
        }
        await Idle(window, token);
        Check(second.ExtensionAnchor(id) == null && window.ExtensionAnchor(id) == ButtonIn(window, "Open " + name),
            "Closing the second window detaches only its anchors.");
        app.Prefs.ExtensionsAtTop = false;
        window.RefreshPreferences();
        await Idle(window, token);
        var foot = ButtonIn(window, puzzleTitle);
        Check(window.ExtensionAnchor("unpinned") == foot && foot.TranslatePoint(new Point(), window).Y > window.ActualHeight / 2,
            "Moving the puzzle back to the footer replaces the header anchor.");
        app.Prefs.ExtensionsAtTop = true;
        window.RefreshPreferences();
        await Idle(window, token);

        static Button ButtonIn(BrowserWindow owner, string title) => VisualChildren(owner).OfType<Button>()
            .Single(button => button.IsVisible && AutomationProperties.GetName(button) == title);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowPos")]
    private static extern bool PositionPopupFixture(nint window, nint after, int x, int y, int width, int height, uint flags);

    private static async Task CheckExtensionPorts(CoreWebView2 core, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        string result;
        while ((result = await core.ExecuteScriptAsync("document.documentElement?.dataset.ports").WaitAsync(limit.Token)) == "null")
            await Task.Delay(20, limit.Token);
        Check(result == "\"passed\"", $"Concurrent worker ports keep their own ordered replies on {core.Source}. Got {result}.");
    }

    private static async Task CheckExternalMessages(CoreWebView2 core, string id, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        await core.ExecuteScriptAsync($$"""
            (async () => {
                const id = '{{id}}';
                const promised = await chrome.runtime.sendMessage(id, 'promise');
                const called = await new Promise(resolve => chrome.runtime.sendMessage(id, 'callback', resolve));
                if (promised.message !== 'promise' || called.message !== 'callback' ||
                    [promised, called].some(r => r.url !== location.href || r.origin !== location.origin))
                    throw Error('incorrect external sender');
                const echoed = await new Promise((resolve, reject) => {
                    const port = chrome.runtime.connect(id, {name:'external'});
                    port.onDisconnect.addListener(() => reject(chrome.runtime.lastError?.message || 'disconnected'));
                    port.onMessage.addListener(reply => { port.disconnect(); resolve(reply); });
                    port.postMessage({external:true});
                });
                if (echoed.from !== location.href || echoed.name !== 'external' || !echoed.message.external)
                    throw Error('incorrect external port reply');
                window.externalReply = 'passed';
            })().catch(error => window.externalReply = String(error));
            """).WaitAsync(limit.Token);
        string result;
        while ((result = await core.ExecuteScriptAsync("window.externalReply").WaitAsync(limit.Token)) == "null")
            await Task.Delay(20, limit.Token);
        Check(result == "\"passed\"", $"Listed website can message the extension via callback, promise and port. Got {result}.");
    }

    private static async Task CheckNativePermission(CoreWebView2 core, string expected, CancellationToken token)
    {
        const string probe = """
            (async () => {
                const runtime = chrome.runtime;
                const manifest = runtime.getManifest();
                const asks = key => manifest[key]?.includes('nativeMessaging');
                const kind = asks('permissions') ? 'required' : asks('optional_permissions') ? 'optional' : 'absent';
                const granted = await chrome.permissions.contains({permissions:['nativeMessaging']});
                if (granted !== (kind === 'required')) throw Error('unexpected grant: ' + granted);
                if (granted) {
                    if (!runtime.sendNativeMessage || !runtime.connectNative) throw Error('native API unavailable');
                    const host = 'org.searchtest.missing_' + crypto.randomUUID().replaceAll('-', '');
                    const sent = await runtime.sendNativeMessage(host, {fixture:true}).then(() => false, e => !!e.message);
                    const closed = await new Promise(resolve => {
                        const port = runtime.connectNative(host);
                        port.onDisconnect.addListener(() => resolve(!!runtime.lastError?.message));
                    });
                    if (!sent || !closed) throw Error('missing host did not report both errors');
                }
                window.nativeResult = kind;
            })().catch(e => window.nativeResult = String(e));
            """;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        while (await core.ExecuteScriptAsync("!!window.chrome?.runtime?.id && document.readyState === 'complete'").WaitAsync(limit.Token) != "true")
            await Task.Delay(20, limit.Token);
        await core.ExecuteScriptAsync(probe).WaitAsync(limit.Token);
        string result;
        while ((result = await core.ExecuteScriptAsync("window.nativeResult").WaitAsync(limit.Token)) == "null")
            await Task.Delay(20, limit.Token);
        Check(result == "\"" + expected + "\"", $"Native messaging permission should be {expected}. Got {result}.");
    }
}
