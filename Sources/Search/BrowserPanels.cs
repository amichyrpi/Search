using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Markup;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

internal enum LibraryPage { Bookmarks, History, Downloads }

internal sealed partial class BrowserWindow
{
    private LibraryPage? libraryPanel;
    private readonly Dictionary<string, Task<CoreWebView2Controller>> settingsProfiles = new(StringComparer.Ordinal);

    internal TabPage OpenPopup(TabPage opener, Uri link, string runtimeProfile, bool foreground)
    {
        var tab = browser.Space.Tabs.Contains(opener.Tab)
            ? browser.OpenLink(opener.Tab, link, controlClick: false, foreground)
            : browser.Open(link.AbsoluteUri, opener.Tab.Private, select: foreground);
        var target = new TabPage(this, app, tab, opener.Profile, popup: true, inheritedProfile: runtimeProfile);
        tab.Waiting = false;
        web.Add(tab.Id, target);
        Draw();
        if (!foreground) AnnounceBehind(tab);
        app.Dirty();
        return target;
    }

    internal void PageAskedToClose(TabPage target)
    {
        if (target.IsPeek) { RemovePeek(target); DrawChrome(); }
        else if (browser.Space.Tabs.Contains(target.Tab)) CloseTab(target.Tab, true);
    }

    private DockPanel SidePanel()
    {
        var panel = new DockPanel();
        Design.Use(panel, Panel.BackgroundProperty, "Ground");
        return panel;
    }

    private void ShowAccessory(FrameworkElement content, double width = 315)
    {
        CloseWebPanel();
        CloseExtensionPanel();
        accessory.Children.Clear();
        accessory.Width = width;
        var card = new Border
        {
            Child = content, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Margin = new Thickness(5, 7, 7, 7)
        };
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        accessory.Children.Add(card);
    }

    internal void ShowLibrary(LibraryPage kind)
    {
        if (PrivateWindow) { app.RegularWindow(CurrentProfile).ShowLibrary(kind); return; }
        if (kind == LibraryPage.Downloads) { ShowDownloads(); return; }
        if (TakeBySpacesSpread(kind == LibraryPage.History ? SpreadPlace.History : SpreadPlace.Bookmarks)) return;
        if (kind == LibraryPage.History) { OpenHistoryTab(); return; }
        OpenBookmarksTab();
    }

    private DockPanel BuildLibraryPanel(LibraryPage kind, Action dismiss)
    {
        if (kind == LibraryPage.Bookmarks) return BuildBookmarksPanel(dismiss);
        var panel = SidePanel();
        Design.LibraryHeader(panel, "History", dismiss);
        ShowHistoryPanel(panel);
        return panel;
    }

    internal void ImportBookmarks() => ReadBookmarks(replace: false);
    internal void ReplaceBookmarksFromFile() => ReadBookmarks(replace: true);

    private CancellationTokenSource? bookmarkRead;

    internal void ImportBookmarkFolder() => ReadBookmarks(replace: false, folder: true);

