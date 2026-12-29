using System.Text;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseAddressCommands(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Address commands use an isolated test profile and a loopback server.");
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_ADDRESS_COMMANDS") == "1")
        {
            ExerciseAddressPasteMenu();
            ExerciseAddressDragOut();
            await ExerciseStartTabPaste(app, origin, token);
        }
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.Sidebar, prefs.Welcomed, prefs.AddressBarCommands, prefs.UsesSpaces,
            prefs.FloatingNewTab, prefs.SearchSuggestions, prefs.ReturnTakesTop, prefs.HomePage, prefs.NewTabsPrivate,
            prefs.CapturesPages, prefs.ListPins, prefs.SitesStyles, prefs.CloseAfterHours, prefs.ProfilesInOneWindow);
        var features = (prefs.DarkenPages, prefs.Look, prefs.EnableDeveloperTools, prefs.Engine,
            prefs.PrivateTabsInSeparateWindow);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.Welcomed = prefs.AddressBarCommands = prefs.FloatingNewTab = true;
        prefs.SearchSuggestions = prefs.ReturnTakesTop = prefs.NewTabsPrivate = prefs.ProfilesInOneWindow =
            prefs.PrivateTabsInSeparateWindow = false;
        prefs.Engine = new SearchEngine("Address fixture", origin + "/address-command-search?q=%s");
        prefs.HomePage = "";
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var tab = new Tab { Url = origin + "/address-commands?x=1&utm_term=t#part" };
        var space = new Workspace { Profile = profile, ActiveId = tab.Id, Tabs = [tab] };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        BrowserWindow? other = null;

        async Task<string[]> Offers(string query)
        {
            window.FocusAddress(true);
            await Idle(window, token);
            AddressEditor(window).Text = query;
            await Idle(window, token);
            return Suggestions(window).Items.OfType<ListBoxItem>().Select(AutomationProperties.GetName).ToArray();
        }

        async Task CheckOffer(string query, string title, bool offered)
        {
            var labels = await Offers(query);
            Check(labels.Contains(title, StringComparer.Ordinal) == offered,
                $"Expected '{title}' to be {(offered ? "offered" : "absent")} for '{query}'. Rows: {string.Join(", ", labels)}.");
        }

        try
        {
            var page = window.GetPage(tab);
            await WaitFor(page, "/address-commands?x=1&utm_term=t#part", token);
            DataObject? clipboard = null;
            window.WriteAddressClipboard = data => clipboard = data;
            void CheckCopied(string command, string expected)
            {
                clipboard = null;
                window.ExecuteCommand(command);
                var bytes = Encoding.Unicode.GetBytes(expected + "\0");
                Check(clipboard != null && ReadFormat(clipboard, DataFormats.UnicodeText, -1, bytes.Length).SequenceEqual(bytes),
                    command + " writes the exact UTF-16 address to a private OLE data object.");
            }
            CheckCopied("copy", origin + "/address-commands?x=1&utm_term=t#part");
            CheckCopied("edit.copyCleanLink", origin + "/address-commands?x=1#part");
            await CheckOffer("el hide", "Hide Elements…", offered: true);
            await CheckOffer("appear", "Appearance Settings", offered: true);
            await CheckOffer("privacy", "Privacy Settings", offered: true);
            await CheckOffer("zo", "Zoom in", offered: false);
            await CheckOffer("zoom", "Zoom in", offered: true);
            await CheckOffer("zoom", "Zoom out", offered: true);
            await CheckOffer("priv tab", "New private tab", offered: true);

            var labels = await Offers("  SIDEBAR ");
            var sidebar = (ListBoxItem)Suggestions(window).Items[0];
            Check(labels[0] == "Toggle Sidebar" && !labels.Contains("Move tabs to the side or top") &&
                AutomationProperties.GetHelpText(sidebar).Contains("Shift", StringComparison.Ordinal),
                "The whole sidebar alias leads, deduplicates its menu entry, and shows the layout shortcut.");
            Check(window.AddressKey(Key.Enter) && prefs.Layout == TabLayout.AcrossTop && prefs.Sidebar == SidebarState.Full,
                "The sidebar alias changes the tab layout.");
            prefs.Layout = TabLayout.Sidebar;
            window.RefreshPreferences();

            prefs.UsesSpaces = false;
            await CheckOffer("new space", "New Space", offered: false);
            await CheckOffer("> new space", "New Space", offered: false);
            prefs.UsesSpaces = true;
            labels = await Offers("new space");
            Check(labels[0] == "New Space" && !labels.Skip(1).Any(label => label is "New Space" or "New space"),
                "Enabling Spaces offers the whole alias once.");

            prefs.AddressBarCommands = false;
            await CheckOffer("settings", "Settings", offered: false);
            await CheckOffer("> split current page", "Split Current Page", offered: false);
            prefs.AddressBarCommands = true;
            await CheckOffer("split.com", "Split Current Page", offered: false);
            await CheckOffer("> find next", "Find next", offered: false);
            await CheckOffer("> focus address", "Focus address", offered: false);

            // This window has its own profile. A profile in a separate window is also a destination.
            if (!app.ManagedProfileSpaces().Any(item => item.Profile != profile))
                await CheckOffer("next profile", "Next profile", offered: false);
            var otherSpace = new Workspace { Name = "Address command alternate", Profile = "Profile-" + Guid.NewGuid().ToString("N") };
            other = app.OpenWindow(new WindowSession { SpaceId = otherSpace.Id, Spaces = [otherSpace] }, show: false);
            other.WindowStartupLocation = WindowStartupLocation.Manual;
            other.Left = other.Top = -30000;
            prefs.UsesSpaces = false;
            await CheckOffer("next profile", "Next profile", offered: true);
            await CheckOffer("> address command alternate", otherSpace.Name, offered: true);
            Check(window.AddressKey(Key.Enter) && other.IsVisible, "A profile command opens the separate profile window.");
            prefs.UsesSpaces = true;

            prefs.CloseAfterHours = 0;
            await CheckOffer("archived tabs", "Archived Tabs…", offered: false);
            prefs.CloseAfterHours = 24;
            await CheckOffer("archived tabs", "Archived Tabs…", offered: true);
            prefs.ListPins = false;
            await CheckOffer("pin tab as row", "Pin Tab as Row", offered: false);
            prefs.ListPins = true;
            await CheckOffer("pin tab as row", "Pin Tab as Row", offered: true);
            await CheckOffer("> pin tab as row", "Pin Tab as Row", offered: true);
            prefs.ListPins = false;
            Check(window.AddressKey(Key.Enter) && !tab.Pinned, "A stale row suggestion cannot pin a tab after pin rows turn off.");
            prefs.SitesStyles = false;
            await CheckOffer("boost", "Edit Site Style…", offered: false);
            prefs.SitesStyles = true;
            await CheckOffer("boost", "Edit Site Style…", offered: true);

            prefs.Look = Look.Dark;
            prefs.DarkenPages = false;
            await CheckOffer("> pause darkening", "Pause Darkening", offered: false);
            await CheckOffer("> darken this site", "Darken This Site", offered: false);
            prefs.DarkenPages = true;
            await CheckOffer("> darken this site", "Darken This Site", offered: !SystemParameters.HighContrast);
            Check((await Offers("> pause darkening"))[0] == "Pause Darkening" && window.AddressKey(Key.Enter) && app.DuskPaused,
                "Pause Darkening runs the native action.");
            await CheckOffer("> darken this site", "Darken This Site", offered: false);
            Check((await Offers("> resume darkening"))[0] == "Resume Darkening" && window.AddressKey(Key.Enter) && !app.DuskPaused,
                "The renamed command resumes darkening.");

            prefs.EnableDeveloperTools = false;
            await CheckOffer("> web inspector", "Web Inspector", offered: false);
            prefs.EnableDeveloperTools = true;
            await CheckOffer("> web inspector", "Web Inspector", offered: true);
            var inspection = await Offers("> devtools");
            Check(inspection.Count(label => label == "Web Inspector") == 1 && inspection[0] == "Web Inspector" &&
                window.AddressKey(Key.Enter) && page.WebInspectorOpen,
                "The DevTools command opens the selected page's Search dock.");
            window.CloseWebInspector();
            await CheckOffer("> summarize page", "Summarize Page", offered: false);
            await CheckOffer("> ai settings", "AI Settings", offered: false);
            await CheckOffer("fold all groups", "Fold All Groups", offered: false);
            var group = new TabGroup { Name = "Address fixture group" };
            space.Groups.Add(group);
            tab.GroupId = group.Id;
            Check((await Offers("> fold all groups"))[0] == "Fold All Groups" && window.AddressKey(Key.Enter) && group.Collapsed,
                "An open group offers and runs Fold All Groups.");
            await CheckOffer("fold all groups", "Fold All Groups", offered: false);
            Check((await Offers("> unfold all groups"))[0] == "Unfold All Groups" && window.AddressKey(Key.Enter) && !group.Collapsed,
                "A collapsed group offers and runs Unfold All Groups.");
            await CheckOffer("unfold all groups", "Unfold All Groups", offered: false);
            tab.GroupId = null;
            space.Groups.Remove(group);

            await ExerciseAddressExtensionCommands(app, window, other, tab, origin, token);

            prefs.CapturesPages = true;
            await CheckOffer("> capture", "Capture…", offered: true);
            prefs.CapturesPages = false;
            Check(window.AddressKey(Key.Enter) && window.PageSelection == null,
                "A capture suggestion cannot run after the feature turns off.");
            await CheckOffer("capture", "Capture…", offered: false);

            prefs.CapturesPages = true;
            await CheckOffer("split cur", "Split Current Page", offered: true);
            await CheckOffer("add page to split", "Add Page to Split View", offered: false);
            await CheckOffer("swap pages", "Swap Pages", offered: false);
            await CheckOffer("> split current page", "Split Current Page", offered: true);
            Check(window.AddressKey(Key.Enter), "Run the live Split Current Page menu action.");
            window.Select(tab);
            await Idle(window, token);
            await CheckOffer("swap pages", "Swap Pages", offered: true);
            await CheckOffer("add page to split", "Add Page to Split View", offered: true);
            await CheckOffer("> focus previous pane", "Focus previous pane", offered: false);
            Check((await Offers("> focus next pane"))[0] == "Focus next pane" && window.AddressKey(Key.Enter) && window.Active != tab,
                "The first split pane can focus the next pane.");
            await CheckOffer("> focus next pane", "Focus next pane", offered: false);
            await CheckOffer("> focus previous pane", "Focus previous pane", offered: true);
            window.Select(tab);
            await CheckOffer("put tab to sleep", "Put Tab to Sleep", offered: false);

            labels = await Offers("new tab");
            Check(labels[0] == "New Tab" && window.AddressKey(Key.Enter) && !window.Launching &&
                window.Active is { Url: Address.Blank } && !space.Panes.Contains(tab.Id),
                "The whole new-tab alias opens a new tab directly when Ctrl+T would open a floating draft.");
            await CheckOffer("reader", "Reading mode", offered: false);
            await CheckOffer("copy clean", "Copy clean link", offered: false);
            await CheckOffer("boost", "Edit Site Style…", offered: false);
            await CheckOffer("> translate page", "Translate Page", offered: false);
            await CheckOffer("> clear site data and reload", SiteDataReload.Title, offered: false);
        }
        finally
        {
            if (other is { IsClosed: false }) other.CloseRequested();
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.Welcomed, prefs.AddressBarCommands, prefs.UsesSpaces,
                prefs.FloatingNewTab, prefs.SearchSuggestions, prefs.ReturnTakesTop, prefs.HomePage, prefs.NewTabsPrivate,
                prefs.CapturesPages, prefs.ListPins, prefs.SitesStyles, prefs.CloseAfterHours, prefs.ProfilesInOneWindow) = before;
            (prefs.DarkenPages, prefs.Look, prefs.EnableDeveloperTools, prefs.Engine, prefs.PrivateTabsInSeparateWindow) = features;
        }
    }

    private static async Task ExerciseAddressExtensionCommands(App app, BrowserWindow window, BrowserWindow other,
        Tab tab, string origin, CancellationToken token)
    {
        const string popup = "Open Address Fixture Popup";
        const string panel = "Open Address Fixture Panel";
        const string clickOnly = "Open Address Fixture Click-only";
        var library = window.CurrentExtensions;
        var profile = await window.BrowserProfile() ?? throw new InvalidOperationException("Missing address test profile.");
        var extensions = new List<CoreWebView2BrowserExtension>();
        async Task<CoreWebView2BrowserExtension> Install(string type, string action)
        {
            var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "address-command-" + type)).FullName;
            File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
                {"manifest_version":3,"name":"Address Fixture {{type}}","version":"1",{{action}}}
                """);
            File.WriteAllText(Path.Combine(folder, "fixture.html"), $"<!doctype html><title>{type}</title><b>{type}</b>");
            if (type == "Click-only")
                File.WriteAllText(Path.Combine(folder, "worker.js"),
                    "chrome.action.onClicked.addListener(() => chrome.action.setBadgeText({text:'bad'}));");
            if (type == "Worker")
                File.WriteAllText(Path.Combine(folder, "worker.js"), """
                    chrome.action.onClicked.addListener(() => chrome.action.setBadgeText({text:'bad'}));
                    chrome.action.setPopup({popup:'fixture.html'});
                    """);
            var extension = await profile.AddBrowserExtensionAsync(folder).WaitAsync(token);
            extensions.Add(extension);
            app.RegisterExtension(library, extension, folder);
            return extension;
        }

        async Task<ListBox> Query(BrowserWindow owner, string typed)
        {
            owner.FocusAddress(true);
            await Idle(owner, token);
            AddressEditor(owner).Text = typed;
            await Idle(owner, token);
            return Suggestions(owner);
        }
        static ListBoxItem? Row(ListBox list, string name) => list.Items.OfType<ListBoxItem>()
            .SingleOrDefault(item => AutomationProperties.GetName(item) == name);
        async Task Until(Func<bool> ready, string failure)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (ready()) return;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException(failure);
        }

        try
        {
            var action = await Install("Popup", "\"action\":{\"default_title\":\"Cobalt Lantern\",\"default_popup\":\"fixture.html\"}");
            var side = await Install("Panel", "\"permissions\":[\"sidePanel\"],\"side_panel\":{\"default_path\":\"fixture.html\"}");
            await Install("Click-only", "\"background\":{\"service_worker\":\"worker.js\"},\"action\":{\"default_title\":\"Toggle fixture\"}");
            await Install("Options", "\"options_page\":\"fixture.html\"");
            var entry = library.ExtensionPages[action.Id];
            var rows = await Query(window, "co fixt");
            await Until(() => Row(rows, popup) != null, "The action title and extension name must match together.");
            Check(rows.Items.IndexOf(Row(rows, popup)) > 0 && rows.SelectedIndex == -1 && window.AddressKey(Key.Enter),
                "Ordinary Return keeps the search while the extension appears below it.");
            var page = window.GetPage(tab);
            await WaitFor(page, "/address-command-search?q=co%20fixt", token);
            Check(page.Source?.Query == "?q=co%20fixt" && window.OpenExtensionPopup == null,
                "The plain query reached the loopback search engine without opening the extension.");

            rows = await Query(window, "> co fixt");
            await Until(() => Row(rows, popup)?.IsSelected == true, "The explicit palette must select the matching extension.");
            Check(Row(rows, clickOnly) == null, "Unavailable click-only extension actions stay out of commands.");
            Check(window.AddressKey(Key.Enter), "Enter runs the unpinned action from the palette.");
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source ==
                $"chrome-extension://{action.Id}/fixture.html", "The action did not open its real WebView2 popup.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);

            var worker = await Install("Worker", "\"background\":{\"service_worker\":\"worker.js\"},\"action\":{\"default_title\":\"Copper lamp\"}");
            Check(library.ExtensionPages[worker.Id].ActionPopup == null, "The worker has no popup in its manifest.");
            rows = await Query(window, "> copp lamp");
            await Until(() => Row(rows, "Open Address Fixture Worker")?.IsSelected == true,
                "The explicit palette did not discover the running worker's popup.");
            Check(window.AddressKey(Key.Enter), "The resolved worker command runs.");
            await Until(() => window.OpenExtensionPopup?.Control.CoreWebView2?.Source ==
                $"chrome-extension://{worker.Id}/fixture.html", "The worker command opened the wrong page.");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            var workerId = worker.Id;
            await worker.RemoveAsync().WaitAsync(token);
            extensions.Remove(worker);
            library.ForgetExtension(workerId);

            var outOfProfile = await Query(other, "co fixt");
            Check(Row(outOfProfile, popup) == null, "Another profile does not inherit extension commands.");
            var shy = window.OpenTab(origin + "/address-command-private", isPrivate: true);
            await WaitFor(window.GetPage(shy), "/address-command-private", token);
            Check(Row(await Query(window, "co fixt"), popup) == null &&
                Row(await Query(window, "> show side panel"), "Show Side Panel") == null &&
                Row(await Query(window, "> open this page in side panel"), "Open This Page in Side Panel") == null &&
                Row(await Query(window, "boost"), "Edit Site Style…") == null,
                "Private tabs suppress extension, website panel and site style commands.");
            window.Select(tab);
            Check(Row(await Query(window, "> open this page in side panel"), "Open This Page in Side Panel") != null &&
                Row(await Query(window, "> clear site data and reload"), SiteDataReload.Title) != null,
                "A regular loaded page offers its website panel and site-data reload actions.");

            rows = await Query(window, "> co fixt");
            await Until(() => Row(rows, popup)?.IsSelected == true, "The extension row must be ready before turning commands off.");
            app.Prefs.AddressBarCommands = false;
            Check(window.AddressKey(Key.Enter) && window.OpenExtensionPopup == null &&
                Row(await Query(window, "co fixt"), popup) == null, "Turning address commands off invalidates existing extension rows.");
            app.Prefs.AddressBarCommands = true;

            rows = await Query(window, "> co fixt");
            await Until(() => Row(rows, popup)?.IsSelected == true, "The extension row must be ready before disabling the runtime action.");
            await action.EnableAsync(false).WaitAsync(token);
            Check(entry.Enabled && window.AddressKey(Key.Enter), "The saved entry can still say enabled when the runtime disables it.");
            rows = await Query(window, "address fixt");
            await Until(() => Row(rows, panel) != null, "An enabled panel action must remain discoverable.");
            Check(Row(rows, popup) == null && Row(rows, "Open Address Fixture Options") == null && window.OpenExtensionPopup == null,
                "The live runtime gate excludes the disabled popup and the options-only extension.");
            Check(Row(await Query(window, "a"), panel) == null && Row(await Query(window, "address.com"), panel) == null,
                "An extension takes at least two characters and cannot match a typed address.");

            await action.EnableAsync(true).WaitAsync(token);
            rows = await Query(window, "address fixt");
            await Until(() => Row(rows, popup) != null, "Re-enabling the runtime action must restore its command.");
            await action.RemoveAsync().WaitAsync(token);
            extensions.Remove(action);
            rows = await Query(window, "address fixt");
            await Until(() => Row(rows, panel) != null, "The panel remains available after removal of another extension.");
            Check(library.ExtensionPages.ContainsKey(action.Id) && Row(rows, popup) == null,
                "A removed action is absent even while its saved manifest entry remains.");
            rows.SelectedItem = Row(rows, panel);
            Check(window.AddressKey(Key.Enter), "The ordinary suggestion runs the panel when explicitly selected.");
            await Until(() => window.OpenExtensionPanel?.Control.CoreWebView2?.Source ==
                $"chrome-extension://{side.Id}/fixture.html", "The extension command did not dock its real WebView2 panel.");
            Invoke(window, "Close extension panel");
            library.ForgetExtension(action.Id);
        }
        finally
        {
            app.Prefs.AddressBarCommands = true;
            foreach (var extension in extensions)
            {
                var id = extension.Id;
                await extension.RemoveAsync().WaitAsync(token);
                library.ForgetExtension(id);
            }
            app.ExtensionsChanged(library);
        }
    }
}
