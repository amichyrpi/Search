using System.Diagnostics;
using System.Text;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseBrowserImportFixtures()
    {
        using var scratch = new BrowserImportFixtures();
        var root = scratch.Browser;
        var first = scratch.Default;
        var work = Directory.CreateDirectory(Path.Combine(root, "Profile 1")).FullName;
        File.WriteAllText(Path.Combine(work, "Bookmarks"), BrowserImportFixtures.Bookmarks);
        File.WriteAllText(Path.Combine(root, "Local State"), """
            {"profile":{"last_used":"Missing","last_active_profiles":["Profile 1"],
              "info_cache":{"Profile 1":{"name":"Work"},"Default":{"name":"Personal"}}}}
            """);
        var source = ImportBrowsers.InFolder("Chrome", root)!;
        Check(source.Profiles.Count == 2 && source.MostRecent.Name == "Work" && source.Select(null).Count == 2 &&
            source.Select(source.MostRecent).Single().Id == "Profile 1",
            "Browser discovery reads names and most recent profile from Local State and preserves all profiles.");

        var findSessions = Path.Combine(first, "Sessions");
        var newer = Path.Combine(findSessions, "Session_100");
        var older = Path.Combine(findSessions, "Session_200");
        var legacy = Path.Combine(first, "Current Session");
        File.WriteAllBytes(newer, BrowserImportFixtures.Session(BrowserImportFixtures.Window(11, 1),
            BrowserImportFixtures.Navigation(1, 0, "https://newer.example/")));
        File.WriteAllBytes(older, BrowserImportFixtures.Session(BrowserImportFixtures.Window(11, 1),
            BrowserImportFixtures.Navigation(1, 0, "https://older.example/")));
        File.SetLastWriteTimeUtc(newer, new DateTime(2025, 6, 2, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(older, new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        Check(ImportSession.ReadProfile(first, 300).Pages.Single().Url.Host == "newer.example",
            "The newest Chromium session is chosen by modification time.");
        File.Move(newer, legacy);
        File.Delete(older);
        Check(ImportSession.ReadProfile(first, 300).Pages.Single().Url.Host == "newer.example",
            "The legacy Current Session file is used when Sessions contains no open window file.");
        File.Move(legacy, Path.Combine(findSessions, "Tabs_100"));
        Check(ImportSession.ReadProfile(first, 300).Pages.Count == 0,
            "Recently closed tab archives are ignored.");

        var outside = Directory.CreateDirectory(Path.Combine(scratch.Root, "browser-other")).FullName;
        var outsideBookmarks = Path.Combine(outside, "Bookmarks");
        File.WriteAllText(outsideBookmarks, BrowserImportFixtures.Bookmarks);
        var profileLink = Path.Combine(root, "Profile 2");
        var otherwiseValid = Path.Combine(outside, "History");
        File.WriteAllBytes(otherwiseValid, "SQLite format 3\0"u8.ToArray());
        Junction(profileLink, outside);
        try
        {
            var linked = ImportBrowsers.InFolder("Chrome", root)!;
            Check(linked.Profiles.Select(item => item.Id).SequenceEqual(["Default", "Profile 1"]) &&
                WelcomeImport.Read(Path.Combine(profileLink, "Bookmarks"), null) is { Bookmarks: null, Errors.Count: 1 } &&
                ImportBrowsers.InFolder("Redirected", profileLink) == null,
                "Browser discovery and readers refuse a redirected browser root, profile or bookmark path.");
            Throws(() => ImportHistory.Read(Path.Combine(profileLink, "History")), "Import rejects a redirected SQLite database.", "symbolic");
        }
        finally { Directory.Delete(profileLink); }

        File.Move(Path.Combine(findSessions, "Tabs_100"), Path.Combine(outside, "Session_100"));
        Directory.Delete(findSessions);
        Junction(findSessions, outside);
        try { Check(ImportSession.ReadProfile(first, 300).Pages.Count == 0, "A redirected Sessions directory is refused."); }
        finally { Directory.Delete(findSessions); }

        var database = Path.Combine(work, "History");
        File.WriteAllBytes(database, "SQLite format 3\0"u8.ToArray());
        var sidecar = database + "-wal";
        Junction(sidecar, outside);
        try { Throws(() => ImportHistory.Read(database), "Import rejects a redirected WAL sidecar.", "symbolic"); }
        finally { Directory.Delete(sidecar); }

        // Windows grants file symlink creation only with Developer Mode or the corresponding privilege.
        var directLink = Path.Combine(first, "History");
        try
        {
            File.CreateSymbolicLink(directLink, otherwiseValid);
            Throws(() => ImportHistory.Read(directLink), "Import refuses a redirected SQLite file.", "symbolic");
            File.CreateSymbolicLink(sidecar, Path.Combine(outside, "missing-wal"));
            Throws(() => ImportHistory.Read(database), "Import refuses a dangling WAL symlink.", "symbolic");
        }
        catch (IOException error) when ((error.HResult & 0xFFFF) == 1314) { }

        foreach (var name in new[] { "Local State", "Bookmarks", "Preferences", "Secure Preferences" })
        {
            var path = Path.Combine(work, name);
            using (var file = File.Create(path)) file.SetLength(64L * 1024 * 1024 + 1);
            Throws(() => ImportFile.Read(path, 64 << 20), "Oversized browser JSON is rejected before parsing.", "too large");
            File.Delete(path);
        }
        Throws(() => ImportFile.Read(work), "A directory cannot be read as a browser file.");

        Directory.CreateDirectory(Path.Combine(work, "Extensions"));
        const string webStore = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string builtIn = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string nonChrome = "cccccccccccccccccccccccccccccccc";
        const string theme = "dddddddddddddddddddddddddddddddd";
        File.WriteAllText(Path.Combine(work, "Preferences"), $$$"""
            {"extensions":{"settings":{
                "{{{webStore}}}":{"location":1},
                "{{{builtIn}}}":{"location":1,"was_installed_by_default":true},
                "{{{nonChrome}}}":{"from_webstore":true,"manifest":{"update_url":"https://edge.example/update"} },
                "{{{theme}}}":{"from_webstore":true,"manifest":{"theme":{} } }
            } } }
            """);
        File.WriteAllText(Path.Combine(work, "Secure Preferences"), $$$"""
            {"extensions":{"settings":{"{{{webStore}}}":{"manifest":{"update_url":"https://clients2.google.com/service/update2/crx"} } } } }
            """);
        Check(ImportBrowsers.ExtensionIds(ImportBrowsers.InFolder("Chrome", root)!.MostRecent).SequenceEqual([webStore]),
            "Only eligible Chrome Web Store extension IDs come from Chromium preferences.");
        var exportedSettings = Path.Combine(scratch.Root, "Search settings.json");
        new SettingsTransfer { RoomyTabs = true }.WriteFile(exportedSettings);
        Check(BrowserWindow.SearchExport(exportedSettings) is ({ RoomyTabs: true }, null),
            "The browser data file picker recognizes a Search settings export.");
        var exportedSpaces = Path.Combine(scratch.Root, "Search spaces.json");
        File.WriteAllBytes(exportedSpaces, SpacesExport.Json(new SpacesExport.Bundle([])));
        Check(BrowserWindow.SearchExport(exportedSpaces) is (null, { Profiles.Count: 0 }),
            "The browser data file picker recognizes a Search spaces export.");

        static void Throws(Action read, string message, string? detail = null)
        {
            try { read(); }
            catch (InvalidDataException error) when (detail == null || error.Message.Contains(detail, StringComparison.Ordinal)) { return; }
            throw new InvalidOperationException(message);
        }

        static void Junction(string path, string target)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /v:off /c mklink /J \"%SEARCH_IMPORT_FIXTURE_LINK%\" \"%SEARCH_IMPORT_FIXTURE_TARGET%\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(path)!
            };
            start.Environment["SEARCH_IMPORT_FIXTURE_LINK"] = path;
            start.Environment["SEARCH_IMPORT_FIXTURE_TARGET"] = target;
            using var command = Process.Start(start) ?? throw new InvalidOperationException("Could not start mklink.");
            command.WaitForExit();
            if (command.ExitCode != 0) throw new InvalidOperationException(command.StandardError.ReadToEnd());
        }
    }

    private static void ExerciseChromiumSessionImport()
    {
        var fixture = BrowserImportFixtures.Session(
            BrowserImportFixtures.Window(8, 201), BrowserImportFixtures.Window(8, 202),
            BrowserImportFixtures.Window(8, 203), BrowserImportFixtures.Window(13, 204),
            BrowserImportFixtures.Window(12, 205), BrowserImportFixtures.Window(12, 206),
            BrowserImportFixtures.Window(15, 207), BrowserImportFixtures.Window(8, 208),
            BrowserImportFixtures.Command(9, 12, 1), BrowserImportFixtures.Command(9, 13, 0),
            BrowserImportFixtures.Command(2, 202, 0), BrowserImportFixtures.Command(2, 201, 1),
            BrowserImportFixtures.Navigation(201, 0, "https://first.example/", "First"),
            BrowserImportFixtures.Navigation(201, 1, "https://selected.example/", " Selected "),
            BrowserImportFixtures.Navigation(201, 2, "https://forward.example/"),
            BrowserImportFixtures.Command(7, 201, 1),
            BrowserImportFixtures.Navigation(202, 0, "https://pinned.example/"),
            BrowserImportFixtures.Frame(12, writer => { writer.Write(202); writer.Write(true); }),
            BrowserImportFixtures.Group(201, 0x1234), BrowserImportFixtures.Group(202, 0x1234),
            BrowserImportFixtures.Metadata(0x1234, "Reading", true),
            BrowserImportFixtures.Navigation(203, 0, "https://loose.example/"),
            BrowserImportFixtures.Group(203, 0x1234), BrowserImportFixtures.Group(203, 0x1234, false),
            BrowserImportFixtures.Navigation(204, 0, "https://second-window.example/"),
            BrowserImportFixtures.Group(204, 0x5678), BrowserImportFixtures.Metadata(0x5678, "Short", null),
            BrowserImportFixtures.Navigation(205, 0, "https://popup.example/"),
            BrowserImportFixtures.Navigation(206, 0, "file:///ignored"),
            BrowserImportFixtures.Navigation(207, 0, "https://closed-window.example/"),
            BrowserImportFixtures.Command(17, 15),
            BrowserImportFixtures.Navigation(208, 0, "https://closed-tab.example/"), BrowserImportFixtures.Command(16, 208),
            BrowserImportFixtures.Command(200, 1, 2));
        var legacy = ImportSession.Read(BrowserImportFixtures.Session(
            BrowserImportFixtures.Group(40, 0x5678, grouped: null),
            BrowserImportFixtures.Window(11, 42), BrowserImportFixtures.Window(11, 40),
            BrowserImportFixtures.Navigation(42, 0, "https://next.example/"),
            BrowserImportFixtures.Navigation(40, 0, "https://legacy.example/", new string('a', 299) + "🍏!")));
        Check(legacy.Pages.Count == 2 && legacy.Pages[0].Title == new string('a', 299) + "🍏" &&
            legacy.Pages[0].Group is { } key && legacy.Groups[key] == new ImportSession.Group("Group 1", false),
            "A group frame ending at the token retains first-seen order and a 300-character title.");
        var open = ImportSession.Read([.. fixture, 72, 0, 6, 1]);
        Check(open.Pages.Select(page => page.Url.Host).SequenceEqual(
            ["pinned.example", "selected.example", "loose.example", "second-window.example"]) &&
            open.Pages[0] is { Pinned: true, Group: null } && open.Pages[1].Title == "Selected" &&
            open.Pages[2].Group == null && open.Groups[open.Pages[1].Group!.Value] == new ImportSession.Group("Reading", true) &&
            open.Groups[open.Pages[3].Group!.Value] == new ImportSession.Group("Short", false),
            "Chromium session import restores ordered windows, current history entries, pins and groups through torn or unknown commands.");

        var active = new Tab();
        var destination = new Workspace { Tabs = [active], ActiveId = active.Id };
        var brought = ImportSession.Bring([open], destination);
        Check(brought == new ImportSession.Added(1, 3, 2) && destination.Active == active &&
            destination.Tabs.Skip(1).All(tab => !tab.Awake && tab.Waiting) &&
            destination.Tabs[1] is { IsPin: true, PinHome: "https://pinned.example/" } &&
            destination.Groups.Single(group => group.Name == "Reading") is { Collapsed: true } reading &&
            destination.Tabs[2].GroupId == reading.Id && ImportSession.Bring([open], destination) == default,
            "Session import brings tabs in asleep, preserves the active tab and restores each pin, tab and group once.");

        var navigation = new[]
        {
            BrowserImportFixtures.Window(8, 201), BrowserImportFixtures.Navigation(201, 0, "https://before.example/"),
            BrowserImportFixtures.Navigation(201, int.MaxValue, "https://after.example/"),
            BrowserImportFixtures.Command(7, 201, int.MaxValue)
        };
        var huge = BrowserImportFixtures.Session([.. navigation, BrowserImportFixtures.Command(24, 201, 1, int.MaxValue - 1)]);
        var overlap = BrowserImportFixtures.Session([.. navigation, BrowserImportFixtures.Command(24, 201, 1, int.MaxValue)]);
        Check(ImportSession.Read(huge).Pages.Single().Url.Host == "after.example" &&
            ImportSession.Read(overlap).Pages.Single().Url.Host == "before.example",
            "Large navigation prunes shift existing entry keys and recover the preceding selected entry.");

        var many = Enumerable.Range(1, 340).SelectMany(id => new[]
        {
            BrowserImportFixtures.Window(8, id), BrowserImportFixtures.Navigation(id, 0, $"https://tab-{id}.example/"),
            BrowserImportFixtures.Group(id, id <= 300 ? 1UL : 2UL)
        }).ToArray();
        var capped = ImportSession.Read(BrowserImportFixtures.Session(many));
        Check(capped.Pages.Count == ImportSession.Limit && capped.Found == 340 && capped.Groups.Count == 1,
            "The Chromium session cap counts omitted tabs and drops groups with no retained tabs.");

        var marked = fixture.ToArray();
        marked[4] = 3;
        var invalid = fixture.ToArray();
        invalid[4] = 2;
        Check(ImportSession.Read(marked).Pages.Count == open.Pages.Count &&
            ImportSession.Read(invalid).Pages.Count == 0 && ImportSession.Read("not a session"u8).Pages.Count == 0,
            "Only recognizable version 1 and 3 SNSS data yields tabs.");

        for (var length = 0; length < fixture.Length; length++)
            Check(ImportSession.Read(fixture.AsSpan(0, length)).Pages.Count <= 8, "Every truncation stays bounded.");
        var random = new Random(841);
        for (var length = 0; length < 200; length++)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            Check(ImportSession.Read([.. "SNSS"u8, 1, 0, 0, 0, .. bytes]).Pages.Count == 0,
                "Unstructured session frames do not yield tabs.");
        }
    }

    private static async Task ExerciseBrowserImportSettings(App app, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        token = limit.Token;
        using var scratch = new BrowserImportFixtures();
        var emptyFolder = Directory.CreateDirectory(Path.Combine(scratch.Root, "empty-folder")).FullName;
        var empty = BrowserWindow.BrowserFolder(emptyFolder);
        var missing = BrowserWindow.BrowserFolder(Path.Combine(emptyFolder, "missing"));
        Check(empty is { Source: null, Error: null, Message: not null } &&
            missing is { Source: null, Error: DirectoryNotFoundException or FileNotFoundException, Message: not null } &&
            empty.Message != missing.Message && BrowserWindow.BrowserFolder(scratch.Browser).Source != null,
            "The Settings folder chooser distinguishes missing, empty and readable browser data.");
        var home = new Workspace();
        var window = app.OpenWindow(new WindowSession { Spaces = [home] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.Show();
        var session = BrowserImportFixtures.Session(BrowserImportFixtures.Window(7, 1),
            BrowserImportFixtures.Navigation(1, 0, "https://imported-tab.example/"));
        File.WriteAllBytes(Path.Combine(scratch.Default, "Sessions", "Session_100"), session);
        var opened = OpenArcFixtureDb(Path.Combine(scratch.Default, "History"), out var historyDb);
        try
        {
            Check(opened == 0 && WriteArcFixtureDb(historyDb, """
                CREATE TABLE urls (url TEXT, title TEXT, visit_count INTEGER, last_visit_time INTEGER, hidden INTEGER);
                INSERT INTO urls VALUES ('https://imported-visit.example/', 'Fixture visit', 5, 13344473600123456, 0);
                INSERT INTO urls VALUES ('https://hidden-visit.example/', 'Hidden visit', 1, 13344473600123456, 1);
                """, 0, 0, 0) == 0, "The synthetic browser history was written.");
        }
        finally { if (historyDb != 0) CloseArcFixtureDb(historyDb); }
        var other = Directory.CreateDirectory(Path.Combine(scratch.Browser, "Profile 1")).FullName;
        var otherMarks = Path.Combine(other, "Bookmarks");
        File.WriteAllText(otherMarks, BrowserImportFixtures.Bookmarks.Replace("imported-mark", "second-profile", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(scratch.Browser, "Local State"), """
            {"profile":{"last_used":"Default","info_cache":{"Default":{"name":"Fixture"},"Profile 1":{"name":"Fixture"}}}}
            """);
        var safari = Directory.CreateDirectory(Path.Combine(scratch.Root, "Safari")).FullName;
        var plist = Path.Combine(safari, "Bookmarks.plist");
        File.WriteAllText(plist, """
            <plist><dict><key>Children</key><array><dict>
              <key>WebBookmarkType</key><string>WebBookmarkTypeLeaf</string>
              <key>Title</key><string>Saved in Safari</string>
              <key>URLString</key><string>https://user:secret@safari-mark.example/</string>
            </dict></array></dict></plist>
            """);
        Check(WelcomeImport.ReadFile(plist, WelcomeImport.FileKind.BrowserData).Bookmarks?.Single().Site?.Url ==
            "https://safari-mark.example/" && WelcomeImport.Profiles(scratch.Root, scratch.Root).Single().Label == "Safari",
            "The combined file picker reads a Safari property list and Welcome offers the copied profile.");
        window.TestBrowserImportSources = () => [ImportBrowsers.InFolder("Fixture Chrome", scratch.Browser)!,
            .. ImportWebKit.Discover(scratch.Root, scratch.Root)];
        Window? dialog = null;
        try
        {
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var original = app.Prefs.ButtonsAtTop;
            var transfer = new SettingsTransfer
            {
                Layout = new() { Switches = new() { ["doorsUp"] = !original, ["unrecognized"] = true } }
            };
            try
            {
                foreach (var accept in new[] { false, true })
                {
                    var decision = window.Dispatcher.InvokeAsync(() => window.ApplyImportedSettings(transfer, window, () => true));
                    while ((dialog = app.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.Owner == window &&
                        candidate.Title == "Import Search settings")) == null) await Task.Delay(20, token);
                    await Idle(dialog, token);
                    var preview = VisualChildren(dialog).OfType<TextBlock>().Single(item => item.Text.Contains("Review the changes"));
                    Check(preview.Text.Contains("Column buttons at the top") && !preview.Text.Contains("unrecognized") &&
                        app.Prefs.ButtonsAtTop == original, "The preview lists only applicable changes and waits for consent.");
                    var button = VisualChildren(dialog).OfType<Button>().Single(item =>
                        AutomationProperties.GetName(item) == (accept ? "Apply settings" : "Cancel import"));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(await decision.Task.WaitAsync(token) == accept && app.Prefs.ButtonsAtTop == (accept ? !original : original),
                        "Only accepting the preview changes the stored preference.");
                    dialog = null;
                }
            }
            finally { app.Prefs.ButtonsAtTop = original; app.PreferencesChanged(); }
            await Idle(window, token);
            var general = VisualChildren(window).OfType<Button>().Single(item => AutomationProperties.GetAutomationId(item) == "general.import");
            _ = window.Dispatcher.BeginInvoke(() => general.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            while ((dialog = app.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.Owner == window &&
                candidate.Title == "Bring things over")) == null) await Task.Delay(20, token);
            var import = VisualChildren(dialog).OfType<Button>().Single(item => AutomationProperties.GetAutomationId(item) == "BringBrowserData");
            var tabs = VisualChildren(dialog).OfType<CheckBox>().Single(item => AutomationProperties.GetName(item) == "Open tabs & tab groups");
            var replace = VisualChildren(dialog).OfType<CheckBox>().Single(item =>
                AutomationProperties.GetName(item) == "Replace earlier bookmarks from the selected profiles");
            var profiles = VisualChildren(dialog).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == "Source profile");
            while (!tabs.IsEnabled) await Task.Delay(20, token);
            var choices = profiles.Items.OfType<ComboBoxItem>().ToArray();
            Check(import.IsEnabled && tabs.IsChecked == false && !replace.IsEnabled &&
                choices.Select(item => item.Content).SequenceEqual(["Most recent: Fixture (Default)", "Fixture (Profile 1)", "All profiles"]) &&
                profiles.SelectedItem == choices[0],
                "General picks the most recent profile, distinguishes repeated display names and requires explicit replacement.");
            profiles.SelectedIndex = -1;
            Check(!import.IsEnabled, "An empty selection does not import from every profile.");
            profiles.SelectedIndex = 0;
            while (!tabs.IsEnabled) await Task.Delay(20, token);
            tabs.IsChecked = true;
            var note = VisualChildren(dialog).OfType<TextBlock>().Single(item => AutomationProperties.GetAutomationId(item) == "BrowserImportStatus");
            await BringAndWait("open tab added");
            Check(note.Text.Contains("history entry added or updated", StringComparison.Ordinal) &&
                window.Library.History.Single(visit => visit.Url == "https://imported-visit.example/") is
                    { Title: "Fixture visit", Count: 5 } &&
                window.Library.History.All(visit => visit.Url != "https://hidden-visit.example/"),
                "General imports history from the same profile, preserving counts and skipping hidden visits.");
            Check(note.Text.Contains("bookmark added", StringComparison.Ordinal) &&
                window.Library.Bookmarks.Any(item => item.Url == "https://imported-mark.example/") &&
                window.Library.Bookmarks.All(item => item.Url != "https://second-profile.example/") &&
                window.ActiveProfileSpace.Tabs.Single(tab => tab.Url == "https://imported-tab.example/") is { Awake: false } &&
                window.Active?.Url == Address.Settings,
                "The General entry point imports only the selected profile's bookmarks and asleep tab into the active space.");

            var previous = VisualChildren(dialog).OfType<TextBlock>().Single(item =>
                AutomationProperties.GetAutomationId(item) == "PreviousBrowserImport");
            Check(previous.IsVisible && previous.Text.Contains("1 bookmark, 1 place and 1 open tab, "),
                "The importer shows dated totals for the source that just finished. " + previous.Text);
            tabs.IsChecked = false;
            replace.IsChecked = true;
            profiles.SelectedIndex = 1;
            Check(replace.IsChecked == false && !replace.IsEnabled, "Changing source profile clears the replacement choice.");
            await BringAndWait("1 bookmark added");
            window.Library.AddBookmark("Manual", "https://manual.example/");
            File.WriteAllText(otherMarks, "broken");
            File.WriteAllText(Path.Combine(scratch.Default, "Bookmarks"), """{"roots":{"bookmark_bar":{"children":[]}}}""");
            profiles.SelectedIndex = 2;
            replace.IsChecked = true;
            await BringAndWait("Earlier bookmarks were kept");
            Check(window.Library.Bookmarks.Any(item => item.Url == "https://imported-mark.example/") &&
                window.Library.Bookmarks.Any(item => item.Url == "https://second-profile.example/") &&
                replace.IsChecked == false, "All-profiles replacement preserves the previous import when one profile fails.");

            profiles.SelectedIndex = 0;
            replace.IsChecked = true;
            await BringAndWait("1 earlier bookmark removed");
            Check(window.Library.Bookmarks.Select(item => item.Url).SequenceEqual(["https://second-profile.example/", "https://manual.example/"]) &&
                !replace.IsEnabled, "Replacing a readable empty profile preserves unrelated and manual bookmarks.");

            Check(previous.Text.Contains("1 bookmark, 1 place and 1 open tab, "),
                "Withdrawing one profile's bookmarks leaves other counts and history intact. " + previous.Text);
            var browsers = VisualChildren(dialog).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == "Source browser");
            browsers.SelectedIndex = 1;
            Check(!previous.IsVisible && browsers.SelectedItem is ImportBrowsers.Source { Name: "Safari" } &&
                profiles.Items.Count == 1 && !tabs.IsEnabled && !replace.IsEnabled && import.IsEnabled,
                "A copied Safari profile offers only its own data and cannot replace another browser's bookmarks.");
            await BringAndWait("1 bookmark added");
            Check(window.Library.Bookmarks.Single(item => item.Title == "Saved in Safari").Url == "https://safari-mark.example/" &&
                window.Library.Bookmarks.Count == 3 && replace.IsEnabled,
                "A Safari tree imported through General omits credentials and keeps unrelated bookmarks.");

            async Task BringAndWait(string message)
            {
                import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while (!note.Text.Contains(message, StringComparison.Ordinal)) await Task.Delay(20, token);
            }
        }
        finally
        {
            dialog?.Close();
            window.CloseRequested();
        }
    }

    private sealed class BrowserImportFixtures : IDisposable
    {
        internal const string Bookmarks = """
            {"roots":{"bookmark_bar":{"children":[{"type":"url","name":"Fixture bookmark","url":"https://imported-mark.example/"}]}}}
            """;

        private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("Search-browser-import-");
        internal string Root => scratch.FullName;
        internal string Browser => Path.Combine(Root, "browser");
        internal string Default => Path.Combine(Browser, "Default");

        internal BrowserImportFixtures()
        {
            Directory.CreateDirectory(Path.Combine(Default, "Sessions"));
            File.WriteAllText(Path.Combine(Default, "Bookmarks"), Bookmarks);
        }

        internal static byte[] Frame(byte id, Action<BinaryWriter> payload)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write((ushort)0);
            writer.Write(id);
            payload(writer);
            stream.Position = 0;
            writer.Write((ushort)(stream.Length - sizeof(ushort)));
            return stream.ToArray();
        }

        internal static byte[] Command(byte id, params int[] data) =>
            Frame(id, writer => { foreach (var value in data) writer.Write(value); });

        internal static byte[] Window(int window, int tab) => Command(0, window, tab);

        internal static byte[] Navigation(int tab, int index, string url, string title = "") => Frame(6, writer =>
        {
            writer.Write(0);
            writer.Write(tab);
            writer.Write(index);
            Text(writer, url, wide: false);
            Text(writer, title, wide: true);
        });

        internal static byte[] Group(int tab, ulong id, bool? grouped = true) => Frame(25, writer =>
        {
            writer.Write(tab);
            writer.Write(0);
            writer.Write(id);
            writer.Write(9UL);
            if (grouped is bool flag) writer.Write(flag);
        });

        internal static byte[] Metadata(ulong id, string name, bool? collapsed) => Frame(27, writer =>
        {
            writer.Write(0);
            writer.Write(id);
            writer.Write(9UL);
            Text(writer, name, wide: true);
            writer.Write(0);
            if (collapsed.HasValue) writer.Write(collapsed.Value ? 1 : 0);
        });

        internal static byte[] Session(params byte[][] frames) =>
            [.. "SNSS"u8, 1, 0, 0, 0, .. frames.SelectMany(frame => frame)];

        private static void Text(BinaryWriter writer, string value, bool wide)
        {
            var bytes = (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(value);
            writer.Write(wide ? value.Length : bytes.Length);
            writer.Write(bytes);
            for (var padding = (4 - bytes.Length % 4) % 4; padding > 0; padding--) writer.Write((byte)0);
        }

        public void Dispose() => scratch.Delete(recursive: true);
    }
}
