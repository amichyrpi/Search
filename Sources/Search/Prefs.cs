namespace Search.Core;

public sealed record LittleFrame(double Left, double Top, double Width, double Height);

public enum Look { System, Light, Dark }
public enum TabLayout { Sidebar, AcrossTop }
public enum SidebarState { Full, Icons, Hidden }
public enum WindowAction { Close, MinimizeToTray }
public enum DownloadsOpening { Tab, Floating, SidePanel }
public enum NewTabPlacement { End, BesideCurrent, Top }
public enum StartupMode { ContinueLast, NewTab }
public enum LinkPeekKey { Alt, Shift, Control }
public enum Webmail { WindowsDefault, Gmail, Outlook, Fastmail, Proton }
public enum PinCorner { Sharp, Boxy, Rounded, Round }
public enum PinSize { Compact, Large }
public enum TabKeyPins { All, Squares, None }
public enum GlassStyle { Frosted, Liquid }

public sealed partial class Preferences
{
    [System.Text.Json.Serialization.JsonPropertyName("profiles.extensions")]
    public bool ProfileExtensions { get; set; }

    // The setup is shared by Settings tabs. Undo belongs to this run, never to the saved profile.
    private sealed record ArcSetup(TabLayout Layout, SidebarState Sidebar, bool Right, bool Narrow, bool Turned,
        bool Spaces, bool Rows, bool Home, bool Peek, bool Floating, int Lifetime,
        bool Leave, bool Away, bool Swipe, bool Links, LinkPeekKey Modifier);
    private ArcSetup? beforeArc;

    private bool LeftColumn => Layout == TabLayout.Sidebar && Sidebar == SidebarState.Full && !SidebarOnRight && !Narrowed;
    public bool LooksLikeArc() => LeftColumn && UsesSpaces && ListPins && PinsGoHome && PinsPeek &&
        FloatingNewTab && CloseAfterHours > 0 && (FloatsOnLeave || FloatsAway) && SwipeBackCloses && PeekLinks;
    public bool CanUndoArc() => beforeArc != null && LooksLikeArc();

    public IReadOnlyList<string> SetUpLikeArc()
    {
        var was = new ArcSetup(Layout, Sidebar, SidebarOnRight, Narrowed, IconsTurnedByFold, UsesSpaces, ListPins,
            PinsGoHome, PinsPeek, FloatingNewTab, CloseAfterHours, FloatsOnLeave, FloatsAway,
            SwipeBackCloses, PeekLinks, PeekModifier);
        var changes = new List<string>();
        if (!LeftColumn)
        {
            ChooseTabPlacement(TabLayout.Sidebar, SidebarState.Full, right: false);
            changes.Add("tabs on the left");
        }
        if (!UsesSpaces) { UsesSpaces = true; changes.Add("Spaces"); }
        if (!ListPins) { ListPins = true; changes.Add("pinned rows"); }
        if (!PinsGoHome || !PinsPeek) { PinsGoHome = PinsPeek = true; changes.Add("pins keep their site"); }
        if (!FloatingNewTab) { FloatingNewTab = true; changes.Add("the floating new tab"); }
        if (CloseAfterHours <= 0) { CloseAfterHours = 12; changes.Add("tabs close after 12 hours"); }
        if (!FloatsOnLeave && !FloatsAway) { FloatsOnLeave = true; changes.Add("the video floats on its own"); }
        if (!SwipeBackCloses) { SwipeBackCloses = true; changes.Add("swipe back closes a link's tab"); }
        if (!PeekLinks)
        {
            PeekLinks = true;
            PeekModifier = LinkPeekKey.Shift;
            changes.Add("Shift-click peeks at a link");
        }
        if (changes.Count != 0) beforeArc = was;
        return changes;
    }

    public bool UndoArc()
    {
        if (beforeArc is not { } was || !LooksLikeArc()) return false;
        (Layout, Sidebar, SidebarOnRight, Narrowed, IconsTurnedByFold) = (was.Layout, was.Sidebar, was.Right, was.Narrow, was.Turned);
        (UsesSpaces, ListPins, PinsGoHome, PinsPeek) = (was.Spaces, was.Rows, was.Home, was.Peek);
        (FloatingNewTab, CloseAfterHours, FloatsOnLeave, FloatsAway) = (was.Floating, was.Lifetime, was.Leave, was.Away);
        (SwipeBackCloses, PeekLinks, PeekModifier) = (was.Swipe, was.Links, was.Modifier);
        beforeArc = null;
        return true;
    }