    private async void ReadBookmarks(bool replace, bool folder = false)
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ReadBookmarks(replace, folder); return; }
        if (bookmarkRead != null) { Status("A bookmark import is already running."); return; }
        var library = Library;
        var archive = new BookmarksExport(app.DataPath, CurrentProfile);
        string path;
        if (folder)
        {
            var directory = new OpenFolderDialog
            {
                Title = "Choose a bookmarks export folder", InitialDirectory = app.Fetches.FolderFor(this)
            };
            if (directory.ShowDialog(this) != true) return;
            path = directory.FolderName;
        }
        else
        {
            var dialog = new OpenFileDialog
            {
                Title = replace ? "Replace bookmarks from file" : "Import bookmarks",
                InitialDirectory = app.Fetches.FolderFor(this),
                Filter = replace ? "Bookmarks HTML|*.html;*.htm" : "Bookmarks HTML or Safari ZIP|*.html;*.htm;*.zip"
            };
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FileName;
        }
        if (closed || Library != library) return;
        using var request = new CancellationTokenSource();
        try
        {
            var progress = new ProgressBar { Height = 4, Margin = new Thickness(0, 12, 0, 12), IsIndeterminate = true };
            var box = new StackPanel { Margin = new Thickness(9) };
            box.Children.Add(Design.Text("Reading bookmarks…", "Ink", 16));
            box.Children.Add(progress);
            box.Children.Add(Design.Button("Cancel", "Cancel bookmark import", DismissOverlay));
            ShowCard(box);
            bookmarkRead = request;
            var last = -1;
            void Progress(int position, int total)
            {
                var percent = (int)(100L * position / Math.Max(1, total));
                if (percent == last) return;
                last = percent;
                Dispatcher.BeginInvoke(() =>
                {
                    if (bookmarkRead != request) return;
                    progress.IsIndeterminate = false;
                    progress.Value = percent;
                });
            }
            var incoming = await Task.Run(() => BookmarksExport.Read(path, request.Token, Progress, htmlOnly: replace), request.Token);
            if (request.IsCancellationRequested || closed || Library != library) return;
            bookmarkRead = null;
            DismissOverlay();
            if (incoming.Roots.Count == 0)
            {
                Status("No bookmarks or folders to import." +
                    (incoming.Dropped == 0 ? "" : $" {incoming.Dropped:N0} links skipped."));
                return;
            }
            if (replace && (library.Bookmarks.Count > 0 || library.BookmarkFolders.Count > 0))
            {
                var name = BookmarkProfileLabel();
                var current = BookmarkCount(library.Bookmarks.Count);
                var kept = name == null ? $"your {current}" : $"the {current} in {name}";
                if (MessageBox.Show(this, $"Replace {kept} with {BookmarkCount(incoming.Count)} from the file?\n\n" +
                    BookmarksExport.ReplacingDetail(incoming.Dropped), "Replace bookmarks", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            }
            if (closed || Library != library) return;
            var count = replace ? archive.Replace(library, incoming) : library.MergeBookmarks(incoming.Roots, incoming.Source);
            BookmarksChanged();
            Status($"{BookmarkCount(count)} imported." + (incoming.Dropped == 0 ? "" : $" {incoming.Dropped:N0} links skipped."));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (BookmarkFileError(error)) { if (!closed && !request.IsCancellationRequested) Status(error.Message); }
        finally
        {
            if (bookmarkRead == request)
            {
                bookmarkRead = null;
                if (!closed) DismissOverlay();
            }
        }
    }

    private static bool BookmarkFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or ArgumentException or FormatException or NotSupportedException or System.Text.Json.JsonException;

    private void BookmarkRecovery(FrameworkElement anchor)
    {
        var library = Library;
        var archive = new BookmarksExport(app.DataPath, CurrentProfile);
        try
        {
            var copies = archive.Copies();
            var items = new List<(string, Action?)> { ("Replace from file…", () => ReadBookmarks(replace: true)) };
            if (copies.Count > 0)
            {
                items.Add(("", null));
                foreach (var copy in copies)
                    items.Add(($"Restore {copy.SavedAt.LocalDateTime:G}", () => Restore(copy)));
            }
            Design.ShowMenu(anchor, Design.Menu(items));
        }
        catch (Exception error) when (BookmarkFileError(error)) { Status(error.Message); }

        void Restore(BookmarksExport.Copy copy)
        {
            if (Library != library || MessageBox.Show(this,
                $"Restore bookmarks from {copy.SavedAt.LocalDateTime:G}? Search will save a copy of the current list first.",
                "Restore bookmarks", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
                != MessageBoxResult.OK || Library != library) return;
            try
            {
                var count = archive.Restore(library, copy);
                BookmarksChanged();
                Status($"{count:N0} bookmarks restored.");
            }
            catch (Exception error) when (BookmarkFileError(error)) { Status(error.Message); }
        }
    }

    internal void ExportBookmarks()
    {
        if (PrivateWindow || Transient) { app.RegularWindow(CurrentProfile).ExportBookmarks(); return; }
        var library = Library;
        var name = BookmarkProfileLabel();
        var dialog = new SaveFileDialog
        {
            Title = "Export Bookmarks", Filter = "Bookmarks HTML|*.html", InitialDirectory = app.Fetches.FolderFor(this),
            FileName = BookmarksExport.FileName(name ?? "", name != null), DefaultExt = ".html"
        };
        if (dialog.ShowDialog(this) != true) return;
        try { Status($"{BookmarkCount(BookmarksExport.Write(library, dialog.FileName))} exported."); }
        catch (Exception error) when (BookmarkFileError(error)) { Status(error.Message); }
    }

    private string? BookmarkProfileLabel() => app.ManagedProfileSpaces().Any(space => App.ProfileName(space.Profile) != CurrentProfile)
        ? AddressProfileName(CurrentProfile, browser.Space.Name) : null;

    private Tab? pendingSiteInformation;

    private Button? SiteInformationTile(Tab tab) =>
        tab.SharedPinKey is { } key && shortcutRows.GetValueOrDefault(key) is Button { IsVisible: true } shared
            ? shared : VisibleTabButton(tab);

    private void ShowSiteInformation(Tab tab)
    {
        if (closed || !browser.Space.Tabs.Contains(tab) || !Address.IsBookmark(tab.Url)) return;
        DismissOverlay();
        if (peek != null) ClosePeek();
        Select(tab, focus: false);
        if (ActivePage is not { } target || target.Tab != tab) return;
        // Sleeping and restored pins do not yet have a document. Keep the
        // request with this tab until WebView2 supplies the actual origin.
        pendingSiteInformation = tab;
        PresentSiteInformation(target);
    }

    private void PresentSiteInformation(TabPage target)
    {
        if (target.Source is not { Scheme: "https" or "http" }) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (pendingSiteInformation != target.Tab) return;
            pendingSiteInformation = null;
            if (closed || target.IsDisposed || target != (peek ?? ActivePage) ||
                target.Source is not { Scheme: "https" or "http" }) return;
            UpdateLayout();
            var tab = target.Tab;
            if (RenameRow(tab) != null && !icons && !OpeningIcons) EditTabAddress(tab);
            else ShowSiteCard(SiteInformationTile(tab) ?? PaneAddressAnchor ?? addressAnchor);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ShowSiteCard() => ShowSiteCard(PaneAddressAnchor ?? addressAnchor);

    private void ShowSiteCard(FrameworkElement? anchor) =>
        ShowSiteCard(anchor, anchor is RestingAddressButton { CardAtEnd: true });

    internal static Rect SiteCardPlacement(Size size, Rect anchor, Rect work, bool trailing)
    {
        const double inset = 8, gap = 12;
        var left = work.Left + inset;
        var right = work.Right - inset;
        var top = work.Top + inset;
        var bottom = work.Bottom - inset;
        var width = Math.Min(size.Width, right - left);
        var x = trailing ? anchor.Right - width : anchor.Left - gap;
        var below = Math.Clamp(anchor.Bottom + gap, top, bottom);
        var above = Math.Clamp(anchor.Top - gap, top, bottom);
        var belowRoom = bottom - below;
        var aboveRoom = above - top;
        var flip = size.Height > belowRoom && aboveRoom > belowRoom;
        var height = Math.Min(size.Height, flip ? aboveRoom : belowRoom);
        return new Rect(Math.Clamp(x, left, right - width), flip ? above - height : below, width, height);
    }

    private void FollowSiteCard(Border card, FrameworkElement anchor, double width, bool trailing)
    {
        var target = peek ?? ActivePage;
        var tile = target != null && SiteInformationTile(target.Tab) == anchor;
        var lastSpot = Rect.Empty;
        var lastRoom = Rect.Empty;
        void Follow(object? sender, EventArgs args)
        {
            if (!card.IsDescendantOf(overlay)) return;
            if (target != (peek ?? ActivePage)) { DismissOverlay(); return; }
            if (!anchor.IsDescendantOf(root))
            {
                var current = tile && target != null ? SiteInformationTile(target.Tab) :
                    anchor is RestingAddressButton ? PaneAddressAnchor ?? addressAnchor : null;
                if (current == null || !current.IsDescendantOf(root)) { DismissOverlay(); return; }
                anchor = current;
                trailing = current is RestingAddressButton { CardAtEnd: true };
            }
            var spot = new Rect(anchor.TranslatePoint(new Point(), root), anchor.RenderSize);
            var room = SiteCardWorkArea(anchor);
            if (room.Width <= 16 || room.Height <= 16 || (spot == lastSpot && room == lastRoom)) return;
            lastSpot = spot;
            lastRoom = room;
            card.Width = Math.Min(width, room.Width - 16);
            card.MaxHeight = room.Height - 16;
            card.Margin = new Thickness();
            card.Measure(new Size(card.Width, card.MaxHeight));
            var frame = SiteCardPlacement(card.DesiredSize, spot, room, trailing);
            card.MaxHeight = frame.Height;
            card.Margin = new Thickness(frame.Left, frame.Top, 0, 0);
        }
        card.Loaded += (_, _) =>
        {
            LocationChanged += Follow;
            card.LayoutUpdated += Follow;
            Follow(null, EventArgs.Empty);
        };
        card.Unloaded += (_, _) =>
        {
            LocationChanged -= Follow;
            card.LayoutUpdated -= Follow;
        };
        Follow(null, EventArgs.Empty);
    }

    private Rect SiteCardWorkArea(FrameworkElement anchor)
    {
        var point = anchor.PointToScreen(new Point(anchor.ActualWidth / 2, anchor.ActualHeight / 2));
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)point.X, (int)point.Y));
        var work = screen.WorkingArea;
        var room = new Rect(root.PointFromScreen(new Point(work.Left, work.Top)),
            root.PointFromScreen(new Point(work.Right, work.Bottom)));
        room.Intersect(new Rect(root.RenderSize));
        return room;
    }

    private void ShowSiteCard(FrameworkElement? anchor, bool trailing)
    {
        if ((peek ?? ActivePage) is not { Source: { } uri } target || uri.Scheme is not ("http" or "https")) return;
        DismissOverlay();
        ShowCard(SiteCardContents(target, uri, () => anchor, trailing), anchor, 320, trailing: trailing, padding: 0);
    }

    private ScrollViewer SiteCardContents(TabPage target, Uri uri, Func<FrameworkElement?> anchor, bool trailing)
    {
        var site = Site(target, uri);
        var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 5), UseLayoutRounding = true };
        var host = uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.IdnHost[4..] : uri.IdnHost;
        var url = Design.Text(host, "Ink", 13);
        url.FontWeight = FontWeights.SemiBold;
        url.ToolTip = uri.AbsoluteUri;
        url.Margin = new Thickness(SiteCardMenu.TextInset, 0, SiteCardMenu.TextInset, 0);
        url.Height = SiteCardMenu.RowHeight;
        panel.Children.Add(url);
        panel.Children.Add(SiteCardMenu.Command(target.Connection(uri).Title,
            () => ShowConnection(target, uri, anchor(), trailing), "›"));
        void Command(string title, Action invoke, string? id = null)
        {
            panel.Children.Add(SiteCardMenu.Command(title, () => Run(invoke), id is null ? "" : SiteCardShortcut(id)));
        }

        void Run(Action invoke)
        {
            DismissOverlay();
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!target.IsDisposed && target.Source == uri && target == (peek ?? ActivePage)) invoke();
            });
        }

        Command("Copy Address", () => CopyAddress(uri.AbsoluteUri), "copy");
        if (ShareAddress(target.Tab) != null) Command("Share…", () => ShareTabs([target.Tab]), "file.share");
        panel.Children.Add(SiteCardMenu.Separator());
        Command("Print…", () => target.Core?.ShowPrintUI(CoreWebView2PrintDialogKind.System), "print");
        AddZoomControls(panel, target, uri);
        var paused = Shield.Paused(Prefs.PausedShieldSites, uri.IdnHost);
        var blocking = !paused && (site?.BlockAds ?? Prefs.Shield);
        SiteCardMenu.AddSwitch(panel, "Block Ads and Trackers", blocking, toggle =>
            {
                if (target.IsDisposed || target.Source?.IdnHost != uri.IdnHost ||
                    Shield.Paused(Prefs.PausedShieldSites, uri.IdnHost) || Site(target, uri, true) is not { } options) return;
                options.BlockAds = toggle.IsChecked == true;
                app.Dirty();
                target.Reload();
            },
            help: paused ? "Shield is paused in Privacy settings." :
                blocking && Shield.MayShowAdWall(uri.IdnHost) ? "This site may ask you to turn off ad blocking. Changing this setting reloads the page." :
                "Turn off here if the site breaks. The page reloads.",
            enabled: !paused);
        AddSharedSignInChoice(panel, target, uri);
        panel.Children.Add(SiteCardMenu.Command("Site Permissions", () =>
        {
            if (!target.IsDisposed && target.Source == uri && target == (peek ?? ActivePage))
                ShowSitePermissions(target, uri, anchor(), trailing);
        }, "›"));
        AddAutoplayChoice(panel, target, uri);
        AddFloatChoice(panel, target, uri);
        if (target.CanDusk)
        {
            SiteCardMenu.AddSwitch(panel, "Darken This Site", target.DuskShown, toggle =>
            {
                if (target.Source == uri && target.CanDusk && toggle.IsChecked != target.DuskShown) target.ToggleDusk();
                else toggle.IsChecked = target.DuskShown;
            }, SiteCardMenu.Shortcut(SiteCardShortcut("view.dusk")));
        }
        AddDeveloperModeChoice(panel, target, uri);
        AddKeepAwake(panel, target);
        panel.Children.Add(SiteCardMenu.Separator());
        Command("Copy clean address", () => CopyAddress(target.Tab.Url, true));
        Command("Hidden elements", ShowHidden);
        AddSiteStyleButton(panel, target, Run);
        if (target.Tab.Popups.Requests.Count > 0)
        {
            panel.Children.Add(SiteCardMenu.Separator());
            PopupChoices(panel, target, siteCard: true);
        }
        var viewport = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        ChromeScrollbars.Use(viewport);
        return viewport;
    }

    private string SiteCardShortcut(string id) =>
        Prefs.Shortcuts.GetValueOrDefault(id, Shortcuts.First(s => s.Id == id).Default);

    private string SiteCardShortcutHelp(string title, string id) =>
        SiteCardShortcut(id) is { Length: > 0 } key ? $"{title} ({key})" : title;

    internal async Task<CoreWebView2Profile?> BrowserProfile()
    {
        if (Active?.Private == true) return null;
        return await StoreProfileAsync(CurrentSignInStore);
    }

    private readonly SearchRequestsWindows searchRequests = new();

    internal SearchFetch SearchRequests(string profile, Func<bool> isCurrent)
    {
        return (target, accept, limit, token) => !Allowed() ? Task.FromResult<SearchResponse?>(null) :
            searchRequests.Get(app.Runtime, new WindowInteropHelper(this).EnsureHandle(), profile,
                target, accept, limit, token, Allowed);

        bool Allowed() => !IsClosed && !app.IsExiting && !app.IsRetiredProfileStore(profile) && isCurrent();
    }

    private async Task<CoreWebView2Profile> StoreProfileAsync(string profile) =>
        (await StoreCoreAsync(profile)).Profile;

    private async Task<CoreWebView2> StoreCoreAsync(string profile)
    {
        if (app.IsRetiredProfileStore(profile)) throw new InvalidOperationException("This profile is being deleted.");
        var existing = web.Values.FirstOrDefault(target => !target.Tab.Private && target.RuntimeProfile == profile && target.Core is not null);
        if (existing?.Core is { } core)
        {
            await app.RestoreSessionSignIn(core, profile);
            return core;
        }
        if (!settingsProfiles.TryGetValue(profile, out var initializer))
            settingsProfiles[profile] = initializer = CreateSettingsProfile(profile);
        try { return (await initializer).CoreWebView2; }
        catch
        {
            if (settingsProfiles.GetValueOrDefault(profile) == initializer) settingsProfiles.Remove(profile);
            throw;
        }
    }

    private async Task<CoreWebView2Controller> CreateSettingsProfile(string profile, bool composition = false)
    {
        var options = app.Runtime.CreateCoreWebView2ControllerOptions();
        options.ProfileName = profile;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var controller = composition
            ? await app.Runtime.CreateCoreWebView2CompositionControllerAsync(handle, options)
            : await app.Runtime.CreateCoreWebView2ControllerAsync(handle, options);
        if (closed)
        {
            controller.Close();
            throw new InvalidOperationException("The Search window was closed.");
        }
        controller.IsVisible = false;
        Tracking.Apply(controller.CoreWebView2.Profile, Prefs);
        await app.RestoreSessionSignIn(controller.CoreWebView2, profile);
        return controller;
    }

    internal async Task ClearSiteData()
    {
        if (await BrowserProfile() is not { } profile) return;
        await app.ClearSessionSignIn(profile, CoreWebView2BrowsingDataKinds.AllSite | CoreWebView2BrowsingDataKinds.DiskCache);
        Status("Site data and cache cleared.");
    }

    internal async Task ClearPermissions()
    {
        if (await BrowserProfile() is not { } profile) return;
        foreach (var setting in await profile.GetNonDefaultPermissionSettingsAsync())
            await profile.SetPermissionStateAsync(setting.PermissionKind, setting.PermissionOrigin, CoreWebView2PermissionState.Default);
        Status("Site permissions cleared.");
    }
}

