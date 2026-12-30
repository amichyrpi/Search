using System.Diagnostics;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSettingsIndex(App app, CancellationToken token)
    {
        var saved = (app.Prefs.SettingsPage, app.Prefs.FullScreenInWindow, app.Prefs.KeepsWindow,
            app.Prefs.UsesSpaces, app.Prefs.PinsSameTab);
        var window = app.OpenWindow(new WindowSession { Width = 1280, Height = 680 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        var previousAssociation = app.DefaultAssociationForTest;
        var associationReads = 0;
        app.DefaultAssociationForTest = (_, _) =>
        {
            associationReads++;
            return null;
        };
        try
        {
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var search = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");

            // Results should render on the next dispatcher pass without waiting for a timer.
            search.Text = "zzzz-no-setting";
            search.Text = "updates.version";
            await Idle(window, token);
            Check(VisualChildren(view).OfType<TextBlock>().Any(label => label.Text == "Settings matching “updates.version”"),
                "Queued search renders the latest text as soon as input is idle.");

            var readsAfterFirstSearch = associationReads;
            search.Text = "sidebar";
            await Idle(window, token);
            Check(readsAfterFirstSearch != 0 && associationReads == readsAfterFirstSearch,
                "Typing another query reuses the current Windows default-app status.");
            search.Text = "a";
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background, token);
            Check(view.SearchInProgress, "A broad settings query leaves time for input before all controls are built.");
            Check(VisualChildren(view).OfType<TextBlock>().Any(label =>
                    label.IsVisible && label.Text == "Open links from other apps"),
                "The first frame of a broad query already has a real matching setting.");
            var firstGroup = VisualChildren(view).OfType<StackPanel>().First(panel =>
                AutomationProperties.GetAutomationId(panel) == "SettingsGroup");
            var resultPeer = UIElementAutomationPeer.CreatePeerForElement(firstGroup);
            Check(resultPeer?.GetAutomationControlType() == AutomationControlType.Group &&
                resultPeer.GetName().Contains("General") && resultPeer.GetChildren().OfType<ButtonAutomationPeer>().Any(),
                "The first matching group exposes its category and buttons to assistive technology.");
            await window.Dispatcher.InvokeAsync(() =>
            {
                search.Text = "privacy.gpc";
            }, DispatcherPriority.Input, token);
            await Idle(window, token);
            Check(!view.SearchInProgress && VisualChildren(view).OfType<TextBlock>().Any(label =>
                label.Text == "Send Global Privacy Control") &&
                !VisualChildren(view).OfType<TextBlock>().Any(label => label.Text == "Settings matching “a”"),
                "A broad search yields to the next keystroke and does not append stale results.");

            // Scrolling into lazily created groups must still materialize the
            // real editors, including standalone cards without SettingsRow IDs.
            search.Text = "a";
            await WaitForSettingsSearch(window, view, search.Text, token);
            Check(VisualChildren(view).OfType<StackPanel>().Any(panel =>
                    AutomationProperties.GetAutomationId(panel) == "ThemesPage"),
                "Scrolling through a broad search builds the theme preview.");
            Check(VisualChildren(view).OfType<Button>().Any(button =>
                    AutomationProperties.GetName(button) == "Add extension from link"),
                "Scrolling through a broad search builds the Web Store editor.");

            // Merged rows have child labels in Windows. Require an actual child,
            // not a breadcrumb or a match in the index that renders nothing.
            var missing = new List<string>();
            foreach (var entry in WpfSettings.SearchEntries)
            {
                token.ThrowIfCancellationRequested();
                var expected = entry.Id switch
                {
                    "downloads.extras" => "Open Downloads",
                    "window.top" => "Shorter tab bar",
                    "buttons.shown" => "Buttons under the column",
                    "bookmarks.extras" => "Show icons only on the bookmarks bar",
                    "home.theme" => "Solid colour",
                    "tabs.switcher" => "Ctrl+Tab goes to a link opened behind",
                    "spaces.commandNumbers" => "Ctrl+1–9 switch spaces and Ctrl+Alt+1–9 switch tabs",
                    "peek.split" => "Controls over a page in Split View",
                    "launcher.key" => "Launcher key",
                    "updates.version" => "Windows updates",
                    "about.notes" => "What's New on Windows",
                    _ => entry.Label
                };
                foreach (var query in new[] { entry.Label, entry.Id })
                {
                    search.Text = query;
                    view.Refresh();
                    view.UpdateLayout();
                    var labels = VisualChildren(view).OfType<TextBlock>().Where(text => text.IsVisible)
                        .Select(text => text.Text).ToHashSet();
                    if (!labels.Contains(expected) && !entry.Aliases.Any(labels.Contains))
                        missing.Add($"{query} → {expected}");
                }
                await Task.Yield();
            }
            Check(missing.Count == 0, "Missing rendered Settings results: " + string.Join(", ", missing));

            app.Prefs.FullScreenInWindow = false;
            app.Prefs.KeepsWindow = true;
            search.Text = "fullscreen.extras";
            await WaitForSettingsSearch(window, view, search.Text, token);
            CheckBox[] FullScreenChoices() => VisualChildren(view).OfType<CheckBox>().Where(box =>
                AutomationProperties.GetAutomationId(box).StartsWith("fullscreen.", StringComparison.Ordinal)).ToArray();
            var choices = FullScreenChoices();
            Check(choices.Select(AutomationProperties.GetAutomationId).SequenceEqual(
                ["fullscreen.inWindow", "fullscreen.keepsWindow", "fullscreen.escapeTwice"]),
                "The full-screen panel shows all three choices in order.");
            choices[0].IsChecked = true;
            choices[0].RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            await Idle(window, token);
            Check(app.Prefs.FullScreenInWindow && !app.Prefs.KeepsWindow &&
                FullScreenChoices().Select(AutomationProperties.GetAutomationId).SequenceEqual(
                    ["fullscreen.inWindow", "fullscreen.escapeTwice"]),
                "Playing in this window turns off the separate-window option and hides it.");
            search.Text = "fullscreen.keepsWindow";
            await WaitForSettingsSearch(window, view, search.Text, token);
            var hidden = FullScreenChoices().Single();
            Check(!hidden.IsEnabled && AutomationProperties.GetHelpText(hidden) == "Only when Full screen in this window is off",
                "The disabled separate-window setting explains how to restore it.");

            app.Prefs.UsesSpaces = false;
            search.Text = "shared pins video";
            await WaitForSettingsSearch(window, view, search.Text, token);
            var sameTab = VisualChildren(view).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "pins.sameTab");
            Check(!sameTab.IsEnabled && AutomationProperties.GetHelpText(sameTab) == "Only with Spaces on",
                "Search keeps the shared-pin tab choice visible with its Spaces requirement.");
            app.Prefs.UsesSpaces = true;
            view.Refresh();
            await Idle(window, token);
            sameTab = VisualChildren(view).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetAutomationId(box) == "pins.sameTab");
            Check(sameTab.IsEnabled, "Turning Spaces on enables the shared-pin tab choice.");
            sameTab.IsChecked = true;
            sameTab.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            Check(app.Prefs.PinsSameTab, "The enabled shared-pin tab choice saves its toggle.");
        }
        finally
        {
            window.CloseRequested();
            app.DefaultAssociationForTest = previousAssociation;
            (app.Prefs.SettingsPage, app.Prefs.FullScreenInWindow, app.Prefs.KeepsWindow,
                app.Prefs.UsesSpaces, app.Prefs.PinsSameTab) = saved;
        }
    }

    private static void ExerciseSettingsFindTiming()
    {
        var entries = WpfSettings.SearchEntries;
        var pages = WpfSettings.PageNames.ToList();
        var ranks = entries.Select(entry => pages.IndexOf(entry.Page)).ToArray();
        Check(entries.Count == 293 && entries.Select(entry => entry.Id).Distinct().Count() == entries.Count &&
            ranks.All(rank => rank >= 0) && ranks.SequenceEqual(ranks.Order()),
            "Search indexes all portable settings once, in rail order.");
        string[] phrases = ["dark", "tabs", "space", "video", "password", "sidebar", "download", "new tab",
            "picture in picture", "keyboard shortcut", "cookies", "zoom"];
        string[] Find(string query)
        {
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return entries.Where(entry => entry.Matches(terms)).Select(entry => entry.Id).ToArray();
        }

        foreach (var phrase in phrases.Concat(["da", "ta", "dark mode", "sp", "CTRL+SHIFT+D", "sync.folder"]))
        {
            var words = phrase.ToLowerInvariant().Split(' ');
            var expected = entries.Where(entry => words.All(word => entry.Text.ToLowerInvariant().Contains(word)))
                .Select(entry => entry.Id);
            Check(Find(phrase).SequenceEqual(expected), $"Release search results for {phrase} preserve page and group order.");
        }
        var initial = Find("d");
        Check(initial.Contains("pages.dusk") && initial.Length < entries.Count / 2 && Find("  ").Length == 0,
            "One character looks for word starts, and empty input has no search results.");
        Check(Find("Ctrl+Shift+D").Contains("pages.dusk") && Find("sync.folder").Contains("sync"),
            "Windows help text and release preference keys are indexed.");

        // Include old names and UK spelling from the portable SettingsIndexTests queries.
        // Match the Windows shortcut and check parent and child discoverability separately.
        var missing = new List<string>();
        void Expect(string id, params string[] aliases)
        {
            foreach (var phrase in aliases)
                if (!Find(phrase).Contains(id)) missing.Add($"{id} ({phrase})");
        }
        Expect("markdown.local", "markdown");
        Expect("passwords.messages", "SMS", "iMessage", "OTP");
        Expect("tabs.closeGroupedTabs", "cmd w", "tab groups", "put away", "gray tab");
        // Keep the remaining portable search vocabulary under coverage too.
        // These are aliases rather than title text on the Windows settings rows.
        Expect("tabs.liquid", "liquid glass");
        Expect("tabs.liquid.pins", "glass on pinned");
        Expect("pins.folders", "folder color", "folder colour");
        Expect("tabs.groupColourBelow", "group colour", "group color", "bottom inset");
        Expect("tabs.copySelectedAddresses", "copy multiple tabs");
        Expect("float.youtubeSkipAd", "youtube skip ad");
        Expect("sites.keep", "cross-site", "itp");
        Expect("privacy.clickIDs", "gclid");
        Expect("privacy.gpc", "global privacy control");
        Expect("bench", "socket");
        Expect("sites.styles", "css");
        Expect("passwords.open", "keychain");
        Expect("privacy.httpsFirst", "https");
        Expect("address.shown", "full URL", "address bar", "HTTPS", "protocol");
        Expect("links.peek.mission", "mission control", "every peek", "grid", "overview");
        Expect("find.center", "cmd f");
        Expect("links.little", "external links", "small window", "browser tab", "last-used space");
        Expect("signins.manage", "shared sign-ins");
        Expect("pins.sameTab", "shared pins video");
        Expect("window.glass.grain", "grain");
        Expect("layout.cardsFullScreen", "full screen");
        Expect("fullscreen.inWindow", "in-window fullscreen");
        Expect("tabs.memory", "tab memory", "memory on hover", "ram");
        Expect("tabs.pullRequestStatus", "GitHub PR");
        Expect("pins.colours", "arc", "border", "ring", "dim");
        Expect("tabs.keepAwakeRing", "ring", "kept awake", "icon colours", "keep this site awake");
        Expect("profiles.extensions", "Separate extensions");
        Expect("tabs.newPlace", "new tab");
        Expect("tabs.closeShortcut", "Ctrl+W");
        Expect("tabs.privateWindow", "incognito");
        Expect("sidebar.roomy", "bigger pinned");
        Expect("sidebar.roomy.squares", "bigger pinned");
        Expect("general.exportSpaces", "export spaces");
        Expect("tabs.layout", "vertical tabs");
        Expect("float.own", "pip");
        Expect("float.scrolled", "scroll comments");
        Expect("sidebar.expandPlayers", "seek volume");
        Expect("pages.bounce", "elastic overscroll");
        Expect("media.click", "autoplay");
        Expect("autocorrect", "spelling");
        Expect("note.split", "split");
        Expect("search.shift", "shift enter");
        Expect("autoscroll", "middle button");
        Expect("tabs.clickRenames", "double click rename");
        Expect("keys.backspaceBack", "backspace");
        Expect("wheel.smooth", "smooth scrolling");
        Expect("home.tiles", "site tiles");
        Expect("fold.loadingLine", "loading", "progress", "line", "loading line");
        Expect("sidebar.floating", "floating island");
        Expect("downloads.speed", "download speed");
        Expect("downloads.icons", "show in finder icon", "remove x", "resume icon");
        Expect("swipe.taps", "haptic", "trackpad tap", "swipe feedback", "force touch");
        Expect("spaces", "reorder", "order", "arrange");
        Expect("profiles", "delete profile", "remove profile", "rename profile", "manage profiles");
        Check(missing.Count == 0, "Settings aliases missing from the index: " + string.Join(", ", missing));
        Check(Find("advanced").Length != 0 && Find("zzzz nothing").Length == 0, "Advanced and empty results match the release.");

        var prefixes = phrases.SelectMany(phrase => Enumerable.Range(1, phrase.Length)
            .Select(length => phrase[..length])).ToArray();
        foreach (var prefix in prefixes) Find(prefix);
        var clock = Stopwatch.StartNew();
        for (var round = 0; round < 5; round++)
            foreach (var prefix in prefixes) Find(prefix);
        var milliseconds = clock.Elapsed.TotalMilliseconds / (5 * prefixes.Length);
        Check(milliseconds < 1, $"Index lookup took {milliseconds:F3} ms per key. The release budget is 1 ms.");
    }
}