    [System.Text.Json.Serialization.JsonPropertyName("privacy.httpsFirst")] public bool TriesHTTPSFirst { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("network.captivePortal")] public bool DetectsCaptivePortals { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("inspector.chrome")] public bool InspectorChrome { get; set; }
    // Older profiles only have the "Keep the Web Inspector dark" switch.
    // Setting that switch and choosing a theme in the dock share one value.
    [System.Text.Json.Serialization.JsonPropertyName("inspector.dark")]
    public bool InspectorDark
    {
        get => InspectorTheme == Look.Dark;
        set
        {
            if (value) InspectorTheme = Look.Dark;
            else if (InspectorTheme == Look.Dark) InspectorTheme = Look.System;
        }
    }

    [System.Text.Json.Serialization.JsonPropertyName("inspector.theme")]
    public Look InspectorTheme
    {
        get => inspectorTheme;
        set => inspectorTheme = Enum.IsDefined(value) ? value : Look.System;
    }
    private Look inspectorTheme;
    public Dictionary<string, double> PageZoomByHost { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Look Look { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("window.glass")]
    public bool Glass { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("tabs.liquid")]
    public bool LiquidTabs { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("tabs.liquid.pins")]
    public bool LiquidPins { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("window.glass.pages")]
    public bool GlassPages { get; set; }
    private double glassDark;
    [System.Text.Json.Serialization.JsonPropertyName("window.glass.dark")]
    public double GlassDark
    {
        get => glassDark;
        set => glassDark = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
    }
    private double glassClear = .5;
    private double glassGrain = .2;
    [System.Text.Json.Serialization.JsonPropertyName("window.glass.clear")]
    public double GlassClear
    {
        get => glassClear;
        set => glassClear = double.IsNaN(value) ? .5 : Math.Clamp(value, 0, 1);
    }
    [System.Text.Json.Serialization.JsonPropertyName("window.glass.grain")]
    public double GlassGrain
    {
        get => glassGrain;
        set => glassGrain = double.IsNaN(value) ? .2 : Math.Clamp(value, 0, 1);
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public GlassStyle GlassStyle { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("window.glass.style")]
    public string StoredGlassStyle
    {
        get => GlassStyle == GlassStyle.Liquid ? "liquid" : "frosted";
        set => GlassStyle = string.Equals(value, "liquid", StringComparison.OrdinalIgnoreCase) ? GlassStyle.Liquid : GlassStyle.Frosted;
    }
    private TabLayout? layout;
    internal bool HasTabLayout => layout.HasValue;
    public TabLayout Layout
    {
        get => layout ?? TabLayout.Sidebar;
        set => layout = value;
    }
    public SidebarState Sidebar { get; set; }
    public double SidebarWidth { get; set; } = Metrics.side;
    public bool NarrowsToIcons { get; set; } = true;
    public bool Narrowed { get; set; }
    // Earlier Windows builds wrote StripNavigation=false even when untouched.
    // Start the strip with its controls visible, then persist an explicit choice.
    [System.Text.Json.Serialization.JsonPropertyName("sidebar.narrowIcons.helm")]
    public bool StripNavigation { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("tabs.reading")]
    public bool ShowsReading { get; set; }
    public bool ShowsPlayer { get; set; } = true;
    public bool ExpandPlayers { get; set; }
    public bool ShowsSpotifyPlayer { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("media.click")] public bool WaitsForPlay { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("media.sound")] public bool PlaysSound { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public AutoplayChoice Autoplay
    {
        get => Search.Core.Autoplay.Choice(WaitsForPlay, PlaysSound);
        set { WaitsForPlay = value == AutoplayChoice.Never; PlaysSound = value == AutoplayChoice.All; }
    }
    public bool VideoKeys { get; set; } = true;
    public bool SingleKeyNavigation { get; set; }
    public bool TabHighlightsLinks { get; set; }
    public bool AutoScroll { get; set; }
    public bool BouncePages { get; set; }
    public bool WheelGlides { get; set; }
    public bool AltClickSplits { get; set; }
    public bool KeepsMediaKeys { get; set; }
    public SpotifyRowStyle SpotifyRowStyle { get; set; }
    public bool EvenNavigation { get; set; }
    public bool IconCloseInMiddle { get; set; }
    public bool IconCloseOnEveryTab { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool NarrowStrip =>
        Layout == TabLayout.Sidebar && Sidebar != SidebarState.Icons && NarrowsToIcons && Narrowed;
    [System.Text.Json.Serialization.JsonIgnore] public bool IconColumn =>
        Layout == TabLayout.Sidebar && (Sidebar == SidebarState.Icons || NarrowStrip);
    [System.Text.Json.Serialization.JsonIgnore] public double ColumnWidth =>
        IconColumn ? Metrics.iconColumn : Math.Clamp(SidebarWidth, Metrics.sideMin, Metrics.sideMax);

    public void HoldSidebar(double wanted)
    {
        var (narrow, width) = SideBar.held(wanted, NarrowsToIcons);
        Sidebar = SidebarState.Full;
        IconsTurnedByFold = false;
        Narrowed = narrow;
        if (width.HasValue) SidebarWidth = width.Value;
    }

    public bool HasIconClose(Tab tab, Tab? active) =>
        IconColumn && !tab.IsPin && (tab == active || IconCloseOnEveryTab);
    public bool SidebarOnRight { get; set; }
    public bool NavigationOnLeft { get; set; }
    public bool CompactTabStrip { get; set; }
    public bool ShowGroupColourBelowTabs { get; set; }
    public bool HideSidebarUntilHover { get; set; }
    private bool foldToIcons;
    public bool FoldToIcons
    {
        get => foldToIcons;
        set
        {
            if (foldToIcons && !value && IconsTurnedByFold)
            {
                if (Sidebar != SidebarState.Hidden) TurnSidebarIcons();
                else IconsTurnedByFold = false;
            }
            foldToIcons = value;
        }
    }
    public bool IconsTurnedByFold { get; set; }

    public void TurnSidebarIcons()
    {
        Sidebar = Sidebar == SidebarState.Icons ? SidebarState.Full : SidebarState.Icons;
        IconsTurnedByFold = !IconsTurnedByFold;
    }

    public void ChooseTabPlacement(TabLayout placement, SidebarState sidebar, bool right)
    {
        Layout = placement;
        Sidebar = sidebar;
        SidebarOnRight = right;
        Narrowed = IconsTurnedByFold = false;
    }
    public bool SaysOpenedBehind { get; set; } = true;
    public bool FoldStaysPut { get; set; }
    public bool FloatingColumn { get; set; }
    public bool SquareFolded { get; set; }
    public bool SlidesColumn { get; set; }
    public bool LiveColumnReflow { get; set; }
    public bool ColumnStill { get; set; }
    public FastPages FastPages { get; set; } = FastPages.Never;
    public bool InstantMotion { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName(Scrollbars.PreferenceKey)]
    public bool ScrollbarsFade { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("sidebar.icons.pills")]
    public bool OpenedIconPills { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("motion.snappySpaces")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool SnappySpaces { get; set; }
    public bool ShowSidebarButton { get; set; }
    public bool ExtensionsAtTop { get; set; }
    public bool ExtensionsAtAddress { get; set; }
    public bool HideExtensionsButton { get; set; }
    public bool HideBookmarksButton { get; set; }
    public bool HideNewTabButton { get; set; }
    public bool HideProfileButton { get; set; }
    public bool ButtonsAtTop { get; set; }
    public bool PageCard { get; set; } = true;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SiteIcons { get => SiteIconsChoice ?? true; set => SiteIconsChoice = value; }
    [System.Text.Json.Serialization.JsonPropertyName("SiteIcons")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? SiteIconsChoice { get; set; }
    public bool RoomyTabs { get; set; }
    public bool RoomySquares { get; set; } = true;
    public PinCorner PinCorner { get; set; } = PinCorner.Rounded;
    public PinSize PinSize { get; set; }
    public bool ListPins { get; set; }
    public bool ListedPinTiles { get; set; }
    public bool PinFolders { get; set; } = true;
    public bool PinFolderPeek { get; set; }
    public bool PinPreviews { get; set; } = true;
    public bool TabPreviews { get; set; }
    public bool ShowPinCounts { get; set; } = true;
    public bool Previews(Tab tab, bool fromFolder = false) => PinPreviews &&
        (fromFolder || Layout == TabLayout.Sidebar) && (tab.IsPin || TabPreviews);
    public bool PinFolderKeepsOpen { get; set; }
    public bool PinCrossDeletes { get; set; }
    public bool DimWaitingPins { get; set; }
    public bool SwitcherLeavesOutPins { get; set; }
    public bool SwitcherKeys { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("tabs.switcherBehindFirst")] public bool SwitcherBehindFirst { get; set; }
    public bool TabNumberStays { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("tabs.shortcuts")] public bool ShowsTabShortcuts { get; set; }
    private TabKeyPins? tabKeyPins;
    private TabKeyPins? releaseTabKeyPins;
    private bool legacyLeavesOutPins;
    public TabKeyPins TabKeyPins
    {
        get => tabKeyPins ?? releaseTabKeyPins ?? (legacyLeavesOutPins ? TabKeyPins.None : TabKeyPins.All);
        set => tabKeyPins = value;
    }

    [System.Text.Json.Serialization.JsonPropertyName("tabs.keysPins")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseTabKeyPins
    {
        get => null;
        set => releaseTabKeyPins = value switch
        {
            "all" => TabKeyPins.All, "squares" => TabKeyPins.Squares, "none" => TabKeyPins.None, _ => null
        };
    }

    [System.Text.Json.Serialization.JsonPropertyName("tabs.keysLeaveOutPins")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyLeavesOutPins { get => false; set => legacyLeavesOutPins = value; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ShowsPinSquares => Layout == TabLayout.Sidebar && !IconColumn;
    [System.Text.Json.Serialization.JsonIgnore] public bool ShowsPinRows => ListPins && Layout == TabLayout.Sidebar;
    [System.Text.Json.Serialization.JsonIgnore] public bool ShowsListedPinTiles => ShowsPinRows && ListedPinTiles;
    public bool CountsForTabKeys(Tab tab) => !tab.IsPin || TabKeyPins == TabKeyPins.All ||
        TabKeyPins == TabKeyPins.Squares && !(ShowsPinRows && tab.PinnedAsRow);
    public bool HighContrastTabs { get; set; }
    public bool ArcSidebar { get; set; }
    public bool SpaceButtons { get; set; }
    public bool UsesSpaces { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("links.ask")] public bool AsksSpaceForLinks { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("links.ask.last")] public List<LinkChooser.Choice> LinkChoices { get; set; } = [];
    public bool SendsLinksToSpaces { get; set; }
    public List<SpaceRoute> SpaceRoutes { get; set; } = [];
    public Guid? SpaceForOtherLinks { get; set; }
    public bool SpaceDots { get; set; }
    public bool SpacePlus { get; set; } = true;
    public bool SpaceButtonsEveryProfile { get; set; }
    public bool SpaceHeading { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool ShowsSpaceHeading => UsesSpaces && SpaceHeading;
    public bool WrapSpaces { get; set; }
    public bool SpacesOnControl { get; set; }
    public bool PinsSameTab { get; set; }
    public bool PinSlash { get; set; }
    public bool PinControlNewTab { get; set; }
    public bool PinLinksOpenTabs { get; set; }
    public bool PinsPeek { get; set; } = true;
    public bool PinsGoHome { get; set; } = true;
    public bool ShowLoadingLine { get; set; }
    public bool ShowBack { get; set; } = true;
    public bool ShowForward { get; set; } = true;
    public bool ShowReload { get; set; } = true;
    public bool AlwaysShowAddress { get; set; }
    public bool FloatingAddressOnCommand { get; set; }
    public bool FloatingAddressOnClick { get; set; }
    public bool FieldHidesPage { get; set; }
    public bool FieldOnWindow { get; set; }
    public bool NewTabFieldHigh { get; set; }
    public bool RecentInNewTab { get; set; } = true;
    public bool BookmarksAfterHistory { get; set; }
    public bool FindOpenTabsOnLaunch { get; set; }
    public bool ReturnTakesTop { get; set; }
    public bool AddressAbovePage { get; set; }
    public bool ShowFullAddress { get; set; } = true;
    public bool ShowAddressOnActiveTab { get; set; } = true;
    public bool ShowBookmarksBar { get; set; }
    public bool BookmarksInSidebar { get; set; }
    public bool SidebarBookmarksReuseTab { get; set; }
    public bool BookmarksIconsOnly { get; set; }
    public bool BookmarksNewTabOnly { get; set; }
    public bool BookmarksFromMenu { get; set; }
    public bool GoToSelection { get; set; } = true;
    public bool OffersOtherBrowsers { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SideBookmarks => Layout == TabLayout.Sidebar && ShowBookmarksBar && BookmarksInSidebar;
    public bool BookmarksBarForTab(bool folded, bool blank) => ShowBookmarksBar && !SideBookmarks &&
        (folded && !(AlwaysShowAddress && AddressAbovePage)
            ? Layout == TabLayout.Sidebar && BookmarksNewTabOnly && blank
            : !BookmarksNewTabOnly || blank);
    public bool RestoreSession { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("start.fresh")]
    public bool StartsFresh { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public StartupMode StartupMode
    {
        get => StartsFresh ? StartupMode.NewTab : StartupMode.ContinueLast;
        set => StartsFresh = value == StartupMode.NewTab;
    }
    private bool keepWindowOpen;
    private bool closeWindowWithPage;
    public bool KeepWindowOpen
    {
        get => keepWindowOpen;
        set { keepWindowOpen = value; if (value) closeWindowWithPage = false; }
    }
    public bool CloseWindowWithPage
    {
        get => closeWindowWithPage;
        set { closeWindowWithPage = value; if (value) keepWindowOpen = false; }
    }
    public bool CloseUnderField { get; set; }
    public bool CopySelectedAddresses { get; set; }
    public bool ClickKeepsName { get; set; }
    public bool ClickRenames { get; set; }
    public bool DoubleClickTitleBar { get; set; }
    public bool ClearKeepsFront { get; set; }
    public NewTabPlacement NewTabPosition { get; set; } = NewTabPlacement.BesideCurrent;
    public bool NewTabRowOnTop { get; set; }
    public bool NewTabAfterCurrent { get; set; }
    public bool GroupControlLinks { get; set; }
    public bool LazyTabs { get; set; }
    public bool NewTabEveryTime { get; set; }
    public bool NewTabsPrivate { get; set; }
    public bool PrivateTabsInSeparateWindow { get; set; }
    public bool EscapeStopsLoading { get; set; }
    public bool FrontLinksBeside { get; set; } = true;
    public bool FloatingNewTab { get; set; }
    public bool CloseGroupedTabs { get; set; }
    public bool CloseToPreviousTab { get; set; }
    public bool CloseTabAfterApp { get; set; }
    public PageMemoryBudget OpenPageMemoryBudget { get; set; }
    public bool DimSleepingTabs { get; set; }
    public int CloseAfterHours { get; set; }
    public bool LaunchInTray { get; set; }
    public bool ConfirmQuit { get; set; }
    public WindowAction CloseButton { get; set; }
    public bool AskToSaveDownloads { get; set; }
    public bool RememberDownloadFolder { get; set; }
    public bool WarnDownloadingTwice { get; set; } = true;
    public bool AlwaysShowDownloads { get; set; }
    public bool ShowDownloadSpeed { get; set; }
    public bool DownloadIcons { get; set; }
    public string ScreenshotFolder { get; set; } = "";
    public bool ScreenshotsInDownloads { get; set; }
    public DownloadsOpening DownloadsOpening { get; set; }
    public bool PreviewMarkdown { get; set; } = true;
    public string DownloadFolder { get; set; } = "";
    // Machine-local destinations stay out of exported spaces and folder sync.
    public Dictionary<string, string> ProfileDownloadFolders { get; set; } = [];
    public Dictionary<Guid, string> SpaceDownloadFolders { get; set; } = [];
    public string HomePage { get; set; } = "";
    public string HomeColor { get; set; } = "";
    public string HomeImage { get; set; } = "";
    public bool HomeBookmarks { get; set; } = true;
    public bool HomeTiles { get; set; }
    public HomeTheme? HomeTheme { get; set; }
    public HomeTuning HomeTuning { get; set; } = new();
    public bool HomeThemeBehindSidebar { get; set; }
    public SearchEngine Engine { get; set; } = SearchEngine.BuiltIn[0];
    public SearchEngine? AlternateSearchEngine { get; set; }
    public SearchEngine? SavedCustomEngine { get; set; }
    public SearchEngine? SavedCustomAlternateEngine { get; set; }
    public bool SearchSuggestions { get; set; }
    public bool SearchesSites { get; set; } = true;

    public SearchEngine CustomEngine(bool alternate = false)
    {
        var selected = alternate ? AlternateSearchEngine : Engine;
        return selected?.IsCustom() == true ? selected :
            (alternate ? SavedCustomAlternateEngine : SavedCustomEngine) ?? SearchEngine.NewCustom();
    }

    public void ChooseSearchEngine(SearchEngine engine)
    {
        if (engine.IsCustom()) SavedCustomEngine = engine;
        else if (Engine?.IsCustom() == true) SavedCustomEngine = Engine;
        Engine = engine;
    }

    public void ChooseAlternateSearchEngine(SearchEngine? engine)
    {
        if (engine?.IsCustom() == true) SavedCustomAlternateEngine = engine;
        else if (AlternateSearchEngine?.IsCustom() == true) SavedCustomAlternateEngine = AlternateSearchEngine;
        AlternateSearchEngine = engine;
    }

    public bool AddressBarCommands { get; set; } = true;
    public bool Shield { get; set; } = true;
    public bool YouTubeAdFreeRequests { get; set; } = true;
    public List<string> PausedShieldSites { get; set; } = [];
    public bool UsesCustomFilters { get; set; }
    public string CustomFilters { get; set; } = "";
    public List<string> FilterSubscriptions { get; set; } = [];
    public bool BlockPopups { get; set; } = true;
    public bool PopupWindows { get; set; } = true;
    private bool? siteNotifications;
    [System.Text.Json.Serialization.JsonPropertyName("notifications.ask")]
    public bool SiteNotifications { get => siteNotifications ?? true; set => siteNotifications = value; }
    [System.Text.Json.Serialization.JsonPropertyName("SiteNotifications")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacySiteNotifications { get => null; set => siteNotifications ??= value; }
    private List<string> popupSites = [];
    public List<string> PopupSites { get => popupSites; set => popupSites = value ?? []; }
    private bool? stripTracking;
    [System.Text.Json.Serialization.JsonPropertyName("privacy.clickIDs")]
    public bool StripTracking { get => stripTracking ?? true; set => stripTracking = value; }

    // Older Windows profiles used the CLR property name. Prefer the release
    // key when both appear, regardless of their order in preferences.json.
    [System.Text.Json.Serialization.JsonPropertyName("StripTracking")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyStripTracking { get => null; set => stripTracking ??= value; }
    public bool GlobalPrivacyControl { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("sites.keep")] public bool KeepsSignIns { get; set; } = true;
    public bool SaveHistory { get; set; } = true;
    private bool savePasswords = true;
    public bool SavePasswords
    {
        get => savePasswords;
        set
        {
            if (savePasswords == value) return;
            savePasswords = value;
            PasswordGenerationRevision++;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public long PasswordGenerationRevision { get; private set; }
    [System.Text.Json.Serialization.JsonPropertyName(MessageCodeTarget.Key)]
    public bool OffersMessageCodes { get; set; }
    private bool fillsPasswords = true;
    [System.Text.Json.Serialization.JsonPropertyName("passwords.fill")]
    public bool FillsPasswords
    {
        get => fillsPasswords;
        set
        {
            if (fillsPasswords == value) return;
            fillsPasswords = value;
            PasswordFillRevision++;
            if (!value) PasswordProofDisabled?.Invoke();
        }
    }

    // An in-flight account choice cannot be revived by turning filling back on.
    [System.Text.Json.Serialization.JsonIgnore]
    public long PasswordFillRevision { get; private set; }

    private bool provePasswordFill;
    public static event Action? PasswordProofDisabled;
    [System.Text.Json.Serialization.JsonPropertyName("passwords.fill.prove")]
    public bool ProvePasswordFill
    {
        get => provePasswordFill;
        set
        {
            if (provePasswordFill == value) return;
            provePasswordFill = value;
            if (!value) PasswordProofDisabled?.Invoke();
        }
    }
    private bool fillsSavedAddresses;

    // Disabling a source retires any offer already displayed, even if the
    // user switches it back on before the pending choice returns.
    [System.Text.Json.Serialization.JsonIgnore]
    public long AddressFillRevision { get; private set; }

    [System.Text.Json.Serialization.JsonPropertyName("cards.fill")]
    public bool FillsSavedAddresses
    {
        get => fillsSavedAddresses;
        set { if (fillsSavedAddresses != value) { fillsSavedAddresses = value; AddressFillRevision++; } }
    }
    public bool NativeAutofill { get; set; }
    public bool DarkenPages { get; set; }
    public Dictionary<string, bool> DuskSites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool PeekLinks { get; set; } = true;
    public LinkPeekKey PeekModifier { get; set; } = LinkPeekKey.Shift;
    public bool KeepPeeksOpen { get; set; }
    public bool PeekOverview { get; set; }
    public Webmail EmailLinks { get; set; }
    public bool FindCenters { get; set; }
    public bool CapturesPages { get; set; } = true;
    public bool CopiesCapturesOnly { get; set; }
    public bool SleepTabs { get; set; } = true;
    public int SleepAfterMinutes { get; set; } = 30;
    public double DefaultZoom { get; set; } = 1;
    public bool WheelZoom { get; set; }
    public double ReaderFontSize { get; set; } = 18;
    private bool? backspaceGoesBack;

    [System.Text.Json.Serialization.JsonPropertyName("keys.backspaceBack")]
    public bool BackspaceGoesBack { get => backspaceGoesBack ?? false; set => backspaceGoesBack = value; }

    [System.Text.Json.Serialization.JsonPropertyName("BackspaceGoesBack")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyBackspaceGoesBack { get => null; set => backspaceGoesBack ??= value; }
    public bool GlobalLauncher { get; set; }
    public string? LauncherShortcut { get; set; }
    public bool LauncherInSearch { get; set; }
    public bool LauncherLittle { get; set; }
    public bool OpenLinksInLittle { get; set; }
    public bool LinksFindTabs { get; set; }
    public LittleFrame? LastLittleFrame { get; set; }

    // Older preferences files lack this key and retain their original tab behavior.
    // Profiles created before Welcome already chose their settings.
    public bool Welcomed { get; set; } = true;
    public string SettingsPage { get; set; } = "General";
    public static Preferences FreshInstall() => new() { OpenLinksInLittle = true, Welcomed = false, DeveloperToolsLite = false };
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.dock")] public InspectorDock DeveloperDock { get; set; } = InspectorDock.Bottom;
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.dock.width")] public double DeveloperDockWidth { get; set; } = InspectorLayout.DefaultExtent(InspectorDock.Right);
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.dock.height")] public double DeveloperDockHeight { get; set; } = InspectorLayout.DefaultExtent(InspectorDock.Bottom);
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.zoom")] public double InspectorZoom { get; set; } = 1;
    [System.Text.Json.Serialization.JsonPropertyName("developerTools.panels.order")] public string[] InspectorToolOrder { get; set; } = [];
    public bool EnableDeveloperTools { get; set; } = true;
    // Keep the keys and defaults aligned with the pinned macOS DevTools settings.
    [System.Text.Json.Serialization.JsonPropertyName("DeveloperJavaScriptSourceMaps")]
    public bool DeveloperJavaScriptSourceMaps { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("DeveloperCSSSourceMaps")]
    public bool DeveloperCSSSourceMaps { get; set; } = true;
    // Older Windows profiles already had the built-in Lite tools available.
    [System.Text.Json.Serialization.JsonPropertyName("devtools.lite")] public bool DeveloperToolsLite { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("devtools.full")] public bool DeveloperToolsFull { get; set; } = true;
    public Dictionary<string, string> Shortcuts { get; set; } = new(StringComparer.Ordinal);
}
