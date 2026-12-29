using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed class SettingsTransfer
{
    public const string FileFormat = "search-settings";
    private const int VersionNumber = 1;
    public const int Limit = 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new TransferTuningConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // These are standalone UTF-8 files. Escaping every non-ASCII rule as \uXXXX would
        // make some valid Search exports exceed the one-megabyte limit on Windows.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    private sealed class TransferTuningConverter : JsonConverter<HomeTuning>
    {
        public override HomeTuning? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            HomeTuningConverter.Decode(ref reader, importing: true);

        public override void Write(Utf8JsonWriter writer, HomeTuning value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value);
    }

    public SettingsTransfer() : this(FileFormat, VersionNumber) { }

    // Absent header fields in input have to stay absent, even though a newly created
    // transfer is a valid v1 file without the caller having to set format and version.
    [JsonConstructor]
    public SettingsTransfer(string? format, int version) => (Format, Version) = (format, version);

    // v1 keeps the allowlisted, portable window choices under layout. Unknown
    // switch names are ignored, as on Swift. Machine-local media hosting is excluded.
    public sealed record LayoutSettings
    {
        [JsonPropertyOrder(0)] public string? AddressPlace { get; init; }
        [JsonPropertyOrder(1)] public string? AddressWidth { get; init; }
        [JsonPropertyOrder(2)] public double? GlassClear { get; init; }
        [JsonPropertyOrder(3)] public double? GlassGrain { get; init; }
        [JsonPropertyOrder(4)] public string? GlassStyle { get; init; }
        [JsonPropertyOrder(5)] public string? HomeTheme { get; init; }
        [JsonPropertyOrder(6)] public HomeTuning? HomeTuning { get; init; }
        [JsonPropertyOrder(7)] public string? PinCorner { get; init; }
        [JsonPropertyOrder(8)] public string? PinSize { get; init; }
        [JsonPropertyOrder(9)] public bool? SideIcons { get; init; }
        [JsonPropertyOrder(10)] public double? SidePanelWidth { get; init; }
        [JsonPropertyOrder(11)] public double? SideWidth { get; init; }
        [JsonPropertyOrder(12)] public Dictionary<string, bool>? Switches { get; init; }
    }

    // Search writes keys in alphabetical order.
    public bool? BlocksAdsAndTrackers { get; init; }
    public bool? CompactTabStrip { get; init; }
    public string? CustomFilters { get; init; }
    public string[]? FilterSubscriptions { get; init; }
    public string? Format { get; init; }
    public bool? GroupsCommandLinks { get; init; }
    public LayoutSettings? Layout { get; init; }
    public string? Look { get; init; }
    public bool? NavigationOnLeft { get; init; }
    public bool? NewTabAfterCurrent { get; init; }
    public string? NewTabPosition { get; init; }
    public bool? RemovesClickIDs { get; init; }
    public bool? RoomyTabs { get; init; }
    public bool? SendsPrivacySignal { get; init; }
    public bool? ShowsBookmarksBar { get; init; }
    public bool? ShowsGroupColourBelowTabs { get; init; }
    public bool? Sidebar { get; init; }
    public bool? SidebarHides { get; init; }
    public string? SidebarPosition { get; init; }
    public bool? SleepsTabs { get; init; }
    public bool? UsesCustomFilters { get; init; }
    public int Version { get; init; }

    public static SettingsTransfer Capture(Preferences preferences) => new()
    {
        Format = FileFormat,
        Version = VersionNumber,
        Layout = CaptureLayout(preferences),
        Look = preferences.Look.ToString().ToLowerInvariant(),
        Sidebar = preferences.Layout == TabLayout.Sidebar,
        SidebarPosition = preferences.SidebarOnRight ? "right" : "left",
        SidebarHides = preferences.HideSidebarUntilHover,
        RoomyTabs = preferences.RoomyTabs,
        ShowsGroupColourBelowTabs = preferences.ShowGroupColourBelowTabs,
        CompactTabStrip = preferences.CompactTabStrip,
        NavigationOnLeft = preferences.NavigationOnLeft,
        ShowsBookmarksBar = preferences.ShowBookmarksBar,
        NewTabPosition = preferences.NewTabPosition switch
        {
            NewTabPlacement.End => "end",
            NewTabPlacement.Top => "top",
            _ => "next"
        },
        NewTabAfterCurrent = preferences.NewTabAfterCurrent,
        GroupsCommandLinks = preferences.GroupControlLinks,
        SleepsTabs = preferences.SleepTabs,
        BlocksAdsAndTrackers = preferences.Shield,
        RemovesClickIDs = preferences.StripTracking,
        SendsPrivacySignal = preferences.GlobalPrivacyControl,
        UsesCustomFilters = preferences.UsesCustomFilters,
        CustomFilters = preferences.CustomFilters,
        FilterSubscriptions = global::Search.Core.CustomFilters.NewSubscriptions(preferences.FilterSubscriptions, []).ToArray()
    };

    private static readonly (string Name, string Label, Func<Preferences, bool> Get, Action<Preferences, bool> Set)[] LayoutSwitches =
    [
        ("slidesColumn", "Slide the column in and out", p => p.SlidesColumn, (p, v) => p.SlidesColumn = v),
        ("doorsUp", "Column buttons at the top", p => p.ButtonsAtTop, (p, v) => p.ButtonsAtTop = v),
        ("evenHelm", "Space out back, forward and reload", p => p.EvenNavigation, (p, v) => p.EvenNavigation = v),
        ("columnStill", "Move the window by its top only", p => p.ColumnStill, (p, v) => p.ColumnStill = v),
        ("extensionsAtAddress", "Extensions by the address", p => p.ExtensionsAtAddress, (p, v) => p.ExtensionsAtAddress = v),
        ("extensionsAtTop", "Extensions at the top", p => p.ExtensionsAtTop, (p, v) => p.ExtensionsAtTop = v),
        ("iconCrossInMiddle", "Close button in the middle of the icon", p => p.IconCloseInMiddle, (p, v) => p.IconCloseInMiddle = v),
        ("iconCrossOnEvery", "Close button on every tab", p => p.IconCloseOnEveryTab, (p, v) => p.IconCloseOnEveryTab = v),
        ("openedIconPills", "Opened icons as one pill per tab", p => p.OpenedIconPills, (p, v) => p.OpenedIconPills = v),
        ("narrowsToIcons", "Narrow the column to icons", p => p.NarrowsToIcons, (p, v) => p.NarrowsToIcons = v),
        ("siteOnlyAddress", "Show only the site in the address bar", p => !p.ShowFullAddress, (p, v) => p.ShowFullAddress = !v),
        ("showsPinCounts", "Unread counts on pins", p => p.ShowPinCounts, (p, v) => p.ShowPinCounts = v),
        ("roomySquares", "Bigger pinned squares", p => p.RoomySquares, (p, v) => p.RoomySquares = v),
        ("foldButton", "Sidebar button", p => p.ShowSidebarButton, (p, v) => p.ShowSidebarButton = v),
        ("foldsToIcons", "Fold the column to icons", p => p.FoldToIcons, (p, v) => p.FoldToIcons = v),
        ("foldStaysPut", "Only Ctrl+S brings the folded column back", p => p.FoldStaysPut, (p, v) => p.FoldStaysPut = v),
        ("stripHelm", "Back, forward and reload in the strip", p => p.StripNavigation, (p, v) => p.StripNavigation = v),
        ("cards", "Page cards", p => p.PageCard, (p, v) => p.PageCard = v),
        ("cardsInFullScreen", "Keep the card in full screen", p => p.CardsInFullScreen, (p, v) => p.CardsInFullScreen = v),
        ("floatingColumn", "Float the hidden column as a card", p => p.FloatingColumn, (p, v) => p.FloatingColumn = v),
        ("lightsInFullScreen", "Window buttons beside full-screen tabs", p => p.LightsInFullScreen, (p, v) => p.LightsInFullScreen = v),
        ("menuBarOverPage", "Menu bar over the full-screen page", p => p.MenuBarOverPage, (p, v) => p.MenuBarOverPage = v),
        ("squareFolded", "Square corners with the column folded", p => p.SquareFolded, (p, v) => p.SquareFolded = v),
        ("scrollbarsFade", "Fade scroll bars after scrolling", p => p.ScrollbarsFade, (p, v) => p.ScrollbarsFade = v),
        ("glass", "Glass", p => p.Glass, (p, v) => p.Glass = v),
        ("glassPages", "Pages on the glass", p => p.GlassPages, (p, v) => p.GlassPages = v),
        ("liquidTabs", "Liquid Glass tab", p => p.LiquidTabs, (p, v) => p.LiquidTabs = v),
        ("liquidPins", "Glass on pinned squares", p => p.LiquidPins, (p, v) => p.LiquidPins = v),
        ("addressLine", "Always show the address bar", p => p.AlwaysShowAddress, (p, v) => p.AlwaysShowAddress = v),
        ("pageColourAddress", "Page colour in the address bar", p => p.PageColourAddress, (p, v) => p.PageColourAddress = v),
        ("paneToolbars", "Toolbar on each split page", p => p.PaneToolbars, (p, v) => p.PaneToolbars = v),
        ("panelToolbarBeside", "Toolbar beside the Side Panel", p => p.PanelBeside, (p, v) => p.PanelBeside = v),
        ("panelToolbar", "Side Panel toolbar", p => p.PanelToolbar, (p, v) => p.PanelToolbar = v),
        ("floatingAddressOnCommand", "Floating address field on CtrlL", p => p.FloatingAddressOnCommand, (p, v) => p.FloatingAddressOnCommand = v),
        ("floatingAddressOnClick", "Floating field on address click", p => p.FloatingAddressOnClick, (p, v) => p.FloatingAddressOnClick = v),
        ("hidesBack", "Hide Back", p => !p.ShowBack, (p, v) => p.ShowBack = !v),
        ("hidesForward", "Hide Forward", p => !p.ShowForward, (p, v) => p.ShowForward = !v),
        ("hidesReload", "Hide Reload", p => !p.ShowReload, (p, v) => p.ShowReload = !v),
        ("hidesExtensionsDoor", "Hide the extensions button", p => p.HideExtensionsButton, (p, v) => p.HideExtensionsButton = v),
        ("hidesBookmarksDoor", "Hide the bookmarks button", p => p.HideBookmarksButton, (p, v) => p.HideBookmarksButton = v),
        ("hidesNewTabRow", "Hide the new tab row", p => p.HideNewTabButton, (p, v) => p.HideNewTabButton = v),
        ("hidesProfileDoor", "Hide the profile button", p => p.HideProfileButton, (p, v) => p.HideProfileButton = v),
        ("newTabRowOnTop", "New tab row at the top", p => p.NewTabRowOnTop, (p, v) => p.NewTabRowOnTop = v),
        ("showsTabShortcuts", "Tab numbers while Ctrl is held", p => p.ShowsTabShortcuts, (p, v) => p.ShowsTabShortcuts = v),
        ("showsReading", "Reading progress", p => p.ShowsReading, (p, v) => p.ShowsReading = v),
        ("showsTabMemory", "Tab memory on hover", p => p.ShowsTabMemory, (p, v) => p.ShowsTabMemory = v),
        ("showsLoadingLine", "Loading line above the page", p => p.ShowLoadingLine, (p, v) => p.ShowLoadingLine = v),
        ("pinColours", "Pin colours", p => p.PinColours, (p, v) => p.PinColours = v),
        ("tabPreviews", "Tab previews", p => p.TabPreviews, (p, v) => p.TabPreviews = v),
        ("listsPins", "Pins as a list", p => p.ListPins, (p, v) => p.ListPins = v),
        ("listedPinsTiles", "Tiles for listed pins", p => p.ListedPinTiles, (p, v) => p.ListedPinTiles = v),
        ("spaceButtons", "Space buttons", p => p.SpaceButtons, (p, v) => p.SpaceButtons = v),
        ("spaceDots", "Space dots", p => p.SpaceDots, (p, v) => p.SpaceDots = v),
        ("spacePlus", "Add space button", p => p.SpacePlus, (p, v) => p.SpacePlus = v),
        ("spaceHeading", "Space heading", p => p.SpaceHeading, (p, v) => p.SpaceHeading = v),
        ("spreadDoor", "Spaces overview button", p => p.SpacesSpread, (p, v) => p.SpacesSpread = v),
        ("arcSidebar", "Arc-style sidebar", p => p.ArcSidebar, (p, v) => p.ArcSidebar = v),
        ("bookmarksInSidebar", "Bookmarks in the sidebar", p => p.BookmarksInSidebar, (p, v) => p.BookmarksInSidebar = v),
        ("sideBookmarksReuse", "Sidebar bookmarks go to their open tab", p => p.SidebarBookmarksReuseTab, (p, v) => p.SidebarBookmarksReuseTab = v),
        ("bookmarksNewTabOnly", "Bookmarks on new tabs only", p => p.BookmarksNewTabOnly, (p, v) => p.BookmarksNewTabOnly = v),
        ("bookmarksIconsOnly", "Bookmarks as icons", p => p.BookmarksIconsOnly, (p, v) => p.BookmarksIconsOnly = v),
        ("floatingNewTab", "Floating new tab", p => p.FloatingNewTab, (p, v) => p.FloatingNewTab = v),
        ("fieldHidesPage", "Hide the page behind the field", p => p.FieldHidesPage, (p, v) => p.FieldHidesPage = v),
        ("fieldOnWindow", "Address field on the window", p => p.FieldOnWindow, (p, v) => p.FieldOnWindow = v),
        ("newTabFieldHigh", "New tab field higher up", p => p.NewTabFieldHigh, (p, v) => p.NewTabFieldHigh = v),
        ("homeThemeBehindSidebar", "Home theme behind the sidebar", p => p.HomeThemeBehindSidebar, (p, v) => p.HomeThemeBehindSidebar = v)
    ];

    private static LayoutSettings CaptureLayout(Preferences p) => new()
    {
        Switches = LayoutSwitches.OrderBy(x => x.Name).ToDictionary(x => x.Name, x => x.Get(p)),
        SideIcons = (p.Sidebar == SidebarState.Icons) != p.IconsTurnedByFold,
        SideWidth = p.SidebarWidth,
        SidePanelWidth = p.SidePanelWidth,
        PinSize = p.PinSize.ToString().ToLowerInvariant(),
        PinCorner = p.PinCorner.ToString().ToLowerInvariant(),
        AddressWidth = p.AddressWidthName,
        AddressPlace = p.AddressAbovePage ? "page" : "side",
        GlassStyle = p.StoredGlassStyle,
        GlassGrain = p.GlassGrain,
        GlassClear = p.GlassClear,
        HomeTheme = p.HomeTheme is { } theme && theme != Search.Core.HomeTheme.Image ? theme.ToString().ToLowerInvariant() : null,
        HomeTuning = p.HomeTuning
    };

    public string[] NewSubscriptions(Preferences preferences) =>
        global::Search.Core.CustomFilters.NewSubscriptions(FilterSubscriptions ?? [], preferences.FilterSubscriptions).ToArray();

    public static SettingsTransfer ReadFile(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a regular Search settings JSON file.");
        return Read(ImportFile.Read(path, Limit));
    }

    public void WriteFile(string path)
    {
        var data = Encode();
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".search-settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(data);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static SettingsTransfer Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > Limit) throw new InvalidDataException("This settings file is larger than 1 MiB.");
        if (bytes.StartsWith(System.Text.Encoding.UTF8.Preamble))
            bytes = bytes[System.Text.Encoding.UTF8.Preamble.Length..];
        var settings = JsonSerializer.Deserialize<SettingsTransfer>(bytes, Options);
        if (settings?.Format != FileFormat) throw new InvalidDataException("This file is not a Search settings export.");
        if (settings.Version != VersionNumber) throw new InvalidDataException("This settings file needs a supported Search version.");
        if (settings.FilterSubscriptions?.Any(address => address == null) == true)
            throw new InvalidDataException("Each filter subscription must be a URL string.");
        return settings;
    }

    public byte[] Encode()
    {
        if (CustomFilters?.Length > Limit) throw new InvalidDataException("This settings file is larger than 1 MiB.");
        var data = JsonSerializer.SerializeToUtf8Bytes(this, Options);
        if (data.Length > Limit) throw new InvalidDataException("This settings file is larger than 1 MiB.");
        return data;
    }

    public IReadOnlyList<string> ProtectionsTurnedOff(Preferences preferences)
    {
        var disabled = new List<string>();
        if (preferences.Shield && BlocksAdsAndTrackers == false) disabled.Add("Block ads and trackers");
        if (preferences.StripTracking && RemovesClickIDs == false) disabled.Add("Remove click trackers from links");
        if (preferences.GlobalPrivacyControl && SendsPrivacySignal == false) disabled.Add("Send Global Privacy Control");
        if (preferences.UsesCustomFilters && UsesCustomFilters == false) disabled.Add("your custom filters");
        return disabled;
    }

    public IReadOnlyList<string> Preview(Preferences preferences)
    {
        var changes = new List<string>();
        void Add<T>(string label, T current, T? incoming, Func<T, string>? show = null) where T : struct
        {
            if (incoming is not T value) return;
            show ??= x => x.ToString()!;
            if (!EqualityComparer<T>.Default.Equals(current, value)) changes.Add($"{label}   {show(current)} → {show(value)}");
        }
        if (Look is "system" or "light" or "dark") Add("Appearance", preferences.Look,
            Look == "system" ? global::Search.Core.Look.System : Look == "light" ? global::Search.Core.Look.Light : global::Search.Core.Look.Dark,
            x => x.ToString());
        Add("Vertical tabs", preferences.Layout == TabLayout.Sidebar, Sidebar, x => x ? "On" : "Off");
        if (SidebarPosition is "left" or "right") Add("Column position", preferences.SidebarOnRight, SidebarPosition == "right", x => x ? "Right" : "Left");
        Add("Hide the column", preferences.HideSidebarUntilHover, SidebarHides, x => x ? "On" : "Off");
        Add("Roomier tabs", preferences.RoomyTabs, RoomyTabs, x => x ? "On" : "Off");
        Add("Group colour below tabs", preferences.ShowGroupColourBelowTabs, ShowsGroupColourBelowTabs, x => x ? "On" : "Off");
        Add("Compact tab strip", preferences.CompactTabStrip, CompactTabStrip, x => x ? "On" : "Off");
        Add("Navigation on the left", preferences.NavigationOnLeft, NavigationOnLeft, x => x ? "On" : "Off");
        Add("Bookmarks bar", preferences.ShowBookmarksBar, ShowsBookmarksBar, x => x ? "On" : "Off");
        if (NewTabPosition is "top" or "end" or "next") Add("New tabs", preferences.NewTabPosition,
            NewTabPosition == "top" ? NewTabPlacement.Top : NewTabPosition == "end" ? NewTabPlacement.End : NewTabPlacement.BesideCurrent);
        Add("New tab after the current one", preferences.NewTabAfterCurrent, NewTabAfterCurrent, x => x ? "On" : "Off");
        Add("Group links opened with Ctrl", preferences.GroupControlLinks, GroupsCommandLinks, x => x ? "On" : "Off");
        Add("Sleep unused tabs", preferences.SleepTabs, SleepsTabs, x => x ? "On" : "Off");
        Add("Block ads and trackers", preferences.Shield, BlocksAdsAndTrackers, x => x ? "On" : "Off");
        Add("Remove click trackers", preferences.StripTracking, RemovesClickIDs, x => x ? "On" : "Off");
        Add("Privacy signal", preferences.GlobalPrivacyControl, SendsPrivacySignal, x => x ? "On" : "Off");
        if (UsesCustomFilters is bool enabled && preferences.UsesCustomFilters != enabled) changes.Add(enabled ? "Turn on custom filters" : "Turn off custom filters");
        if (CustomFilters != null && preferences.CustomFilters != CustomFilters) changes.Add(CustomFilters.Length == 0 ? "Clear custom rules" : preferences.CustomFilters.Length == 0 ? "Add custom rules" : "Replace custom rules");
        if (Layout?.Switches is { } switches)
            foreach (var item in LayoutSwitches)
                if (switches.TryGetValue(item.Name, out var value) && item.Get(preferences) != value)
                    changes.Add($"{item.Label}   {(item.Get(preferences) ? "On" : "Off")} → {(value ? "On" : "Off")}");
        if (Layout?.SideIcons != null && preferences.IconsTurnedByFold) changes.Add("Clear the temporary column fold");
        if (Layout?.SideIcons is bool icons && (preferences.Sidebar == SidebarState.Icons) != icons) changes.Add("Icons only");
        if (Layout?.AddressPlace is "page" or "side" && preferences.AddressAbovePage != (Layout.AddressPlace == "page")) changes.Add("Address position");
        if (Layout?.SideWidth is double width && double.IsFinite(width) && width >= Metrics.sideMin && width <= Metrics.sideMax && preferences.SidebarWidth != width) changes.Add("Column width");
        if (Layout?.SidePanelWidth is double panelWidth && double.IsFinite(panelWidth) && panelWidth >= 300 && panelWidth <= 640 && preferences.SidePanelWidth != panelWidth) changes.Add("Side Panel width");
        if (Layout?.PinSize is "compact" or "large" && Enum.TryParse<PinSize>(Layout.PinSize, true, out var pinSize) && preferences.PinSize != pinSize) changes.Add("Pinned square size");
        if (Layout?.PinCorner is "sharp" or "boxy" or "rounded" or "round" && Enum.TryParse<PinCorner>(Layout.PinCorner, true, out var pinCorner) && preferences.PinCorner != pinCorner) changes.Add("Pinned square corners");
        if (Layout?.AddressWidth is "small" or "medium" && Enum.TryParse<AddressWidth>(Layout.AddressWidth, true, out var addressWidth) && preferences.AddressWidth != addressWidth) changes.Add("Address width");
        if (Layout?.GlassStyle is "frosted" or "liquid" && (preferences.GlassStyle == GlassStyle.Liquid) != (Layout.GlassStyle == "liquid")) changes.Add("Glass style");
        if (Layout?.GlassGrain is double grain && double.IsFinite(grain) && grain >= 0 && grain <= 1 && preferences.GlassGrain != grain) changes.Add("Glass grain");
        if (Layout?.GlassClear is double clear && double.IsFinite(clear) && clear >= 0 && clear <= 1 && preferences.GlassClear != clear) changes.Add("Glass clarity");
        if (Layout?.HomeTheme is "off" or "solid" or "gradient" && Enum.TryParse<HomeTheme>(Layout.HomeTheme, true, out var theme) && preferences.HomeTheme != theme) changes.Add("Home theme");
        if (Layout?.HomeTuning is { } tuning && Valid(tuning) && preferences.HomeTuning != tuning) changes.Add("Replace Home colours and theme adjustments");
        changes.Sort(StringComparer.Ordinal);
        return changes;
    }

    private static bool Valid(HomeTuning tuning) => double.IsFinite(tuning.Angle) && tuning.Angle is >= 0 and <= 360 &&
        new[] { tuning.Intensity, tuning.FieldClarity, tuning.StickerDensity, tuning.StickerScale }.All(x => double.IsFinite(x) && x is >= 0 and <= 1) &&
        new[] { tuning.Solid, tuning.GradientA, tuning.GradientB }.All(x => x is { Length: 7 } && x[0] == '#' && x[1..].All(Uri.IsHexDigit));

    public void Apply(Preferences preferences, bool addSubscriptions = false)
    {
        ApplyLayout(preferences);
        preferences.Look = Look switch
        {
            "system" => global::Search.Core.Look.System,
            "light" => global::Search.Core.Look.Light,
            "dark" => global::Search.Core.Look.Dark,
            _ => preferences.Look
        };
        if (Sidebar is bool sidebar)
            preferences.Layout = sidebar ? TabLayout.Sidebar : TabLayout.AcrossTop;
        if (SidebarPosition is "left" or "right")
            preferences.SidebarOnRight = SidebarPosition == "right";
        if (SidebarHides is bool hidden)
            preferences.HideSidebarUntilHover = hidden;
        if (RoomyTabs is bool roomy)
            preferences.RoomyTabs = roomy;
        if (ShowsBookmarksBar is bool bookmarks)
            preferences.ShowBookmarksBar = bookmarks;
        preferences.ShowGroupColourBelowTabs = ShowsGroupColourBelowTabs ?? preferences.ShowGroupColourBelowTabs;
        preferences.CompactTabStrip = CompactTabStrip ?? preferences.CompactTabStrip;
        preferences.NavigationOnLeft = NavigationOnLeft ?? preferences.NavigationOnLeft;
        preferences.GroupControlLinks = GroupsCommandLinks ?? preferences.GroupControlLinks;
        preferences.NewTabAfterCurrent = NewTabAfterCurrent ?? preferences.NewTabAfterCurrent;
        preferences.NewTabPosition = NewTabPosition switch
        {
            "top" => NewTabPlacement.Top,
            "end" => NewTabPlacement.End,
            "next" => NewTabPlacement.BesideCurrent,
            _ => preferences.NewTabPosition
        };
        if (SleepsTabs is bool sleep)
            preferences.SleepTabs = sleep;
        if (BlocksAdsAndTrackers is bool shield)
            preferences.Shield = shield;
        if (RemovesClickIDs is bool cleanLinks)
            preferences.StripTracking = cleanLinks;
        if (SendsPrivacySignal is bool privacySignal)
            preferences.GlobalPrivacyControl = privacySignal;
        if (addSubscriptions) preferences.FilterSubscriptions.AddRange(NewSubscriptions(preferences));
        preferences.CustomFilters = CustomFilters ?? preferences.CustomFilters;
        preferences.UsesCustomFilters = UsesCustomFilters ?? preferences.UsesCustomFilters;
    }

    private void ApplyLayout(Preferences p)
    {
        if (Layout is not { } layout) return;
        if (layout.Switches is { } switches)
            foreach (var item in LayoutSwitches) if (switches.TryGetValue(item.Name, out var value)) item.Set(p, value);
        if (layout.SideIcons is bool icons)
        {
            p.IconsTurnedByFold = false;
            p.Sidebar = icons ? SidebarState.Icons : SidebarState.Full;
        }
        if (layout.AddressPlace is "page" or "side") p.AddressAbovePage = layout.AddressPlace == "page";
        if (layout.SideWidth is double width && double.IsFinite(width) && width >= Metrics.sideMin && width <= Metrics.sideMax) p.SidebarWidth = width;
        if (layout.SidePanelWidth is double panelWidth && double.IsFinite(panelWidth) && panelWidth >= 300 && panelWidth <= 640) p.SidePanelWidth = panelWidth;
        if (layout.PinSize is "compact" or "large" && Enum.TryParse<PinSize>(layout.PinSize, true, out var size)) p.PinSize = size;
        if (layout.PinCorner is "sharp" or "boxy" or "rounded" or "round" && Enum.TryParse<PinCorner>(layout.PinCorner, true, out var corner)) p.PinCorner = corner;
        if (layout.AddressWidth is "small" or "medium" && Enum.TryParse<AddressWidth>(layout.AddressWidth, true, out var addressWidth)) p.AddressWidth = addressWidth;
        if (layout.GlassStyle is "frosted" or "liquid") p.GlassStyle = layout.GlassStyle == "liquid" ? GlassStyle.Liquid : GlassStyle.Frosted;
        if (layout.GlassGrain is double grain && double.IsFinite(grain) && grain >= 0 && grain <= 1) p.GlassGrain = grain;
        if (layout.GlassClear is double clear && double.IsFinite(clear) && clear >= 0 && clear <= 1) p.GlassClear = clear;
        if (layout.HomeTheme is "off" or "solid" or "gradient" && Enum.TryParse<HomeTheme>(layout.HomeTheme, true, out var theme)) p.HomeTheme = theme;
        if (layout.HomeTuning is { } tuning && Valid(tuning)) p.HomeTuning = tuning;
    }
}
