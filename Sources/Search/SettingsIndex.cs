using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class WpfSettings
{
    // Keep localized Windows labels and explanations searchable alongside
    // the release keywords. Profile paths and current shortcuts stay dynamic.
    internal sealed class SettingEntry(string id, string label, string icon, string page, string group,
        string words, params string[] aliases)
    {
        internal readonly string Id = id;
        internal readonly string Label = label;
        internal readonly string Icon = icon;
        internal readonly string Page = page;
        internal readonly string[] Aliases = aliases;
        internal readonly string Text = $"{page} {group} {label} {words} {StaticPresentation(label).Detail} {Explanation(label)}";

        // Terms have already been split on whitespace. Match the fields
        // separately so each keystroke doesn't copy every setting's keywords.
        internal bool Matches(string[] terms, string extra = "", string? section = null, bool advanced = false)
        {
            foreach (var term in terms)
                if (!Contains(Text, term) && !Contains(extra, term) &&
                    (section == null || !Contains(section, term)) && (!advanced || !Contains("advanced", term)))
                    return false;
            return terms.Length != 0;
        }

        internal static bool Contains(string text, string term) => term.Length == 1
            ? Fuzzy.StartsWord(term, text) : text.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private static class Index
    {
        internal static readonly SettingEntry[] Rows = ReleaseSettings();
        internal static readonly Dictionary<string, SettingEntry> ByName = new(StringComparer.Ordinal);

        static Index()
        {
            foreach (var row in Rows)
            {
                ByName.Add(row.Id, row);
                ByName.Add(row.Label, row);
                foreach (var alias in row.Aliases) ByName.Add(alias, row);
            }
        }
    }

    internal static IReadOnlyList<SettingEntry> SearchEntries => Index.Rows;
    internal static (string Words, string Icon) ReleaseRow(string name) =>
        Index.ByName.TryGetValue(name, out var row) ? (row.Text, row.Icon) : ("", "");
    private static string ReleaseWords(string name) => ReleaseRow(name).Words;

    // Section names and ordering follow SettingsIndex.swift. A heading only appears
    // when at least one of its rows passes the current search.
    private sealed record SettingsGroup(string Title, string Icon, bool Advanced);
    // Collect matches without mounting each one on a temporary WPF panel.
    // A deferred row needs only its title for counts, dividers and navigation.
    private readonly record struct SettingsPart(FrameworkElement? Element = null, SettingsGroup? Group = null,
        string? Title = null, Func<FrameworkElement>? Create = null)
    {
        public static implicit operator SettingsPart(FrameworkElement element) =>
            new(element, Title: AutomationProperties.GetAutomationId(element) == "SettingsRow"
                ? AutomationProperties.GetName(element) : null);
    }

    private sealed record SettingsDestination(string Page, SettingsGroup Group, string? FirstRow);
    private static readonly object Standalone = new();
    private SettingsGroup? pendingSection;
    private string sectionIcon = "\uE713";
    private string? sectionTitle;
    private bool renderingAdvanced;
    private readonly HashSet<string> expanded = new();
    private SettingsDestination? destination;

    private void AddUpdateSettings()
    {
        var updates = app.Updates;
        var panel = new StackPanel { MaxWidth = 283 };
        AutomationProperties.SetAutomationId(panel, "updates.version");
        var status = Design.Text("", "Muted", 12);
        status.TextWrapping = TextWrapping.Wrap;
        var actions = new WrapPanel();
        panel.Children.Add(status);
        panel.Children.Add(actions);
        void RefreshState()
        {
            var state = updates.State;
            status.Text = state.Message;
            if (updates.HasProvider && !state.IsBusy && state.Stage != UpdateStage.Ready)
                status.Text += state.LastChecked is { } last
                    ? $" Last checked {last.LocalDateTime:g}. Checks hourly." : " Checks hourly.";
            actions.Children.Clear();
            if (!updates.HasProvider || state.IsBusy) return;
            if (state.CanInstall) ActionButton(updates.InstallAction, () => _ = updates.InstallAsync());
            else if (state.Stage == UpdateStage.Ready) ActionButton(updates.ReadyAction, app.ActOnUpdate);
            else ActionButton("Check for updates", () => _ = updates.CheckAsync());
            if (updates.UsesGitHub) ActionButton("Release notes", () => App.OpenSystem(GitHubUpdates.Releases));
            if (updates.ShouldShowNotice) ActionButton("Dismiss notice", app.DismissUpdateNotice);
        }
        void ActionButton(string name, Action action)
        {
            var button = Design.Button(Design.Text(name, "Ink", 12), name, action, "Tile");
            button.Margin = new Thickness(0, 4, 4, 0);
            actions.Children.Add(button);
        }
        panel.Loaded += (_, _) => { updates.Changed += RefreshState; RefreshState(); };
        panel.Unloaded += (_, _) => updates.Changed -= RefreshState;
        RefreshState();
        Row("Windows updates", panel);
    }

    private void AddProxySettings(bool regular, bool inPrivate)
    {
        if (regular) AddRoute("Proxy", Prefs.Proxy ?? new(), value => Prefs.Proxy = value,
            "Applies to regular windows and, by default, private windows.");
        if (inPrivate) AddRoute("Private proxy", Prefs.PrivateProxy ?? new(), value => Prefs.PrivateProxy = value,
            "Off uses the regular proxy setting. Private tabs exclude extensions.");

        void AddRoute(string row, ProxySettingsValue stored, Action<ProxySettingsValue> save, string scope)
        {
            var mode = stored.Mode;
            var panel = new StackPanel { MaxWidth = 278 };
            var modeLine = new WrapPanel();
            var location = new DockPanel { Margin = new Thickness(0, 5, 0, 2) };
            var host = Design.Entry(row + " host", stored.Host);
            var port = Design.Entry(row + " port", stored.Port);
            host.ToolTip = "Hostname or IP address";
            port.ToolTip = "Port";
            port.Width = 69;
            port.MaxLength = 5;
            port.Margin = new Thickness(5, 0, 0, 0);
            DockPanel.SetDock(port, Dock.Right);
            location.Children.Add(port);
            location.Children.Add(host);
            var state = Design.Text("", "Muted", 11.5);
            state.TextWrapping = TextWrapping.Wrap;
            state.Margin = new Thickness(0, 3, 0, 0);
            var apply = Design.Button("Save", $"Save {row.ToLowerInvariant()} settings", () =>
            {
                var candidate = mode == ProxyMode.Off ? new ProxySettingsValue() :
                    new ProxySettingsValue(mode, host.Text.Trim(), port.Text.Trim());
                if (candidate.Validation is { } problem) { state.Text = problem; return; }
                save(candidate);
                Changed();
                state.Text = "Saved. Exit Search from the tray and reopen it to apply this change.";
            }, "Tile");
            apply.Margin = new Thickness(5, 0, 0, 0);
            void Choose(ProxyMode selected)
            {
                mode = selected;
                var label = selected switch { ProxyMode.Http => "HTTP", ProxyMode.Socks5 => "SOCKS5", _ => "Off" };
                modeLine.Children.Clear();
                modeLine.Children.Add(Picker(row + " type", label,
                    [("Off", () => Choose(ProxyMode.Off)), ("HTTP", () => Choose(ProxyMode.Http)), ("SOCKS5", () => Choose(ProxyMode.Socks5))]));
                modeLine.Children.Add(apply);
                location.Visibility = selected == ProxyMode.Off ? Visibility.Collapsed : Visibility.Visible;
                state.Text = scope + (selected == ProxyMode.Off ? " Changes apply after restarting Search." :
                    " Enter the server and port. Restart Search to apply this change.");
            }
            Choose(mode);
            panel.Children.Add(modeLine);
            panel.Children.Add(location);
            panel.Children.Add(state);
            Row(row, panel);
        }
    }

    private void ApplySettingsTheme()
    {
        Design.Apply(this, Prefs.Look);
        var dark = Design.IsDark(Prefs.Look);
        void Tone(string name, byte light, byte dim)
        {
            var value = dark ? dim : light;
            Resources[name] = SystemParameters.HighContrast
                ? (name == "SettingsCaption" ? SystemColors.WindowTextBrush : SystemColors.WindowBrush) :
                new SolidColorBrush(Color.FromRgb(value, value, value));
        }
        Tone("SettingsRail", 0xf8, 0x22);
        Tone("SettingsIcon", 0xef, Design.DarkWash);
        Tone("SettingsCaption", 0x6f, 0x9f);
        Tone("Tile", 0xee, 0x30);
    }

    private void Section(string title, string icon)
    {
        sectionIcon = icon;
        sectionTitle = title;
        pendingSection = new SettingsGroup(title, icon, renderingAdvanced);
    }

    private void BeginSection()
    {
        if (pendingSection is not { } group) return;
        pendingSection = null;
        rows.Add(new SettingsPart(Group: group));
    }

    // Keep the entire match list and exact category counts, but don't inflate
    // every control template on the input thread for a single-letter query.
    private readonly Dictionary<Border, Func<FrameworkElement>> pendingGroups = [];
    private sealed class SettingsGroupPanel : StackPanel
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new PanelGroupPeer(this);
    }

    private DispatcherOperation? loadMatches;
    private double checkedOffset = double.NaN;
    private const double Overscan = 64;
    private bool deferRows;
    private Border ReserveResult(double height, Func<FrameworkElement> create)
    {
        var slot = new Border { Height = height };
        pendingGroups.Add(slot, create);
        return slot;
    }

    private void QueueVisibleGroups(bool offsetOnly = false)
    {
        if (loadMatches != null || pendingGroups.Count == 0) return;
        // The last pass already filled both sides of the viewport. Keep at
        // least half of that buffer before scanning all pending rows again.
        if (offsetOnly && Math.Abs(scroll.VerticalOffset - checkedOffset) < Overscan / 2) return;
        loadMatches = Dispatcher.BeginInvoke(DispatcherPriority.Background, LoadVisibleGroups);
    }

    private void LoadVisibleGroups()
    {
        loadMatches = null;
        if (!IsLoaded || renderedQuery != search.Text.Trim()) return;
        var top = checkedOffset = scroll.VerticalOffset;
        var bottom = top + Math.Max(480, scroll.ViewportHeight) + Overscan;
        // Find slots before creating controls. A group can reserve more
        // slots, and adding to the dictionary invalidates its enumerator.
        List<Border>? visible = null;
        foreach (var slot in pendingGroups.Keys)
        {
            var y = slot.Parent == contentRows ? VisualTreeHelper.GetOffset(slot).Y :
                slot.TranslatePoint(default, contentRows).Y;
            if (y + slot.ActualHeight < top - Overscan || y > bottom) continue;
            (visible ??= []).Add(slot);
            if (visible.Count == 12) break;
        }
        if (visible == null) return;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var slot in visible)
        {
            if (!pendingGroups.Remove(slot, out var create)) continue;
            slot.Height = double.NaN;
            slot.Child = create();
            // Let small rows share a layout pass. Yield between expensive
            // groups so input can replace this search immediately.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 5) break;
        }
        QueueVisibleGroups();
    }

    private int AddPageContent(string page, string query, string[] terms, bool pacedSearch = false)
    {
        deferRows = pacedSearch;
        try { RenderCategory(page, query, terms); }
        finally { deferRows = false; }
        var entries = rows.ToArray();
        rows.Clear();
        var searching = query.Length != 0;
        var count = 0;
        for (var index = 0; index < entries.Length;)
        {
            var entry = entries[index++];
            if (entry.Group is not { } group)
            {
                if (!searching) contentRows.Children.Add(entry.Element!);
                else
                {
                    AddGroup(new SettingsGroup(page, sectionIcon, false), [entry]);
                    count++;
                }
                continue;
            }
            var start = index;
            while (index < entries.Length && entries[index].Group == null && entries[index].Element?.Tag != Standalone) index++;
            if (index == start) continue;
            var groupRows = entries[start..index];
            count += Math.Max(1, groupRows.Count(row => row.Title != null));
            AddGroup(group, groupRows);
        }
        return count;

        void AddGroup(SettingsGroup group, SettingsPart[] groupRows)
        {
            var first = contentRows.Children.Count == 0;
            if (!pacedSearch || first)
            {
                // Small groups can be painted in one pass. For a broad query
                // show one real result before constructing the rest of the card.
                var eager = pacedSearch && groupRows.Length > 2 ? 1 : groupRows.Length;
                contentRows.Children.Add(BuildGroup(group, groupRows, first, eager));
                return;
            }

            // A group near the bottom may have only its header on screen.
            // Avoid inflating a fixed batch of controls below the viewport.
            var slot = new Border { Height = 46 + groupRows.Sum(EstimateHeight) };
            pendingGroups.Add(slot, () =>
            {
                var room = scroll.VerticalOffset + scroll.ViewportHeight + Overscan -
                    VisualTreeHelper.GetOffset(slot).Y - 46;
                // Allow one more short row to absorb estimate error, but
                // don't build an entire preview outside the scroll buffer.
                var eager = 0;
                while (room > 0 && eager < groupRows.Length && eager < 5)
                    room -= EstimateHeight(groupRows[eager++]);
                if (eager < groupRows.Length && EstimateHeight(groupRows[eager]) <= 54) eager++;
                return BuildGroup(group, groupRows, false, eager);
            });
            contentRows.Children.Add(slot);
        }

        // The picture pickers occupy several lines even at full width.
        // Reserving just a switch height causes the groups below to load
        // before WPF has measured the pictures and pushed them offscreen.
        int EstimateHeight(SettingsPart part) => page == "Appearance" ? part.Title switch
        {
            "Appearance" or "The page as a card" => 144,
            "Tabs" => 160,
            _ => 54
        } : 54;

        FrameworkElement BuildGroup(SettingsGroup group, SettingsPart[] groupRows, bool firstGroup, int eagerRows)
        {
            var titled = group.Title.Length != 0;
            var widePanel = group.Advanced && (page == "Tabs" && group.Title is TabMarksTitle or TabClickTitle or TabCloseTitle ||
                page == "Appearance" && group.Title is MotionTitle or InspectorTitle or ColumnTitle ||
                page == "Keyboard & Mouse" && group.Title == MouseHabitsTitle ||
                page == "Browsing" && group.Title is PageExtras or "Full screen");
            var title = group.Title;
            if (searching) title = titled && page != group.Title ? $"{page}  ›  {group.Title}" : page;
            var caption = Caption(title, group.Icon);
            caption.Margin = new Thickness(2, 0, 0, 8);
            if (!searching && (!titled || widePanel)) caption.Visibility = Visibility.Collapsed;
            FrameworkElement header = caption;
            if (searching)
            {
                var name = !titled || page == group.Title ? $"Open {page}" : $"Open {page} at {group.Title}";
                var arrow = Symbols.Draw("arrow.right", "SettingsCaption", 9);
                arrow.Margin = new Thickness(6, 0, 0, 0);
                caption.Children.Add(arrow);
                caption.Margin = new Thickness(0);
                var open = Design.Button(caption, name, () =>
                {
                    var first = groupRows.FirstOrDefault(row => row.Title != null);
                    destination = new SettingsDestination(page, group, first.Title);
                    if (group.Advanced) expanded.Add(page);
                    SwitchTo(page);
                });
                open.HorizontalAlignment = HorizontalAlignment.Left;
                open.Padding = new Thickness(1, 0, 2, 0);
                open.MinHeight = 16;
                open.Margin = new Thickness(0, 0, 0, 6);
                header = open;
            }
            var items = new StackPanel();
            for (var i = 0; i < groupRows.Length; i++)
            {
                var row = groupRows[i];
                if (items.Children.Count != 0 && row.Title != null)
                {
                    var divider = Design.Line();
                    divider.Margin = new Thickness(0);
                    items.Children.Add(divider);
                }
                if (row.Create is not { } create) items.Children.Add(row.Element!);
                else if (i < eagerRows) items.Children.Add(create());
                else items.Children.Add(ReserveResult(EstimateHeight(row), create));
            }
            var card = SettingsCard(items);
            // The theme gallery already has framed previews, swatches and segments.
            if (page == "Themes" && !searching)
            {
                card.BorderThickness = new Thickness(0);
                card.Background = Brushes.Transparent;
            }
            var block = new SettingsGroupPanel
            {
                Margin = new Thickness(0, firstGroup ? 0 :
                    !titled ? (page == "Extensions" ? 14 : 0) : widePanel && !searching ? 8 : 22, 0, 0),
                Children = { header, card }
            };
            AutomationProperties.SetAutomationId(block, "SettingsGroup");
            AutomationProperties.SetName(block, title);
            if (!searching && destination is { } target && target.Page == page &&
                (target.Group == group || target.Group.Title == page))
            {
                destination = null;
                var row = items.Children.OfType<Grid>().FirstOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == "SettingsRow" &&
                    AutomationProperties.GetName(item) == target.FirstRow);
                if (row == null && widePanel)
                    row = items.Children.OfType<Grid>().FirstOrDefault(item => AutomationProperties.GetName(item) == group.Title);
                if (row == null && group.Title == "Window" && target.FirstRow is "Close button on every tab" or "Close button in the middle of the icon")
                    row = items.Children.OfType<Grid>().FirstOrDefault(item => AutomationProperties.GetName(item) == "Tabs");
                if (row == null && page == "Appearance" && group.Title == "Window" &&
                    target.FirstRow is GlassPagesTitle or GlassDarkTitle or GlassStyleTitle or GlassClearTitle)
                    row = items.Children.OfType<Grid>().FirstOrDefault(item => AutomationProperties.GetName(item) == GlassTitle);
                Reveal(row, block, card);
            }
            return block;
        }
    }

    private const string PinPreviewTitle = "Preview pins on hover";
    private const string MouseHabitsTitle = "Mouse and key habits";
    private const string ContextMenuTitle = "In the right-click menu";
    private const string SwipeTapsTitle = "Trackpad taps on back and forward swipes";

    private sealed record BuiltInChoice(string Id, string Key, string Category, string Icon, string Title,
        string Detail, string Words, Func<Preferences, bool> Read, Action<Preferences, bool> Write);

    // Search v1.0.30 removed these switches from the regular panes. The settings
    // index and the persisted key sometimes differ, e.g. updates.notice.
    private static readonly BuiltInChoice[] BuiltIns =
    [
        new("sidebar.player", "sidebar.player", "Appearance", "speaker.wave.2.fill", "What's playing in other tabs",
            "Pause, resume or return to what’s playing at the foot of the sidebar", "sidebar player media music audio sound now playing",
            p => p.ShowsPlayer, (p, on) => p.ShowsPlayer = on),
        new("tabs.pinCounts", "tabs.pinCounts", "Appearance", "pin", "Show counts on pins",
            "A pinned page’s unread count appears on its icon", "badge unread messages notifications pinned whatsapp",
            p => p.ShowPinCounts, (p, on) => p.ShowPinCounts = on),
        new("motion.light", "motion.light", "Appearance", "\uE8BE", "Save power in Energy Saver",
            "Use shorter transitions and put idle tabs to sleep sooner while Windows saves power", "battery animations motion light low power mode sleep sooner",
            p => p.SavePower, (p, on) => p.SavePower = on),
        new("tabs.frontBeside", "tabs.frontBeside", "Tabs", "arrow.right", "Links opened in front go beside their page",
            "A link that opens a new tab lands beside its source tab", "target blank new tab order next to opener link",
            p => p.FrontLinksBeside, (p, on) => p.FrontLinksBeside = on),
        new("tabs.newAfterLast", "tabs.newAfterLast", "Tabs", "plus", "Leave a new tab when the last tab closes",
            "Keep a new tab available after closing the last one", "last tab blank",
            p => p.NewTabAfterLast, (p, on) => p.NewTabAfterLast = on),
        new("tabs.swipeBackCloses", "tabs.swipeBackCloses", "Tabs", "xmark.circle", "Swipe back closes a tab a link opened",
            "Return to the tab you were on by swiping back", "trackpad previous page history gesture target blank opener",
            p => p.SwipeBackCloses, (p, on) => p.SwipeBackCloses = on),
        new("home.grid", "home.grid", "Tabs", "bookmark", "Show the Home bookmarks on a new tab",
            "Find the sites in your Home bookmark folder under the address field", "bookmarks grid blank tab home page start speed dial favorites",
            p => p.HomeBookmarks, (p, on) => p.HomeBookmarks = on),
        new("tabs.undoReopens", "tabs.undoReopens", "Tabs", "arrow.uturn.backward", "Ctrl+Z reopens a closed tab",
            "Use Ctrl+Z just after closing a tab or moving it into a folder or group", "undo reopen closed tab cmd z restore move folder group selection page undo",
            p => p.UndoReopensTab, (p, on) => p.UndoReopensTab = on),
        new("tabs.popupWindows", "tabs.popupWindows", "Tabs", "rectangle.on.rectangle", "Open sized pop-ups in small windows",
            "A site can request a small window for a chat or sign-in page", "popup pop-up window",
            p => p.PopupWindows, (p, on) => p.PopupWindows = on),
        new("reader.follows", "reader.follows", "Browsing", "circle.lefthalf.filled", "Reading mode follows light and dark",
            "A dark window shows the article with light text on a dark page", "reader dark",
            p => p.ReaderFollowsLook, (p, on) => p.ReaderFollowsLook = on),
        new("float.minimize", "float.minimize", "Browsing", "minus", "Minimize the floating video",
            "The minimize button tucks the video away and brings it back", "minimize pip collapse small",
            p => p.FloatMinimizes, (p, on) => p.FloatMinimizes = on),
        new("meet.pip", "meet.pip", "Browsing", "person.2", "Google Meet's own mini window",
            "Keep a call in view when leaving its tab on supported Meet pages", "google meet picture in picture pip mini window call video call document picture-in-picture",
            p => p.MeetPiP, (p, on) => p.MeetPiP = on),
        new("video.keys", "video.keys", "Browsing", "keyboard", "Space and arrow keys control videos",
            "After clicking a video, use Space to play or pause and the arrow keys to skip five seconds", "video keyboard space bar spacebar seek",
            p => p.VideoKeys, (p, on) => p.VideoKeys = on),
        new("pages.capture", "pages.capture", "Browsing", "camera.viewfinder", "Capture pages",
            "Choose Capture to copy an area or the whole page", "screen shot capture selection image screenshot",
            p => p.CapturesPages, (p, on) => p.CapturesPages = on),
        new("pins.keep", "pins.keep", "Spaces & Pins", "pin", "Pins keep their site",
            "Links elsewhere open over the pin, and Ctrl+W takes it back home", "pins.home pins.peek pinned tabs go home reset pin",
            p => p.PinsGoHome || p.PinsPeek, (p, on) => p.PinsGoHome = p.PinsPeek = on),
        new("pins.preview", "pins.preview", "Spaces & Pins", "rectangle.on.rectangle", "Preview pins on hover",
            "Rest the pointer on a sidebar pin to see a picture and its unread count", "hover card glance peek thumbnail pinned gmail unread calendar arc",
            p => p.PinPreviews, (p, on) => p.PinPreviews = on),
        new("pins.folders", "pins.folders", "Spaces & Pins", "folder", "Folders in pinned rows",
            "Organize pinned rows with folders and subfolders", "arc nested pinned folder pinned tabs live folder feed rss atom color colour",
            p => p.PinFolders, (p, on) => p.PinFolders = on),
        new("newtab.recent", "newtab.recent", "Spaces & Pins", "clock.arrow.circlepath", "Recent places in the new tab",
            "Use the down arrow in the Ctrl+T field for up to three recent places", "recent history suggestions cmd t last visited",
            p => p.RecentInNewTab, (p, on) => p.RecentInNewTab = on),
        new("commandbar", "commandbar", "Spaces & Pins", "terminal", "Address bar commands",
            "Type part of a command name to find it in the address field", "commands command palette",
            p => p.AddressBarCommands, (p, on) => p.AddressBarCommands = on),
        new("swipe.history", "swipe.history", "Keyboard & Mouse", "hand.draw", "Hold a swipe to pick from history",
            "Keep your fingers down after swiping back or forward, then move up or down to pick a page", "gesture trackpad touchpad",
            p => p.HoldsSwipeHistory, (p, on) => p.HoldsSwipeHistory = on),
        new("updates.notice", "update.notice", "About", "arrow.down.circle", "Show when an update is ready",
            "Show an available update at the foot of the column or beside the tabs", "update.notice restart to update update notice new version notification",
            p => p.ShowsUpdateReady, (p, on) => p.ShowsUpdateReady = on),
        new("note.switcher", "switcher.keys", "Keyboard & Mouse", "rectangle.stack", "Keys in the tab switcher",
            "Use Ctrl+W, Ctrl+R, Ctrl+M and Ctrl+O while holding Ctrl+Tab", "switcher.keys ctrl tab close reload mute keep",
            p => p.SwitcherKeys, (p, on) => p.SwitcherKeys = on)
    ];

    // Find-only entries describe existing gestures and commands. The release
    // collects them in a separate card after the matching settings.
    private void AddAlwaysOnNotes(string[] terms, Dictionary<string, int> counts, bool pacedSearch)
    {
        var matches = new List<(string Key, string Title, string Icon, string Detail)>();
        var split = ShortcutValue(browser.Shortcuts.First(item => item.Id == "split"));
        foreach (var choice in BuiltIns)
            if (choice.Id != "note.switcher") AddChoiceNote(choice);

        void AddChoiceNote(BuiltInChoice choice) =>
            Note(choice.Category, choice.Id, choice.Title, choice.Icon, choice.Detail, $"{choice.Key} {choice.Words}");

        Note("Appearance", "note.split", "Split View", "rectangle.split.2x1",
            "Alt-click a tab or drag a tab onto a page" + (split.Length > 0 ? $", or press {split}" : ""),
            "splitView window side by side tile two pages split tabs");
        Note("Tabs", "note.groups", "Tab groups", "folder",
            "Right-click a tab and choose Group tab… to name a new group or use an existing one",
            "tabs.groups move to group folder new group");
        Note("Browsing", "note.panel", "Websites in the side panel", "sidebar.right",
            "Choose Side Panel from the main menu or right-click a tab. Use Keep This Page in Side Panel to add your own sites.",
            "panel.sites Claude ChatGPT Gemini Perplexity add site custom");
        Note("Browsing", "note.translate", "Translate pages on this device", "translate",
            "Right-click a page and choose Translate Page. Translation uses the language models already available on this device.",
            "translate.pages language offline local privacy");
        Note("Extensions", "extensions.sites", "Where an extension runs", "globe",
            "Review requested sites in the extension’s details. Disable an extension to stop it on all sites.",
            "site access permissions host on click activetab memory extension native messaging");
        Note("Tabs", "note.awake", "Keep selected sites awake", "sun.max",
            "Choose Keep this site awake on the site’s card or in the tab’s menu",
            "tabs.keepAwake sleep standby kept awake ring pins pinned loaded notifications");
        Note("Browsing", "note.sitesearch", "Search a site from the address field", "arrow.right",
            "Type a site keyword and press Tab to search that site", "search.sites tab to search site search reddit");
        Note("Spaces & Pins", "note.spaceGradient", "A space's colour or gradient", "paintpalette",
            "Choose Colour in the space's menu to use one colour or a gradient",
            "spaces.gradient theme color tint grain arc");
        Note("Spaces & Pins", "note.sharedpins", "Pins in every space", "pin",
            "Right-click a tab and choose Pin in every space", "pins.shared shared pins favourites favorites");
        Note("Spaces & Pins", "note.pinback", "A pin's number again goes back", "arrow.uturn.backward",
            $"Press a pin’s number again with {(TabNumberModifiers == ModifierKeys.Control ? "Ctrl" : "Ctrl+Alt")} to go back, unless number shortcuts always stay on the tab",
            "pins.numberBack ctrl 1 toggle");
        AddChoiceNote(BuiltIns.Single(choice => choice.Id == "note.switcher"));
        Note("Browsing", "note.links", "Show where links go", "link",
            "Rest the pointer on a link to see its address at the bottom of the page", "links.show hover status bar");
        Note("Browsing", "note.flick", "Flick the floating video to a corner", "hand.raised.fingers.spread",
            "Two fingers send the floating video to the corner they point at", "float.flicks gesture trackpad touchpad");
        if (matches.Count == 0) return;
        var first = contentRows.Children.Count == 0;
        if (pacedSearch && !first)
        {
            contentRows.Children.Add(ReserveResult(46 + matches.Count * 54, BuildNotes));
            QueueVisibleGroups();
        }
        else contentRows.Children.Add(BuildNotes());

        void Note(string category, string key, string title, string icon, string detail, string words)
        {
            var text = $"{category} {key} {title} {detail} {ReleaseWords(key)} {words}";
            if (!terms.All(term => term.Length == 1 ? Fuzzy.StartsWord(term, text) :
                text.Contains(term, StringComparison.OrdinalIgnoreCase))) return;
            matches.Add((key, title, icon, detail));
            counts[category] = counts.GetValueOrDefault(category) + 1;
        }

        FrameworkElement BuildNotes()
        {
            var notes = new StackPanel();
            foreach (var (key, title, icon, detail) in matches)
            {
                if (notes.Children.Count != 0)
                {
                    var divider = Design.Line();
                    divider.Margin = new Thickness(0);
                    notes.Children.Add(divider);
                }
                var badge = new CapsuleBorder
                {
                    Padding = new Thickness(8, 3, 8, 3),
                    Child = Design.Text("Always on", "Muted", 11)
                };
                Design.Use(badge, Border.BackgroundProperty, "Wash");
                AutomationProperties.SetAutomationId(badge, key);
                notes.Children.Add(BuildRow(title, badge, false, false, null, (icon, detail), null));
            }
            var heading = Caption("Always on, nothing to set", "checkmark.circle");
            heading.Margin = new Thickness(2, 0, 0, 8);
            var group = new StackPanel
            {
                Margin = new Thickness(0, first ? 0 : 22, 0, 0),
                Children = { heading, SettingsCard(notes) }
            };
            AutomationProperties.SetAutomationId(group, "AlwaysOnNotes");
            return group;
        }
    }

    internal static Border SettingsCard(FrameworkElement child)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Child = child
        };
        Design.Use(card, Border.BackgroundProperty, "Ground");
        Design.Use(card, Border.BorderBrushProperty, "Hairline");
        AutomationProperties.SetAutomationId(card, "SettingsCard");
        return card;
    }

    private void Reveal(Grid? row, FrameworkElement block, Border card)
    {
        if (row != null) Design.Use(row, Panel.BackgroundProperty, "Hover");
        FrameworkElement target = row ?? block;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (!target.IsVisible) return;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + target.TranslatePoint(new Point(), scroll).Y -
                (scroll.ViewportHeight - target.ActualHeight) / 2);
            // Return keyboard navigation to the destination after the result button goes away.
            if (!target.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))) scroll.Focus();
        });
        if (row == null) return;
        var clip = (FrameworkElement)card.Child;
        clip.SizeChanged += (_, e) => clip.Clip = new RectangleGeometry(new Rect(e.NewSize), 10, 10);
        var glow = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1.4) };
        glow.Tick += (_, _) =>
        {
            glow.Stop();
            if (row.IsVisible && Design.MotionAllowed && row.Background is Brush ink)
            {
                // Animate a private copy so other hovered rows keep their colour.
                var highlight = ink.CloneCurrentValue();
                row.Background = highlight;
                var fade = QuickFade(highlight.Opacity, 0);
                fade.Completed += (_, _) => row.ClearValue(Panel.BackgroundProperty);
                highlight.BeginAnimation(Brush.OpacityProperty, fade);
            }
            else row.ClearValue(Panel.BackgroundProperty);
        };
        glow.Start();
    }

    private static StackPanel Caption(string title, string glyph, double size = 10.5)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = Symbols.Draw(glyph, "SettingsCaption", size);
        icon.Margin = new Thickness(0, 0, 6, 0);
        line.Children.Add(icon);
        var label = Design.Text(title.ToUpperInvariant(), "SettingsCaption", 10.5);
        label.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(label, AutomationHeadingLevel.Level2);
        line.Children.Add(label);
        return line;
    }

    private void Advanced(string page, string query, Action render)
    {
        var start = rows.Count;
        renderingAdvanced = true;
        render();
        renderingAdvanced = false;
        if (query.Length != 0) return;
        var count = rows.Count - start - rows.Skip(start)
            .Count(item => item.Group != null);
        if (count == 0) return;
        var open = expanded.Contains(page);
        if (!open) rows.RemoveRange(start, rows.Count - start);
        var line = Caption("Advanced", "chevron.right", 9);
        var arrow = line.Children[0];
        arrow.RenderTransformOrigin = new Point(.5, .5);
        arrow.RenderTransform = new RotateTransform(open ? 90 : 0);
        var number = Design.Text(count.ToString(System.Globalization.CultureInfo.CurrentCulture), "Muted", 10);
        number.Margin = new Thickness(6, 0, 0, 0);
        number.FontWeight = FontWeights.Medium;
        line.Children.Add(number);
        var button = Design.Button(line, "Advanced " + page + " settings", () =>
        {
            var from = ((RotateTransform)arrow.RenderTransform).Angle;
            if (!expanded.Remove(page)) expanded.Add(page);
            Render();
            advancedDisclosure?.Focus();
            if (!Design.MotionAllowed || advancedDisclosure?.Content is not StackPanel next) return;
            var rotation = (RotateTransform)next.Children[0].RenderTransform;
            rotation.BeginAnimation(RotateTransform.AngleProperty, AddressMotion.Tween(from, rotation.Angle));
            if (open) return;
            var below = false;
            foreach (FrameworkElement entry in contentRows.Children)
            {
                if (below) entry.BeginAnimation(OpacityProperty, AddressMotion.Tween(0, 1));
                if (entry is ContentPresenter presenter && presenter.Content == advancedDisclosure) below = true;
            }
        });
        button.HorizontalAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(2, 0, 5, 0);
        button.MinHeight = 16;
        AutomationProperties.SetItemStatus(button, open ? "Expanded" : "Collapsed");
        advancedDisclosure = button;
        rows.Insert(start, new ContentPresenter { Tag = Standalone, Content = button,
            Margin = new Thickness(0, 22, 0, 0) });
    }

    private Button? advancedDisclosure;

    private sealed record ShortcutRecording(BrowserWindow.Shortcut Command, Button Button, TextBlock Label);
    private ShortcutRecording? shortcutRecording;
    private (Key Key, ModifierKeys Modifiers)? shortcutCandidate;
    private string shortcutQuery = "";
    private TextBox? shortcutHunt;
    private readonly Dictionary<string, Button> shortcutButtons = new();
    private static readonly string[] ShortcutMenus = ["Search", "File", "Edit", "View", "Tabs", "Spaces", "Profiles", "Bookmarks", "History"];

    private void AddShortcutEditor(string query, Func<string, bool> found)
    {
        var severalProfiles = app.LinkSpaces().Select(space => App.ProfileName(space.Profile)).Distinct().Skip(1).Any();
        var commands = browser.Shortcuts.Where(command =>
            (Prefs.UsesSpaces || !command.Id.StartsWith("spaces.", StringComparison.Ordinal)) &&
            (severalProfiles || !command.Id.StartsWith("profiles.", StringComparison.Ordinal)) &&
            IsShortcutEditorCommandAvailable(command)).ToArray();
        shortcutButtons.Clear();
        if (query.Length != 0)
        {
            foreach (var binding in ModernKeys.Bindings(Prefs.SingleKeyNavigation))
                if (found("Single-key navigation " + binding.Title + " " + string.Join(" ", binding.Keys)))
                    RowFrom(binding.Title, () => FixedShortcut(string.Join(" or ", binding.Keys)));
            foreach (var command in commands)
                if (found(command.Title + " shortcut " + command.Default) || MatchesShortcutSearch(ShortcutValue(command), query))
                    RowFrom(command.Title, () => ShortcutButton(command));
            if (found("Tab 1 to 9 pick tabs with numbers") || MatchesTabNumberSearch(query))
                RowFrom("Tab 1 to 9", () => FixedShortcut(TabNumberLabel));
            return;
        }

        var editor = new StackPanel { Tag = Standalone, Margin = new Thickness(0, 12, 0, 0) };
        var results = new StackPanel();
        var hunt = Design.Entry("Search commands or keys", shortcutQuery);
        shortcutHunt = hunt;
        hunt.MinHeight = 32;
        hunt.BorderThickness = new Thickness(0);
        hunt.Padding = new Thickness(30, 0, 32, 0);
        hunt.Background = Brushes.Transparent;
        var field = new Grid();
        var magnifier = Symbols.Draw("magnifyingglass", "Muted", 11);
        magnifier.HorizontalAlignment = HorizontalAlignment.Left;
        magnifier.Margin = new Thickness(12, 0, 0, 0);
        magnifier.IsHitTestVisible = false;
        var placeholder = Design.Placeholder(hunt, "Search commands or keys");
        var clear = Design.Button(Symbols.Draw("xmark.circle.fill", "Muted", 11), "Clear shortcut search", () =>
        {
            hunt.Clear();
            hunt.Focus();
        });
        clear.MinHeight = 0;
        clear.Padding = new Thickness(4);
        clear.Margin = new Thickness(0, 0, 7, 0);
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.VerticalAlignment = VerticalAlignment.Center;
        field.Children.Add(hunt);
        field.Children.Add(magnifier);
        field.Children.Add(placeholder);
        field.Children.Add(clear);
        var searchFrame = new Border { CornerRadius = new CornerRadius(10), Child = field };
        Design.Use(searchFrame, Border.BackgroundProperty, "Wash");
        editor.Children.Add(searchFrame);
        editor.Children.Add(results);
        rows.Add(editor);
        hunt.TextChanged += (_, _) => Fill();
        Fill();

        void Fill()
        {
            StopShortcutRecording();
            shortcutQuery = hunt.Text;
            var filter = hunt.Text.Trim();
            clear.Visibility = hunt.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            results.Children.Clear();
            shortcutButtons.Clear();
            var bindings = ModernKeys.Bindings(Prefs.SingleKeyNavigation).Where(binding => filter.Length == 0 ||
                binding.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                binding.Keys.Any(key => key.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
            if (bindings.Length != 0)
                AddMenu("Added single-key shortcuts", bindings.Select(binding =>
                    ShortcutLine(binding.Title, FixedShortcut(string.Join(" or ", binding.Keys)))));
            foreach (var menu in ShortcutMenus)
            {
                var matching = commands.Where(command => ShortcutMenu(command.Id) == menu && (filter.Length == 0 ||
                    command.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    menu.Contains(filter, StringComparison.OrdinalIgnoreCase) || MatchesShortcutSearch(ShortcutValue(command), filter)));
                var lines = matching.Select(command => ShortcutLine(command.Title, ShortcutButton(command))).ToList();
                if (menu == "Tabs" && (filter.Length == 0 || MatchesTabNumberSearch(filter) ||
                    "Tab 1 to 9 numbers".Contains(filter, StringComparison.OrdinalIgnoreCase)))
                {
                    var detail = Prefs.UsesSpaces ? "The ninth is the last. Change how numbers switch tabs and spaces in Spaces & Pins."
                        : "The ninth is the last. You can use numbers to switch spaces once spaces are on.";
                    lines.Add(ShortcutLine("Tab 1 to 9", FixedShortcut(TabNumberLabel), detail));
                }
                if (lines.Count != 0) AddMenu(menu, lines);
            }
            if (results.Children.Count == 0)
            {
                var empty = Design.Text("No command called that, or on that key", "Muted");
                empty.Margin = new Thickness(14, 11, 14, 11);
                empty.TextWrapping = TextWrapping.Wrap;
                var card = SettingsCard(empty);
                card.Margin = new Thickness(0, 18, 0, 0);
                results.Children.Add(card);
            }
            if (filter.Length != 0 || Prefs.Shortcuts.Count == 0 && Prefs.PeekModifier == LinkPeekKey.Shift) return;
            var reset = Design.ActionPill("Reset All to Defaults", "Reset all keyboard shortcuts", () =>
            {
                Prefs.Shortcuts.Clear();
                Prefs.PeekModifier = LinkPeekKey.Shift;
                Changed();
                Render();
                FocusSearch();
            });
            reset.HorizontalAlignment = HorizontalAlignment.Left;
            reset.Margin = new Thickness(0, 18, 0, 0);
            results.Children.Add(reset);
        }

        void AddMenu(string title, IEnumerable<FrameworkElement> lines)
        {
            var caption = Design.Text(title, "Muted", 11.5);
            caption.Margin = new Thickness(2, 18, 0, 6);
            caption.FontWeight = FontWeights.Medium;
            AutomationProperties.SetHeadingLevel(caption, AutomationHeadingLevel.Level3);
            results.Children.Add(caption);
            var list = new StackPanel();
            foreach (var line in lines)
            {
                if (list.Children.Count > 0)
                {
                    var divider = Design.Line();
                    divider.Margin = new Thickness(0);
                    list.Children.Add(divider);
                }
                list.Children.Add(line);
            }
            results.Children.Add(SettingsCard(list));
        }
    }

    // Keep the command editor in step with the menu commands that exist in
    // this configuration. Global shortcut dispatch still owns its existing
    // availability checks independently of this editor projection.
    private bool IsShortcutEditorCommandAvailable(BrowserWindow.Shortcut command) => command.Id switch
    {
        "view.dusk" or "view.duskPause" => Prefs.DarkenPages,
        "history.archive" => Prefs.CloseAfterHours != 0,
        _ => true
    };

    private static FrameworkElement ShortcutLine(string title, FrameworkElement key, string? detail = null)
    {
        var line = new Grid { Margin = new Thickness(13, 11, 13, 11) };
        line.ColumnDefinitions.Add(new ColumnDefinition());
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = Design.Text(title, "Ink", 13);
        text.TextWrapping = TextWrapping.Wrap;
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { text } };
        if (detail != null)
        {
            var note = Design.Text(detail, "Muted", 11.5);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 3, 0, 0);
            words.Children.Add(note);
        }
        Grid.SetColumn(key, 1);
        key.Margin = new Thickness(12, 0, 0, 0);
        key.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(words);
        line.Children.Add(key);
        return line;
    }

    private static Border FixedShortcut(string name)
    {
        var label = Design.Text(name, "Muted", 12);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        var key = new Border
        {
            Child = label, MinWidth = 64, MinHeight = 24, CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0)
        };
        Design.Use(key, Border.BorderBrushProperty, "Hairline");
        return key;
    }

    private Button ShortcutButton(BrowserWindow.Shortcut command)
    {
        var value = ShortcutValue(command);
        var changed = Prefs.Shortcuts.ContainsKey(command.Id);
        var label = Design.Text(value.Length == 0 ? "None" : value, value.Length == 0 ? "Muted" : "Ink", 12);
        if (changed) label.FontWeight = FontWeights.SemiBold;
        Button? button = null;
        button = Design.Button(label, command.Title + " shortcut", () =>
        {
            if (shortcutRecording?.Button == button) { StopShortcutRecording(); return; }
            StopShortcutRecording();
            shortcutRecording = new ShortcutRecording(command, button!, label);
            button!.Focus();
            ShortcutPrompt("Type a shortcut");
        }, "Ground");
        button.Tag = new CornerRadius(7);
        button.MinWidth = 64;
        button.MinHeight = 24;
        button.Padding = new Thickness(9, 0, 9, 0);
        button.ToolTip = "Click, then press the new shortcut. Escape cancels. Backspace clears.";
        AutomationProperties.SetItemStatus(button, label.Text);
        AutomationProperties.SetAutomationId(button, "ShortcutKey");
        Design.Use(button, Control.BorderBrushProperty, "Hairline");
        button.LostKeyboardFocus += (_, _) =>
        {
            if (shortcutRecording?.Button == button) StopShortcutRecording();
        };
        var menu = SearchMenu.Create();
        var remove = new MenuItem { Header = "Clear Shortcut", IsEnabled = value.Length != 0 };
        var reset = new MenuItem { Header = "Reset to Default", IsEnabled = changed };
        remove.Click += (_, _) => SaveShortcut(command, Key.None, ModifierKeys.None, "");
        reset.Click += (_, _) => SaveShortcut(command, command.Key, command.Modifiers, command.Default);
        menu.Items.Add(remove);
        menu.Items.Add(reset);
        button.ContextMenu = menu;
        shortcutButtons[command.Id] = button;
        return button;
    }

    internal bool RecordShortcut(Key key, ModifierKeys modifiers, bool isRepeat = false)
    {
        if (shortcutRecording is not { } recording) return false;
        if (isRepeat || key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return true;
        if (key == Key.Escape && modifiers == ModifierKeys.None) StopShortcutRecording();
        else if (key is Key.Back or Key.Delete && modifiers == ModifierKeys.None)
            SaveShortcut(recording.Command, Key.None, ModifierKeys.None, "");
        else if (key is >= Key.D1 and <= Key.D9 && modifiers == TabNumberModifiers)
            ShortcutPrompt("Picks a tab by number");
        else if (App.IsStopAgentKey(key, modifiers) ||
            (key, modifiers) is (Key.Left or Key.Right or Key.F4, ModifierKeys.Alt))
            ShortcutPrompt("That shortcut is reserved");
        else if (FormatShortcut(key, modifiers) is not { } gesture)
            ShortcutPrompt("Add Ctrl or Alt");
        else
        {
            var other = browser.ShortcutOwner(key, modifiers, recording.Command.Id);
            if (other != null && shortcutCandidate != (key, modifiers))
            {
                ShortcutPrompt($"Used by {other.Title}. Press again.");
                shortcutCandidate = (key, modifiers);
            }
            else SaveShortcut(recording.Command, key, modifiers, gesture);
        }
        return true;
    }

    private bool RecordShortcut(KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (!RecordShortcut(key, Keyboard.Modifiers, args.IsRepeat)) return false;
        args.Handled = true;
        return true;
    }

    private void ShortcutPrompt(string text)
    {
        if (shortcutRecording is not { } recording) return;
        shortcutCandidate = null;
        recording.Label.Text = text;
        AutomationProperties.SetItemStatus(recording.Button, text);
        Design.Use(recording.Button, Control.BackgroundProperty, "Wash");
    }

    private void StopShortcutRecording()
    {
        if (shortcutRecording is not { } recording) return;
        shortcutRecording = null;
        shortcutCandidate = null;
        var value = ShortcutValue(recording.Command);
        recording.Label.Text = value.Length == 0 ? "None" : value;
        AutomationProperties.SetItemStatus(recording.Button, recording.Label.Text);
        Design.Use(recording.Button, Control.BackgroundProperty, "Ground");
    }

    private void SaveShortcut(BrowserWindow.Shortcut command, Key key, ModifierKeys modifiers, string value)
    {
        StopShortcutRecording();
        var other = key == Key.None ? null : browser.ShortcutOwner(key, modifiers, command.Id);
        if (other != null) Prefs.Shortcuts[other.Id] = "";
        if ((key, modifiers) == (command.Key, command.Modifiers)) Prefs.Shortcuts.Remove(command.Id);
        else Prefs.Shortcuts[command.Id] = value;
        Changed();
        Render();
        if (other != null) message.Text = $"{value} moved from {other.Title}.";
        if (shortcutButtons.TryGetValue(command.Id, out var button)) button.Focus();
    }

    private string ShortcutValue(BrowserWindow.Shortcut command) => Prefs.Shortcuts.GetValueOrDefault(command.Id, command.Default);
    private ModifierKeys TabNumberModifiers => Prefs.UsesSpaces && Prefs.SpacesOnControl
        ? ModifierKeys.Control | ModifierKeys.Alt : ModifierKeys.Control;
    private string TabNumberLabel => (TabNumberModifiers == ModifierKeys.Control ? "Ctrl" : "Ctrl+Alt") + "+1–9";
    private bool MatchesTabNumberSearch(string query) => MatchesShortcutSearch(TabNumberLabel, query) ||
        Enumerable.Range(1, 9).Any(number => MatchesShortcutSearch(TabNumberLabel.Replace("1–9", number.ToString(
            System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal), query));

    private static bool MatchesShortcutSearch(string value, string query) => value.Contains(
        string.Concat(query.Where(c => !char.IsWhiteSpace(c))), StringComparison.OrdinalIgnoreCase);

    private static string? FormatShortcut(Key key, ModifierKeys modifiers)
    {
        if (key == Key.None || modifiers.HasFlag(ModifierKeys.Windows)) return null;
        try { return new KeyGestureConverter().ConvertToInvariantString(new KeyGesture(key, modifiers)); }
        catch (Exception problem) when (problem is ArgumentException or NotSupportedException) { return null; }
    }

    private static string ShortcutMenu(string id) => id.Split('.')[0] switch
    {
        "quit" or "preferences" or "passwords" or "extensions" or "help" => "Search",
        "window" or "closeWindow" or "private" or "openFile" or "print" => "File",
        "edit" or "copy" or "paste" or "find" => "Edit",
        "view" or "back" or "forward" or "reload" or "reloadOrigin" or "layout" or "sidebar" or "site" or
            "reader" or "pip" or "hide" or "hidden" or "fullscreen" or "developer" or "zoomIn" or
            "zoomOut" or "zoomReset" => "View",
        "spaces" => "Spaces",
        "profiles" => "Profiles",
        "bookmark" or "bookmarks" => "Bookmarks",
        "history" or "download" or "toggleDownloadsPanel" => "History",
        _ => "Tabs"
    };

    private void AddExtensionPosition(Func<string, bool> found)
    {
        const string title = "Extensions button at the top";
        const string detail = "Beside back, forward and reload, leaving the sidebar's bottom row to the spaces";
        const string words = "extensions.atTop puzzle toolbar footer bottom address bar sidebar";
        if (!found($"{title} {detail} {ReleaseWords(title)} {words}")) return;
        var needs = !ExtensionsAtAddress.Offered(Prefs, iconColumn: false)
            ? "Only with Always show the address bar on and Address bar position set to Sidebar"
            : Prefs.IconColumn || Prefs.ButtonsAtTop || Prefs.HideExtensionsButton
                ? "Only with titles in the column, Buttons at the top off and the extensions button shown"
                : null;
        var toggle = TabLineToggle(new("extensions.atTop", title, Prefs.ExtensionsAtTop,
            value => Prefs.ExtensionsAtTop = value, words, needs));
        Row(title, toggle, presentation: ("puzzlepiece.extension", needs ?? detail));
    }

    private void AddButtonSettings(Func<string, bool> found)
    {
        Section("Buttons", "sidebar.left");
        Ticks("helm.shown", "Back, forward and reload", "navigation toolbar minimal hide show button clean",
            ("Back", Prefs.ShowBack, value => Prefs.ShowBack = value),
            ("Forward", Prefs.ShowForward, value => Prefs.ShowForward = value),
            ("Reload", Prefs.ShowReload, value => Prefs.ShowReload = value));
        Ticks("foot.shown", "Buttons under the column", "toolbar footer bottom hide show plus puzzle customize minimal clean",
            ("New tab", !Prefs.HideNewTabButton, value => Prefs.HideNewTabButton = !value),
            ("Extensions", !Prefs.HideExtensionsButton, value => Prefs.HideExtensionsButton = !value),
            ("Bookmarks", !Prefs.HideBookmarksButton, value => Prefs.HideBookmarksButton = !value),
            ("Profile", !Prefs.HideProfileButton, value => Prefs.HideProfileButton = !value));

        void Ticks(string id, string name, string words, params (string Title, bool On, Action<bool> Set)[] choices)
        {
            if (!found($"{id} {ReleaseWords(id)} buttons.shown {name} {words} {string.Join(" ", choices.Select(item => item.Title))}")) return;
            AddRow(name, () =>
            {
                var panel = new WrapPanel { Margin = new Thickness(0, 0, -14, 0) };
                AutomationProperties.SetAutomationId(panel, id);
                foreach (var choice in choices)
                {
                    var check = Design.Tick(choice.Title, choice.On, 12.5);
                    check.Margin = new Thickness(0, 2, 14, 2);
                    check.Click += (_, _) => { choice.Set(check.IsChecked == true); Changed(); if (id == "helm.shown" || choice.Title == "Extensions") Render(); };
                    panel.Children.Add(check);
                }
                return BuildRow(name, panel, true, false, null, null, null);
            });
        }
    }

    private const string TabCloseTitle = "What Ctrl+W closes";
    private const string TabMarksTitle = "Tab titles and indicators";
    private const string TabClickTitle = "Clicks on and beside the tabs";
    private const string TabSleepTitle = "Sleep tabs you aren't using";
    private const string SelfSavingSleepTitle = "Sleep pages that save by themselves, like Google Docs";

    private const string InspectorTitle = "Web Inspector";
    private const string ColumnTitle = "The column";
    private const string SpotifyRowTitle = "Spotify row";
    private const string MotionTitle = "Motion";
    private const string EnergySaverTitle = "Save power in Energy Saver";
    private const string DownloadMotionTitle = "Animate downloads";
    private const string SnappySpacesTitle = "Snappier space switches";
    private const string ReduceMotionTitle = "Reduce animations";

    private sealed record TabSettingLine(string Key, string Title, bool Value, Action<bool> Set,
        string Words, string? Needs = null, string? More = null);

    private const string GlassTitle = "Glass";
    private const string GlassPagesTitle = "Pages on the glass";
    private const string GlassDarkTitle = "Dark layer";
    private const string GlassStyleTitle = "Glass style";
    private const string GlassClearTitle = "Transparency";
    private const string GlassGrainTitle = "Grain";
    private const string GlassOff = "Only with Glass on, in Appearance › Window";

    private void AddLiquidTabs(string query, Func<string, bool> found)
    {
        const string title = "Liquid Glass tab";
        const string detail = "The tab you're on sits under a pane of glass that slides to the next tab";
        const string more = "Split pages and pinned squares in colour keep their own look. With reduced motion the glass goes straight to the tab you pick.";
        var tab = new TabSettingLine("tabs.liquid", title, Prefs.LiquidTabs,
            value => { Prefs.LiquidTabs = value; Render(); }, "active tab selected tab animation wobble", null, more);
        var pin = new TabSettingLine("tabs.liquid.pins", "Glass on pinned squares", Prefs.LiquidPins,
            value => Prefs.LiquidPins = value, "liquid glass pin square", Prefs.LiquidTabs ? null : "Only with Liquid Glass tab on");
        var show = found($"{title} {detail} {tab.Key} {tab.Words}");
        if (show)
            AddRow(title, () => BuildRow(title, TabLineToggle(tab), false, false, null,
                ("drop.halffull", detail), more, Prefs.LiquidTabs ? TabLine(pin) : null));
        if (query.Length != 0 && (!show || !Prefs.LiquidTabs) && found($"{pin.Title} {pin.Key} {pin.Words}"))
            AddRow(pin.Title, () => BuildRow(pin.Title, TabLineToggle(pin), false, false, null,
                ("pin", pin.Needs ?? "The pinned square you're on sits under the glass too"), null));
    }

    private void AddGlassSettings(string query, Func<string, bool> found)
    {
        var (icon, detail) = RowPresentation(GlassTitle);
        var showGlass = found($"{GlassTitle} {detail} window.glass translucent transparent blur frosted vibrancy see through arc zen {Explanation(GlassTitle)}");
        var pages = new TabSettingLine("window.glass.pages", GlassPagesTitle, Prefs.GlassPages,
            value => Prefs.GlassPages = value, "glass transparent see through page background extension",
            Prefs.Glass ? null : GlassOff);
        if (showGlass)
        {
            AddRow(GlassTitle, () =>
            {
                var toggle = Design.Toggle(GlassTitle, Prefs.Glass);
                AutomationProperties.SetAutomationId(toggle, "window.glass");
                AutomationProperties.SetHelpText(toggle, detail ?? "");
                toggle.Click += (_, _) =>
                {
                    Prefs.Glass = toggle.IsChecked == true;
                    Changed();
                    Render();
                };
                return BuildRow(GlassTitle, toggle, false, false, null, (icon, detail), null, Prefs.Glass ? TabLine(pages) : null);
            });
        }
        if (query.Length != 0 && (!showGlass || !Prefs.Glass))
        {
            var (pagesIcon, pagesDetail) = RowPresentation(GlassPagesTitle);
            if (found($"{pages.Title} {pagesDetail} {pages.Key} {pages.Words} {Explanation(GlassPagesTitle)}"))
                AddRow(pages.Title, () => BuildRow(pages.Title, TabLineToggle(pages), false, false, null,
                (pagesIcon, pages.Needs ?? pagesDetail), null));
        }

        AddGlassAmount(GlassDarkTitle, "window.glass.dark", "darker dim black contrast readable opacity",
            Prefs.GlassDark, v => Prefs.GlassDark = v, query, found);
        var (styleIcon, styleDetail) = RowPresentation(GlassStyleTitle);
        if ((Prefs.Glass || query.Length != 0) && found($"{GlassStyleTitle} {styleDetail} window.glass.style frosted liquid blur rim"))
        {
            AddRow(GlassStyleTitle, () =>
            {
                var control = SettingSegments(GlassStyleTitle, "Frosted", "Liquid", Prefs.GlassStyle == GlassStyle.Liquid, liquid =>
                {
                    Prefs.GlassStyle = liquid ? GlassStyle.Liquid : GlassStyle.Frosted;
                    Changed();
                });
                control.IsEnabled = Prefs.Glass;
                AutomationProperties.SetAutomationId(control, "window.glass.style");
                AutomationProperties.SetHelpText(control, (Prefs.Glass ? styleDetail : GlassOff) ?? "");
                return BuildRow(GlassStyleTitle, control, false, false, null, (styleIcon, Prefs.Glass ? styleDetail : GlassOff), null);
            });
        }
        AddGlassAmount(GlassClearTitle, "window.glass.clear", "tint opacity transparent",
            Prefs.GlassClear, v => Prefs.GlassClear = v, query, found);
    }

    private void AddGlassAmount(string title, string key, string words, double current, Action<double> set,
        string query, Func<string, bool> found)
    {
        var (icon, detail) = RowPresentation(title);
        var needs = !Prefs.Glass ? GlassOff :
            title != GlassDarkTitle && Prefs.UsesSpaces ? "With spaces on, open Color… in the space's menu" : null;
        if ((needs != null && query.Length == 0) || !found($"{title} {detail} {ReleaseWords(key)} {key} {words}")) return;
        AddRow(title, () =>
        {
            var slider = GlassSlider(title, key, current, value =>
            {
                set(value);
                UpdateGlassAmounts(app);
                message.Text = "Saved";
            });
            slider.Width = 160;
            slider.IsEnabled = needs == null;
            AutomationProperties.SetHelpText(slider, needs ?? detail ?? "");
            return BuildRow(title, slider, false, false, null, (icon, needs ?? detail), null);
        });
    }

    internal static Slider GlassSlider(string title, string key, double value, Action<double> change)
    {
        var slider = MakeSlider(value, 1, .01, .1);
        AutomationProperties.SetName(slider, title);
        AutomationProperties.SetAutomationId(slider, key);
        slider.ValueChanged += (_, args) => change(args.NewValue);
        return slider;
    }

    internal static Slider MakeSlider(double value, double maximum, double small, double large)
    {
        var slider = new ScrubSlider { Maximum = maximum, Value = value, SmallChange = small,
            LargeChange = large, VerticalAlignment = VerticalAlignment.Center };
        // Keep the native Slider track, commands, focus and automation peer.
        if (!SystemParameters.HighContrast)
        {
            var template = new ControlTemplate(typeof(Slider));
            var area = new FrameworkElementFactory(typeof(Grid));
            area.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
            area.SetValue(FrameworkElement.HeightProperty, 22d);
            var rail = new FrameworkElementFactory(typeof(Border));
            rail.SetValue(FrameworkElement.HeightProperty, 4d);
            rail.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            rail.SetValue(UIElement.OpacityProperty, .18);
            rail.SetResourceReference(Border.BackgroundProperty, "Ink");
            area.AppendChild(rail);
            area.AppendChild(new FrameworkElementFactory(typeof(GlassTrack), "PART_Track"));
            template.VisualTree = area;
            slider.Template = template;
            slider.IsEnabledChanged += (_, _) => slider.Opacity = slider.IsEnabled ? 1 : .45;
        }
        return slider;
    }

    // IsMoveToPointEnabled handles only the initial click on the track. Keep
    // capture from pointer down to release, even when starting outside the thumb.
    internal static double SliderFraction(Track track, double pointer, double grabOffset)
    {
        var width = track.Thumb.ActualWidth;
        if (track.ActualWidth <= width) return double.NaN;
        return Math.Clamp((pointer - grabOffset - width / 2) / (track.ActualWidth - width), 0, 1);
    }

    private sealed class ScrubSlider : Slider
    {
        private double grabOffset;

        protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (Template.FindName("PART_Track", this) is not Track track || !CaptureMouse())
            {
                base.OnPreviewMouseLeftButtonDown(e);
                return;
            }
            e.Handled = true;
            Focus();
            grabOffset = track.Thumb.IsMouseOver ? e.GetPosition(track.Thumb).X - track.Thumb.ActualWidth / 2 : 0;
            MoveTo(track, e);
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);
            if (!IsMouseCaptured) return;
            if (e.LeftButton != MouseButtonState.Pressed) ReleaseMouseCapture();
            else if (Template.FindName("PART_Track", this) is Track track) MoveTo(track, e);
        }

        protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (!IsMouseCaptured) { base.OnPreviewMouseLeftButtonUp(e); return; }
            e.Handled = true;
            if (Template.FindName("PART_Track", this) is Track track) MoveTo(track, e);
            ReleaseMouseCapture();
        }

        private void MoveTo(Track track, MouseEventArgs e)
        {
            var fraction = SliderFraction(track, e.GetPosition(track).X, grabOffset);
            if (double.IsNaN(fraction)) return;
            SetCurrentValue(ValueProperty, Minimum + (IsDirectionReversed ? 1 - fraction : fraction) * (Maximum - Minimum));
        }
    }

    private sealed class GlassTrack : Track
    {
        public GlassTrack()
        {
            var thumb = new FrameworkElementFactory(typeof(Border));
            thumb.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            thumb.SetValue(Border.BackgroundProperty, Brushes.White);
            thumb.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)));
            thumb.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            Thumb = new Thumb
            {
                Width = 14, Height = 14, Focusable = false,
                Template = new ControlTemplate(typeof(Thumb)) { VisualTree = thumb }
            };
            var progress = new FrameworkElementFactory(typeof(Border));
            progress.SetValue(FrameworkElement.HeightProperty, 4d);
            progress.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, -7, 0));
            progress.SetValue(Border.CornerRadiusProperty, new CornerRadius(2));
            progress.SetResourceReference(Border.BackgroundProperty, "Ink");
            DecreaseRepeatButton = new RepeatButton
            {
                Focusable = false, Command = Slider.DecreaseLarge,
                Template = new ControlTemplate(typeof(RepeatButton)) { VisualTree = progress }
            };
            IncreaseRepeatButton = new RepeatButton
            {
                Focusable = false, Command = Slider.IncreaseLarge, Opacity = 0
            };
        }
    }

    internal static void UpdateGlassAmounts(App app)
    {
        foreach (var window in app.Windows.OfType<BrowserWindow>()) window.RefreshGlassAppearance();
        app.Dirty();
    }

    private void AddPinSettings(string query, Func<string, bool> found)
    {
        var rows = Prefs.ShowsPinRows ? null : "Only with Pinned rows on";
        AddSwitchPanel("pins.clicks", "Clicks on pins", query, found,
        [
            new("pins.slash", "A slash on a pinned row away from its page", Prefs.PinSlash,
                value => Prefs.PinSlash = value, "arc slash pinned row pinned url away wandered indicator separator", rows),
            new("pins.commandNewTab", "Ctrl-click on a pin opens a new tab", Prefs.PinControlNewTab,
                value => Prefs.PinControlNewTab = value, "ctrl click pinned arc selection multi select",
                More: "Ctrl-click a pin to open its site in a new tab. If the pin is away from home, keep that page as a loose tab and return the pin home."),
            new("pins.linksNewTab", "Links from pinned tabs open in a new tab", Prefs.PinLinksOpenTabs,
                value => Prefs.PinLinksOpenTabs = value, "pinned folder links new tab arc pin stays open links"),
            new("pins.crossDeletes", "A pinned row's cross deletes the pin", Prefs.PinCrossDeletes,
                value => Prefs.PinCrossDeletes = value, "remove pin delete pin unpin minus cross close pin pinned row arc")
        ]);
        const string peek = "Peek into folded folders and groups";
        var previews = Prefs.Layout == TabLayout.Sidebar ? null : "Only with the tabs down a side";
        AddSwitchPanel("pins.folderPeek", peek, query, found,
        [
            new("tabs.preview", "Preview every tab on hover", Prefs.TabPreviews,
                value => Prefs.TabPreviews = value, "glance thumbnail peek tab previews chrome hover card", previews),
            new("pins.folderKeepsOpen", "Open pins stay under a folded folder", Prefs.PinFolderKeepsOpen,
                value => Prefs.PinFolderKeepsOpen = value, "arc folder collapsed open loaded awake visible keep pinned folder tabs", rows)
        ], () => TabLineToggle(new("pins.folderPeek", peek, Prefs.PinFolderPeek,
            value => Prefs.PinFolderPeek = value, "")), "arc collapsed preview hover list pinned folder recent tab group");
    }

    private void AddFieldSettings(string query, Func<string, bool> found)
    {
        AddSwitchPanel("field.extras", "The Ctrl+T field", query, found,
        [
            new("field.window", "The field in the middle of the window", Prefs.FieldOnWindow,
                value => Prefs.FieldOnWindow = value, "floating address center centre split pane command bar position Ctrl+L"),
            new("newtab.high", "A new tab's field higher up", Prefs.NewTabFieldHigh,
                value => Prefs.NewTabFieldHigh = value, "empty tab field position higher top theme background picture"),
            new("field.bookmarksAfter", "Bookmarks after places you've been", Prefs.BookmarksAfterHistory,
                value => Prefs.BookmarksAfterHistory = value, "history order suggestions Ctrl+T Ctrl+L"),
            new("newtab.arc", "Ctrl+T finds your open tabs", Prefs.FindOpenTabsOnLaunch,
                value => Prefs.FindOpenTabsOnLaunch = value, "Arc switch tab pins tab search",
                Prefs.FloatingNewTab ? null : "Only with the new tab in a floating field")
        ]);
    }

    private void AddMouseHabits(string query, Func<string, bool> found)
    {
        TabSettingLine[] menu =
        [
            new("menu.bookmark", "Bookmark", Prefs.BookmarksFromMenu,
                value => Prefs.BookmarksFromMenu = value, "bookmark page context menu tabs favorite save page"),
            new("menu.goToSelection", "Go to selected address", Prefs.GoToSelection,
                value => Prefs.GoToSelection = value, "open address selected text selection url domain",
                More: "Go to opens an address in selected text in a new tab."),
            new("menu.otherBrowsers", "Open in another browser", Prefs.OffersOtherBrowsers,
                value => Prefs.OffersOtherBrowsers = value, "chrome edge firefox hand off open link tab bookmark",
                More: "Send just the web address to the browser you pick. Private tabs never offer this command.")
        ];
        var showHabits = AddSwitchPanel("mouse.habits", MouseHabitsTitle, query, found,
        [
            new("keys.backspaceBack", "Backspace goes back", Prefs.BackspaceGoesBack,
                value => Prefs.BackspaceGoesBack = value, "delete key back previous page go back shift history keyboard",
                More: "Backspace goes back a page and Shift+Backspace goes forward when you aren’t editing text."),
            new("keys.tabLinks", "Tab highlights each item on a page", Prefs.TabHighlightsLinks,
                value => Prefs.TabHighlightsLinks = value, "tab key keyboard navigation highlight each item accessibility links focus"),
            new("keys.escapeStops", "Escape stops a page that is loading", Prefs.EscapeStopsLoading,
                value => Prefs.EscapeStopsLoading = value, "esc stop loading cancel keyboard"),
            new("media.keepKeys", "Keep media keys on a paused tab", Prefs.KeepsMediaKeys,
                value => Prefs.KeepsMediaKeys = value, "pause play music audio"),
            new(Swipe.TapsKey, SwipeTapsTitle, Prefs.SwipeTaps,
                value => Prefs.SwipeTaps = value, "gesture touchpad haptic feedback force touch click vibration",
                More: "Turning off taps keeps back and forward swipes working without touchpad feedback."),
            new("autoscroll", "Scroll with the middle button", Prefs.AutoScroll,
                value => Prefs.AutoScroll = value, "autoscroll middle click wheel"),
            new("wheel.smooth", "Smooth scrolling with a mouse wheel", Prefs.WheelGlides,
                value => Prefs.WheelGlides = value, "wheel smooth notch logitech jumpy choppy"),
            new("pages.bounce", "Bounce at the top and bottom", Prefs.BouncePages,
                value => Prefs.BouncePages = value, "elastic rubber band spring bouncy overscroll scroll trackpad"),
            new("wheel.zoom", "Zoom with Ctrl and the mouse wheel", Prefs.WheelZoom,
                value => Prefs.WheelZoom = value, "scroll bigger smaller ctrl")
        ], lastLine: MenuLines);
        if (!showHabits)
            AddSwitchPanel("bookmarks.fromMenu", ContextMenuTitle, query, found,
                menu, words: "right click context menu", withinSection: true);

        StackPanel MenuLines()
        {
            var panel = new StackPanel { Children = { Design.Text(ContextMenuTitle, "Muted", 12) } };
            AutomationProperties.SetAutomationId(panel, "bookmarks.fromMenu");
            foreach (var line in menu)
            {
                var row = TabLine(line);
                row.Margin = new Thickness(0, 6, 0, 0);
                panel.Children.Add(row);
            }
            return panel;
        }
    }

    private void AddSpaceSettings(string query, Func<string, bool> found)
    {
        var spaces = Prefs.UsesSpaces ? null : "Only with Spaces on";
        var buttons = spaces ?? (Prefs.SpaceButtons ? null : "Only with One button per space on");
        var spread = spaces ?? (Prefs.SpacesSpread ? null : "Only with Every space side by side on");
        AddSwitchPanel("spaces.extras", "More for spaces", query, found,
        [
            new("spaces.commandNumbers", "Ctrl+1–9 switch spaces and Ctrl+Alt+1–9 switch tabs", Prefs.SpacesOnControl,
                value => { Prefs.SpacesOnControl = value; Render(); }, "arc command control numbers digits shortcut keys switch spaces swap",
                More: "Swap the number shortcuts for spaces and tabs. Shortcuts you assigned to individual spaces stay the same."),
            new("spaces.buttons", "One button per space", Prefs.SpaceButtons,
                value => { Prefs.SpaceButtons = value; Render(); }, "arc spaces buttons icons switcher dot footer bottom", spaces,
                "When the buttons no longer fit, the spaces menu keeps every space within reach."),
            new("spaces.dots", "Other spaces as dots", Prefs.SpaceDots,
                value => Prefs.SpaceDots = value, "zen dots spaces buttons small compact footer", buttons),
            new("spaces.plus", "A + after the last space", Prefs.SpacePlus,
                value => Prefs.SpacePlus = value, "plus + new space add button hide spaces footer", buttons),
            new("spaces.buttons.everyProfile", "Spaces of every profile", Prefs.SpaceButtonsEveryProfile,
                value => Prefs.SpaceButtonsEveryProfile = value, "space buttons profiles switcher", buttons),
            new("spaces.heading", "Space name above the tabs", Prefs.SpaceHeading,
                value => Prefs.SpaceHeading = value, "arc spaces name title heading header label", spaces),
            new("spaces.wrap", "Wrap spaces at the ends", Prefs.WrapSpaces,
                value => Prefs.WrapSpaces = value, "spaces wrap loop cycle round ends circular ring", spaces),
            new("spaces.spread", "Every space side by side", Prefs.SpacesSpread,
                value => { Prefs.SpacesSpread = value; Render(); }, "spaces all overview expand spread columns panels footer bottom", spaces),
            new("spaces.spreadPages", "Search's own pages beside the spaces", Prefs.SpacesSpreadPages,
                value => Prefs.SpacesSpreadPages = value, "spaces side by side tray bookmarks history settings downloads archive panel spread", spread),
            new("links.ask", "Ask which space for links from other apps", Prefs.AsksSpaceForLinks,
                value => Prefs.AsksSpaceForLinks = value, "choose space which space links from other apps panel ask", spaces),
            new("pins.sameTab", "Use the same tab across spaces", Prefs.PinsSameTab,
                value => Prefs.PinsSameTab = value, "shared pins video playback scroll", spaces)
        ]);
    }

    private void AddColumnSettings(string query, Func<string, bool> found)
    {
        var sideLayout = Prefs.Layout == TabLayout.Sidebar;
        var sideTitles = sideLayout && Prefs.Sidebar != SidebarState.Icons;
        var manualFold = sideLayout && !Prefs.HideSidebarUntilHover;
        var navCount = (Prefs.ShowBack ? 1 : 0) + (Prefs.ShowForward ? 1 : 0) + (Prefs.ShowReload ? 1 : 0);
        var column = sideLayout ? null : "Only with the tabs down a side";
        var titles = sideTitles ? null : "Only with titles in the column";
        var fold = manualFold ? null : "Only with the tabs down a side and automatic hiding off";
        var spotify = titles ?? (Prefs.ShowsSpotifyPlayer ? null : "Turn on Spotify in the sidebar");
        const string spotifyKey = "sidebar.spotify.style";
        var showPanel = AddSwitchPanel("window.column", ColumnTitle, query, found,
        [
            new("sidebar.slides", "Slide the column in and out", Prefs.SlidesColumn, value => Prefs.SlidesColumn = value,
                "animation animate smooth slide sidebar arc motion", column),
            new("sidebar.liveReflow", "Reflow the page while the column slides", Prefs.LiveColumnReflow,
                value => Prefs.LiveColumnReflow = value, "resize live animation sidebar reflow",
                column ?? (Prefs.SlidesColumn ? null : "Only when the column slides")),
            new("sidebar.foldIcons", "Ctrl+S makes the column icons only", Prefs.FoldToIcons,
                value => { Prefs.FoldToIcons = value; Render(); }, "collapse compact favicons hide sidebar", fold),
            new("sidebar.icons.pills", "Opened icons as one pill per tab", Prefs.OpenedIconPills, value => Prefs.OpenedIconPills = value,
                "pill icons only hover titles close button speaker", fold ?? (Prefs.FoldToIcons ? null : "Only with Ctrl+S makes the column icons only on")),
            new("sidebar.foldStays", "Only Ctrl+S brings the folded column back", Prefs.FoldStaysPut, value => Prefs.FoldStaysPut = value,
                "edge hover peek auto show sidebar shortcut arc", fold),
            new("fold.saysOpenedBehind", "Say when a link opens behind the folded column", Prefs.SaysOpenedBehind,
                value => Prefs.SaysOpenedBehind = value, "opened in a new tab notice toast background tab ctrl click folded hidden sidebar arc"),
            new("layout.cardsFullScreen", "Keep the card in full screen", Prefs.CardsInFullScreen, value => Prefs.CardsInFullScreen = value,
                "fullscreen rounded margin zen arc", sideLayout && Prefs.PageCard ? null : "Only with the tabs down a side and The page as a card on"),
            new("sidebar.floating", "Float the hidden column as a card", Prefs.FloatingColumn, value => Prefs.FloatingColumn = value,
                "floating island sidebar edge to edge rounded folded", column ?? (Prefs.PageCard ? "Only with Edge to edge selected" : null)),
            new("window.squareFolded", "Square window corners with the column folded away", Prefs.SquareFolded, value => Prefs.SquareFolded = value,
                "corner radius rounded edge to edge edgeless hide sidebar", column),
            new("window.lightsFullScreen", "Window buttons beside the tabs in full screen", Prefs.LightsInFullScreen,
                value => Prefs.LightsInFullScreen = value, "caption buttons window controls fullscreen exit"),
            new("window.menuBarOver", "Menu bar over the page in full screen", Prefs.MenuBarOverPage,
                value => Prefs.MenuBarOverPage = value, "fullscreen overlay hover reveal move push"),
            new("sidebar.doorsUp", "Buttons at the top", Prefs.ButtonsAtTop, value => { Prefs.ButtonsAtTop = value; Render(); },
                "toolbar sidebar downloads extensions bookmarks footer bottom", titles),
            new("sidebar.evenHelm", "Space out back, forward and reload", Prefs.EvenNavigation, value => Prefs.EvenNavigation = value,
                "sidebar narrow evenly spacing equal center navigation", titles ??
                (Prefs.Toolbar || navCount < 2 ? "Only with two or more navigation buttons in the column" : null)),
            new("sidebar.still", "Move the window by its top only", Prefs.ColumnStill, value => Prefs.ColumnStill = value,
                "sidebar drag background title bar"),
            new("sidebar.arc", "Arc-style sidebar", Prefs.ArcSidebar, value => Prefs.ArcSidebar = value,
                "arc sidebar layout favorites pins folders look cards",
                sideLayout && !Prefs.IconColumn ? null : "Only with titles in the column"),
            new("extensions.atAddress", "Extensions at the address", Prefs.ExtensionsAtAddress, value => Prefs.ExtensionsAtAddress = value,
                "pinned extension rows grid toolbar", ExtensionsAtAddress.Offered(Prefs, Prefs.IconColumn)
                    ? null : "Only with the address bar in the column"),
            new("sidebar.foldButton", "Sidebar button", Prefs.ShowSidebarButton, value => Prefs.ShowSidebarButton = value,
                "show hide fold collapse toggle toolbar safari arc", column),
            new("sidebar.narrowIcons", "Narrow to icons", Prefs.NarrowsToIcons, value =>
            {
                Prefs.NarrowsToIcons = value;
                if (!value) Prefs.Narrowed = false;
                Render();
            }, "sidebar resize column strip collapse compact favicons", titles),
            new("sidebar.narrowIcons.helm", "Back, forward and reload in the strip", Prefs.StripNavigation, value => Prefs.StripNavigation = value,
                "sidebar narrow icons navigation buttons refresh", titles ??
                (!Prefs.NarrowsToIcons || Prefs.Toolbar || navCount == 0 ? "Only with Narrow to icons on and a navigation button in the column" : null)),
            new("sidebar.expandPlayers", "Expand player on hover", Prefs.ExpandPlayers, value => Prefs.ExpandPlayers = value,
                "media video music seek volume Spotify playback hover", titles,
                More: "Seek, jump 10 seconds, adjust volume and control Spotify from the sidebar."),
            new("sidebar.spotify", "Spotify in the sidebar", Prefs.ShowsSpotifyPlayer, value => { Prefs.ShowsSpotifyPlayer = value; Render(); },
                "sidebar music song now playing player pause play audio", titles,
                More: "Show music from a background Spotify tab or the Spotify desktop app. Click the song to go back to Spotify.")
        ], lastLine: spotify == null ? () => LabeledSettingLine(SpotifyRowTitle, SpotifyPicker()) : null);

        var (icon, detail) = RowPresentation(SpotifyRowTitle);
        if (query.Length != 0 && (!showPanel || spotify != null) &&
            found($"{SpotifyRowTitle} {spotifyKey} {detail} compact thin album art cover artist song"))
            AddRow(SpotifyRowTitle, () => BuildRow(SpotifyRowTitle, SpotifyPicker(), false, false, null,
                (icon, spotify ?? detail), null));

        Border SpotifyPicker()
        {
            var picker = SettingSegments(SpotifyRowTitle, "Thin", "Album art",
                Prefs.SpotifyRowStyle == SpotifyRowStyle.AlbumArt, artwork =>
                {
                    Prefs.SpotifyRowStyle = artwork ? SpotifyRowStyle.AlbumArt : SpotifyRowStyle.Thin;
                    Changed();
                });
            picker.Opacity = spotify == null ? 1 : .45;
            picker.IsEnabled = spotify == null;
            AutomationProperties.SetAutomationId(picker, spotifyKey);
            AutomationProperties.SetHelpText(picker, spotify ?? RowPresentation(SpotifyRowTitle).Detail ?? "");
            return picker;
        }
    }

    private void AddMotionSettings(string query, Func<string, bool> found)
    {
        var tabKeys = Prefs.UsesSpaces && Prefs.SpacesOnControl ? "Ctrl+Alt+1–9" : "Ctrl+1–9";
        AddSwitchPanel("motion.extras", MotionTitle, query, found,
        [
            new("motion.downloads", DownloadMotionTitle, Prefs.AnimatesDownloads, value => Prefs.AnimatesDownloads = value,
                "downloads animation arc fly checkmark motion",
                More: "From where you clicked. The animation respects Windows animation effects and Reduce animations. The Saved line still says when a file is in."),
            new("motion.snappySpaces", SnappySpacesTitle, Prefs.SnappySpaces, value => Prefs.SnappySpaces = value,
                "spaces spring snappy faster animation motion arc switch click shortcut",
                More: "Pressing a space button makes it shrink briefly. Clicks and shortcuts use a tighter spring. Precision scrolling keeps its usual response. Reduce animations skips the slide."),
            new("motion.instant", ReduceMotionTitle, Prefs.InstantMotion, value => Prefs.InstantMotion = value,
                "animations motion instant faster reduce motion transitions",
                More: $"Applies to Search regardless of the Windows animation effects setting. {tabKeys} highlights the tab and shows its page at once.")
        ]);

    }

    private void AddTabCloseSettings(string query, Func<string, bool> found)
    {
        AddSwitchPanel("tabs.closeShortcut", TabCloseTitle, query, found,
        [
            new("tabs.closeGroupedTabs", "Ctrl+W closes grouped tabs in one press", Prefs.CloseGroupedTabs,
                value => Prefs.CloseGroupedTabs = value, "tab groups close put away grey"),
            new("tabs.keepWindow", "Keep the window when its last tab closes", Prefs.KeepWindowOpen,
                value => { Prefs.KeepWindowOpen = value; Render(); }, "keep window Ctrl+W"),
            new("tabs.closeWindowWithPage", "Close the window with its last page", Prefs.CloseWindowWithPage,
                value => { Prefs.CloseWindowWithPage = value; Render(); }, "last tab close window Ctrl+W safari chrome"),
            new("tabs.closeUnderField", "Ctrl+W closes the tab under the address field", Prefs.CloseUnderField,
                value => Prefs.CloseUnderField = value, "Ctrl+L address field close tab safari chrome")
        ]);
    }

    private void AddTabMarks(string query, Func<string, bool> found)
    {
        var shortcutTitle = Prefs.UsesSpaces && Prefs.SpacesOnControl
            ? "Show tab numbers while Ctrl+Alt is held" : "Show tab numbers while Ctrl is held";
        var lines = new List<TabSettingLine>
        {
            new("tabs.sleep.dim", "Dim sleeping tabs", Prefs.DimSleepingTabs,
                value => Prefs.DimSleepingTabs = value, "sleep fade inactive suspend"),
            new("tabs.sleep.dimWaitingPins", "Dim pins not opened since launch", Prefs.DimWaitingPins,
                value => Prefs.DimWaitingPins = value, "pinned dim fade launch loaded unloaded sleep"),
            new("tabs.keepAwakeRing", "Ring kept-awake tabs in their icon’s colours", Prefs.RingsKeptAwakeTabs,
                value => Prefs.RingsKeptAwakeTabs = value, "ring keep this site awake favicon color pins border outline sleep standby"),
            new("pins.colours", "Pinned squares in colour", Prefs.PinColours,
                value => Prefs.PinColours = value, "arc favourites favorites ring border outline color dim fade grey gray sleeping favicon"),
            new("tabs.memory", "Show tab memory on hover", Prefs.ShowsTabMemory,
                value => Prefs.ShowsTabMemory = value, "ram process memory usage working set hover"),
            new("tabs.shortcuts", shortcutTitle, Prefs.ShowsTabShortcuts,
                value => Prefs.ShowsTabShortcuts = value, "shortcut hints numbers space numbers control"),
            new("tabs.groupColourBelow", "Show group color below the last tab", Prefs.ShowGroupColourBelowTabs,
                value => Prefs.ShowGroupColourBelowTabs = value, "tab groups colour padding inset bottom spacing"),
            new("tabs.pullRequestStatus", "Show GitHub pull request status on tabs", Prefs.ShowsPullRequestStatus,
                value => Prefs.ShowsPullRequestStatus = value, "PR open merged draft closed")
        };
        if (TidyTitles.Available)
            lines.Add(new("tabs.tidy", "Tidy tab titles", Prefs.TidiesTitles, value => Prefs.TidiesTitles = value,
                "shorten clean page titles local arc"));
        AddSwitchPanel("tabs.marks", TabMarksTitle, query, found, lines);
    }

    private void AddTabClickSettings(string query, Func<string, bool> found)
    {
        AddSwitchPanel("tabs.click", TabClickTitle, query, found,
        [
            new("tabs.copySelectedAddresses", "Copy selected tab addresses", Prefs.CopySelectedAddresses,
                value => Prefs.CopySelectedAddresses = value, "clipboard copy links multiple tabs Ctrl+Shift+C"),
            new("tabs.clickKeepsName", "Clicking the tab you're on keeps its name", Prefs.ClickKeepsName,
                value => Prefs.ClickKeepsName = value, "tab name title edit address url sidebar rename arc",
                Prefs.AlwaysShowAddress && !Prefs.IconColumn ? null : "Only with the address bar always shown and tab titles visible"),
            new("tabs.clickRenames", "Double click to rename", Prefs.ClickRenames,
                value => Prefs.ClickRenames = value, "name title tab name double-click",
                Prefs.IconColumn ? "Only with titles in the column or tabs across the top" : null),
            new("tabs.doubleClickTitleBar", "Double-click beside the tabs acts as the title bar", Prefs.DoubleClickTitleBar,
                value => Prefs.DoubleClickTitleBar = value, "double click titlebar maximize empty space new tab"),
            new("tabs.clearKeepsFront", "Clear keeps the tab you're on", Prefs.ClearKeepsFront,
                value => Prefs.ClearKeepsFront = value, "close tabs keep active tab loose arc zen")
        ]);
    }

    private bool AddSwitchPanel(string key, string title, string query, Func<string, bool> found,
        IReadOnlyList<TabSettingLine> lines, Func<FrameworkElement>? choices = null, string words = "",
        Func<FrameworkElement>? lastLine = null, bool withinSection = false)
    {
        var (icon, detail) = RowPresentation(title);
        if (choices == null && !withinSection) Section(title, icon);
        var showPanel = query.Length == 0 || found($"{title} {detail} {ReleaseWords(key)} {key} {words}");
        // These panels can hold dozens of switches. Keep their factories
        // with the result slots until the group comes into view.
        if (showPanel) RowFrom(title, BuildPanel, wide: true);

        FrameworkElement BuildPanel()
        {
            var panel = new StackPanel();
            AutomationProperties.SetAutomationId(panel, key);
            if (choices != null) panel.Children.Add(choices());
            foreach (var line in lines.Where(line => line.Needs == null))
            {
                AddLine(TabLine(line));
            }
            if (lastLine != null) AddLine(lastLine());
            return panel;

            void AddLine(FrameworkElement item)
            {
                if (panel.Children.Count > 0) item.Margin = new Thickness(0, 8, 0, 0);
                panel.Children.Add(item);
            }
        }
        if (query.Length == 0) return showPanel;
        foreach (var line in lines)
        {
            if (showPanel && line.Needs == null) continue;
            var (symbol, summary) = RowPresentation(line.Title);
            var more = line.More ?? Explanation(line.Title);
            if (!found($"{line.Title} {summary} {ReleaseWords(line.Key)} {line.Key} {line.Words} {more}")) continue;
            AddRow(line.Title, () => BuildRow(line.Title, TabLineToggle(line), false, false, null,
                (symbol, line.Needs ?? summary), line.More));
        }
        return showPanel;
    }

    private FrameworkElement TabLine(TabSettingLine line) => LabeledSettingLine(line.Title, TabLineToggle(line));

    private FrameworkElement LabeledSettingLine(string title, FrameworkElement control)
    {
        var (_, detail) = RowPresentation(title);
        var label = Design.Text(title, "Ink", 12);
        label.TextWrapping = TextWrapping.Wrap;
        control.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(control, Dock.Right);
        var panel = new DockPanel { MinHeight = 18, ToolTip = detail };
        panel.Children.Add(control);
        panel.Children.Add(label);
        Design.ConnectSwitchRow(panel, control);
        return panel;
    }

    private CheckBox TabLineToggle(TabSettingLine line)
    {
        var toggle = Design.Toggle(line.Title, line.Value);
        toggle.IsEnabled = line.Needs == null;
        AutomationProperties.SetAutomationId(toggle, line.Key);
        AutomationProperties.SetHelpText(toggle, line.Needs ?? RowPresentation(line.Title).Detail ?? "");
        if ((line.More ?? Explanation(line.Title)) is { } more) toggle.ToolTip = more;
        toggle.Click += (_, _) => { line.Set(toggle.IsChecked == true); Changed(); };
        return toggle;
    }

    private static string? Explanation(string name) => name switch
    {
        GlassTitle => "Glass takes the space's color. With Spaces on, adjust Transparency and Grain in the space's menu under Color…. Glass is off in full screen.",
        GlassPagesTitle => "Glass shows through where a site or an extension's styles leave the background clear. Most sites draw their own background and look the same.",
        Scrollbars.Title => "Show a thin bar over the page as it scrolls. It fades away when you stop.",
        "Keep selected sites awake" => "Kept pages stay loaded when idle. You can mark their icons with a ring in Tabs settings. You can still close them yourself.",
        "Email links open in" => "Search fills in the recipient, subject and message from the link. Links on pages open a compose tab beside the page, including from private tabs. Use Make Search open email links to get drafts from other apps too.",
        "Make Search open email links" => "Choose Search for MAILTO links in Windows Default apps. You can change the association there at any time.",
        "Bring things over" => "Choose a browser profile or an exported file. For passwords, select a CSV exported by your browser.",
        "Export spaces" => "Choose bookmarks for another browser, or use Search’s own format to move your spaces to another copy of Search.",
        "Export bookmarks" => "Saves the current profile’s bookmarks as an HTML file. Use Bring things over to import the file again.",
        "Preview Markdown files" => "Web previews are read-only. Local edits stay in the tab until you save. Open or reload a file to see a change to this setting.",
        "Show screenshots in Downloads" => "Search lists new captures from your Screenshots folder, ready to drag onto a page. The files stay where they were saved. You can choose a different folder here.",
        "Warn before downloading a file again" => "If the file is still downloading, Search shows it in Downloads. The extra warning is skipped in private tabs and when you choose where to save each file.",
        "Open Downloads" => "Open Downloads in its own tab, in a card by the downloads button or in the side panel beside your page.",
        "Home background" => "The background appears on blank tabs. A picture you choose is stored locally so you can keep browsing after moving the original.",
        "Darken pages that stay light" => "While Search is dark, light pages use darker versions of their own colors. Ctrl+Shift+D changes this for the current site. Ctrl+Alt+Shift+D pauses darkening everywhere until you resume it or quit.",
        "Chrome's colors in the Web Inspector" => "This changes the colors of the developer tools. Turn it off to use the original palette.",
        "Keep the Web Inspector dark" => "When this is off, the developer tools follow Appearance.",
        "Tabs" => "Icons only gives each tab a tile in a narrow column. Rest the pointer over a tile to see the title without widening the column.",
        "Close button in the middle of the icon" => "Click the middle of the icon to close the tab. When this is off, the close button appears in the corner after a short pause.",
        "Close button on every tab" => "Close a background tab from its corner without switching to it first. Pinned tiles keep their icons.",
        "Slide the column in and out" => "Search skips the transition when you turn on Reduce animations.",
        "Opened icons as one pill per tab" => "Applies when hovering a column set to Icons only. Off, each title sits beside its tile, with its own close button and speaker.",
        "Show how far you've read" => "The active tab tracks your position as you scroll. Jump back to the top to clear its fill.",
        "Loading line along the page's top" => "The line follows the page you’re viewing, even when the column is folded away. It disappears when the document is ready.",
        "Keep the card in full screen" => "Press F11 to enter browser full screen. With tabs down a side and As a card selected, this keeps the rounded corners and margin. A full-screen video always fills the display.",
        "Full screen in this window" => "Use the full-screen button on a video. When this is off, the video opens in a separate full-screen window. Changes apply the next time a page enters full screen.",
        "The page as a card" => "Turn this off to let the page reach the edges of the window, with a thin line separating it from the column.",
        "Window buttons beside the tabs in full screen" => "Keep the three window buttons in the corner of the sidebar or before the tabs across the top when the window fills the screen.",
        "Menu bar over the page in full screen" => "When this is off, the page moves down to make room for the menu.",
        "Show only the site in the address bar" => "Click the address bar to see, edit or copy the full address.",
        "The address bar in the page's colour" => "The address bar follows the page, so a dark page gets a dark bar. You can still display the full address.",
        "A toolbar on each page in Split View" => "Give each page its own row with its address and a button to close it. Otherwise the shared row follows the page you last clicked.",
        "A toolbar for the page beside the Side Panel" => "The page’s row ends where the side panel begins, leaving the panel its own space.",
        "Show Side Panel's toolbar" => "The toolbar appears above websites and extension pages in the panel. Downloads keeps its own heading.",
        "Address bar position" => "Above the page, the address gets a row of its own with the navigation buttons. In the column it stays beside your tabs.",
        "Space out back, forward and reload" => "When the column gets too narrow for these buttons beside the window controls, they move to a row of their own.",
        "Move the window by its top only" => "Turn this off to move the window by dragging the empty part of the column below the tabs.",
        "Back, forward and reload" => "Hiding a button leaves its keyboard shortcut available. You can change shortcuts in Settings.",
        "Buttons under the column" => "Choose the buttons that sit at the foot of the sidebar. The New Tab button goes below the last tab.",
        "Sidebar button" => "Bring the column back with Ctrl+S or move the pointer to the edge of the window, unless you’ve set the column to stay folded.",
        "Narrow to icons" => "Pull the column in to leave a strip of icons. It keeps the space’s color and your choice of letters or site icons.",
        "Back, forward and reload in the strip" => "When these buttons are hidden, you can still go back, go forward and reload with the keyboard.",
        "What's playing in tabs" => "When a tab plays sound, its controls appear at the foot of the sidebar.",
        "Tabs show" => "This applies beside tab titles and on pinned squares.",
        "Show the bookmarks bar in the sidebar" => "Each bookmark or folder on the bar gets a row before your pinned tabs.",
        "Show icons only on the bookmarks bar" => "Folders keep their names. In the column the bookmark icons sit side by side.",
        "Show the bookmarks bar only on new tabs" => "The bar reappears when you open or return to an empty tab.",
        "Ctrl+S makes the column icons only" => "Ctrl+S folds the column to icons. Hover leaves it folded. Press Ctrl+S again to restore the column.",
        "Only Ctrl+S brings the folded column back" => "Moving the pointer to the edge of the window leaves the column tucked away.",
        "Open new tabs" => "Choose where new tabs appear in relation to your other tabs. You can also choose whether Ctrl+T follows this setting.",
        "Ctrl+T opens after current too" => "When you open new links beside the current tab, use the same position for a blank tab opened with Ctrl+T.",
        "Ctrl+T always opens another tab" => "Open another tab even when the current tab is still blank.",
        "Group Ctrl-clicked links" => "Links you open in the background from the same page can share a tab group.",
        "New tabs are private" => "When you keep private tabs in a separate window, new private tabs open there.",
        "Links opened in front go beside their page" => "Links from the same page stay in the order you clicked them as you move between pages.",
        "Keep the window when its last tab closes" => "Closing the last page leaves a blank tab. You can still close the window with the red button.",
        "Close the window with its last page" => "This applies when the page is the only tab in the window. A remaining pinned tab keeps the window open.",
        "Closing a tab goes back to the one before" => "Go back to the last tab you viewed in this space. In Split View the other half of the split takes priority.",
        "Swipe back closes a tab a link opened" => "On the first page of a tab opened from a link, a back gesture can close the tab and return you to the page you came from.",
        "Show the Home bookmarks on a new tab" => "Make a folder called Home in Bookmarks and add sites to it. The folder’s contents appear on a blank tab.",
        "Your sites on a new tab" => "Click + to add a site or right-click a tab and choose Add to New Tabs.",
        "Load background tabs when you go to them" => "Background links opened with Ctrl+click or the middle mouse button wait until you switch to them before loading.",
        "Open sized pop-ups in small windows" => "A chat or sign-in page that requests a particular window size can open separately.",
        "Sleep tabs you aren't using" => "Tabs playing sound, handling a call or holding unsaved input stay awake. You can also keep a particular site awake.",
        "Sleep pages that save by themselves, like Google Docs" => "Normally typing on a page keeps it awake. Allow sites that save as you type to sleep too.",
        "Dim pins not opened since launch" => "A restored pin stays dim until you first open it. Pinned squares in colour can keep their full color.",
        "Ring kept-awake tabs in their icon’s colours" => "The ring marks a background page you’ve chosen to keep awake. It disappears while the tab is active or asleep.",
        "Pinned squares in colour" => "Leave the square tiles in the full column at full color even when sleeping tabs are dimmed.",
        "Show tab memory on hover" => "Rest the pointer on a tab to see how much memory its page is using.",
        "Close tabs you leave alone" => "Choose how long an unused tab can stay open before Search closes it.",
        "Double-click beside the tabs acts as the title bar" => "Double-click empty space below the tabs or after the last tab across the top to maximize or restore the window. The top band always does this.",
        "Clear keeps the tab you're on" => "When you clear the other tabs, the page you’re looking at stays open.",
        "Tidy tab titles" => "Shorten repeated site names in the tab list. The page itself keeps its original title.",
        "Same tabs in every window" => "Show the same set of tabs in your other windows so changes to the list follow you.",
        "Move the page to the window you're using" => "Bring the live page into the window you switch to, keeping its current state.",
        "Tabs dragged out open in a window without pins" => "Drag a tab out of the window to view it separately without your pins.",
        "Show GitHub pull request status on tabs" => "Search reads the status from the pull request page you have open on GitHub. If it can’t identify a pull request, the tab keeps its usual icon.",
        "Show the address on the tab you're on" => "See the address beside the title of the active page. Click the address to edit or copy it.",
        "Copy selected tab addresses" => "Select tabs with Ctrl+click or Shift+click and use Copy Address to copy their addresses together.",
        "Clicking the tab you're on keeps its name" => "With the address bar always visible, clicking the active tab can leave its title in place.",
        "Double click to rename" => "Double-click a tab to edit its name, just as you can with Rename in the tab’s menu.",
        "Ctrl+W closes grouped tabs in one press" => "Close a grouped tab directly when you press Ctrl+W.",
        "Ctrl+W closes the tab under the address field" => "When the field is open over a page, Ctrl+W can close the page as well as dismissing the field.",
        "Ctrl+Tab goes to a link opened behind" => "After opening a link in the background, press Ctrl+Tab to switch straight to it.",
        "The Ctrl+Tab switcher leaves out pinned tabs" => "Cycle through unpinned pages. Your pins are still available in the tab list.",
        "Suggestions from your search engine" => "As you type, your search engine receives the query so it can suggest completions below the address field.",
        "Shift+Enter searches with" => "Press Enter to use your usual search engine or Shift+Enter to use this one.",
        "Open links from other apps in" => "Press Escape to dismiss a small window. Choose Open in Search to keep its page as a tab.",
        "Reading mode follows light and dark" => "Use the switch in the corner of an article to choose a light page, a dark page or the window’s current appearance.",
        "The floating video" => "Choose how a video is shown outside its tab. The available controls depend on the site and player.",
        "Float the video on its own" => "The video goes back into its page when you return to its tab.",
        "Auto-play" => "With sound blocked, a muted video can start on its own. Click the page to allow playback with sound.",
        "Space and arrow keys control videos" => "Works with standard video controls. A site with its own player can handle the keys itself.",
        "Capture pages" => "Drag over an area, click an element or choose Whole Page. Press Escape to cancel.",
        ResizeElementsTitle => "Changes are remembered for the site. Review them with the elements you’ve hidden to put things back.",
        "Set Up Like Arc" => "This also turns on a floating new tab, automatic video floating and swipe back to close. Use Undo to restore your previous choices.",
        "Spaces" => "Spaces keep separate sets of tabs. You can decide whether a space shares sign-ins or starts with its own.",
        "One button per space" => "Click a space to open it. Click the space you’re in to see the menu.",
        "Other spaces as dots" => "The other spaces appear as small dots in their own colors. A space without a color gets a grey dot.",
        "A + after the last space" => "When the + is hidden, you can still create a space from the space menu.",
        "Space name above the tabs" => "A line under your pinned squares shows the name and icon of the space you’re in.",
        "Wrap spaces at the ends" => "Move past the final space to return to the first, or back from the first to reach the last.",
        "Every space side by side" => "Choose a tab in any space to switch to it. Click the overview button again to dismiss it.",
        "Search's own pages beside the spaces" => "Reach Search’s own pages, including Settings, History and Bookmarks, from the spaces overview.",
        "Profiles" => "Each profile has its own browsing data. Use a separate window for each or switch between profiles in one window.",
        "Profiles in one window" => "Choosing a space from another profile brings that profile’s window into the current window’s place.",
        "Send links to a space" => "Send matching links to a space from other apps or when a page opens a new tab in another space.",
        "Ask which space for links from other apps" => "Choose the space when a link arrives from another app. A number key can pick a space directly.",
        "Use the same tab across spaces" => "Open a shared pin in another space of the same window and continue where you left off without reloading.",
        "Pins keep their site" => "Links away from a pin’s site can open in a preview. The pinned address stays available when you return.",
        "Pinned rows" => "Use squares for sites and rows for saved pages. Right-click a tab to pin it.",
        "Listed pins as tiles" => "Show pinned rows as tiles below your shared squares. Pins in folders keep their rows.",
        PinPreviewTitle => "The card shows the pin’s title and unread count. A sleeping page can show its last picture. Search never opens or wakes a page to preview it, and private pages have no picture.",
        "Folders in pinned rows" => "Right-click a pinned row to make a folder. Drag a row onto a folder to put it inside.",
        "Peek into folded folders and groups" => "After half a second, the list shows the pages directly inside the folder or group, most recently opened first. Click a page to open it and keep the folder folded. Live folders have no list. With tabs across the top, the list hangs below the group heading.",
        "Preview every tab on hover" => "The pin preview card also appears over background tab rows, tiles in the column of icons, and pages in a folded group’s list.",
        "Open pins stay under a folded folder" => "Keep open pins visible just below the folded folder’s heading.",
        "A slash on a pinned row away from its page" => "A slash after the icon means the tab has moved away from its pinned address.",
        "Ctrl-click on a pin opens a new tab" => "Hold Ctrl while clicking a pin to open another tab at its saved address.",
        "Links from pinned tabs open in a new tab" => "This also applies to links within the pinned site and to pins kept in folders.",
        "A pinned row's cross deletes the pin" => "Clicking the cross removes both the pin and its page. Use Reopen Closed Tab to bring the page back.",
        "New tab in a floating field" => "Press Enter to open the address in a new tab. Escape or a click outside dismisses the field.",
        "The field in the middle of the window" => "Open the address field over the page, closer to the top of the window.",
        "A new tab's field higher up" => "Move the field up to leave more of your Home background visible.",
        "Recent places in the new tab" => "Press the down arrow to choose a recent place from your history.",
        "Bookmarks after places you've been" => "Show places you’ve visited ahead of your bookmarks when typing in the address field.",
        "Address bar commands" => "Type part of a command name in the address field. Select a command to run it from the list.",
        "Shared sign-ins" => "Choose the sites whose sign-ins can follow you across spaces in the same profile.",
        "Fill in sign-ins" => "Click an empty sign-in field on a secure page to choose an account for the site, or choose Fill saved login from the browser menu. WebView2 and extensions manage their own autofill.",
        "Offer passkeys" => "WebView2 and Windows handle passkey sign-ins. Search cannot turn passkey prompts on or off. Manage passkeys saved on this device in Windows Settings. Security keys and phones keep their own passkeys.",
        "Offer codes from Messages" => "Copy a verification code, then right-click the code field on a secure page to paste it. Search doesn’t read your messages.",
        "Suggest strong passwords" => "On a sign-up form, you can use the generated password or type your own.",
        "Block ads and trackers" => "You can pause blocking for a particular site if a page stops working.",
        "Stop trackers following you between sites" => "This limits cross-site tracking. Some sites may ask you to sign in again.",
        "Let sites ask to read a MIDI keyboard" => "A secure site can ask to read notes from a MIDI keyboard after you interact with the page.",
        "Send Global Privacy Control" => "Ask websites not to sell or share your information. Private tabs always send this signal. Websites decide how they respond.",
        "Try HTTPS first" => "Try an encrypted connection for eligible HTTP links and addresses. On a connection failure, Search can retry once over HTTP. Local addresses open as requested.",
        "Remove click trackers from links" => "Remove advertising click IDs before opening a page. Campaign tags stay in the loaded address. Private tabs always remove click IDs.",
        "Backspace goes back" => "Use Backspace to go back and Shift+Backspace to go forward. Text fields and editors keep their usual behavior. Holding Ctrl, Alt or the Windows key leaves navigation alone.",
        "Ctrl+Z reopens a closed tab" => "Right after a close or a move to a folder or group, Ctrl+Z undoes that action. A page that handles undo itself keeps the shortcut. Clicking or typing ends the opportunity.",
        "Single-key navigation" => "Text fields and forms keep their usual keys.",
        "Peek at a link" => "Escape dismisses the preview. Use Open in Tab to keep the page.",
        "Alt-click a link opens it in Split View" => "Hold Alt while clicking a link to open the destination beside the current page.",
        "Controls over a page in Split View" => "Use the controls over the page to reach the actions in the divider’s menu.",
        "Drop a tab onto another to split them" => "The half of the page you drop the tab on becomes its side of the split.",
        "Tab highlights each item on a page" => "Use Tab to move through links and other controls on a page.",
        "Escape stops a page that is loading" => "Escape dismisses open fields, panels and previews first. Once the page has loaded, it handles Escape itself.",
        "Keep media keys on a paused tab" => "Let the media keys resume a paused background tab.",
        "Trackpad taps on back and forward swipes" => "Turning this off keeps back and forward gestures available without tap feedback.",
        "Smooth scrolling with a mouse wheel" => "Only stepped mouse wheels need smoothing. Trackpads and smooth scrolling devices keep their usual response.",
        "Hold a swipe to pick from history" => "Hold a back or forward gesture to pick a destination in that direction.",
        "Open the address field from any app" => "Press Enter to open the address in Search or select an existing tab from the results.",
        "Also with Search in front" => "Use the same shortcut while browsing in Search and while using other apps.",
        "Open in a small window" => "Open the result in a small window. You can move its page into Search later.",
        "Show when an update is ready" => "The notice appears when a new version is waiting. Dismiss it to keep browsing.",
        "Enable developer tools" => "Open Search's docked Web Inspector with F12.",
        "Developer Tools Lite" => "Show Device Toolbar, Lighthouse and Recorder on regular web pages.",
        "Developer Tools Full" => "Show Performance, Memory, Application, Issues, Coverage and CSS Overview. Changing this closes open inspectors.",
        "Developer Mode for local sites" => "Keep the full address, developer tools and reload controls close at hand for a local development site.",
        "Let coding agents use Search" => "Review the request before a coding agent connects. Only allow access for tools you trust.",
        "Where an extension runs" => "The extension’s manifest lists the sites it asks to access. You can disable the extension to stop it everywhere.",
        _ => null
    };

    private (string Symbol, string? Detail) RowPresentation(string name) => name switch
    {
        "Download folder" => ("\uE8B7", Prefs.DownloadFolder.Length == 0 ? "Your Windows Downloads folder" : Prefs.DownloadFolder),
        "Spaces" => ("square.3.layers.3d", "Separate sets of tabs, switched with " + (Prefs.SpacesOnControl ? "Ctrl+1–9" : "Ctrl+Alt+1–9") + " or a swipe"),
        _ => StaticPresentation(name) is { Symbol.Length: > 0 } row ? row : (sectionIcon, null)
    };

    private static (string Symbol, string? Detail) StaticPresentation(string name) => name switch
    {
        "Open links from other apps" => ("\uE774", "Choose Search for web links in Windows"),
        "Email links open in" => ("\uE715", "Write mail in an app or a browser tab"),
        "Make Search open email links" => ("\uE8A7", "Open email links from other apps in your webmail"),
        "Bring things over" => ("\uE896", "Import bookmarks, history, passwords, open tabs and extensions"),
        "Ask where to save each download" => ("\uE8E5", "Choose a location each time you save a file"),
        "Show screenshots in Downloads" => ("\uE722", null),
        "Show download speed" => ("\uEC4A", null),
        "Icons for a download's buttons" => ("folder", "Use icons for Resume, Remove and Show in Explorer. Hover over a completed download to see its buttons."),
        "Restore windows and tabs at launch" => ("\uE81C", "Reopen your previous session when Search starts"),
        "Start Search in the notification area" => ("\uE7F4", "Keep Search in the tray until you open a window"),
        "Sync devices through a folder" => ("\uE753", "Choose a trusted folder. Devices with access can read and change bookmarks, spaces, pins and synced settings."),
        "Proxy" => ("\uE774", "Use separate HTTP or SOCKS5 routes for regular and private windows. Restart to apply changes."),
        "Private proxy" => ("\uE774", "Override the regular route for private tabs."),
        MotionTitle => ("\uE945", "Fewer animations, download arcs, or snappier space switches"),
        DownloadMotionTitle => ("arrow.down.circle", "A new download arcs into the downloads button, and a check shows when it's in"),
        SnappySpacesTitle => ("\uE8AB", "Quicker spring when changing spaces by click or key; swipes stay as they are"),
        ReduceMotionTitle => ("\uE916", "Switching tabs, spaces and panels happens at once, without sliding or fading"),
        Scrollbars.Title => ("\uE8CB", "Thin bars over the page that come up only as it scrolls, even with a mouse"),
        GlassTitle => ("square.on.square.intersection.dashed", "What is behind the window shows through the tabs and the frame, blurred"),
        GlassPagesTitle => ("doc.on.doc", "Pages leave out the ground they draw under themselves"),
        GlassStyleTitle => ("drop", "Frosted, or Liquid with a lighter blur and rim on Windows"),
        GlassDarkTitle => ("circle.bottomhalf.filled", "Black over the glass, so text reads over a bright desktop"),
        GlassClearTitle => ("circle.lefthalf.filled", "From the space's color on the glass to clear glass"),
        GlassGrainTitle => ("circle.dotted", "A fine speckle over the glass"),
        "Back, forward and reload on the left" => ("\uE72B", null),
        "Shorter tab bar" => ("\uE8FD", null),
        "Appearance" => ("circle.lefthalf.filled", "Light, dark, or whatever Windows is doing. Pages follow it too"),
        InspectorTitle => ("hammer", "Colours like Chrome's, and dark even when Search is light"),
        "Close button on every tab" => ("xmark.square", "In Icons only, every tab has a close button in its corner"),
        "Close button in the middle of the icon" => ("xmark.circle", "In Icons only, the active tab shows a large × on hover"),
        "Darken pages that stay light" => ("\uE708", "Pages with no dark look of their own are darkened too"),
        "Hide the column until the pointer reaches the edge" => ("sidebar.left", "The page takes the whole window. Ctrl+S keeps the tabs out"),
        "Show how far you've read" => ("text.line.first.and.arrowtriangle.forward", "The tab you're on fills with grey as you scroll down"),
        "Loading line along the page's top" => ("slider.horizontal.below.rectangle", "A thin line shows how far a page has loaded"),
        "Arc-style sidebar" => ("sidebar.left", "Airier pinned squares, the tab you're on as a raised card, guides in pin folders"),
        "Set Up Like Arc" => ("wand.and.stars", "Tabs on the left, spaces, pinned rows, and Arc's habits, like closing tabs after 12 hours"),
        "Bring Arc's spaces and pins over" => ("square.and.arrow.down", "Import your spaces, pinned tabs and folders from Arc"),
        "More for spaces" => ("rectangle.3.group", "Ctrl+1–9, a button per space, asking where links go, and the same tab across spaces"),
        "Ctrl+1–9 switch spaces and Ctrl+Alt+1–9 switch tabs" => ("command", "Swap the number shortcuts for tabs and spaces"),
        "One button per space" => ("square.stack", "Every space beside the bookmarks, one click away"),
        "Other spaces as dots" => ("circle.grid.2x1", "Only the current space shows its icon"),
        "A + after the last space" => ("plus", "Make a new space from the row of buttons"),
        "Spaces of every profile" => ("person.2", "Include spaces from your other profiles"),
        "Space name above the tabs" => ("text.alignleft", "The space's icon and name, as Arc shows it"),
        "Wrap spaces at the ends" => ("arrow.triangle.2.circlepath", "Past the last space comes the first, and before the first the last"),
        "Every space side by side" => ("rectangle.split.3x1", "A button at the foot of the sidebar that lays out every space's tabs"),
        "Search's own pages beside the spaces" => ("sidebar.left", "Bookmarks, Downloads, Settings, History and Archive in place of the panels"),
        "Ask which space for links from other apps" => ("questionmark.square.dashed", "Choose the space before the link loads"),
        "Use the same tab across spaces" => ("pin", "A pin kept in every space keeps its page in spaces that share sign-ins"),
        "Send links to a space" => ("\uE71C", "Links to sites you choose open in their space, with its sign-ins"),
        "Pins keep their site" => ("\uE718", "Links elsewhere open over the pin, and Ctrl+W takes it back home"),
        EnergySaverTitle => ("\uE8BE", "Shorter transitions and earlier sleep for idle tabs while Windows saves power"),
        "Chrome's colors in the Web Inspector" => ("\uE790", "Use the DevTools palette for the toolbar and code"),
        "Keep the Web Inspector dark" => ("\uE708", "Keep the tools dark even while Search is light"),
        "Tabs" => ("sidebar.left", "Across the top of the window, down a side as a column, or as icons only"),
        "Keep the card in full screen" => ("arrow.up.left.and.arrow.down.right", "Keep rounded page corners in browser full screen (F11)"),
        "Full screen in this window" => ("macwindow", "Use this Search window when a video fills the screen"),
        "Full screen" => ("arrow.up.left.and.arrow.down.right", "Where full-screen video plays and how Esc exits it"),
        ColumnTitle => ("sidebar.left", "How it folds and slides, its buttons, and the card in full screen"),
        SpotifyRowTitle => ("rectangle.portrait", "Thin, or taller with the song’s album cover and two lines"),
        "The page as a card" => ("rectangle.inset.filled", "A little room around the page, with rounded corners"),
        "Window buttons beside the tabs in full screen" => ("\uE740", "Keep the window controls beside your tabs"),
        "Menu bar over the page in full screen" => ("\uE737", "Keep the page still when you reveal the menu at the top"),
        "Correct spelling as you type" => ("\uE8C1", "Allow corrections on supported sites. Also in the Spelling and Grammar menu."),
        "Show inline predictions" => ("\uE765", "Use the Right arrow to accept a suggestion on supported sites and keyboards. Escape dismisses it."),
        "Fill in sign-ins" => ("key", "Fill a saved Search account on a secure sign-in page"),
        "Addresses and cards saved in Search" => ("creditcard", "Fill shipping and billing addresses or choose a saved payment card. Confirm with Windows Hello before filling a card."),
        "Use WebView2 form autofill" => ("person.crop.rectangle", "Let WebView2 remember names, addresses and other form entries. Payment cards are excluded."),
        "Offer passkeys" => ("person.badge.key", "Sign in with Windows Hello on sites that offer passkeys"),
        "Offer codes from Messages" => ("key", "Right-click a verification field on an HTTPS page to paste a code copied from Phone Link or Messages"),
        "Let coding agents use Search" => ("terminal", "For this session only. Review sites and text in an isolated window. Stop with Ctrl+Alt+Shift+."),
        "Suggest strong passwords" => ("\uE192", "Right-click an empty new-password field on a secure sign-up form"),
        "Allow local test plans" => ("\uE943", "Review each JSON plan before running it on isolated built-in test pages"),
        "Windows updates" => ("\uE895", "Search " + WindowsUpdater.RunningVersion),
        "Show the bookmarks bar" => ("bookmark", "Your bookmarks in a row above the page"),
        "Show the bookmarks bar in the sidebar" => ("sidebar.left", "At the top of the sidebar in every space, with folders opening inline"),
        "Show icons only on the bookmarks bar" => ("bookmark", "Each bookmark as its site's icon, its name on hover"),
        "Show the bookmarks bar only on new tabs" => ("square.on.square", "Hide the bar while a page is open"),
        "Cache" => ("\uE7F1", "Only the saved copies of pages' pictures and files"),
        "Sidebar button" => ("\uE700", null),
        "Roomier tabs" => ("\uE8BB", "Taller rows, larger titles and bigger pinned squares in the column"),
        "Bigger pinned squares" => ("square.grid.2x2", "The pinned squares grow with the rows. Turn this off to keep their usual size"),
        "Pinned square corners" => ("square.on.square", "From sharp, boxy corners to round ones"),
        "Pinned square size" => ("square.grid.2x2", "As many to a row as fit, or fewer and wider"),
        "Tabs show" => ("\uE774", "A letter or the site's icon"),
        "Address bar position" => ("\uE8D2", null),
        "Address width" => ("\uE8D2", null),
        "The floating video" => ("\uE714", null),
        "Translation language" => ("translate", "Choose the language to translate pages into"),
        "Your own style for a site" => ("paintbrush", "Change how a site looks with your own rules"),
        "Capture pages" => ("camera.viewfinder", "Capture an area, an element or the whole page"),
        PageExtras => ("camera.viewfinder", "Copy captures only, move or resize hidden things, run your own scripts, center matches"),
        "Copy captures only" => ("doc.on.clipboard", "The picture is copied, and no file is saved in Downloads"),
        ResizeElementsTitle => ("arrow.up.and.down.and.arrow.left.and.right", "Drag the right or bottom edge of an outlined element to resize it"),
        PageScriptsTitle => ("chevron.left.forwardslash.chevron.right", "JavaScript files in your Scripts folder that declare where to run"),
        "Center matches when finding" => ("magnifyingglass", "Ctrl+F scrolls off-screen matches to the middle and marks the current one in a yellow bubble"),
        TabMarksTitle => ("\uE8EF", "Sleeping tabs, shortcut numbers, memory on hover, tidy titles and GitHub pull requests"),
        "Clicks on pins" => ("\uE718", "Ctrl-click opens a tab, and links from a pin open beside it"),
        "Peek into folded folders and groups" => ("\uE8B7", "Rest the pointer on a folded folder or tab group for a list of its pages"),
        "The Ctrl+T field" => ("\uE721", "Position, bookmarks and open tabs"),
        MouseHabitsTitle => ("\uE962", "Backspace, swipe taps, middle-button scrolling, a smooth wheel and menu extras"),
        SwipeTapsTitle => ("hand.tap", "A tap when a swipe is far enough to go, a lighter one when it steps back"),
        ContextMenuTitle => ("\uE8A1", "Bookmark, go to a selected address or open a link, tab or bookmark in another browser"),
        TabClickTitle => ("\uE962", "Rename tabs, copy selected addresses, or maximize from beside the tabs"),
        TabSleepTitle => ("\uE708", "A resting tab lets its page go and comes back where you left it"),
        SelfSavingSleepTitle => ("\uE8A5", "Docs, Sheets and Slides can sleep even with something typed in them"),
        "Dim sleeping tabs" => ("\uE708", "A resting tab's title and icon fade until you go to it"),
        "Dim pins not opened since launch" => ("\uE77A", "A pin holding no page yet fades until you open it"),
        "Ring kept-awake tabs in their icon’s colours" => ("\uE706", "A ring in the site's icon colours marks a tab kept awake while it holds its page"),
        "Pinned squares in colour" => ("\uE790", "Sleeping squares keep their colour, and the one you're on has a border in its icon's colours"),
        "Show tab memory on hover" => ("\uE950", "After a second, the WebView2 renderer's memory replaces the tab title. A sleeping or empty tab keeps its title."),
        "Show tab numbers while Ctrl is held" => ("\uE8EF", "See which tab each Ctrl+1–9 selects"),
        "Show tab numbers while Ctrl+Alt is held" => ("\uE8EF", "See which tab each Ctrl+Alt+1–9 selects"),
        "Show group color below the last tab" => ("sidebar.left", "In the sidebar, leave as much colour below the last tab as beside it"),
        "Show GitHub pull request status on tabs" => ("\uE8A0", "An icon beside the title for open, draft, merged or closed pull requests"),
        "Tidy tab titles" => ("sparkle", "Shorten long page titles on this PC. Tabs you rename keep their names."),
        "Show the address on the tab you're on" => ("\uE72E", "Its site in place of its title. The title comes back under the pointer."),
        "Copy selected tab addresses" => ("\uE71B", "Copy Address puts each selected tab's URL on its own line"),
        "Clicking the tab you're on keeps its name" => ("\uE8D2", "Edit its address in the address bar or with Ctrl+L"),
        "Double click to rename" => ("\uE70F", "Double-click a tab to edit its name"),
        "Double-click beside the tabs acts as the title bar" => ("\uE737", "Double-click the empty space beside the tabs to maximize or restore the window"),
        "Clear keeps the tab you're on" => ("\uE74D", "The first click keeps the tab on screen and any tabs you've picked"),
        "Close tabs you leave alone" => ("\uE823", "Pinned, named and grouped tabs stay. Ctrl+Shift+T brings one back."),
        "Back, forward and reload" => ("\uE8A7", "Untick any you reach with the keys to leave more room for tabs"),
        "Buttons under the column" => ("sidebar.left", "Untick New tab, Extensions, Bookmarks or Profile to hide its button"),
        TabCloseTitle => ("\uE8BB", "By default, grouped tabs unload and keep their rows"),
        "Keep the window when its last tab closes" => ("\uE737", "Ctrl+W leaves the last empty tab open. Ctrl+Shift+W closes the window"),
        "Close the window with its last page" => ("\uE737", "Ctrl+W on the only page closes the window"),
        "Ctrl+W closes grouped tabs in one press" => ("\uE8BB", "When off, Ctrl+W puts the page away and keeps its tab in the group"),
        "Ctrl+W closes the tab under the address field" => ("\uE8BB", "Otherwise Ctrl+W dismisses the field first"),
        "Leave a new tab when the last tab closes" => ("\uE710", "Otherwise you land on a pinned tab"),
        "Ctrl+Z reopens a closed tab" => ("\uE7A7", "Right after closing a tab, Ctrl+Z can bring it back like Ctrl+Shift+T"),
        "Closing a tab goes back to the one before" => ("\uE7A7", "Otherwise you land on the tab beside it"),
        "Tabs dragged out open in a window without pins" => ("\uE8A7", "Hide pins in a new window made by moving a tab"),
        "Same tabs in every window" => ("\uE8A7", "Keep the same open tabs across windows in a space"),
        "Move the page to the window you're using" => ("\uE8A5", "Bring the live page with you when you change windows"),
        "Search engine" => ("\uE721", "Where words that aren’t an address go"),
        "Suggestions from your search engine" => ("\uE8C4", "Ask for suggestions as you type"),
        "Site shortcuts" => ("\uE97E", "A word before a search sends it to a particular site"),
        "Peek at a link" => ("eye", "Open its page in a panel over the one you're reading"),
        "Peek stays with its tab" => ("eye", "When you return to its tab, the peek is still there"),
        "Mission Control for peeks" => ("rectangle.3.group", "See every peek in the window laid out as cards"),
        "A toolbar on each page in Split View" => ("\uE8A9", "With the address bar above the page, each page gets its own toolbar"),
        "Alt-click a link opens it in Split View" => ("\uE8A9", "Open its page beside the one you're reading"),
        "Controls over a page in Split View" => ("\uE8A9", "Move the page, take it out of the split or close it"),
        "Drop a tab onto another to split them" => ("\uE8A9", "Drop onto the middle of a tab in the column"),
        "Splits side by side in the column" => ("\uE8A9", "Show the pages of a split in one row"),
        "Page zoom" => ("\uE71E", "Where new pages start"),
        "Profiles" => ("person.2", "Spaces with their own sign-ins, history and bookmarks"),
        "Profiles in one window" => ("\uE77B", "Switch profiles with the spaces while keeping their data separate"),
        "Show a note after updates" => ("\uE946", "See what changed when you open a new version"),
        "Remove click trackers from links" => ("\uE72E", "Leave advertising click IDs out of page addresses"),
        "Try HTTPS first" => ("\uE72E", "Try a secure connection when opening a web address"),
        "Notice Wi-Fi sign-ins" => ("\uE701", "Offer the sign-in page when Windows detects a captive portal"),
        "Let sites ask to read a MIDI keyboard" => ("\uE8D6", "Allow input requests after a click or keypress"),
        "Block automatic pop-ups" => ("\uE8A7", null),
        "Block ads and trackers" => ("shield.lefthalf.filled", "Block ads and tracking requests before they load"),
        "From another browser" => ("arrow.down.circle", "Install Chrome Web Store extensions from another browser, with your approval for each one"),
        "Load an unpacked extension" => ("puzzlepiece.extension", "Choose a trusted folder containing a manifest.json file"),
        "Your passwords" => ("key.viewfinder", "View and manage sign-ins saved in this profile"),
        "Stop trackers following you between sites" => ("eye.slash", "Private tabs keep this on"),
        "Send Global Privacy Control" => ("hand.raised", "Tell sites not to sell or share your data"),
        "Clear browsing history" => ("clock.arrow.circlepath", "Remove visited pages from this profile"),
        "Cookies and sign-ins" => ("person.crop.circle.badge.xmark", "Sign out of sites in this profile"),
        "Let sites ask to send notifications" => ("bell.badge", "Choose whether a site can send notifications when it asks"),
        "Browser data" => ("\uE8B7", null),
        _ => ("", null)
    };
}
