using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal sealed partial class App : Application
{
    private readonly Store store;
    private readonly string? initialUrl;
    private readonly Queue<string> startupRequests = new();
    private readonly List<BrowserWindow> windows = [];
    private readonly Dictionary<string, Library> libraries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> purgeLibraryBackups = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource stop = new();
    private readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private long lastWheelInput = long.MinValue;
    private int deferredSaves;
    private readonly DispatcherTimer filterTimer = new() { Interval = TimeSpan.FromHours(1) };
    private CoreWebView2Environment? environment;
    private Forms.NotifyIcon? tray;
    private Screenshots? screenshots;
    private bool exiting;
    private BrowserWindow? front;
    private List<WindowSession> closedWindows = [];
    internal ClosedWindows RecentlyClosedWindows { get; private set; } = new();
    private string? dataFailure;

    internal Preferences Prefs { get; private set; }
    internal Fetches Fetches { get; }
    internal FilterService Filters { get; }
    internal string DataPath => store.DirectoryPath;
    internal bool IsExiting => exiting;
    internal bool IsTest { get; }
#if SEARCH_SMOKE_TESTS
    internal bool SaveInSmokeTest { get; set; }
#endif
    internal bool SeparateProfileExtensions { get; }
    internal bool HasLaunchTarget => initialUrl is not null;

    private App(Store store, string? initialUrl, bool test, Task<Preferences> preferences)
    {
        this.store = store;
        this.initialUrl = initialUrl;
        IsTest = test;
        Prefs = preferences.GetAwaiter().GetResult();
        SeparateProfileExtensions = Prefs.ProfileExtensions;
        if (Prefs.GlobalLauncher && Prefs.LauncherShortcut == null) Prefs.LauncherShortcut = "Ctrl+Alt+Space";
        if (LauncherKey.Parse(Prefs.LauncherShortcut) == null && Prefs.LauncherShortcut != null)
            Prefs.LauncherShortcut = "";
        Filters = new FilterService(DataPath);
        Filters.Changed += () =>
        {
            foreach (var window in windows.ToArray()) window.FiltersChanged();
        };
        filterTimer.Tick += (_, _) => _ = Filters.Update(Prefs, scheduled: true);
        Fetches = new Fetches(this);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        saveTimer.Tick += (_, _) =>
        {
            // Avoid serializing and flushing every profile mid-scroll.
            // Bound the delay even if a long gesture never stops.
            if (WheelActive && deferredSaves < 2)
            {
                deferredSaves++;
                return;
            }
            Save();
        };
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (StartUpdatedCopy(args) is { } result) return result;
        ReadStartupTicket();
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Search");
        if (args is ["--mcp"]) return RunAgentBridge(data);
        if (args is ["--mcp", "--data-dir", var directory]) return RunAgentBridge(directory);
        string? target = null;
        var test = false;
        var explicitData = false;
        if (args.FirstOrDefault() == BrowserRegistration.LaunchSwitch)
        {
            target = BrowserRegistration.LaunchTarget(args);
            if (target == null) return 2;
        }
        else for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--data-dir" && index + 1 < args.Length)
            {
                data = args[++index];
                explicitData = true;
            }
            else if (args[index] == "--smoke-test")
#if SEARCH_SMOKE_TESTS
                test = true;
#else
                return 2;
#endif
            else if (args[index] == ReviewPlanSwitch)
            {
                if (index + 2 != args.Length || ReviewPlanTarget(args[index + 1]) is not { } review) return 2;
                target = review;
                break;
            }
            else if (MailDraft.IsMailto(args[index]))
                target = args[index];
            else if (Address.LocalFile(args[index]) is { } file)
                target = file.AbsoluteUri;
            else if (Address.TryNavigate(args[index], out var url))
                target = url.AbsoluteUri;
        }

        try
        {
            if (test && !explicitData)
                return 2;
            var store = new Store(data);
            var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(store.DirectoryPath.ToUpperInvariant())));
            var pipe = "Search-" + identity;
            using var instance = new Mutex(true, @"Local\" + pipe, out var first);
            if (!first)
            {
                using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out);
                client.Connect(2500);
                using var writer = new StreamWriter(client);
                writer.WriteLine(target ?? "");
                return 0;
            }

            // Set the same identity as the Start shortcut before creating
            // any windows, even when running from a versioned update folder.
            if (!test && DesktopBrowser) SetCurrentProcessExplicitAppUserModelID(DesktopAppId);
            // Deserialize preferences while WPF constructs Application on the STA.
            // Only the process owning this profile's mutex reads its store.
            var app = new App(store, target, test, Task.Run(store.ReadPreferences));
            _ = app.ListenAsync(pipe);
            var exitCode = app.Run();
            if (exitCode == 0 && !app.RestartAfterShutdown(instance.Dispose, explicitData))
                MessageBox.Show("The update is ready. Open Search again from Start.", "Search");
            return exitCode;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or TimeoutException)
        {
            MessageBox.Show(error.Message, "Search", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    internal static bool RestartPackage(string target, Action releaseInstance, Action<ProcessStartInfo> activate,
        Action<TimeSpan> wait)
    {
        const string prefix = @"shell:AppsFolder\";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var id = target[prefix.Length..].Split('!');
        if (id.Length != 2 || id.Any(part => part.Length == 0 || !char.IsAsciiLetterOrDigit(part[0]) ||
            part.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))) return false;

        // A newly registered package can briefly be missing or busy while Windows
        // finishes the swap. Release the old instance before the first activation.
        releaseInstance();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                activate(new ProcessStartInfo(target) { UseShellExecute = true });
                return true;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                if (attempt >= 5 || error.NativeErrorCode is not (2 or 3 or 32 or 33 or 170 or 1155)) return false;
                wait(TimeSpan.FromMilliseconds(500));
            }
        }
    }

    internal sealed record StartupSession(ClosedWindows Closed, List<WindowSession> Windows,
        List<ProfileRemoval> Removals, List<StoredProfile> Profiles, (string Profile, Library Data)? FirstLibrary = null);

    internal static StartupSession ReadStartupSession(Store store, bool saveHistory, bool restore, bool test)
    {
        ClosedWindows closed = saveHistory ? store.Read("closed-windows", () => new ClosedWindows()) : new();
        if (!saveHistory) closed.Clear();
        if (test) return new(closed, [], [], []);
        var windows = store.Read<List<WindowSession>>("session", () => []);
        var removals = store.Read<List<ProfileRemoval>>(ProfileRemovalsFile, () => []);
        var profiles = store.Read<List<StoredProfile>>("profiles", () => []);
        // Deserialize just the first restored space's library alongside WebView2
        // startup. Keep profile removal and extension reconciliation on the STA.
        if (restore && removals.Count == 0 && windows.FirstOrDefault() is { PrivateWindow: false } window &&
            window.Spaces.Find(space => space.Id == window.SpaceId)?.Profile is { } name && ProfileName(name) == name)
            return new(closed, windows, removals, profiles, (name, ReadLibrary(store, name)));
        return new(closed, windows, removals, profiles);
    }

    protected override async void OnStartup(StartupEventArgs args)
    {
        base.OnStartup(args);
        ProcessHealth.Install(this);
        try
        {
            Directory.CreateDirectory(DataPath);
            privateRoute = ProxyWindows.PrivateRoute(Prefs.Proxy, Prefs.PrivateProxy ?? new());
            var browserArguments = ProxyWindows.ConfigureAtStartup(Prefs.Proxy, WebMIDIWindows.BrowserArguments);
#if SEARCH_SMOKE_TESTS
            if (IsTest && SmokeTest.ShieldOnly) browserArguments += " " + SmokeTest.ShieldBrowserArguments;
            if (IsTest && Environment.GetEnvironmentVariable("SEARCH_SMOKE_DNS_RETRY") == "1")
                browserArguments += " --no-proxy-server --host-resolver-rules=\"MAP retry.parity.test ~NOTFOUND\"";
#endif
            var runtime = CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(DataPath, "WebView2"),
                options: ProxyWindows.BrowserOptions(Prefs.Proxy, browserArguments));
            InitializeWhatsNew();
            // Store tracks backup recovery across reads. Give it one reader until
            // the files are ready, while the STA sets up WPF and WebView2 starts.
            var saveHistory = Prefs.SaveHistory;
            var restore = Prefs.RestoreSession;
            var session = Task.Run(() => ReadStartupSession(store, saveHistory, restore, IsTest));
            var scripts = ReloadPageScripts();
            var cachedFilters = IsTest ? Task.CompletedTask : Filters.Update(Prefs, cacheOnly: true);
            InstallScrollbars();
            appliedRate = Prefs.FastPages;
            FrameRateWindows.Install(this);
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
            SearchMenu.Install();
            await Task.WhenAll(runtime, scripts, cachedFilters, session);
            var startup = await session;
            RecentlyClosedWindows = startup.Closed;
            environment = await runtime;
#if SEARCH_SMOKE_TESTS
            if (IsTest)
            {
                if (await FrameBench.RunIfRequested(this)) return;
                await SmokeTest.Run(this);
                return;
            }
#endif

            var savedSession = startup.Windows;
            RestoreProfileRemovals(savedSession, startup.Removals);
            LoadProfileLayouts(savedSession, startup.Profiles);
            if (startup.FirstLibrary is { } first && !IsRetiredProfile(first.Profile) &&
                libraries.TryAdd(first.Profile, first.Data)) RestoreExtensionCopies(first.Data);
            StartSessionSignIns(savedSession.Count != 0);
            SeedLegacySpaceHistories(savedSession);
            UpdateCaptivePortal();
            var restored = Prefs.RestoreSession
                ? WindowSession.AtLaunch(savedSession, Prefs).ToList()
                : [];
            var showWindows = initialUrl == null ? !Prefs.LaunchInTray :
                !((Prefs.OpenLinksInLittle || Prefs.AsksSpaceForLinks && Prefs.UsesSpaces) && (Address.IsBookmark(initialUrl) ||
                    Prefs.EmailLinks != Webmail.WindowsDefault && MailDraft.IsMailto(initialUrl)));
            if (!showWindows) CreateTray();
            if (RestoreOneWindowSessions(restored, showWindows) == null) OpenWindow(show: showWindows);
            ConfirmStartup();
            Activated += (_, _) =>
            {
                if (!exiting && !saveTimer.IsEnabled && store.FollowAppearance(Prefs))
                    foreach (var window in windows.ToArray()) window.RefreshPreferences();
                ScheduleFolderSync();
            };
            if (initialUrl is not null && !TryReviewLocalTestPlan(initialUrl))
                OpenExternal(initialUrl);
            while (!exiting && startupRequests.TryDequeue(out var request))
                OpenForwarded(request);
            if (store.ReadWarning is { } warning)
                front?.Status(warning);

            // Let the first window paint before starting maintenance work.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (exiting) return;
            if (tray == null) CreateTray();
            ConfigureLauncher();
            ConfigureScreenshots();
            StartFolderSync();
            StartUpdates();
            StartExtensionUpdates();
            _ = Filters.Update(Prefs, scheduled: true);
            filterTimer.Start();
        }
        catch (Exception error)
        {
            if (IsTest)
            {
                File.WriteAllText(Path.Combine(DataPath, "smoke-test.txt"), error.ToString());
                Shutdown(1);
                return;
            }
            var message = error is WebView2RuntimeNotFoundException
                ? "Search requires the Microsoft Edge WebView2 Evergreen Runtime."
                : error.Message;
            MessageBox.Show(message, "Search could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    internal CoreWebView2Environment Runtime => environment
        ?? throw new InvalidOperationException("The WebView2 runtime is starting.");

    internal Library Library(string profile)
    {
        profile = ProfileName(profile);
        if (retiredProfiles.Contains(profile)) return new Library();
        if (!libraries.TryGetValue(profile, out var library))
        {
            libraries[profile] = library = ReadLibrary(store, profile);
            RestoreExtensionCopies(library);
        }
        return library;
    }

    private static Library ReadLibrary(Store store, string profile)
    {
        var library = store.Read("library-" + profile, () => new Library());
        library.LoadHistory();
        var savedSearches = library.LearnedSearches;
        library.LearnedSearches = [];
        if (profile == "Default")
            foreach (var site in savedSearches) library.KeepSearch(site);
        for (var index = 0; index < library.Downloads.Count; index++)
        {
            var item = library.Downloads[index];
            library.Downloads[index] = item with
            {
                Url = Loot.AddressOf(item.Url),
                Status = item.Status == "Downloading" ? "Interrupted" : item.Status
            };
        }
        return library;
    }

    internal void ClearHistory(string profile)
    {
        profile = ProfileName(profile);
        var library = Library(profile);
        library.ForgetHistorySince(null);
        TileIcons.Forget(profile, library);
        Prefs.LinkChoices = LinkChooser.Cleared(Prefs.LinkChoices,
            LinkSpaces().Where(space => space.Profile == profile).Select(space => space.Id));
        ForgetClosedPages(profile, DateTimeOffset.MinValue);
        library.LearnedSearches = [];
        Loot.ForgetAddresses(library.Downloads);
        Fetches.ForgetAddresses(profile);
        SaveHistoryRemoval(profile, forgetSessionBackup: true);
    }

    internal static string ProfileName(string profile) =>
        profile == "Default" || profile.StartsWith("Profile-", StringComparison.Ordinal) &&
        Guid.TryParseExact(profile[8..], "N", out _) ? profile : "Default";

    internal BrowserWindow OpenWindow(WindowSession? session = null, bool show = true)
    {
        if (session is null && Prefs.NewTabsPrivate && Prefs.PrivateTabsInSeparateWindow)
            return OpenPrivateWindow(front?.CurrentProfile ?? "Default", Address.Blank, focus: true, show: show);
        if (session is null && NextRegularWindow() == null && closedWindows.Count != 0 && Prefs.RestoreSession)
        {
            var saved = closedWindows;
            closedWindows = [];
            foreach (var member in saved) member.FreshOnReopen = Prefs.StartsFresh;
            if (RestoreOneWindowSessions(saved, show) is { } reopened) return reopened;
        }
        if (session is null && Prefs.NewTabsPrivate)
        {
            var tab = new Tab { Private = true };
            session = new WindowSession { Spaces = [new Workspace { Tabs = [tab], ActiveId = tab.Id }] };
        }
        if (session != null)
        {
            LeaveLiveLittleTabsParked(session);
            SpaceRoutes.Migrate(Prefs, session.Spaces);
            PageZoom.Migrate(session, Prefs, Library);
        }
        session ??= NewTwinWindowSession();
        if (session == null && NextRegularWindow()?.ActiveProfileSpace is { } source &&
            source.Tabs.Any(tab => tab.Pinned && !tab.Private))
        {
            var space = source.CopyWindowPins();
            var blank = new Tab();
            space.Tabs.Add(blank);
            space.ActiveId = blank.Id;
            session = new WindowSession { SpaceId = space.Id, Spaces = [space] };
        }
        var window = new BrowserWindow(this, session ?? new WindowSession());
        windows.Add(window);
        if (Prefs.MirrorsTabs) Dispatcher.BeginInvoke(window.JoinTwins);
        window.IsVisibleChanged += (_, _) => { if (window.IsVisible) TryShowUpdateNote(window); };
        window.Activated += (_, _) =>
        {
            front = window;
            window.MarkSwitcherActivation();
            RegularWindowActivatedForLittle(window);
        };
        window.Activated += (_, _) => Dispatcher.BeginInvoke(ConfigureLauncher);
        window.Deactivated += (_, _) => Dispatcher.BeginInvoke(ConfigureLauncher);
        front = window;
        if (!Prefs.Welcomed && !window.PrivateWindow && !window.Transient &&
            !windows.Any(other => other.Welcoming)) window.ShowWelcome();
        if (show) window.Show();
        return window;
    }

    internal SpacesExport.Bundle GatherSpaces() =>
        SpacesExport.Gather(SavedWindows(), Library);

    internal IEnumerable<Workspace> OtherSpaces(BrowserWindow owner) =>
        windows.Where(window => !window.PrivateWindow && !window.Transient && window != owner).SelectMany(window => window.SpaceRows);

    internal void SpacesChanged()
    {
        foreach (var window in windows) window.RefreshSpaceChrome();
        Dirty();
    }

    internal void SharedPinsChanged(BrowserWindow origin, string profile, Guid? localSpace, IReadOnlySet<Guid>? returning)
    {
        foreach (var window in windows.Where(window => window != origin && !window.IsClosed &&
                     !window.Transient && !window.PrivateWindow && window.SpaceRows.Any(space => space.Profile == profile)).ToArray())
            window.RefreshSharedPins(localSpace, returning);
        Dirty();
    }

    internal void OpenExternal(string target)
    {
        if (MailDraft.IsMailto(target)) { OpenExternalMail(target); return; }
        if (Uri.TryCreate(target, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            if (RouteLink(url, includeFallback: false)) return;
            if (Prefs.LinksFindTabs && GoToExistingPage(target, includeSmall: Prefs.OpenLinksInLittle)) return;
            if (AskSpaceForLink(url)) return;
            if (Prefs.OpenLinksInLittle)
            {
                OpenLittle(target, NextRegularWindow()?.CurrentProfile ?? "Default", externalLink: true);
                return;
            }
        }
        var window = ShowFront();
        window.OpenTab(target).OpenedFromAnotherApp = true;
    }

    private BrowserWindow ShowFront(BrowserWindow? preferred = null)
    {
        var window = preferred ?? NextRegularWindow() ?? RestoreRegularWindow("Default");
        window = ShowOneWindowTarget(window);
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        return window;
    }

    internal void CloseWindow(BrowserWindow window)
    {
        if (exiting)
            return;
        RememberProfileLayout(window);
        if (TryCloseOneWindow(window)) return;
        if (!window.PrivateWindow && !window.Transient)
        {
            if (!windows.Any(other => other != window && !other.PrivateWindow && !other.Transient))
                closedWindows = [window.Capture()];
            else if (Prefs.SaveHistory)
                RecentlyClosedWindows.Remember(window.Capture(includeLifted: false), window.CurrentProfile);
        }
        windows.Remove(window);
        if (front == window) front = windows.LastOrDefault(other => !other.PrivateWindow && !other.Transient && !other.IsTucked);
        Dirty();
    }

    private FastPages appliedRate;

    internal void RefreshFrameRate()
    {
        if (appliedRate == Prefs.FastPages) return;
        appliedRate = Prefs.FastPages;
        FrameRateWindows.RefreshAll();
    }

    // A column drag does not change any page or service settings.
    internal void SidebarResized()
    {
        foreach (var window in windows.ToArray()) window.RefreshColumn();
        Dirty();
    }

    internal void PreferencesChanged()
    {
        RefreshFrameRate();
        RefreshSubstitutions();
        UnmergeProfileWindows();
        RefreshTwins();
        ConfigureLauncher();
        ConfigureScreenshots();
        Fetches.PreferencesChanged();
        UpdateCaptivePortal();
        RefreshWebInspectors();
        if (appliedScrollbars != (Prefs.ScrollbarsFade, Design.MotionAllowed))
            _ = ApplyScrollbarPreference();
        RefreshTidyTitles();
        MediaKeysSettingChanged();
        if (!Prefs.SaveHistory && RecentlyClosedWindows.Entries.Count != 0) RecentlyClosedWindows.Clear();
        _ = Filters.Update(Prefs);
        foreach (var window in windows.ToArray())
            window.RefreshPreferences();
        Dirty();
    }

    private void ConfigureScreenshots() => ConfigureScreenshotDownloads(Prefs.ScreenshotFolder);

    internal void NoteWheelInput() => lastWheelInput = Environment.TickCount64;
    internal bool WheelActive => lastWheelInput > Environment.TickCount64 - 300;

    internal void Dirty()
    {
        QueueTwins();
        if (exiting || IsTest)
            return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    private void Save()
    {
        saveTimer.Stop();
        deferredSaves = 0;
#if SEARCH_SMOKE_TESTS
        if (IsTest && !SaveInSmokeTest) return;
#else
        if (IsTest) return;
#endif
        try
        {
            SaveProfileLayouts();
            store.Autosave("preferences", Prefs, keepBackup: !purgeSessionBackup && pendingProfileRemovals.Count == 0);
            SaveSiteStyles();
            SaveHiddenElements();
            if (RecentlyClosedWindows.Dirty)
            {
                store.Write("closed-windows", RecentlyClosedWindows, keepBackup: !RecentlyClosedWindows.PurgeBackup);
                RecentlyClosedWindows.Saved();
            }
            store.Autosave("session", Prefs.RestoreSession ? SavedWindows() : [], keepBackup: !purgeSessionBackup);
            purgeSessionBackup = false;
            foreach (var (profile, library) in libraries)
            {
                store.Autosave("library-" + profile, library, keepBackup: !purgeLibraryBackups.Contains(profile));
                purgeLibraryBackups.Remove(profile);
            }
            dataFailure = null;
            ScheduleFolderSync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (dataFailure != error.Message)
                front?.Status("Search couldn't save its data. " + error.Message);
            dataFailure = error.Message;
        }
    }

    private void CreateTray()
    {
        tray = new Forms.NotifyIcon { Icon = IconSource.Tray(), Text = "Search", ContextMenuStrip = CreateTrayMenu(), Visible = true };
        tray.DoubleClick += (_, _) => ShowFront();
    }

    internal Forms.ContextMenuStrip CreateTrayMenu()
    {
        var menu = SearchMenu.CreateTray(() => Prefs.Look);
        menu.Items.Add("Open Search", null, (_, _) => ShowFront());
        menu.Items.Add("New tab", null, (_, _) => TrayTab(Prefs.NewTabsPrivate));
        menu.Items.Add("New private tab", null, (_, _) => TrayTab(true));
        menu.Items.Add("New window", null, (_, _) => OpenWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("About Search", null, (_, _) => ShowAbout());
        menu.Items.Add("Settings", null, (_, _) => ShowFront().OpenSettings());
        menu.Items.Add("Welcome…", null, (_, _) => ShowFront().ShowWelcome());
        var stopAgent = menu.Items.Add("Stop Agent", null, (_, _) => StopAgent());
        stopAgent.Visible = false;
        menu.Opening += (_, _) => stopAgent.Visible = HasAgent;
        var update = menu.Items.Add("Update Search", null, (_, _) => ShowFront().ShowSettingsCategory("About"));
        menu.Opening += (_, _) =>
        {
            update.Visible = Updates.ShouldShowNotice;
            update.Text = Updates.State.Stage == UpdateStage.Ready ? "Update ready" : "Update available";
        };
        menu.Items.Add("Bookmarks", null, (_, _) => ShowFront().ShowLibrary(LibraryPage.Bookmarks));
        menu.Items.Add("History", null, (_, _) => ShowFront().ShowLibrary(LibraryPage.History));
        menu.Items.Add("Downloads", null, (_, _) => ShowFront().ShowDownloads());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit Search", null, (_, _) => ExitSearch());
        return menu;
    }

    internal void ExitSearch() => ExitSearch(null);

    private async void ExitSearch(string? restart, Func<bool>? stillSafe = null)
    {
        if (exiting || quitting) return;
        if (!ShouldQuit(Fetches.ActiveCount, front is { IsVisible: true } ? front : null)) return;
        if (!windows.All(window => window.ConfirmDocuments())) return;
        quitting = true;
        await SaveSessionSignIns(all: true);
        foreach (var window in LittleWindows()) window.RememberLittleFrame();
        Save();
        if (restart != null && (dataFailure != null || Fetches.ActiveCount > 0 || stillSafe?.Invoke() == false ||
            windows.Any(window => window.HasUnsavedUpdateDocuments)))
        {
            quitting = false;
            front?.Status("Finish downloads and save your work before restarting Search.");
            return;
        }
        restartTarget = restart;
        exiting = true;
        Shutdown();
    }

    // Keep the shared palette current even when only the tray icon is left.
    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs args)
        => Dispatcher.BeginInvoke(() =>
        {
            Design.InvalidateSystemLook();
            if (exiting || Prefs.Look != Look.System) return;
            foreach (var window in windows.ToArray())
                if (!window.IsClosed) window.RefreshPreferences();
        });

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        // Release popup capture before WPF tears down tablet input. A late
        // WM_CAPTURECHANGED during HWND disposal can otherwise wait on a stopped pen thread.
        if (Mouse.Captured != null) Mouse.Capture(null);
        SetAgentsEnabled(false);
        sharedSignInTimer?.Stop();
        sessionCookieTimer?.Stop();
        StopUpdates();
        StopFolderSync();
        StopCaptivePortal();
        stop.Cancel();
        filterTimer.Stop();
        Filters.Dispose();
        launcherKey?.Dispose();
        screenshots?.Dispose();
        Fetches.Dispose();
        if (tray is not null)
        {
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
        }
        base.OnExit(e);
    }

    private async Task ListenAsync(string name)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var reader = new StreamReader(server);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                var buffer = new char[16_385];
                var length = await reader.ReadBlockAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                if (length == buffer.Length || Dispatcher.HasShutdownStarted) continue;
                var text = new string(buffer, 0, length).TrimEnd('\r', '\n');
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (exiting) return;
                    if (environment is null)
                    {
                        // The pipe can accept a second launch while the session is
                        // still loading. Route it once the restored windows exist.
                        if (!IsTest) startupRequests.Enqueue(text);
                        return;
                    }
                    if (IsTest)
                    {
#if SEARCH_SMOKE_TESTS
                        if (ReviewPlanPathForTest is { } path && text == ReviewPlanTarget(path)) TryReviewLocalTestPlan(text);
#endif
                        return;
                    }
                    OpenForwarded(text);
                });
            }
            catch (OperationCanceledException) { }
            catch (IOException) when (!stop.IsCancellationRequested) { }
        }
    }

    private void OpenForwarded(string text)
    {
        if (text.Length == 0) ShowFront();
        else if (TryReviewLocalTestPlan(text)) return;
        else if (MailDraft.IsMailto(text)) OpenExternal(text);
        else if (Address.TryNavigate(text, out var url)) OpenExternal(url.AbsoluteUri);
    }

    internal static async Task<bool> OpenTypedProtocol(Uri link)
    {
        try
        {
            var supported = await global::Windows.System.Launcher.QueryUriSupportAsync(link,
                global::Windows.System.LaunchQuerySupportType.Uri);
            if (supported != global::Windows.System.LaunchQuerySupportStatus.Available) return false;
            // A cancellation after handing the URI to Windows must not send it to the search engine.
            await global::Windows.System.Launcher.LaunchUriAsync(link);
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return false; }
    }

    internal static void OpenSystem(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