internal static class SiteCardMenu
{
    internal const double RowHeight = 24;
    internal const double TextInset = 16;
    private const double HighlightInset = 4;

    private static readonly Lazy<ControlTemplate> ButtonTemplate = new(() => (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="Button"
          xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border x:Name="Surface" Background="Transparent" CornerRadius="6">
            <ContentPresenter Margin="{TemplateBinding Padding}"
              HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}" VerticalAlignment="Center" />
          </Border>
          <ControlTemplate.Triggers>
            <MultiTrigger>
              <MultiTrigger.Conditions>
                <Condition Property="IsMouseOver" Value="True" />
                <Condition Property="IsEnabled" Value="True" />
              </MultiTrigger.Conditions>
              <Setter TargetName="Surface" Property="Background" Value="{DynamicResource Hover}" />
            </MultiTrigger>
            <Trigger Property="IsEnabled" Value="False">
              <Setter TargetName="Surface" Property="Opacity" Value=".55" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """));

    internal static DockPanel Row(string title, string brush = "Ink", FrameworkElement? trailing = null)
    {
        var row = new DockPanel { Height = RowHeight, Margin = new Thickness(TextInset, 0, TextInset, 0) };
        if (trailing is not null) AddTrailing(row, trailing);
        row.Children.Add(Design.Text(title, brush));
        return row;
    }

    internal static CheckBox AddSwitch(Panel panel, string title, bool on, Action<CheckBox> change, FrameworkElement? hint = null,
        string? help = null, bool enabled = true)
    {
        var toggle = Design.Toggle(title, on);
        toggle.IsEnabled = enabled;
        var row = Row(title, enabled ? "Ink" : "Muted", toggle);
        if (hint is not null)
        {
            hint.Margin = new Thickness(8, 0, 8, 0);
            DockPanel.SetDock(hint, Dock.Right);
            row.Children.Insert(1, hint);
        }
        if (help is not null)
        {
            row.ToolTip = toggle.ToolTip = help;
            ToolTipService.SetShowOnDisabled(toggle, true);
            AutomationProperties.SetHelpText(toggle, help);
        }
        toggle.Checked += Changed;
        toggle.Unchecked += Changed;
        panel.Children.Add(row);
        return toggle;

        void Changed(object sender, RoutedEventArgs args) => change(toggle);
    }

    internal static TextBlock? Shortcut(string key) => key.Length == 0 ? null : Design.Text(key, "Muted");

    internal static Button Command(string title, Action run, string key = "")
    {
        var row = new DockPanel();
        if (key.Length > 0)
        {
            var hint = Label(key);
            hint.Margin = new Thickness(12, 0, 0, 0);
            if (!SystemParameters.HighContrast) hint.Opacity = .72;
            AddTrailing(row, hint);
        }
        row.Children.Add(Label(title));
        var button = MakeButton(row, title, run);
        button.Height = RowHeight;
        button.Margin = new Thickness(HighlightInset, 0, HighlightInset, 0);
        button.Padding = new Thickness(TextInset - HighlightInset, 0, TextInset - HighlightInset, 0);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    internal static Button ZoomStep(string label, string help, Action run, bool reset)
    {
        var text = Label(label);
        if (reset) Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        else text.FontWeight = FontWeights.SemiBold;
        var button = MakeButton(text, help, run);
        button.Width = reset ? 44 : 22;
        button.Height = 18;
        return button;
    }

    internal static FrameworkElement Separator()
    {
        var rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center };
        Design.Use(rule, Border.BackgroundProperty, "Hairline");
        return new Grid { Height = 11, Margin = new Thickness(15, 0, 15, 0), Children = { rule } };
    }

    private static Button MakeButton(object content, string label, Action run)
    {
        var button = Design.Button(content, label, run);
        button.Template = ButtonTemplate.Value;
        button.MinHeight = 0;
        button.Padding = new Thickness(0);
        return button;
    }

    private static TextBlock Label(string title)
    {
        var text = Design.Text(title);
        text.ClearValue(TextBlock.ForegroundProperty);
        return text;
    }

    private static void AddTrailing(DockPanel row, FrameworkElement element)
    {
        DockPanel.SetDock(element, Dock.Right);
        row.Children.Add(element);
    }
}
