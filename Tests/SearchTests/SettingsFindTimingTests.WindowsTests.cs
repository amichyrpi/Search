using System.Diagnostics;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseSettingsFindTiming()
    {
        var entries = WpfSettings.SearchEntries;
        var pages = WpfSettings.PageNames.ToList();
        var ranks = entries.Select(entry => pages.IndexOf(entry.Page)).ToArray();
        Check(entries.Count == 280 && entries.Select(entry => entry.Id).Distinct().Count() == entries.Count &&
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

        // Portable SettingsIndexTests queries at da77e742, including old names and UK spelling.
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
