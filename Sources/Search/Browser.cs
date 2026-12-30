using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Data;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow : Window
{
    private readonly App app;
    private readonly Browser browser;
    private readonly Grid root = new();
    private readonly WindowCorners windowCorners;
    private readonly Grid startingPages = new() { Visibility = Visibility.Hidden, IsHitTestVisible = false };
    private readonly Grid chrome = new WindowLayer("Browser");
    private readonly DockPanel sidebar = new() { LastChildFill = true };
    private readonly Grid scene = new();
    private readonly DockPanel page = new();
    // Swapping pages should invalidate the page subtree, not all the window
    // controls and sidebar buttons in the enclosing Browser automation group.
    private readonly Grid stage = new WindowLayer("Page area");
    private readonly Grid stageSurface = new();
    private readonly LoadingLine loadingLine = new();
    private readonly Grid accessory = new();
    private readonly CardEdge stageCard = new();
    private readonly DockPanel cardBody = new();
    private readonly Grid overlay = new WindowLayer("Search commands");

    private sealed class WindowLayer : Grid
    {
        internal WindowLayer(string name) => AutomationProperties.SetName(this, name);
        protected override AutomationPeer OnCreateAutomationPeer() => new PanelGroupPeer(this);
    }

    private readonly Grid downloadEdge = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 13, 12)
    };
    private readonly TextBlock behindNotice = Design.Text("Opened in a new tab");
    private readonly Dictionary<Guid, TabPage> web = [];
    private readonly Dictionary<Guid, LocalMarkdownView> documents = [];
    private readonly Dictionary<Guid, SitePreferences> privateSites = [];
    private readonly DispatcherTimer sleepTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer behindTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly DispatcherTimer backgroundChromeTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly HashSet<Tab> backgroundRows = [];
    private long backgroundDue, backgroundRefreshAfter;
    private readonly HashSet<Guid> refreshedRows = [];
    private readonly List<Border> paneBorders = [];
    private readonly ConditionalWeakTable<Tab, WpfSettings> settingsViews = new();
    private WpfSettings? settings => Active is { } tab && Address.InternalRoot(tab.Url) == Address.Settings && settingsViews.TryGetValue(tab, out var view)
        ? view : null;
    private TabPage? peek;
    private bool closed;
    private bool fullScreen;
    private bool little;
    private bool forceClose;
    private bool savingSignInsOnClose;
    private bool finishingSignInClose;
    private bool hiddenRevealed;
    private TextBox? address;
    private bool addressFloating;
    private string? findTerm;

    internal Preferences Prefs => app.Prefs;
    internal bool PrivateWindow => browser.Session.PrivateWindow;
    internal Library Library => app.Library(browser.Space.Profile);
    internal Tab? Active => browser.Active;
    internal bool IsClosed => closed;
    internal bool FocusContentOnLoad { get; set; }
    internal bool AllowExit => forceClose || app.IsExiting;

    internal BrowserWindow(App app, WindowSession session)
    {
        this.app = app;
        FocusContentOnLoad = !app.IsTest;
        browser = new Browser(session, Prefs, app.Library);
        browser.Restore(resetPins: !session.MovingTab);
        browser.SharedPinsChanged += (profile, localSpace, returning) =>
            app.SharedPinsChanged(this, profile, localSpace, returning);
        browser.SharedPinRemoved += ReleasePage;
        browser.SharedPinUsesStore = (space, tab) => !web.TryGetValue(tab.Id, out var page) ||
            page.RuntimeProfile == space.SignInStore(App.ProfileName(space.Profile));
        browser.SharedPinDisplaced += SleepDisplacedSharedPin;
        browser.RefreshSharedPinReuse();
        Title = "Search";
        Icon = IconSource.Window();
        WindowStyle = WindowStyle.None;
        // SceneRoot's minimum for a normal browser. Smaller work areas must still fit the window.
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(640, workArea.Width);
        MinHeight = Math.Min(420, workArea.Height);
        Width = Math.Clamp(session.Width, MinWidth, workArea.Width);
        Height = Math.Clamp(session.Height, MinHeight, workArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        RestoreOneWindowPlacement(session);
        if (session.Maximized) WindowState = WindowState.Maximized;
        windowCorners = new WindowCorners(this, 6);
        FontFamily = Design.SmallText;
        Content = root;
        SourceInitialized += (_, _) =>
        {
            // CenterScreen can choose a narrower monitor than the primary
            // work area. Fit it before the first layout, leaving explicit
            // placements (restored windows, popups and Little) alone.
            if (WindowStartupLocation == WindowStartupLocation.CenterScreen && WindowState == WindowState.Normal)
            {
                var screen = OpenerWorkArea();
                if (Width > screen.Width)
                {
                    MinWidth = Math.Min(MinWidth, screen.Width);
                    Width = screen.Width;
                    Left = screen.Left;
                }
                if (Height > screen.Height)
                {
                    MinHeight = Math.Min(MinHeight, screen.Height);
                    Height = screen.Height;
                    Top = screen.Top;
                }
            }
            WatchGlass();
            FrameRateWindows.Watch(this);
        };
        Design.Use(root, Panel.BackgroundProperty, "Frame");
        Design.Use(this, BackgroundProperty, "Frame");
        Design.Use(this, ForegroundProperty, "Ink");
        root.Children.Add(startingPages);
        root.Children.Add(chrome);
        root.Children.Add(downloadEdge);
        SetupDownloadFlights();
        root.Children.Add(overlay);
        overlay.Visibility = Visibility.Collapsed;
        root.Children.Add(behindNotice);
        behindNotice.HorizontalAlignment = HorizontalAlignment.Left;
        behindNotice.VerticalAlignment = VerticalAlignment.Bottom;
        behindNotice.Margin = new Thickness(15, 5, 15, 13);
        behindNotice.Padding = new Thickness(8, 4, 8, 4);
        behindNotice.Cursor = Cursors.Hand;
        behindNotice.Visibility = Visibility.Collapsed;
        Design.Use(behindNotice, TextBlock.BackgroundProperty, "Ground");
        behindTimer.Tick += (_, _) => HideBehindNotice();
        behindNotice.MouseLeftButtonUp += (_, args) =>
        {
            if (AnnouncedTab == null) return;
            args.Handled = true;
            GoToAnnouncedTab();
        };
        downloadPulse.Tick += (_, _) => UpdateDownloadDoor();
        app.Fetches.Changed += DownloadsChanged;
        Deactivated += (_, _) =>
        {
            RemoveHomeFade();
            if (cyclingRecent) DismissOverlay();
            ClearHints();
            ActivePage?.ReleasePointer();
            CloseDownloadsPopup();
            HideHoverCards();
        };
        PreviewMouseDown += (_, args) =>
        {
            LandHomePreview();
            if (!OnTileControl(args.OriginalSource)) HideHoverCards();
        };
        LocationChanged += (_, _) => HideHoverCards();
        AttachColumnMenu(sidebar, strip: false);
        stageSurface.Children.Add(stage);
        page.SizeChanged += (_, args) => { if (args.WidthChanged) SizeExtensionPanel(); };
        stage.SizeChanged += (_, args) =>
        {
            if (args.WidthChanged && !CancelSplitResize()) RefreshSplitStage();
        };
        cardBody.Children.Add(stageSurface);
        System.Windows.Automation.AutomationProperties.SetAutomationId(stageCard, "PageCard");
        stageCard.Child = cardBody;
        EnableMarkdownDrop();
        loadingLine.SetBinding(Border.CornerRadiusProperty, new Binding(nameof(Border.CornerRadius)) { Source = stageCard });
        stageSurface.Children.Add(loadingLine);
        stageSurface.Children.Add(peekLayer);
        InstallCaptivePortalBar();
        peekLayer.MouseLeftButtonDown += (_, args) =>
        {
            if (args.OriginalSource != peekLayer) return;
            args.Handled = true;
            DismissPeek();
        };
        SetupEdgeColumn();
        SetupSleep();
        SetupFloatingVideo();
        // Include Settings, the tab column and native pages, even if a nested
        // control consumes the wheel before it bubbles back to the window.
        PreviewMouseWheel += (_, _) =>
        {
            app.NoteWheelInput();
            DeferSwitcherPreview();
        };
        sleepTimer.Tick += async (_, _) => await SleepOldTabs();
        backgroundChromeTimer.Tick += (_, _) => FlushBackgroundRows();
        previewWarmup.Tick += (_, _) =>
        {
            previewWarmup.Stop();
            _ = WarmSwitcherPreview();
        };
        Loaded += (_, _) =>
        {
            Draw();
            TidyTitlesRefresh();
            sleepTimer.Start();
            if (!Transient) StartFeedRefresh();
            if (FocusContentOnLoad && !Welcoming && !WebsitePopup && Active is { } opening)
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (closed || !IsActive || Active != opening || EditingChrome || app.GlobalField != null ||
                        opening.Url == Address.Blank && app.HasLaunchTarget) return;
                    FocusSelectedContent();
                });
        };
        StateChanged += (_, _) =>
        {
            if (closed || changingFullScreenFrame) return;
            DrawChrome();
            if (WindowState != WindowState.Minimized)
                foreach (var page in web.Values)
                    page.CheckRestoredViewport();
            app.Dirty();
        };
        SizeChanged += (_, _) => app.Dirty();
        TextInput += TypeInHomeField;
        PreviewKeyDown += (_, args) =>
        {
            ScheduleHints(Keyboard.Modifiers);
            HideHoverCards();
            if (args.Key == Key.Escape && !AddressEditorOpen && (peek ?? ActivePage)?.CancelPageDialog() == true)
            {
                args.Handled = true;
                return;
            }
            if (args.IsRepeat && KeepFullScreenRepeat(args.Key)) { args.Handled = true; return; }
            if (args.IsRepeat && cyclingRecent && IsSwitcherGesture(args.Key == Key.System ? args.SystemKey : args.Key, Keyboard.Modifiers))
            {
                args.Handled = true;
                return;
            }
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            if (args.IsRepeat && args.Key is not (Key.Tab or Key.F3))
            {
                if (CanFloatSidebar && MatchesShortcut(Shortcuts.First(s => s.Id == "view.floatingSidebar"), key, Keyboard.Modifiers))
                    args.Handled = true;
                return;
            }
            // A rename editor can receive its first key before deferred focus settles.
            if (key is Key.Escape or Key.Enter && args.OriginalSource is TextBox editor && editor == nameEditor) return;
            if (WebInspectorKeepsKey(key, Keyboard.Modifiers)) return;
            if (RunShortcut(key, Keyboard.Modifiers)) args.Handled = true;
        };
        PreviewKeyUp += (_, args) =>
        {
            ScheduleHints(Keyboard.Modifiers);
            if (KeepFullScreenKeyUp(args.Key)) { args.Handled = true; return; }
            if (args.Key is Key.LeftCtrl or Key.RightCtrl && cyclingRecent &&
                !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                AcceptSwitcher();
        };
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += SwitcherMessage;
        Closed += OnClosed;
        SystemParameters.StaticPropertyChanged += OnContrastChanged;
        Design.Apply(this, Prefs.Look);
        InitFullScreen();
    }

    private void OnContrastChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(() => { if (!closed) RefreshPreferences(); });
    }

    internal WindowSession Capture(bool includeLifted = true)
    {
        var session = browser.Session.Snapshot(
            IsVisible && WindowState != WindowState.Minimized ? DateTimeOffset.UtcNow : null, SplitPaneIsVisible);
        if (includeLifted) app.CaptureLiftedLittleTabs(this, session);
        var bounds = RestoreBounds;
        if (bounds.Width > 0) session.Width = bounds.Width;
        if (bounds.Height > 0) session.Height = bounds.Height;
        session.Maximized = WindowState == WindowState.Maximized && !fullScreen;
        CaptureFullScreen(session);
        CaptureOneWindowPlacement(session);
        CaptureRegularFrame(session);
        return session;
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        // WPF owns the Closing subscribers for the lifetime of the window.
        // Honor their veto before prompting for drafts or handing pages off.
        base.OnClosing(args);
        if (args.Cancel)
        {
            forceClose = false;
            return;
        }
        if (savingSignInsOnClose && !app.IsExiting && !discardingProfile)
        {
            args.Cancel = true;
            return;
        }
        ActivePage?.CancelPermission();
        peek?.CancelPermission();
        if (!PrivateWindow && !Transient && !AllowExit && Prefs.CloseButton == WindowAction.MinimizeToTray)
        {
            args.Cancel = true;
            EndFullScreen();
            Hide();
            return;
        }
        if (!finishingSignInClose && !app.IsExiting && !app.IsClosingOneWindowMember(this) &&
            (!ConfirmDocuments() || !app.ConfirmOneWindowClose(this)))
        {
            forceClose = false;
            args.Cancel = true;
        }
        if (args.Cancel || discardingProfile) return;
        if (!finishingSignInClose && app.SavesSessionSignInsOnClose(this))
        {
            args.Cancel = true;
            savingSignInsOnClose = true;
            var wasEnabled = IsEnabled;
            SetCurrentValue(IsEnabledProperty, false);
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
            {
                await app.SaveSessionSignIns(all: true, only: this);
                savingSignInsOnClose = false;
                if (closed || app.IsExiting) return;
                finishingSignInClose = true;
                try { Close(); }
                finally
                {
                    finishingSignInClose = false;
                    if (!closed) SetCurrentValue(IsEnabledProperty, wasEnabled);
                }
            });
            return;
        }
        HandOffLiveTwins();
        if (LittlePreview) FinishLittleClose();
    }

    private void OnClosed(object? sender, EventArgs args)
    {
        closed = true;
        backgroundChromeTimer.Stop();
        previewWarmup.Stop();
        if (tabHistoryMenu != null) tabHistoryMenu.IsOpen = false;
        pendingWindowTitle?.Stop();
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage -= SwitcherMessage;
        RefreshLoadingLine();
        RemoveCaptivePortalBar();
        CloseWebInspector();
        TidyTitlesClose();
        CloseWebPanel();
        ForgetKeptWebPanel();
        CloseSpacesSpread();
        EndSwitcher();
        ResetShortcutRows();
        CloseFullScreen();
        if (findTerm != null) CloseFind();
        bookmarkRead?.Cancel();
        CloseExtensionPanel();
        CloseExtensionPopup();
        HideHoverCards();
        addressLookup?.Cancel();
        SystemParameters.StaticPropertyChanged -= OnContrastChanged;
        settlePages.Stop();
        sleepTimer.Stop();
        feedTimer.Stop();
        feedRequests.Cancel();
        feedRequests.Dispose();
        searchRequests.Dispose();
        behindTimer.Stop();
        downloadPulse.Stop();
        app.Fetches.Changed -= DownloadsChanged;
        CloseDownloadsPopup();
        CloseAllPeeks();
        foreach (var document in documents.Values) document.Dispose();
        documents.Clear();
        foreach (var controller in settingsProfiles.Values)
            if (controller.IsCompletedSuccessfully) controller.Result.Close();
        foreach (var target in web.Values) target.Dispose();
        web.Clear();
        app.CloseWindow(this);
    }

    internal void CloseRequested()
    {
        forceClose = true;
        Close();
    }

    internal void RefreshPreferences()
    {
        browser.RefreshSharedPinReuse();
        Design.Apply(this, Prefs.Look);
        welcome?.RefreshTints();
        if (!Prefs.EnableLocalAutomation) CancelLocalAutomation();
        RefreshDeveloperLite();
        foreach (var target in web.Values) target.ApplyPreferences();
        websitePanel?.RefreshPasswordSaving();
        keptWebsitePanel?.RefreshPasswordSaving();
        foreach (var document in documents.Values) document.UpdateAppearance();
        foreach (var target in peekStacks.Values.SelectMany(stack => stack)) target.ApplyPreferences();
        if (peek != null) DetachPeek();
        Draw();
        RefreshFullScreenMenuBar();
    }

    internal Guid? AnnouncedTab { get; private set; }
    internal string? Announcement => behindNotice.Visibility == Visibility.Visible ? behindNotice.Text : null;

    private void HideBehindNotice()
    {
        behindTimer.Stop();
        behindNotice.Visibility = Visibility.Collapsed;
        AnnouncedTab = null;
    }

    internal void GoToAnnouncedTab()
    {
        if (AnnouncedTab is not { } id) return;
        HideBehindNotice();
        if (browser.Space.Tabs.Find(item => item.Id == id) is { } tab) Select(tab);
    }

    private void AnnounceBehind(Tab tab)
    {
        if (!barHidden || OverPage || little || WebsitePopup || !Prefs.SaysOpenedBehind || tab == Active) return;
        AnnouncedTab = tab.Id;
        behindNotice.Visibility = Visibility.Visible;
        behindTimer.Stop();
        behindTimer.Start();
    }

    // Only the settings-controlled link to a background tab is interactive. Routine actions
    // are announced to assistive technology without drawing over the page.
    internal event Action<string>? StatusAnnounced;
    internal void Status(string message)
    {
        if (AnnouncedTab != null) HideBehindNotice();
        StatusAnnounced?.Invoke(message);
        if (!closed && AutomationPeer.ListenerExists(AutomationEvents.Notification))
            UIElementAutomationPeer.CreatePeerForElement(this)?.RaiseNotificationEvent(
                AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, message, "Search.Action");
    }

    internal Tab OpenTab(string url = Address.Blank, bool isPrivate = false, bool focus = false, bool foreground = true,
        Uri? guess = null, Guid? privateStoreId = null, bool typed = false)
    {
        if (WebsitePopup)
            return app.RegularWindow(CurrentProfile).OpenTab(url, isPrivate || PrivateWindow, focus, foreground, guess, privateStoreId, typed);
        if (Address.InternalRoot(url) is { } own)
            return own switch
            {
                Address.Settings => OpenSettingsTab(new Uri(url).AbsoluteUri),
                Address.Downloads => OpenDownloadsTab(),
                Address.History => OpenHistoryTab(),
                Address.Bookmarks => OpenBookmarksTab(),
                Address.Passwords => OpenPasswordsTab(),
                _ => OpenNativeTab(own, new Uri(url).AbsoluteUri)
            };
        var previous = Active;
        isPrivate |= PrivateWindow || focus && Prefs.NewTabsPrivate;
        var carry = focus && isPrivate && previous is { Url: not Address.Blank } ? WordsToCarry() ?? "" : "";
        if (foreground) DismissOverlay();
        var reuseColumn = foreground && !isPrivate && previous is { Private: false } &&
            (url == Address.Blank || Uri.TryCreate(url, UriKind.Absolute, out var webUrl) && webUrl.Scheme is "http" or "https") &&
            CanInsertColumnRow(previous, url == Address.Blank);
        if (isPrivate && !PrivateWindow && Prefs.PrivateTabsInSeparateWindow)
            return app.OpenPrivateWindow(CurrentProfile, url, focus, carry, privateStoreId: privateStoreId).Active!;
        var tab = focus && foreground ? browser.LaunchTab(url, isPrivate) : browser.Open(url, isPrivate, foreground);
        if (tab.Private && privateStoreId.HasValue) tab.PrivateStoreId = privateStoreId;
        if (guess != null) MarkHTTPSGuess(tab, guess);
        SetTypedAddress(tab, url, typed);
        if (previous != null && !browser.Space.Tabs.Contains(previous) && web.Remove(previous.Id, out var idle)) idle.Dispose();
        if (carry.Length > 0 && tab.Url == Address.Blank) tab.Draft = carry;
        if (MarkdownFileName(url) is { } name) tab.Title = name;
        Draw(reuseColumn ? previous : null);
        if (!foreground && tab != Active && Uri.TryCreate(url, UriKind.Absolute, out var address) &&
            address.Scheme is "http" or "https")
            OpenedInBackground(tab);
        app.Dirty();
        if (focus)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (!closed && tab == Active && !EditingChrome && spaceCreation == null)
                    FocusAddress(tab.Url == Address.Blank || Prefs.FloatingNewTab);
            });
        return tab;
    }

    internal void FollowAltLink(Tab source, Uri address)
    {
        if (!browser.Space.Tabs.Contains(source) || closed) return;
        if (!Prefs.AltClickSplits || peek != null || WebsitePopup || little)
        {
            if (source == Active) Navigate(address.AbsoluteUri);
            return;
        }
        var other = browser.OpenLink(source, address, controlClick: false, foreground: false);
        PairWithLink(source, other);
    }

    private void PairWithLink(Tab source, Tab other)
    {
        if (browser.PairTabs(source, other, beside: true))
        {
            DismissOverlay();
            ReleaseFind();
            Draw();
            ActivePage?.FocusPage();
        }
        else DrawChrome();
        app.Dirty();
    }

    internal void FollowControlLink(Tab source, Uri address, bool foreground)
    {
        if (!browser.Space.Tabs.Contains(source) || app.RouteLink(address, source)) return;
        OpenPageLink(source, address, foreground, controlClick: true);
    }

    internal Tab OpenPageLink(Tab source, Uri address, bool foreground, bool controlClick)
    {
        if (LittlePreview && !source.Private)
            return app.OpenLittle(Address.WithoutCredentials(address).AbsoluteUri, CurrentProfile, ChosenLinkSpace).Active!;
        var tab = browser.OpenLink(source, address, controlClick, foreground);
        // OpenLink can turn the source and child into a group. Only splice a
        // single loose link into an otherwise unchanged run.
        var reuse = address.Scheme is "http" or "https" && !source.Private &&
            source.GroupId == null && tab.GroupId == null && CanInsertColumnRow(source, blank: false);
        if (foreground) Draw(reuse ? source : null);
        else
        {
            if (!reuse || Active != source || !InsertColumnRow(source, tab)) DrawChrome();
            OpenedInBackground(tab);
        }
        app.Dirty();
        return tab;
    }

    private void OpenedInBackground(Tab tab)
    {
        AnnounceBehind(tab);
        if (Prefs.LazyTabs) return;
        var page = GetPage(tab);
        page.SetVisible(false);
        app.BackgroundLoads.Enqueue(page);
    }

    internal bool HasLivePage(Tab tab) => web.ContainsKey(tab.Id);

    // Composition controls need a presentation source while creating their
    // controller, including popups born in a background tab.
    internal void AttachForStartup(FrameworkElement view)
    {
        if (closed || view.Parent != null) return;
        // A PDF can choose its initial fit while the tab is still hidden. Size the
        // startup host to this window's page, excluding the sidebar and toolbar.
        // Keep the last usable size across a brief detach during a pane change.
        var size = ActivePage?.View is { IsVisible: true } shown ? shown.RenderSize : stageSurface.RenderSize;
        if (size.Width > 0 && size.Height > 0)
        {
            startingPages.MaxWidth = size.Width;
            startingPages.MaxHeight = size.Height;
        }
        startingPages.Children.Add(view);
    }

    internal void FinishStartup(FrameworkElement view)
    {
        if (view.Parent == startingPages) startingPages.Children.Remove(view);
    }

    internal TabPage GetPage(Tab tab)
    {
        tab.Waiting = tab.PutDown = false;
        if (web.TryGetValue(tab.Id, out var existing)) return existing;
        var space = browser.Session.Spaces.First(space => space.Tabs.Contains(tab));
        var target = new TabPage(this, app, tab, space.Profile,
            inheritedProfile: tab.Private ? null : space.SignInStore(App.ProfileName(space.Profile)));
        web.Add(tab.Id, target);
        RestoreReleasedPage(target);
        return target;
    }

    private readonly CrashCount processFailures = new();

    // WebView2 reports one process loss on every controller. Mark all affected
    // views immediately, then release them outside the COM callback. A new
    // controller can use the same environment and the same profile.
    internal void BrowserProcessLost(uint process)
    {
        if (closed || app.IsExiting || process == 0) return;
        var pages = web.Values.Concat(peekStacks.Values.SelectMany(stack => stack))
            .Where(page => !page.ProcessLost && page.BrowserProcess == process).ToArray();
        if (pages.Length == 0) return;
        foreach (var target in pages) target.MarkProcessLost();
        var retry = processFailures.Another(DateTimeOffset.UtcNow);
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (closed || app.IsExiting) return;
            searchRequests.Reset();
            foreach (var profile in settingsProfiles.Keys.ToArray()) _ = ReleaseProfileSettings(profile);
            if (movie?.Page.ProcessLost == true) LandVideo();
            foreach (var (id, stack) in peekStacks.ToArray())
                if (stack.Any(target => target.ProcessLost)) CloseStack(id);
            foreach (var target in pages)
            {
                var tab = target.Tab;
                if (web.GetValueOrDefault(tab.Id) != target) continue;
                web.Remove(tab.Id);
                target.Dispose();
                tab.Suspended = false;
                // Background tabs stay dormant until selected. A crash loop
                // requires explicit input even for visible split panes.
                if (!retry && browser.Space.Panes.Contains(tab.Id)) GetPage(tab).WaitForReload();
            }
            Draw();
        });
    }

    private TabPage? ActivePage => Active is { } tab && web.TryGetValue(tab.Id, out var target) ? target : null;
    internal LocalMarkdownView? CurrentMarkdown => Active is { } tab ? documents.GetValueOrDefault(tab.Id) : null;

    internal void SavedMarkdownAs(LocalMarkdownView document, string path)
    {
        var id = documents.FirstOrDefault(pair => ReferenceEquals(pair.Value, document)).Key;
        var tab = browser.Session.Spaces.SelectMany(space => space.Tabs).FirstOrDefault(item => item.Id == id);
        if (tab == null) return;
        tab.Url = new Uri(Path.GetFullPath(path)).AbsoluteUri;
        MarkdownFor(tab).Document = new Uri(tab.Url);
        tab.Title = Path.GetFileName(path);
        tab.Draft = "";
        DrawChrome();
        UpdateTitle();
        app.Dirty();
    }

    internal bool ConfirmDocuments() => documents.Values.All(document => document.ConfirmClose());

    private bool CanCloseDocument(Tab tab) => !documents.TryGetValue(tab.Id, out var document) || document.ConfirmClose();

    private void RemoveDocument(Tab tab)
    {
        markdownStates.Remove(tab);
        if (documents.Remove(tab.Id, out var document)) document.Dispose();
    }

    private string? MarkdownFileName(string url) =>
        Prefs.PreviewMarkdown && Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        address.IsFile && MarkdownDocument.IsMarkdown(address) ? Path.GetFileName(address.LocalPath) : null;

    internal void Select(Tab tab, bool focus = true, bool keepFolded = false)
    {
        if (FrontFullScreenPage(tab)) return;
        var acquired = TakeLiveTwin(tab);
        if (tab == Active)
        {
            if (acquired)
            {
                Draw();
                if (focus) ActivePage?.FocusPage();
            }
            if (browser.Selection.Count > 0) { browser.Selection.Clear(); DrawChrome(); }
            return;
        }
        CancelPageCapture();
        DismissOverlay();
        ReleaseFind();
        var previous = !acquired && browser.Selection.Count == 0 ? Active : null;
        browser.Select(tab, keepFolded);
        Draw(switchFrom: previous);
        if (findTerm is not null) _ = FindText();
        app.Dirty();
        if (focus) FocusSelectedContent();
    }

    private void FocusSelectedContent()
    {
        // An existing WebView may have navigated to about:blank. Only the
        // native Home surface should open a new-tab editor.
        if ((peek ?? ActivePage) is { } target) target.FocusPage();
        else if (CurrentMarkdown is { IsEditing: true } document) document.FocusEditor();
        else if (Active?.Url == Address.Blank) FocusAddress(true);
    }

    internal void PageFocused(TabPage target)
    {
        if (!target.IsPeek) FocusPane(target.Tab);
    }

    private void FocusPane(Tab tab)
    {
        if (Active == tab || !browser.Space.Panes.Contains(tab.Id)) return;
        CancelPageCapture();
        ActivePage?.ReleasePointer();
        ActivePage?.CancelPermission();
        if (Active is { } previous && passwordViews.TryGetValue(previous, out var passwords)) passwords.Conceal();
        browser.Select(tab);
        if (soloSplitPane != null) RefreshSplitStage();
        SyncFloatingVideo();
        UpdatePaneOutlines();
        FollowPeeks();
        DrawChrome();
        UpdateTitle();
        app.Dirty();
    }

    internal void Navigate(string url, Uri? guess = null, bool typed = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || !Address.IsPage(target)) return;
        if (Address.InternalRoot(target.AbsoluteUri) is { } kind && NavigateOwnPage(target, kind)) return;
        if (target.AbsoluteUri == Address.Settings) { OpenSettings(); return; }
        if (target.AbsoluteUri == Address.Downloads) { OpenDownloadsTab(); return; }
        if (target.AbsoluteUri == Address.History) { ShowLibrary(LibraryPage.History); return; }
        if (target.AbsoluteUri == Address.Bookmarks) { ShowLibrary(LibraryPage.Bookmarks); return; }
        if (target.AbsoluteUri == Address.Passwords) { OpenPasswords(); return; }
        if (Address.IsInternal(target.AbsoluteUri)) { OpenTab(target.AbsoluteUri); return; }
        if (Address.IsInternal(Active?.Url)) { OpenTab(Address.ForCopy(target), guess: guess, typed: typed); return; }
        if (Active is { } current && NavigateMarkdown(current, target)) return;
        DismissOverlay();
        var tab = Active ?? browser.Open();
        // Check Home visibility and pin separators before changing the URL.
        var acquired = TakeLiveTwin(tab);
        var reuse = !acquired && target.Scheme is "http" or "https" &&
            !tab.Private && !tab.IsPin && tab.GroupId == null && CanInsertColumnRow(tab, blank: false);
        if (guess != null) MarkHTTPSGuess(tab, guess);
        tab.Draft = "";
        tab.Url = Address.ForCopy(target);
        tab.Title = MarkdownFileName(tab.Url);
        SetTypedAddress(tab, tab.Url, typed);
        // A live page can start its normal navigation (including the privacy
        // signal and site settings) while WPF refreshes the same column row.
        // Home, sleeping pages and replacements need Draw to mount them first.
        var mounted = reuse && !tab.Suspended && paneBorders.Count == 1 &&
            ActivePage is { View.IsVisible: true, Core: not null } live &&
            paneBorders[0].Child == live.View ? live : null;
        mounted?.Navigate(Address.WithoutCredentials(target), typed);
        Draw(switchFrom: reuse ? tab : null);
        if (mounted == null && ActivePage is { } engine) engine.Navigate(Address.WithoutCredentials(target), typed);
        app.Dirty();
    }

    // Following an internal address keeps the current internal tab. Explicit
    // OpenTab actions and links to a page already open still select that page.
    private bool NavigateOwnPage(Uri target, string kind)
    {
        if (PrivateWindow || Transient || WebsitePopup || Welcoming || browser.Space.Panes.Count != 1 ||
            Active is not { Private: false } tab || !Address.IsInternal(tab.Url)) return false;
        if (browser.Space.Tabs.Any(item => !item.Private && Address.InternalRoot(item.Url) == kind))
        {
            OpenTab(target.AbsoluteUri);
            return true;
        }

        CloseSpacesSpread();
        CloseDownloadsPopup();
        CloseDownloadSidePanel();
        ClosePeek();
        var state = MarkdownFor(tab);
        state.Back.Push(new Uri(tab.Url));
        state.Forward.Clear();
        ReplaceSurface(tab, state, target);
        return true;
    }

    private void QueueBackgroundRow(Tab tab)
    {
        backgroundRows.Add(tab);
        var visibleRow = CanRefreshColumn && !Prefs.Toolbar && websitePanel == null &&
            looseTabRun is { IsLoaded: true } && shortcutRows.ContainsKey(tab.Id) && !tab.IsPin && tab.GroupId == null;
        // A visible row should not wait behind an offscreen update. Coalesce
        // repeat changes to the same page within the current 100 ms batch.
        var now = Environment.TickCount64;
        var due = !visibleRow ? now + 500 : now < backgroundRefreshAfter && refreshedRows.Contains(tab.Id)
            ? backgroundRefreshAfter : now + 1;
        if (backgroundChromeTimer.IsEnabled && backgroundDue <= due) return;
        backgroundDue = due;
        backgroundChromeTimer.Interval = TimeSpan.FromMilliseconds(due - now);
        backgroundChromeTimer.Start();
    }

    private void FlushBackgroundRows()
    {
        backgroundChromeTimer.Stop();
        var rows = backgroundRows.ToArray();
        backgroundRows.Clear();
        if (closed || EditingChrome || rows.Length == 0) return;
        if (!StableColumn || Prefs.Toolbar || websitePanel != null || looseTabRun is not { IsLoaded: true } run)
        {
            DrawChrome();
            return;
        }
        var now = Environment.TickCount64;
        if (now >= backgroundRefreshAfter)
        {
            refreshedRows.Clear();
            backgroundRefreshAfter = now + 100;
        }
        foreach (var row in rows)
        {
            if (row == Active || !run.RefreshRow(row))
            {
                DrawChrome();
                return;
            }
            refreshedRows.Add(row.Id);
        }
        RefreshPlayers();
        RestoreHints();
    }

    private bool chromeRefreshPending;
    private Tab? pendingRow;
    private bool pendingTitleOnly;

    // WebView2 can report history, title, loading and icon changes in a single
    // turn. Rebuild once and leave an editor opened since the event intact.
    private void QueuePageChrome(Tab? changed = null, bool titleOnly = false)
    {
        if (chromeRefreshPending)
        {
            // Changes to different rows still need a full refresh.
            if (pendingRow != changed) pendingRow = null;
            pendingTitleOnly &= titleOnly;
            return;
        }
        if (EditingChrome) return;
        pendingRow = changed;
        pendingTitleOnly = titleOnly;
        chromeRefreshPending = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!chromeRefreshPending) return;
            chromeRefreshPending = false;
            var row = pendingRow;
            var title = pendingTitleOnly;
            pendingRow = null;
            if (closed || EditingChrome) return;
            if (row != null && StableColumn && !Prefs.Toolbar && (title || websitePanel == null &&
                row is { Private: false, Url: not Address.Blank } && !Address.IsInternal(row.Url) &&
                web.GetValueOrDefault(row.Id) is { IsDisposed: false, WebInspectorOpen: false }) &&
                looseTabRun is { IsLoaded: true } run && run.RefreshRow(row))
            {
                if (!title && row == Active) RefreshColumnPage();
                else RefreshPlayers();
                RestoreHints();
                return;
            }
            DrawChrome();
        });
    }

    private bool EditingChrome => nameEditor != null || spaceCreationCard?.IsKeyboardFocusWithin == true ||
        bookmarkRowEditor?.IsKeyboardFocusWithin == true || address?.IsKeyboardFocusWithin == true ||
        findBox?.IsKeyboardFocusWithin == true || overlay.Visibility == Visibility.Visible;

    internal void PageChanged(TabPage target, bool titleOnly = false)
    {
        if (closed) return;
        if (target == fullScreenPage && fullScreenVideo != null)
            fullScreenVideo.Title = FullScreenTitle.label(target.Tab.Title, target.Source);
        if (target.IsPeek)
        {
            if (target == peek)
            {
                if (peekTitle != null) peekTitle.Text = Address.Display(target.Tab.Url);
                // Peek skips UpdateTitle, but its Stop/Reload state is shared by the split toolbars.
                RefreshPaneNavigation();
                QueuePageChrome();
            }
            return;
        }
        if (!target.Loading) TidyTitleSaw(target.Tab);
        var space = browser.Session.Spaces.Find(space => space.Tabs.Contains(target.Tab));
        var firstTitle = space != null && Prefs.SaveHistory && !target.Tab.Private &&
            target.Tab.Title is { Length: > 0 } title && !target.Loading &&
            app.VisitLibrary(space).Retitle(target.Tab.Url, title);
        if (space == browser.Space)
        {
            if (target.Tab == Active || browser.Space.Panes.Contains(target.Tab.Id))
            {
                QueuePageChrome(target.Tab, titleOnly);
                UpdateTitle();
                if (!target.Loading) ScheduleSwitcherPreview();
            }
            else QueueBackgroundRow(target.Tab);
            if (pendingSiteInformation == target.Tab) PresentSiteInformation(target);
        }
        if (firstTitle || (!titleOnly && space == browser.Space)) app.Dirty();
        else if (titleOnly) app.QueueTwins();
    }

    // A background tab may get its WebView2 controller only when selected.
    private static readonly ConditionalWeakTable<Tab, TypedAddressNavigation.Submission> typedAddresses = new();

    private void SetTypedAddress(Tab tab, string url, bool typed)
    {
        if (typed && Prefs.SaveHistory && !Transient && !tab.Private && History.Kept(url) is { } address)
            typedAddresses.AddOrUpdate(tab, new(address, DateTimeOffset.UtcNow));
        else
            typedAddresses.Remove(tab);
    }

    internal static TypedAddressNavigation.Submission? TakeTypedAddress(Tab tab, Uri target, bool typed = true)
    {
        typedAddresses.TryGetValue(tab, out var submission);
        typedAddresses.Remove(tab);
        return typed && submission?.Address == target ? submission : null;
    }

    internal void RecordVisit(TabPage target, Uri? typedAddress)
    {
        if (Prefs.SaveHistory && !target.IsPeek && !target.Tab.Private &&
            browser.Session.Spaces.Find(space => space.Tabs.Contains(target.Tab)) is { } space)
        {
            if (typedAddress != null && Prefs.StripTracking) typedAddress = Shield.RemoveClickIdentifiers(typedAddress);
            app.VisitLibrary(space).Record(target.Tab, typedAddress: typedAddress);
        }
        if (findTerm is not null && target == (peek ?? ActivePage)) _ = FindText();
        app.Dirty();
    }

    internal SitePreferences? Site(TabPage target, Uri uri, bool create = false)
    {
        if (uri.Scheme is not ("http" or "https")) return null;
        if (target.Tab.Private)
        {
            return privateSites.TryGetValue(target.Tab.Id, out var local) ? local :
                create ? privateSites[target.Tab.Id] = new SitePreferences() : null;
        }
        var library = app.Library(target.Profile);
        return create ? library.Site(uri) : library.Sites.GetValueOrDefault(uri.IdnHost);
    }

    private bool CanCloseTab(Tab tab) => browser.CanClose(tab, member =>
        web.GetValueOrDefault(member.Id)?.Core?.IsSuspended == true);

    private void CloseTab(Tab tab, bool single = false, bool remember = true, bool deletePin = false, bool goingBack = false)
    {
        var keepPin = tab.IsPin && remember && !deletePin;
        if (remember && !deletePin && !single && browser.ClosesWindowWithPage(tab) && !PrivateWindow && !Transient)
        {
            CloseRequested();
            return;
        }
        if (keepPin && !CanCloseTab(tab)) return;
        var candidates = keepPin || deletePin ? browser.PinUnit(tab).ToArray() : [tab];
        if (!candidates.All(CanCloseDocument)) return;
        DismissOverlay();
        ReleaseFind();
        if (keepPin) browser.PutDownPin(tab);
        else if (deletePin && tab.SharedPinId != null && Library.SharedPins.Find(pin => pin.Key == tab.SharedPinKey) is { } shared)
        {
            browser.TakeSharedPinOut(shared, keepHere: false);
            foreach (var member in candidates.Reverse()) browser.CloseOne(member);
        }
        else if (deletePin && tab.Pinned) browser.DeletePin(tab);
        else browser.CloseOne(tab, remember, goingBack);
        var removeRow = !keepPin && !deletePin && !Address.IsInternal(tab.Url) &&
            web.GetValueOrDefault(tab.Id)?.WebInspectorOpen != true;
        foreach (var item in candidates) ReleasePage(item);
        if (Active is null)
        {
            if (PrivateWindow || Transient || !browser.KeepsEmptyTab && tab.Url == Address.Blank) { CloseRequested(); return; }
            browser.Open();
        }
        Draw(removed: removeRow ? tab : null);
        if (findTerm is not null) _ = FindText();
        app.Dirty();
    }

    private void UpdateTitle()
    {
        RefreshPaneToolbars();
        RefreshWindowName();
        RefreshLoadingLine();
    }

    internal void DocumentLoadingChanged(TabPage target)
    {
        if (target == ActivePage) RefreshLoadingLine();
    }

    // Completion can await Markdown detection and session restoration before
    // the queued chrome refresh. Don't leave Stop on an already loaded page.
    internal void NavigationFinished(TabPage target)
    {
        if (!closed && target == (peek ?? ActivePage) &&
            columnNav is { Reload.ToolTip: "Stop loading" } nav)
            RefreshNavigationButtons(nav.Back, nav.Forward, nav.Reload, NavigationFor());
    }

    private void RefreshLoadingLine() => loadingLine.Watch(
        !closed && Prefs.ShowLoadingLine && fullScreenPage == null ? ActivePage : null,
        !Prefs.InstantMotion && SystemParameters.ClientAreaAnimation);

    private sealed class LoadingLine : Border
    {
        private const double VisibleOpacity = .9;
        private static readonly TimeSpan Travel = TimeSpan.FromSeconds(.2);
        private static readonly TimeSpan Fade = TimeSpan.FromSeconds(.3);
        private static readonly DependencyProperty FractionProperty = DependencyProperty.Register(
            nameof(Fraction), typeof(double), typeof(LoadingLine),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

        private TabPage? page;
        private (ulong Navigation, double Fraction)? progress;

        internal double Fraction => (double)GetValue(FractionProperty);
        internal double CornerInset => Math.Min(ActualWidth / 2, CornerRadius.TopLeft);

        internal LoadingLine()
        {
            Height = 2;
            VerticalAlignment = VerticalAlignment.Top;
            IsHitTestVisible = false;
            Opacity = 0;
            SetResourceReference(BackgroundProperty, SystemColors.HighlightBrushKey);
        }

        internal void Watch(TabPage? next, bool animate)
        {
            var nextProgress = next?.DocumentLoad;
            var samePage = page == next;
            if (samePage && progress == nextProgress) return;

            var previous = progress;
            page = next;
            progress = nextProgress;
            BeginAnimation(OpacityProperty, null);
            if (progress is { } loading)
            {
                SetFraction(loading.Fraction, animate && samePage && previous?.Navigation == loading.Navigation);
                Opacity = VisibleOpacity;
            }
            else if (animate && samePage && previous.HasValue)
            {
                SetFraction(1, animate: true);
                Opacity = 0;
                var fade = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
                fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(VisibleOpacity, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(VisibleOpacity, KeyTime.FromTimeSpan(Travel)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Travel + Fade)));
                BeginAnimation(OpacityProperty, fade);
            }
            else
            {
                SetFraction(0, animate: false);
                Opacity = 0;
            }
        }

        private void SetFraction(double value, bool animate)
        {
            var from = Fraction;
            BeginAnimation(FractionProperty, null);
            SetValue(FractionProperty, value);
            if (animate && from != value)
                BeginAnimation(FractionProperty, new DoubleAnimation(from, value, Travel) { FillBehavior = FillBehavior.Stop });
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (Fraction <= 0) return;
            var inset = CornerInset;
            drawing.DrawRectangle(Background, null, new Rect(inset, 0, (ActualWidth - 2 * inset) * Fraction, ActualHeight));
        }
    }

    private void Draw(Tab? insertAfter = null, Tab? switchFrom = null, Tab? removed = null)
    {
        if (closed || Welcoming) return;
        browser.LeaveHiddenPin();
        if (AnnouncedTab is { } id && (!Prefs.SaysOpenedBehind || Active?.Id == id ||
            !browser.Space.Tabs.Any(item => item.Id == id))) HideBehindNotice();
        SyncFloatingVideo();
        SyncPageFullScreen();
        browser.VisitActiveRow();
        FollowPeeks();
        UpdateExtensionPanel();
        if (extensionPopup is { StillEnabled: false }) DismissOverlay();
        var panes = browser.Space.Panes;
        foreach (var pane in paneBorders)
            if (pane.Tag is Guid previous && !panes.Contains(previous) && web.TryGetValue(previous, out var leaving))
                RememberSwitcherDeparture(previous, SwitcherPreview(leaving.Tab));
        var reused = insertAfter != null && InsertColumnRow(insertAfter) ||
            switchFrom != null && SwitchColumnRow(switchFrom) ||
            removed != null && RemoveColumnRow(removed);
        if (!reused) DrawChrome();
        // A background close or address commit in the same live controller
        // leaves every pane's visibility unchanged. Home, sleeping pages and
        // replaced controllers still need the normal mount and wake-up path.
        if (!reused || removed == null || !Equals(paneBorders[0].Tag, Active?.Id))
        {
            var sameController = reused && switchFrom is { Suspended: false } && switchFrom == Active &&
                ActivePage is { View.IsVisible: true } current && paneBorders[0].Child == current.View;
            if (!sameController) RenderPanes(reused);
            ScheduleSwitcherPreview();
        }
        UpdateTitle();
        RefreshSpaceAnnouncement();
    }

    private void RenderPanes(bool reuseHome = false)
    {
        if (!IsLoaded)
            return;
        if (TryReuseSinglePane(reuseHome))
        {
            RefreshSplitStage(syncPages: true);
            UpdatePaneOutlines();
            return;
        }
        spareHome = null;
        ClearPaneToolbars();
        foreach (var border in paneBorders) border.Child = null;
        paneBorders.Clear();
        stage.Children.Clear();
        stage.ColumnDefinitions.Clear();
        if (Active is not { } selected)
            return;
        var panes = browser.Space.Panes.Select(id => browser.Space.Tabs.Find(tab => tab.Id == id)).OfType<Tab>().ToArray();
        for (var index = 0; index < panes.Length; index++)
        {
            var tab = panes[index];
            if (web.TryGetValue(tab.Id, out var loading)) FinishStartup(loading.View);
            if (index > 0)
            {
                stage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SplitLayout.Gutter) });
                var divider = MakeSplitDivider(index - 1);
                Grid.SetColumn(divider, stage.ColumnDefinitions.Count - 1);
                stage.Children.Add(divider);
            }
            stage.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(browser.Space.PaneShare(tab.Id), GridUnitType.Star)
            });
            var border = new Border { BorderThickness = new Thickness(panes.Length > 1 ? 1 : 0), Tag = tab.Id };
            if (!TryShowAwayTwin(tab, border))
                border.Child = (Address.InternalRoot(tab.Url) ?? tab.Url) switch
                {
                    Address.Settings => SettingsView(tab),
                    Address.Downloads => DownloadsTabView(),
                    Address.History => HistoryTabView(tab),
                    Address.Bookmarks => BookmarksTabView(tab),
                    Address.Passwords => PasswordsTabView(tab),
                    Address.ArchivedTabs => ArchiveTabView(tab),
                    Address.ReleaseNotes or Address.Import => NativeInformationPage(tab),
                    Address.Blank when !web.ContainsKey(tab.Id) => MakeHome(tab),
                    _ => MarkdownSurface(tab) ?? GetPage(tab).View
                };
            if (Address.IsInternal(tab.Url)) AttachOwnPageButtons(tab, border);
            InstallOwnPageZoom(tab, border);
            var host = SplitPaneHost(tab, border, index, panes.Length);
            Grid.SetColumn(host, stage.ColumnDefinitions.Count - 1);
            stage.Children.Add(host);
            paneBorders.Add(border);
        }
        RefreshSplitStage(syncPages: true);
        if (peek is { } preview) ShowPeekPanel(preview);
        UpdatePaneOutlines();
        stage.AllowDrop = true;
    }

    private bool TryReuseSinglePane(bool reuseHome)
    {
        if (fullScreenPage != null || peek != null || browser.Space.Panes.Count != 1 ||
            Active is not { } next ||
            paneBorders.Count != 1 || stage.Children.Count != 1 || stage.Children[0] != paneBorders[0])
            return false;
        var pane = paneBorders[0];
        if (pane.Tag is not Guid old || pane.Child is not Grid { Tag: Button } &&
            (!web.TryGetValue(old, out var previous) || pane.Child != previous.View))
            return false;
        FrameworkElement content;
        if (next.Url == Address.Blank && !web.ContainsKey(next.Id))
        {
            if (reuseHome && pane.Child is Grid home && RebindHome(home, old, next))
            {
                pane.Tag = next.Id;
                return true;
            }
            content = reuseHome && spareHome is { } cached && RebindHome(cached.View, cached.Tab, next)
                ? cached.View : MakeHome(next);
            spareHome = null;
        }
        // A local page already hosted by WebView2 can reuse the same pane as
        // a web page. New files still go through Markdown and file handling.
        else if (Uri.TryCreate(next.Url, UriKind.Absolute, out var address) &&
            (address.Scheme is "http" or "https" ||
                address.IsFile && web.ContainsKey(next.Id) && !documents.ContainsKey(next.Id)))
        {
            if (!web.TryGetValue(next.Id, out var target))
            {
                if (documents.ContainsKey(next.Id) || FindLiveTwin(next) != null) return false;
                target = GetPage(next);
            }
            FinishStartup(target.View);
            target.PrepareForMount();
            if (reuseHome && !next.Private && pane.Child is Grid previousHome && CanKeepHome(previousHome))
                spareHome = (previousHome, old);
            content = target.View;
        }
        else return false;
        pane.Tag = next.Id;
        if (pane.Child != content) pane.Child = content;
        return true;
    }

    private void UpdatePaneOutlines()
    {
        foreach (var border in paneBorders)
            Design.Use(border, Border.BorderBrushProperty, Equals(border.Tag, Active?.Id) ? "Muted" : "Hairline");
    }

    internal static Color? ParseColor(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        try { return (Color)ColorConverter.ConvertFromString(source); }
        catch (FormatException) { return null; }
    }

    internal void OpenSettings()
    {
        if (Welcoming) FinishWelcome();
        if (!TakeBySpacesSpread(SpreadPlace.Settings)) OpenSettingsTab();
    }

    private WpfSettings SettingsView(Tab tab)
    {
        // The constructor performs the initial render.
        if (!settingsViews.TryGetValue(tab, out var view))
        {
            view = settingsViews.GetValue(tab, _ => new WpfSettings(this, app));
            SelectSettingsDetail(view, tab.Url);
            return view;
        }
        view.Refresh();
        return view;
    }

    private static void SelectSettingsDetail(WpfSettings view, string url)
    {
        if (url == Address.Settings) return;
        var detail = Uri.UnescapeDataString(new Uri(url).AbsolutePath.Trim('/'));
        if (WpfSettings.PageNames.FirstOrDefault(name => name.Equals(detail, StringComparison.OrdinalIgnoreCase)) is { } section)
            view.SwitchTo(section);
    }

    private Tab OpenSettingsTab(string url = Address.Settings)
    {
        if (PrivateWindow || WebsitePopup) return app.RegularWindow(CurrentProfile).OpenSettingsTab(url);
        DismissOverlay();
        if (!Prefs.KeepPeeksOpen) ClosePeek();
        if (findTerm is not null) CloseFind();
        var tab = browser.Space.Tabs.Find(item => Address.InternalRoot(item.Url) == Address.Settings) ?? browser.Open(url);
        tab.Url = url;
        tab.Title = "Settings";
        browser.Select(tab);
        if (settingsViews.TryGetValue(tab, out var view)) SelectSettingsDetail(view, url);
        Draw();
        return tab;
    }

    private Tab OpenNativeTab(string kind, string url)
    {
        if (PrivateWindow || Transient) return app.RegularWindow(CurrentProfile).OpenTab(url);
        CloseSpacesSpread();
        DismissOverlay();
        ClosePeek();
        if (findTerm is not null) CloseFind();
        var tab = browser.Space.Tabs.Find(item => !item.Private && Address.InternalRoot(item.Url) == kind) ?? browser.Open(url);
        tab.Url = url;
        tab.Title = Address.Display(url);
        browser.Select(tab);
        Draw();
        app.Dirty();
        return tab;
    }

    private FrameworkElement NativeInformationPage(Tab tab)
    {
        var rows = new StackPanel { Margin = new Thickness(24), MaxWidth = 680 };
        rows.Children.Add(WhatsNewPresentation.Heading(Address.Display(tab.Url), 22));
        if (Address.InternalRoot(tab.Url) == Address.ReleaseNotes)
        {
            app.MarkWhatsNewOpened();
            var release = WhatsNew.CurrentWindowsRelease;
            rows.Children.Add(WhatsNewPresentation.Heading($"Search {release.Version} for Windows", 16));
            rows.Children.Add(WhatsNewPresentation.Paragraph(release.Summary));
            foreach (var highlight in release.Highlights)
            {
                rows.Children.Add(WhatsNewPresentation.Heading(highlight.Title, 14));
                rows.Children.Add(WhatsNewPresentation.Paragraph(highlight.Detail));
            }
            rows.Children.Add(Design.Pill("Release history…", () => app.ShowReleaseHistory(this)));
        }
        else
        {
            rows.Children.Add(WhatsNewPresentation.Paragraph("Choose a browser or file to import into this profile. You can review what to bring over before importing."));
            rows.Children.Add(Design.Pill("Choose browser or file…", BringThingsOver));
            if (new Uri(tab.Url).AbsolutePath.Trim('/').Equals("Arc", StringComparison.OrdinalIgnoreCase))
                rows.Children.Add(Design.Pill("Arc spaces…", () => ImportSpaces(false)));
        }
        return new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    internal void CloseSettings()
    {
        if (LeaveSpacesSpread(SpreadPlace.Settings)) return;
        if (Active is { } tab && Address.InternalRoot(tab.Url) == Address.Settings) CloseTab(tab, single: true);
    }

    internal void EditSpaceRoutes()
    {
        var space = browser.Space;
        var existing = Prefs.SpaceRoutes.Where(rule => rule.Space == space.Id).Select(rule => rule.Site);
        if (AskText("Send links to " + space.Name, string.Join(Environment.NewLine, existing), multiline: true) is not { } input)
            return;
        var hosts = new List<string>();
        foreach (var item in input.Split(['\r', '\n', ',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (SpaceRoutes.Site(item) is not { } host) { Status("Enter one web domain per line."); return; }
            hosts.Add(host);
        }
        Prefs.SpaceRoutes.RemoveAll(rule => rule.Space == space.Id);
        foreach (var host in hosts) SpaceRoutes.Set(Prefs, host, space.Id);
        if (hosts.Count > 0) Prefs.UsesSpaces = Prefs.SendsLinksToSpaces = true;
        app.PreferencesChanged();
        Status("Space link routing saved.");
    }
}
