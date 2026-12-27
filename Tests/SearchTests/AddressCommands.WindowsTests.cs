using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseAddressCommands(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.Sidebar, prefs.Welcomed, prefs.AddressBarCommands, prefs.UsesSpaces,
            prefs.FloatingNewTab, prefs.SearchSuggestions, prefs.ReturnTakesTop, prefs.HomePage, prefs.NewTabsPrivate,
            prefs.CapturesPages, prefs.ListPins, prefs.SitesStyles, prefs.CloseAfterHours, prefs.ProfilesInOneWindow);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.Welcomed = prefs.AddressBarCommands = prefs.FloatingNewTab = true;
        prefs.SearchSuggestions = prefs.ReturnTakesTop = prefs.NewTabsPrivate = prefs.ProfilesInOneWindow = false;
        prefs.HomePage = "";
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var tab = new Tab { Url = origin + "/address-commands" };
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
            await WaitFor(page, "/address-commands", token);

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
            await CheckOffer("put tab to sleep", "Put Tab to Sleep", offered: false);

            labels = await Offers("new tab");
            Check(labels[0] == "New Tab" && window.AddressKey(Key.Enter) && !window.Launching &&
                window.Active is { Url: Address.Blank } && !space.Panes.Contains(tab.Id),
                "The whole new-tab alias opens a new tab directly when Ctrl+T would open a floating draft.");
            await CheckOffer("reader", "Reading mode", offered: false);
            await CheckOffer("boost", "Edit Site Style…", offered: false);
        }
        finally
        {
            if (other is { IsClosed: false }) other.CloseRequested();
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.Welcomed, prefs.AddressBarCommands, prefs.UsesSpaces,
                prefs.FloatingNewTab, prefs.SearchSuggestions, prefs.ReturnTakesTop, prefs.HomePage, prefs.NewTabsPrivate,
                prefs.CapturesPages, prefs.ListPins, prefs.SitesStyles, prefs.CloseAfterHours, prefs.ProfilesInOneWindow) = before;
        }
    }
}
