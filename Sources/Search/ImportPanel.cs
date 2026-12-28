using System.Text.Json;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal async void ImportSearchSpaces()
    {
        var picker = new OpenFileDialog { Title = "Import Search spaces", Filter = "Search spaces file|*.json" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var result = await ImportSearchSpacesFrom(picker.FileName);
            if (result is null) return;
            static string Count(int n, string word) => n == 1 ? $"1 {word}" : $"{n:N0} {word}s";
            Status(result.Spaces + result.Pins + result.Tabs == 0 ? "Those spaces were all here already." :
                $"{Count(result.Spaces, "new space")}, {Count(result.Pins, "pin")}, {Count(result.Tabs, "tab")}.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            if (!closed) Status(error.Message);
        }
    }

    internal async Task<ImportSidebars.SpacesResult?> ImportSearchSpacesFrom(string path)
    {
        var profile = CurrentProfile;
        var bundle = await Task.Run(() => SpacesExport.Read(ImportFile.Read(path, SpacesExport.Limit)));
        if (closed) return null;
        if (CurrentProfile != profile) throw new InvalidDataException("The profile changed during import. Choose the file again.");
        return LandImport(() => ImportSidebars.SearchSpaces(bundle, browser.Session, app.OtherSpaces(this), app.Library,
            showSharedPins: true));
    }

    private ImportSidebars.SpacesResult LandImport(Func<ImportSidebars.SpacesResult> apply)
    {
        var before = browser.Space;
        var home = browser.Session.Spaces[0];
        var result = apply();
        if (result.Spaces > 0) Prefs.UsesSpaces = true;
        if (!browser.Session.Spaces.Contains(home))
        {
            foreach (var tab in home.Tabs)
            {
                RemoveDocument(tab);
                if (web.Remove(tab.Id, out var existing)) existing.Dispose();
                tab.Popups.Close();
            }
            app.Fetches.ForgetFolder(home.Id);
        }
        if (result.FirstSpace is { } first && browser.Session.Spaces.Contains(first) &&
            (result.Spaces > 0 || !browser.Session.Spaces.Contains(before)))
            ChangeSpace(first);
        else if (!browser.Session.Spaces.Contains(before))
            ChangeSpace(browser.Space);
        app.SpacesChanged();
        return result;
    }

    internal async void ExportSpaces()
    {
        var picker = new SaveFileDialog
        {
            Title = "Export spaces, pins, folders and open tabs", FileName = "Search Spaces",
            InitialDirectory = app.Fetches.FolderFor(this), AddExtension = true,
            Filter = "Bookmarks file for any browser|*.html|Search spaces file with colors and icons|*.json"
        };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var count = await ExportSpacesTo(picker.FileName);
            if (!closed) Status(count == 1 ? "1 space exported." : $"{count} spaces exported.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!closed) Status("Couldn't save the spaces. " + error.Message);
        }
    }

    internal async Task<int> ExportSpacesTo(string path)
    {
        var bundle = app.GatherSpaces();
        await Task.Run(() =>
        {
            var data = Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? SpacesExport.Json(bundle) : Encoding.UTF8.GetBytes(SpacesExport.Html(bundle));
            var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            try
            {
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    output.Write(data);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        });
        return bundle.Profiles.Sum(profile => profile.Spaces.Count);
    }

    internal void ImportSpaces(bool zen)
    {
        if (zen) ImportSidebar("Choose a Zen session, workspace file or places.sqlite",
            "Zen profile files|*.jsonlz4;*.baklz4;*.json;places.sqlite", path => new(ImportZen.ReadFile(path)));
        else ImportArcSidebar();
    }

    private void ImportArcSidebar()
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ImportArcSidebar(); return; }
        var destinationProfile = CurrentProfile;
        var destinationSpace = browser.Space;
        var localData = app.IsTest ? app.DataPath : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dialog = new ArcImportDialog(this, localData, (sidebar, icons) =>
        {
            if (closed || destinationProfile != CurrentProfile || destinationSpace != browser.Space)
                throw new InvalidDataException("The selected space changed during import. Open the Arc import again.");
            var bySpace = icons.ToLookup(icon => icon.Space);
            var library = Library;
            var result = LandBrowserSidebar(sidebar, (source, target) =>
            {
                var profile = App.ProfileName(target.Profile);
                foreach (var icon in bySpace[source])
                    app.TileIcons.Adopt(profile, icon.Page, app.Library(profile), icon.Bitmap);
            });
            library.NoteImport("Arc", spaces: result.Spaces, pins: result.Pins + result.Tabs);
            app.Dirty();
            return result;
        });
        dialog.ShowDialog();
    }

    private sealed class ArcImportDialog : Window
    {
        private readonly BrowserWindow browser;
        private readonly string localData;
        private readonly Func<ImportSidebars.Sidebar, IReadOnlyList<ImportArc.CachedFavicon>, ImportSidebars.SpacesResult> land;
        private readonly TextBlock summary = Design.Text("", "Ink");
        private readonly TextBlock detail = Design.Text("", "Muted", 12);
        private readonly ComboBox profiles = new()
        {
            Margin = new Thickness(0, 10, 0, 0), MaxDropDownHeight = 260, Visibility = Visibility.Collapsed
        };
        private readonly StackPanel options = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        private readonly Button browse;
        private readonly Button bring;
        private readonly Button cancel;
        private readonly Button rows;
        private readonly Button folders;
        private readonly Button setup;
        private readonly Button undo;
        private string? path;
        private ImportArc.Preview? preview;
        private ImportArc.Selection? selection;
        private bool dismissed;

        internal ArcImportDialog(BrowserWindow browser, string localData,
            Func<ImportSidebars.Sidebar, IReadOnlyList<ImportArc.CachedFavicon>, ImportSidebars.SpacesResult> land)
        {
            this.browser = browser;
            this.localData = localData;
            this.land = land;
            Owner = browser;
            Title = "Import Arc sidebar";
            Width = 480;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Design.Apply(this, browser.Prefs.Look);
            Design.Use(this, BackgroundProperty, "Ground");

            var form = new StackPanel { Margin = new Thickness(18, 12, 18, 16) };
            Content = form;
            summary.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(summary, "ArcImportSummary");
            form.Children.Add(summary);
            SearchPicker.Apply(profiles);
            AutomationProperties.SetName(profiles, "Arc profile");
            form.Children.Add(profiles);
            detail.TextWrapping = TextWrapping.Wrap;
            detail.Margin = new Thickness(0, 6, 0, 0);
            form.Children.Add(detail);

            rows = Design.ActionPill("Turn on pinned rows", "Turn on pinned rows", () =>
            {
                browser.Prefs.ListPins = true;
                browser.app.PreferencesChanged();
                RenderSelection();
            });
            folders = Design.ActionPill("Turn on folders", "Turn on folders", () =>
            {
                browser.Prefs.PinFolders = true;
                browser.app.PreferencesChanged();
                RenderSelection();
            });
            setup = Design.ActionPill("Set Up Like Arc", "Set Up Like Arc", SetUpArc, filled: true);
            undo = Design.ActionPill("Undo", "Undo Arc setup", UndoArcSetup);
            setup.Visibility = undo.Visibility = Visibility.Collapsed;
            options.Children.Add(rows);
            options.Children.Add(folders);
            options.Children.Add(setup);
            options.Children.Add(undo);
            form.Children.Add(options);

            var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            form.Children.Add(buttons);
            browse = Design.ActionPill("Choose file…", "Choose Arc sidebar file", ChooseFile);
            DockPanel.SetDock(browse, Dock.Left);
            buttons.Children.Add(browse);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(actions);
            cancel = Design.ActionPill("Cancel", "Cancel", () => DialogResult = false);
            cancel.IsCancel = true;
            bring = Design.ActionPill("Bring them in", "Bring them in", BringSelected, filled: true);
            bring.IsDefault = true;
            actions.Children.Add(cancel);
            actions.Children.Add(bring);

            Closed += (_, _) => dismissed = true;
            Loaded += async (_, _) => await Load(null);
            profiles.SelectionChanged += async (_, _) =>
            {
                if (preview is { } source && profiles.SelectedItem is ComboBoxItem item)
                    await Count(source, item.Tag as string);
            };
            RenderSelection();
        }

        private void ChooseFile()
        {
            var picker = new OpenFileDialog { Title = "Choose Arc's StorableSidebar.json", Filter = "Arc sidebar JSON|*.json" };
            if (path != null)
            {
                picker.InitialDirectory = Path.GetDirectoryName(path);
                picker.FileName = Path.GetFileName(path);
            }
            if (picker.ShowDialog(this) == true) _ = Load(picker.FileName);
        }

        private async Task Load(string? file)
        {
            SetBusy(true);
            preview = null;
            profiles.Items.Clear();
            profiles.Visibility = Visibility.Collapsed;
            selection = null;
            RenderSelection();
            summary.Text = file == null ? "Looking for Arc's sidebar…" : "Reading Arc's sidebar…";
            try
            {
                var (found, source) = await Task.Run(() =>
                {
                    var candidate = file ?? ImportArc.FindWindowsSidebar(localData);
                    return (candidate, candidate == null ? null : ImportArc.PreviewFile(candidate));
                });
                if (dismissed) return;
                path = found;
                if (source == null)
                {
                    summary.Text = "No Arc sidebar was found. Choose Arc's StorableSidebar.json to preview it.";
                    return;
                }
                foreach (var profile in source.Profiles)
                    profiles.Items.Add(new ComboBoxItem
                    {
                        Tag = profile.Id,
                        Content = profile.Id == source.MostRecent ? $"Most recent: {profile.Name}" : profile.Name
                    });
                profiles.Items.Add(new ComboBoxItem { Content = "All profiles" });
                profiles.SelectedItem = profiles.Items.OfType<ComboBoxItem>()
                    .First(item => Equals(item.Tag, source.DefaultProfile));
                profiles.Visibility = source.Profiles.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                preview = source;
                await Count(source, source.DefaultProfile);
            }
            catch (Exception error) when (CannotReadSidebar(error))
            {
                if (!dismissed) summary.Text = "Couldn't read Arc's sidebar. " + error.Message;
            }
            finally { if (!dismissed) SetBusy(false); }
        }

        private async Task Count(ImportArc.Preview source, string? profile)
        {
            SetBusy(true);
            selection = null;
            RenderSelection();
            summary.Text = "Counting Arc's spaces and pins…";
            try
            {
                var result = await Task.Run(() => source.Select(profile));
                if (dismissed) return;
                selection = result;
                RenderSelection();
            }
            catch (Exception error) when (CannotReadSidebar(error))
            {
                if (!dismissed) summary.Text = "Couldn't read Arc's sidebar. " + error.Message;
            }
            finally { if (!dismissed) SetBusy(false); }
        }

        private void SetBusy(bool busy) => browse.IsEnabled = profiles.IsEnabled = !busy;

        private void RenderSelection()
        {
            bring.IsEnabled = selection is { HasContent: true };
            options.Visibility = Visibility.Collapsed;
            detail.Visibility = Visibility.Collapsed;
            if (selection is not { } current) return;
            if (!current.HasContent)
            {
                summary.Text = "No spaces or pins were found for this selection.";
                return;
            }
            var spaces = current.SpaceCount == 1 ? "1 space" : $"{current.SpaceCount:N0} spaces";
            summary.Text = $"{spaces}, {current.PinnedCount:N0} pinned";
            if (current.PinnedCount == 0) return;
            var prefs = browser.Prefs;
            detail.Text = !prefs.ListPins ? "Favorites become pins, and pinned pages open as sleeping tabs."
                : prefs.PinFolders ? "Favorites become pins, and pinned pages and their folders become pinned rows."
                : "Favorites become pins. Loose pinned pages become rows, and folders become groups of sleeping tabs.";
            if (!prefs.ListPins && prefs.Layout != TabLayout.Sidebar)
                detail.Text += " Pinned rows show when tabs are down the side.";
            detail.Visibility = Visibility.Visible;
            rows.Visibility = prefs.ListPins ? Visibility.Collapsed : Visibility.Visible;
            folders.Visibility = prefs.ListPins && !prefs.PinFolders ? Visibility.Visible : Visibility.Collapsed;
            if (!prefs.ListPins || !prefs.PinFolders) options.Visibility = Visibility.Visible;
        }

        private async void BringSelected()
        {
            if (selection is not { HasContent: true } chosen || preview is not { } source) return;
            selection = null;
            preview = null;
            profiles.Visibility = browse.Visibility = bring.Visibility = Visibility.Collapsed;
            rows.Visibility = folders.Visibility = Visibility.Collapsed;
            bring.IsDefault = false;
            summary.Text = "Bringing in Arc's spaces and pins…";
            cancel.Focus();

            try
            {
                var icons = await Task.Run(() => source.ReadFavicons(chosen));
                if (dismissed) return;
                var result = land(chosen.Sidebar, icons);
                static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n:N0} {noun}s";
                summary.Text = result.Spaces + result.Pins + result.Tabs == 0 ? "Arc's spaces and pins were already here." :
                    $"Imported {Count(result.Spaces, "new space")}, {Count(result.Pins, "pin")} and {Count(result.Tabs, "pinned tab")}.";
                ShowArcSetupOffer();
            }
            catch (Exception error) when (CannotReadSidebar(error))
            {
                if (!dismissed)
                {
                    summary.Text = error.Message;
                    detail.Visibility = options.Visibility = Visibility.Collapsed;
                }
            }
            finally
            {
                if (!dismissed)
                {
                    cancel.IsDefault = true;
                    cancel.Content = Design.Text("Done");
                    cancel.ToolTip = "Done";
                    AutomationProperties.SetName(cancel, "Done");
                }
            }
        }

        private void ShowArcSetupOffer()
        {
            var visibility = browser.Prefs.LooksLikeArc() ? Visibility.Collapsed : Visibility.Visible;
            detail.Text = "Tabs on the left, pinned rows, and Arc's habits too?";
            detail.Visibility = options.Visibility = setup.Visibility = visibility;
            undo.Visibility = Visibility.Collapsed;
        }

        private void SetUpArc()
        {
            var changes = browser.Prefs.SetUpLikeArc();
            if (changes.Count == 0) { ShowArcSetupOffer(); return; }
            browser.app.PreferencesChanged();
            detail.Text = "Turned on " + string.Join(", ", changes) + ".";
            setup.Visibility = Visibility.Collapsed;
            undo.Visibility = browser.Prefs.CanUndoArc() ? Visibility.Visible : Visibility.Collapsed;
            undo.Focus();
        }

        private void UndoArcSetup()
        {
            var spacesWereEnabled = browser.Prefs.UsesSpaces;
            if (browser.Prefs.UndoArc())
            {
                browser.app.ApplySpacesAvailability(spacesWereEnabled);
                browser.app.PreferencesChanged();
            }
            ShowArcSetupOffer();
            setup.Focus();
        }
    }

    internal void ImportArdia() => ImportSidebar("Choose Ardia's session.json", "Ardia session|*.json",
        path => ImportSidebars.Ardia(ImportFile.Read(path)));

    internal void ImportYab() => ImportSidebar("Choose Yab's spaces.json or session.json", "Yab spaces and session|*.json",
        path => ImportSidebars.Yab(path));

    internal void ImportDia() => ImportSidebar("Choose a Dia SQLite export", "Unencrypted Dia SQLite export|*.db;*.sqlite;*.sqlite3",
        ImportSidebars.Dia);

    internal async void ImportBrowserBookmarks()
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ImportBrowserBookmarks(); return; }
        var owner = Library;
        var picker = new OpenFileDialog
        {
            Title = "Choose browser bookmarks",
            Filter = "Browser bookmarks|Bookmarks;Bookmarks.bak;*.json;places.sqlite;*.plist|All files|*.*"
        };
        if (picker.ShowDialog(this) != true) return;
        var path = picker.FileName;
        try
        {
            var imported = await Task.Run(() => ImportFile.BrowserBookmarkTree(path));
            if (closed) return;
            if (owner != Library) throw new InvalidDataException("The selected profile changed during import. Choose the file again.");
            var count = owner.MergeBookmarks(imported);
            if (imported.Count > 0) BookmarksChanged();
            if (refreshBookmarkPanel == null) ShowLibrary(LibraryPage.Bookmarks);
            Status(count == 1 ? "Imported 1 bookmark." : $"Imported {count:N0} bookmarks.");
        }
        catch (Exception error) when (CannotReadSidebar(error))
        {
            if (!closed) Status(error.Message);
        }
    }

    private static bool CannotReadSidebar(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or ArgumentException or NotSupportedException;

    private async void ImportSidebar(string title, string filter, Func<string, ImportSidebars.Sidebar> read)
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ImportSidebar(title, filter, read); return; }
        var picker = new OpenFileDialog { Title = title, Filter = filter };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var profile = CurrentProfile;
            var current = browser.Space;
            var path = picker.FileName;
            var sidebar = await Task.Run(() => read(path));
            if (closed) return;
            if (profile != CurrentProfile || current != browser.Space)
                throw new InvalidDataException("The selected space changed during import. Choose the file again.");
            if (sidebar.Spaces.Count == 0) { Status("No spaces were found in this file."); return; }
            var result = LandBrowserSidebar(sidebar);
            Status(result.Spaces + result.Pins + result.Tabs == 0 ? "Those spaces and tabs were already here." :
                $"Imported {result.Spaces:N0} new spaces, {result.Pins:N0} pins and {result.Tabs:N0} tabs.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or NotSupportedException)
        {
            if (!closed) Status(error.Message);
        }
    }

    private ImportSidebars.SpacesResult LandBrowserSidebar(ImportSidebars.Sidebar sidebar, Action<Workspace?, Workspace>? landed = null) =>
        LandImport(() => ImportSidebars.BrowserSpaces(sidebar, browser.Session, app.OtherSpaces(this), app.Library, Prefs, landed));
}
