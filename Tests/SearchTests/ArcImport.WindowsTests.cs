using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseArcImport(App app, CancellationToken token)
    {
        var fixture = Path.Combine(app.DataPath, "Arc");
        var userData = Directory.CreateDirectory(Path.Combine(fixture, "User Data"));
        File.WriteAllText(Path.Combine(userData.FullName, "Local State"), """
            {"profile":{"last_used":"Profile 2","info_cache":{"Default":{"name":"Personal Arc"},"Profile 2":{"name":"Team"},
                "Profile 3":{"name":"Browsing Only"}}}}
            """);
        var articleUrl = new Uri("https://article.example/");
        var teamIcon = Color.FromRgb(37, 132, 205);
        WriteArcFavicon(Path.Combine(userData.FullName, "Default"), articleUrl, Colors.OrangeRed);
        WriteArcFavicon(Path.Combine(userData.FullName, "Profile 2"), articleUrl, teamIcon);
        var chromiumOnly = Directory.CreateDirectory(Path.Combine(userData.FullName, "Profile 3"));
        File.WriteAllText(Path.Combine(chromiumOnly.FullName, "History"), "synthetic");
        File.WriteAllText(Path.Combine(fixture, "StorableSidebar.json"), """
            {"sidebar":{"containers":[{"spaces":[
              {"title":"Home","containerIDs":["pinned","home"]},
              {"title":"Office","profile":{"custom":{"directoryBasename":"Profile 2"}},"newContainerIDs":[{"pinned":{}},"work"]}],
              "topAppsContainerIDs":[{"custom":{"_0":{"directoryBasename":"Profile 2"}}},"favorites",
                {"custom":{"directoryBasename":"Profile 4"}},"orphan"],
              "items":[{"id":"home","childrenIds":["home-page"]},{"id":"work","childrenIds":["folder"]},
                {"id":"folder","title":"Reading","data":{"list":{}},"childrenIds":["article"]},
                {"id":"favorites","childrenIds":["favorite"]},{"id":"orphan","childrenIds":["extra"]},
                {"id":"home-page","data":{"tab":{"savedURL":"https://home.example/"}}},
                {"id":"article","data":{"tab":{"savedURL":"https://article.example/"}}},
                {"id":"favorite","data":{"tab":{"savedURL":"https://favorite.example/"}}},
                {"id":"extra","data":{"tab":{"savedURL":"https://extra.example/"}}}]}]}}
            """);
        var prefs = app.Prefs;
        var before = (prefs.UsesSpaces, prefs.ListPins, prefs.PinFolders, prefs.FloatingNewTab);
        var setupApplied = false;
        var window = app.OpenWindow(new WindowSession { Width = 1200, Height = 680 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.UsesSpaces = true;
            prefs.ListPins = prefs.PinFolders = prefs.FloatingNewTab = false;
            var original = window.SpaceRows.Select(space => space.Id).ToArray();
            await OpenPreview();
            Check(Profile().SelectedItem is ComboBoxItem { Content: "Most recent: Team" }, "Arc preselects the most recent named profile.");
            Check(Control<Button>(Dialog()!, "Choose Arc sidebar file").IsEnabled, "Arc preview lets the user choose a different sidebar file.");
            Select("Browsing Only");
            await Until(() => Summary() == "No spaces or pins were found for this selection.", "A Chromium-only profile has an empty sidebar preview.");
            Check(!Control<Button>(Dialog()!, "Bring them in").IsEnabled, "An empty sidebar selection cannot be imported.");
            Select("All profiles");
            await Until(() => Summary() == "2 spaces, 4 pinned", "Arc preview counts the favorites that land across All profiles.");
            Click(Control<Button>(Dialog()!, "Cancel"));
            await Idle(window, token);
            Check(original.SequenceEqual(window.SpaceRows.Select(space => space.Id)) && !prefs.ListPins && !prefs.PinFolders,
                "Cancel closes the preview without importing spaces or changing preferences.");

            await OpenPreview();
            Select("Personal Arc");
            await Until(() => Summary() == "1 space, 1 pinned", "Arc preview updates the counts for a different profile.");
            Select("Most recent: Team");
            await Until(() => Summary() == "1 space, 2 pinned", "Arc preview returns to the selected team's counts.");
            Click(Control<Button>(Dialog()!, "Turn on pinned rows"));
            Click(Control<Button>(Dialog()!, "Turn on folders"));
            var importingLibrary = window.Library;
            Click(Control<Button>(Dialog()!, "Bring them in"));
            await Until(() => Summary() == "Imported 1 new space, 2 pins and 0 pinned tabs.", "Arc keeps the import result in the dialog.");
            Check(importingLibrary.LastImport("Arc") is { Spaces: 1, Pins: 2 },
                "The profile that requested the Arc import retains the totals after the active space changes.");
            var office = window.SpaceRows.Single(space => space.Name == "Office");
            Check(window.SpaceRows.All(space => space.Name != "Home") && office.Profile != "Default" &&
                app.Library(office.Profile).ProfileLabel == "Team", "Confirmation imports only the selected source profile into its namesake Search profile.");
            var teamLibrary = app.Library(office.Profile);
            Check(Midpoint(app.TileIcons.Cached(office.Profile, articleUrl, teamLibrary)) == teamIcon &&
                app.TileIcons.Cached("Default", articleUrl, app.Library("Default")) is null,
                "The Arc import adopts the selected profile's favicon without lending it to another Search profile.");
            var persisted = new Store(Path.Combine(fixture, "search-cache-fixture"));
            persisted.Write("library", teamLibrary);
            var reloaded = persisted.Read("library", () => new Library());
            Check(Midpoint(new Favicons().Cached(office.Profile, articleUrl, reloaded)) == teamIcon,
                "The imported favicon survives a library read and a new browser icon cache.");
            Check(prefs.ListPins && prefs.PinFolders && office.Groups.Single() is { Name: "Reading", PinFolder: true } folder &&
                office.Tabs.Any(tab => tab.Url == "https://article.example/" && tab.PinnedAsRow && tab.GroupId == folder.Id) &&
                office.Tabs.Any(tab => tab.Url == "https://favorite.example/" && tab.Pinned && !tab.PinnedAsRow),
                "Arc preview's folder option keeps folder rows and Arc favorites keep their pin tiles.");
            Click(Control<Button>(Dialog()!, "Set Up Like Arc"));
            setupApplied = true;
            Check(prefs.LooksLikeArc() && prefs.FloatingNewTab && VisualChildren(Dialog()!).OfType<TextBlock>()
                .Any(label => label.Text.StartsWith("Turned on ", StringComparison.Ordinal)),
                "The import result offers the shared Arc setup and lists the changes it made.");
            Click(Control<Button>(Dialog()!, "Undo Arc setup"));
            Check(!prefs.LooksLikeArc() && !prefs.FloatingNewTab && prefs.ListPins && prefs.PinFolders && window.SpaceRows.Contains(office),
                "Undo restores pre-setup preferences and keeps the imported spaces and pins.");
            setupApplied = false;
            Click(Control<Button>(Dialog()!, "Done"));
            await Idle(window, token);
            Check(Dialog() == null, "Done closes the Arc import result.");
        }
        finally
        {
            Dialog()?.Close();
            window.CloseRequested();
            if (setupApplied) prefs.UndoArc();
            (prefs.UsesSpaces, prefs.ListPins, prefs.PinFolders, prefs.FloatingNewTab) = before;
            app.PreferencesChanged();
        }

        async Task OpenPreview()
        {
            window.ShowSettingsCategory("Spaces & Pins");
            await Idle(window, token);
            var button = Control<Button>(window, "Import Arc sidebar");
            // The Settings click opens a modal dialog whose dispatcher keeps servicing the test.
            _ = window.Dispatcher.InvokeAsync(() => Click(button));
            await Until(() => Summary() == "1 space, 2 pinned", "Spaces & Pins opens a populated Arc preview from the installed sidebar.");
        }

        Window? Dialog() => Application.Current.Windows.OfType<Window>()
            .SingleOrDefault(dialog => dialog.Owner == window && dialog.Title == "Import Arc sidebar");
        string? Summary() => Dialog() is { } dialog ? VisualChildren(dialog).OfType<TextBlock>()
            .Single(label => AutomationProperties.GetAutomationId(label) == "ArcImportSummary").Text : null;
        ComboBox Profile() => Control<ComboBox>(Dialog()!, "Arc profile");
        void Select(string name)
        {
            var profile = Profile();
            profile.SelectedItem = profile.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Content, name));
        }

        static T Control<T>(DependencyObject owner, string name) where T : FrameworkElement => VisualChildren(owner).OfType<T>()
            .Single(control => AutomationProperties.GetName(control) == name);
        static void Click(Button button)
        {
            Check(button.IsEnabled && button.IsVisible, $"{AutomationProperties.GetName(button)} is available.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        async Task Until(Func<bool> ready, string assertion)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready() && timer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(25, token);
            Check(ready(), assertion);
        }
    }
    private static Color? Midpoint(ImageSource? image)
    {
        if (image is not BitmapSource bitmap) return null;
        var source = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[4];
        source.CopyPixels(new Int32Rect(source.PixelWidth / 2, source.PixelHeight / 2, 1, 1), pixels, 4, 0);
        return Color.FromArgb(pixels[3], pixels[2], pixels[1], pixels[0]);
    }

    private static void WriteArcFavicon(string profile, Uri page, Color color)
    {
        Directory.CreateDirectory(profile);
        var pixels = Enumerable.Repeat(new[] { color.B, color.G, color.R, color.A }, 32 * 32).SelectMany(pixel => pixel).ToArray();
        var bitmap = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        const string schema = """
            CREATE TABLE icon_mapping (page_url TEXT, icon_id INTEGER);
            CREATE TABLE favicon_bitmaps (icon_id INTEGER, width INTEGER, height INTEGER, image_data BLOB);
            """;
        var address = page.AbsoluteUri.Replace("'", "''");
        var data = Convert.ToHexString(png.ToArray());
        var opened = OpenArcFixtureDb(Path.Combine(profile, "Favicons"), out var database);
        try
        {
            Check(opened == 0 && WriteArcFixtureDb(database, schema + $"""
                INSERT INTO icon_mapping VALUES ('{address}', 1);
                INSERT INTO favicon_bitmaps VALUES (1, 32, 32, X'{data}');
                """, 0, 0, 0) == 0, "The synthetic Arc favicon database was written.");
        }
        finally { if (database != 0) CloseArcFixtureDb(database); }
    }

    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenArcFixtureDb([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    private static extern int WriteArcFixtureDb(nint database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        nint callback, nint context, nint error);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CloseArcFixtureDb(nint database);

}
