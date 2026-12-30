using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal sealed partial class WpfSettings : UserControl
{
    private readonly App app;
    private readonly BrowserWindow browser;
    private readonly TextBox search = Design.Entry("Find a setting");
    private readonly StackPanel pages = new();
    private readonly Dictionary<string, (Button Button, FrameworkElement Icon, TextBlock Label, Border Badge, TextBlock Count, Border Unread)> pageButtons = new();
    private const double RailWidth = 196;
    private readonly TranslateTransform selectionOffset = new();
    private readonly Border selection = new()
    {
        Height = 30, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
        CornerRadius = new CornerRadius(8)
    };
    private readonly TextBlock compactCategory = Design.Text("General", "Ink", 12.5);
    // The feature-specific partials supply rows and auxiliary content here.
    private readonly List<SettingsPart> rows = [];
    private readonly StackPanel contentRows = new SettingsGroupPanel { Margin = new Thickness(24, 0, 24, 24) };
    private readonly TextBlock pageTitle = Design.Text("", "Ink", 17);
    private readonly ContentControl pageIcon = new() { Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false };
    private readonly ScrollViewer scroll = new() { Background = Brushes.Transparent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly ScrollKept position;
    private DispatcherOperation? pendingSearch;
    private bool searchComplete = true;
#if SEARCH_SMOKE_TESTS
    internal bool SearchInProgress => !searchComplete;
    internal bool HasDeferredMatches => pendingGroups.Count != 0;
#endif
    private readonly Dictionary<bool, (bool Assigned, string? Handler)> defaultHandlers = new();
    private readonly TextBlock message = Design.Text("", "Muted", 12);
    private string current = "General";
    private string renderedQuery = "";
    private readonly BuiltInChoice[] earlierChoices;
    private readonly HashSet<string> expandedHelp = new();
    private Preferences Prefs => app.Prefs;
    private static readonly (string Name, string Icon)[] Categories =
    [
        (WhatsNewPage, "sparkle"),
        ("General", "gearshape"), ("Appearance", "paintbrush"), ("Themes", "photo.artframe"), ("Tabs", "square.on.square"),
        ("Browsing", "globe"), ("Spaces & Pins", "square.stack"), ("Passwords", "key"), ("Privacy", "hand.raised"),
        ("Extensions", "puzzlepiece.extension"), ("Keyboard & Mouse", "keyboard"), ("About", "info.circle")
    ];
    internal static IEnumerable<string> PageNames => Categories.Select(page => page.Name);

    internal WpfSettings(BrowserWindow browser, App app)
    {
        this.app = app;
        this.browser = browser;
        // Keep a restored choice visible until this Settings view closes.
        earlierChoices = BuiltIns.Where(choice => !choice.Read(Prefs)).ToArray();
        if (PageNames.Contains(Prefs.SettingsPage)) current = Prefs.SettingsPage;
        FontFamily = Design.SmallText;
        SnapsToDevicePixels = true;
        ApplySettingsTheme();
        Design.Use(this, BackgroundProperty, "Ground");
        Design.Use(this, ForegroundProperty, "Ink");

        var frame = new DockPanel();
        var nav = new DockPanel { Width = RailWidth };
        AutomationProperties.SetAutomationId(nav, "SettingsRail");
        var rail = new Border { Child = nav, BorderThickness = new Thickness(0, 0, 1, 0) };
        Design.Use(rail, Border.BackgroundProperty, "SettingsRail");
        Design.Use(rail, Border.BorderBrushProperty, "Hairline");
        DockPanel.SetDock(rail, Dock.Left);
        frame.Children.Add(rail);
        var navTitle = Design.Text("Settings", "Ink", 13);
        navTitle.FontWeight = FontWeights.SemiBold;
        navTitle.Margin = new Thickness(18, 22, 12, 12);
        DockPanel.SetDock(navTitle, Dock.Top);
        nav.Children.Add(navTitle);
        var compactLine = new DockPanel();
        var chevron = Symbols.Draw("chevron.down", "Muted", 9);
        chevron.Margin = new Thickness(9, 0, 0, 0);
        DockPanel.SetDock(chevron, Dock.Right);
        compactLine.Children.Add(chevron);
        compactLine.Children.Add(compactCategory);
        Button? categories = null;
        categories = Design.Button(compactLine, "Settings categories", CompactMenu);
        categories.Margin = new Thickness(8, 8, 0, 8);
        DockPanel.SetDock(categories, Dock.Left);
        nav.Children.Add(categories);
        void CompactMenu()
        {
            var choices = new List<(string, Action?)>();
            foreach (var category in Categories) choices.Add((category.Name, () => SwitchTo(category.Name)));
            Design.ShowMenu(categories!, Design.Menu(choices));
        }
        var searchBox = new Grid();
        search.MinHeight = 0;
        search.FontSize = 12.5;
        search.Padding = new Thickness(27, 0, 28, 0);
        search.BorderThickness = new Thickness(0);
        search.Background = Brushes.Transparent;
        searchBox.Children.Add(search);
        var magnifier = Symbols.Draw("magnifyingglass", "Muted", 11);
        magnifier.HorizontalAlignment = HorizontalAlignment.Left;
        magnifier.Margin = new Thickness(9, 0, 0, 0);
        magnifier.IsHitTestVisible = false;
        searchBox.Children.Add(magnifier);
        searchBox.Children.Add(Design.Placeholder(search, "Find a setting", trailing: 33));
        var key = Design.Text("Ctrl+F", "Muted", 10.5);
        key.HorizontalAlignment = HorizontalAlignment.Right;
        key.Margin = new Thickness(0, 0, 9, 0);
        key.IsHitTestVisible = false;
        searchBox.Children.Add(key);
        var clear = Design.Button(Symbols.Draw("xmark.circle.fill", "Muted", 11), "Clear settings search", () =>
        {
            search.Clear();
            FocusSearch();
        });
        clear.MinHeight = 0;
        clear.Padding = new Thickness(4);
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        clear.VerticalAlignment = VerticalAlignment.Center;
        clear.Margin = new Thickness(0, 0, 4, 0);
        clear.Visibility = Visibility.Collapsed;
        searchBox.Children.Add(clear);
        var searchFrame = new Border
        {
            Margin = new Thickness(8, 0, 8, 12), CornerRadius = new CornerRadius(8),
            Height = 28, BorderThickness = new Thickness(1), Child = searchBox
        };
        AutomationProperties.SetAutomationId(searchFrame, "SettingsSearch");
        Design.Use(searchFrame, Border.BackgroundProperty, "Ground");
        Design.Use(searchFrame, Border.BorderBrushProperty, "Hairline");
        AddressMotion.HoverField(searchFrame, "Hairline");
        DockPanel.SetDock(searchFrame, Dock.Top);
        nav.Children.Add(searchFrame);
        selection.IsHitTestVisible = false;
        selection.RenderTransform = selectionOffset;
        AutomationProperties.SetAutomationId(selection, "SettingsSelection");
        Design.Use(selection, Border.BackgroundProperty, "Ground");
        if (!SystemParameters.HighContrast)
            selection.Effect = new System.Windows.Media.Effects.DropShadowEffect
                { Opacity = .06, BlurRadius = 3, Direction = 270, ShadowDepth = 1 };
        var railContent = new Grid { Margin = new Thickness(8, 0, 8, 8) };
        railContent.Children.Add(selection);
        railContent.Children.Add(pages);
        BuildPageButtons();
        var navList = new ScrollViewer { Content = railContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        ChromeScrollbars.Use(navList);
        ChromeScrollbars.Use(scroll);
        nav.Children.Add(navList);
        categories.Visibility = Visibility.Collapsed;
        SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 680;
            nav.Width = compact ? double.NaN : RailWidth;
            navTitle.Visibility = navList.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            categories.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            categories.MaxWidth = Math.Max(46, e.NewSize.Width * .44);
            searchFrame.Margin = compact ? new Thickness(8, 8, 8, 8) : new Thickness(8, 0, 8, 12);
            DockPanel.SetDock(rail, compact ? Dock.Top : Dock.Left);
            rail.BorderThickness = compact ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        };
        var pane = new Grid();
        var main = new DockPanel();
        var heading = new DockPanel { Margin = new Thickness(24, 44, 24, 18) };
        AutomationProperties.SetAutomationId(heading, "SettingsHeading");
        DockPanel.SetDock(pageIcon, Dock.Left);
        heading.Children.Add(pageIcon);
        pageTitle.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(pageTitle, AutomationHeadingLevel.Level1);
        AutomationProperties.SetLiveSetting(pageTitle, AutomationLiveSetting.Polite);
        heading.Children.Add(pageTitle);
        DockPanel.SetDock(heading, Dock.Top);
        main.Children.Add(heading);
        var column = new Grid
        {
            MaxWidth = OwnPageMetrics.settingsTabCap,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        AutomationProperties.SetName(contentRows, "Settings");
        column.Children.Add(contentRows);
        pane.SizeChanged += (_, e) =>
        {
            var width = Math.Min(e.NewSize.Width, OwnPageMetrics.settingsWidth(e.NewSize.Width));
            column.Width = width;
            var inset = e.NewSize.Width < 440 ? 12 : 24;
            contentRows.Margin = new Thickness(inset, 0, inset, 24);
            heading.Margin = new Thickness((e.NewSize.Width - width) / 2 + inset, 44, (e.NewSize.Width - width) / 2 + inset, 18);
        };
        pane.Children.Add(main);
        frame.Children.Add(pane);
        message.Margin = new Thickness(24, 6, 24, 10);
        message.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var emptyMessage = new DataTrigger
        {
            Binding = new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = message },
            Value = ""
        };
        emptyMessage.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        message.Style = new Style(typeof(TextBlock)) { Triggers = { emptyMessage } };
        DockPanel.SetDock(message, Dock.Bottom);
        main.Children.Add(message);
        scroll.Content = column;
        System.Windows.Automation.AutomationProperties.SetName(scroll, "Settings section");
        position = new ScrollKept(scroll, () => Prefs.WheelGlides && !Prefs.InstantMotion);
        scroll.ScrollChanged += (_, args) =>
        {
            if (args.OriginalSource == scroll)
                QueueVisibleGroups(offsetOnly: args.ExtentHeightChange == 0 && args.ExtentWidthChange == 0 &&
                    args.ViewportHeightChange == 0 && args.ViewportWidthChange == 0);
        };
        main.Children.Add(scroll);
        Content = frame;
        search.TextChanged += (_, _) =>
        {
            var empty = search.Text.Length == 0;
            key.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            if (string.IsNullOrWhiteSpace(search.Text)) Render();
            else QueueSearch();
        };
        Loaded += FocusOnOpen;
        // Refreshing chrome detaches the existing Settings view. A query can
        // arrive before the dispatcher delivers that old Unloaded event.
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            browser.Activated -= RefreshDefaultHandlers;
            CancelPendingSearch();
        };
        Loaded += (_, _) =>
        {
            browser.Activated -= RefreshDefaultHandlers;
            browser.Activated += RefreshDefaultHandlers;
            RefreshDefaultHandlers();
            QueueSearch();
            QueueVisibleGroups();
        };
        PreviewKeyDown += (_, args) =>
        {
            if (RecordShortcut(args)) return;
            if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { FocusSearch(); args.Handled = true; }
            if (args.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (shortcutHunt is { IsKeyboardFocusWithin: true } hunt && hunt.Text.Length != 0) hunt.Clear();
                else if (search.Text.Length != 0) search.Clear();
                else if (search.IsKeyboardFocusWithin)
                {
                    if (categories.IsVisible) categories.Focus();
                    else pageButtons[current].Button.Focus();
                }
                else browser.CloseSettings();
                args.Handled = true;
            }
        };
        Render();
    }

    private void FocusOnOpen(object sender, RoutedEventArgs args)
    {
        Loaded -= FocusOnOpen;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsVisible && browser.IsActive) FocusSearch();
        });
    }

    internal bool KeepsKey(Key key, ModifierKeys modifiers) => IsKeyboardFocusWithin &&
        (shortcutRecording != null || (key, modifiers) is (Key.Escape, ModifierKeys.None) or (Key.F, ModifierKeys.Control));

    internal void FocusSearch()
    {
        search.Focus();
        search.SelectAll();
    }

    internal void Refresh()
    {
        ApplySettingsTheme();
        Render();
    }

    internal void SwitchTo(string page)
    {
        if (!pageButtons.ContainsKey(page)) return;
        message.Text = "";
        var animate = current != page && contentRows.IsVisible && Design.MotionAllowed;
        if (current != page) expandedHelp.Clear();
        current = page;
        if (Prefs.SettingsPage != page)
        {
            Prefs.SettingsPage = page;
            app.Dirty();
        }
        if (search.Text.Length == 0) Render();
        else search.Clear();
        if (animate) contentRows.BeginAnimation(OpacityProperty, AddressMotion.Tween(.68, 1));
    }

    private void BuildPageButtons()
    {
        foreach (var category in Categories)
        {
            var name = category.Name;
            if (name is "Passwords" or "About")
            {
                var separator = Design.Line();
                separator.Margin = new Thickness(10, 7, 10, 9);
                pages.Children.Add(separator);
            }
            var content = new DockPanel();
            var icon = new Grid { Width = 16 };
            icon.Resources["PageInk"] = Brushes.Transparent;
            icon.Children.Add(Symbols.Draw(category.Icon, "PageInk", 12));
            var number = Design.Text("", "Ink", 10.5);
            number.FontWeight = FontWeights.Medium;
            var pill = new Border
            {
                Height = 17, Padding = new Thickness(6, 0, 6, 0), Child = number,
                CornerRadius = new CornerRadius(8.5), VerticalAlignment = VerticalAlignment.Center
            };
            Design.Use(pill, Border.BackgroundProperty, "Ground");
            DockPanel.SetDock(pill, Dock.Right);
            content.Children.Add(pill);
            var unread = new Border
            {
                Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetName(unread, "New");
            Design.Use(unread, Border.BackgroundProperty, "Ink");
            DockPanel.SetDock(unread, Dock.Right);
            content.Children.Add(unread);
            content.Children.Add(icon);
            var text = Design.Text(name, "Muted", 13);
            text.Margin = new Thickness(9, 0, 0, 0);
            content.Children.Add(text);
            var button = Design.Button(content, name, () => SwitchTo(name));
            pageButtons.Add(name, (button, icon, text, pill, number, unread));
            button.MouseEnter += (_, _) => UpdateRailInk(name, true);
            button.MouseLeave += (_, _) => UpdateRailInk(name, true);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Height = 30;
            button.Padding = new Thickness(10, 0, 10, 0);
            button.Margin = new Thickness(0, 0, 0, 2);
            pages.Children.Add(button);
        }
    }

    private void UpdateRailInk(string name, bool animate)
    {
        var (button, icon, label, _, _, _) = pageButtons[name];
        var selected = renderedQuery.Length == 0 && name == current;
        var hover = !selected && button.IsMouseOver && !SystemParameters.HighContrast;
        var tone = ((SolidColorBrush)FindResource(selected || hover ? "Ink" : "Muted")).Color;
        if (hover) tone.A = (byte)Math.Round(tone.A * .75);

        // Text and symbol share one brush. Keep the palette immutable and pick
        // up the current interpolated colour on rapid changes of direction.
        var previous = icon.Resources["PageInk"] as SolidColorBrush;
        if (previous?.GetAnimationBaseValue(SolidColorBrush.ColorProperty) is Color target &&
            target == tone && (animate || !previous.HasAnimatedProperties)) return;
        var brush = new SolidColorBrush(tone);
        if (animate && previous != null && button.IsVisible && Design.MotionAllowed && !SystemParameters.HighContrast)
            brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(previous.Color, tone,
                TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        icon.Resources["PageInk"] = label.Foreground = brush;
    }

    private static DoubleAnimation QuickFade(double from, double to) => new(from, to, TimeSpan.FromMilliseconds(140))
    {
        FillBehavior = FillBehavior.Stop,
        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
    };

    private void QueueSearch()
    {
        if (searchComplete && renderedQuery == search.Text.Trim())
        {
            CancelPendingSearch();
            return;
        }
        // Coalesce edits and include the first result in the same frame as the
        // new text. A stale continuation shouldn't hold up the next query.
        if (pendingSearch?.Priority == DispatcherPriority.DataBind) return;
        CancelPendingSearch();
        pendingSearch = Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            pendingSearch = null;
            Render(pacedSearch: true);
        });
    }

    private void ContinueSearch(Action next)
    {
        // Give keyboard input and painting priority over the next result batch.
        pendingSearch = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            pendingSearch = null;
            next();
        });
    }

    private void CancelPendingSearch()
    {
        pendingSearch?.Abort();
        pendingSearch = null;
    }

    private static (bool Assigned, string? Handler) ReadDefaultHandler(bool mail)
    {
        var assigned = mail ? DefaultBrowser.IsMailDefault : DefaultBrowser.IsBrowserDefault;
        return (assigned, mail && !assigned ? DefaultBrowser.MailHandlerName : null);
    }

    private void RefreshDefaultHandlers(object? sender = null, EventArgs? args = null)
    {
        var changed = false;
        foreach (var (mail, previous) in defaultHandlers.ToArray())
        {
            var current = defaultHandlers[mail] = ReadDefaultHandler(mail);
            if (previous != current) changed = true;
        }
        if (changed && IsVisible) Render();
    }

    private void Render() => Render(pacedSearch: false);

    private void Render(bool pacedSearch)
    {
        CancelPendingSearch();
        StopShortcutRecording();
        shortcutHunt = null;
        advancedDisclosure = null;
        themePage = null;
        var query = search.Text.Trim();
        var searching = query.Length != 0;
        compactCategory.Text = current;
        if (!searching && current == WhatsNewPage) app.MarkWhatsNewOpened();
        if (!searching || query != renderedQuery) position.Show(searching ? null : current);
        if (query != renderedQuery) expandedHelp.Clear();
        renderedQuery = query;
        pageTitle.Text = searching ? $"Settings matching “{query}”" : current;
        pageIcon.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        if (!searching) pageIcon.Content = Symbols.Draw(Categories.First(page => page.Name == current).Icon, "Ink", 15);
        loadMatches?.Abort();
        loadMatches = null;
        pendingGroups.Clear();
        checkedOffset = double.NaN;
        contentRows.Children.Clear();
        if (searching)
        {
            searchComplete = false;
            var counts = new Dictionary<string, int>();
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var page = 0;
            AddSearchBatch();
            return;

            void AddSearchBatch()
            {
                if (query != search.Text.Trim())
                {
                    Render(pacedSearch: true);
                    return;
                }
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var first = contentRows.Children.Count == 0;
                // Release notes sit first on the rail and last in search order.
                while (page < Categories.Length)
                {
                    var name = Categories[(++page) % Categories.Length].Name;
                    counts[name] = AddPageContent(name, query, terms, pacedSearch);
                    if (pacedSearch && counts[name] > 0) QueueVisibleGroups();
                    if (pacedSearch && page < Categories.Length &&
                        (first && counts[name] > 0 || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 4))
                    {
                        ContinueSearch(AddSearchBatch);
                        return;
                    }
                }
                AddAlwaysOnNotes(terms, counts, pacedSearch);
                if (contentRows.Children.Count == 0)
                {
                    var nothing = Design.Text("No setting called that. Try other words, like dark, tabs or video", "Muted");
                    nothing.Margin = new Thickness(14, 11, 14, 11);
                    nothing.TextWrapping = TextWrapping.Wrap;
                    contentRows.Children.Add(SettingsCard(nothing));
                }
                searchComplete = true;
                UpdateSearchRail(counts);
            }
        }
        searchComplete = true;
        AddPageContent(current, "", []);
        destination = null;
        UpdateSearchRail(null);
    }

    private void UpdateSearchRail(Dictionary<string, int>? counts)
    {
        var searching = counts != null;
        var wasVisible = selection.IsVisible && selection.GetAnimationBaseValue(OpacityProperty) is 1d;
        var opacity = searching ? 0d : 1d;
        if (selection.GetAnimationBaseValue(OpacityProperty) is double goal && goal != opacity)
        {
            var from = selection.Opacity;
            selection.Opacity = opacity;
            selection.BeginAnimation(OpacityProperty, selection.IsVisible && Design.MotionAllowed
                ? QuickFade(from, opacity) : null);
        }
        var y = 0d;
        foreach (FrameworkElement entry in pages.Children)
        {
            if (entry is not Button button)
            {
                y += entry.Height + entry.Margin.Top + entry.Margin.Bottom;
                continue;
            }
            var name = AutomationProperties.GetName(button);
            var (_, _, text, badge, count, unread) = pageButtons[name];
            var selected = !searching && name == current;
            if (selected) Design.Slide(selectionOffset, TranslateTransform.YProperty, y, glide: true, animate: wasVisible);
            if (selected) button.Resources["Hover"] = Brushes.Transparent;
            else if (button.Resources.Contains("Hover")) button.Resources.Remove("Hover");
            UpdateRailInk(name, wasVisible && !searching);
            var weight = selected ? FontWeights.Medium : FontWeights.Normal;
            if (text.FontWeight != weight) text.FontWeight = weight;
            var unreadVisibility = name == WhatsNewPage && !searching && app.HasUnreadWhatsNew
                ? Visibility.Visible : Visibility.Collapsed;
            if (unread.Visibility != unreadVisibility) unread.Visibility = unreadVisibility;
            var matches = counts?.GetValueOrDefault(name) ?? 0;
            var opacityGoal = searching && matches == 0 && !SystemParameters.HighContrast ? .4 : 1;
            var content = (FrameworkElement)button.Content;
            if (content.Opacity != opacityGoal) content.Opacity = opacityGoal;
            var status = searching
                ? matches switch { 0 => "No matches", 1 => "1 match", _ => $"{matches} matches" }
                : selected ? "Selected" : "";
            if (AutomationProperties.GetItemStatus(button) != status)
                AutomationProperties.SetItemStatus(button, status);
            var visibility = matches > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (badge.Visibility != visibility) badge.Visibility = visibility;
            if (matches > 0)
            {
                var number = matches.ToString(CultureInfo.CurrentCulture);
                if (count.Text != number) count.Text = number;
            }
            y += button.Height + button.Margin.Bottom;
        }
    }

    private void RenderCategory(string category, string query, string[] terms)
    {
        pendingSection = null;
        sectionTitle = null;
        sectionIcon = Categories.First(item => item.Name == category).Icon;
        bool Found(string title) => MatchFields(title, null, null, null);
        bool MatchFields(string title, string? detail, string? description, string? keywords)
        {
            foreach (var term in terms)
                if (!SettingEntry.Contains(title, term) && !SettingEntry.Contains(category, term) &&
                    (sectionTitle == null || !SettingEntry.Contains(sectionTitle, term)) &&
                    (detail == null || !SettingEntry.Contains(detail, term)) &&
                    (description == null || !SettingEntry.Contains(description, term)) &&
                    (keywords == null || !SettingEntry.Contains(keywords, term)) &&
                    (!renderingAdvanced || !SettingEntry.Contains("advanced", term))) return false;
            return true;
        }
        bool MatchRow(string title, string words = "")
        {
            if (terms.Length == 0) return true;
            // Windows presents some merged release rows as sections. Searching
            // by the parent preference key should reveal their child controls.
            if (sectionTitle != null && Index.ByName.TryGetValue(sectionTitle, out var section) &&
                query.Equals(section.Id, StringComparison.OrdinalIgnoreCase)) return true;
            if (Index.ByName.TryGetValue(title, out var row))
            {
                if (title == row.Label && title != "Spaces")
                    return row.Matches(terms, words, sectionTitle, renderingAdvanced);
                return MatchFields(title, RowPresentation(title).Detail, row.Text, words);
            }
            return MatchFields(title, RowPresentation(title).Detail, Explanation(title), words);
        }
        switch (category)
        {
            case WhatsNewPage:
                RenderWhatsNew(query);
                break;
            case "General":
                Section("Your browser", "globe.desk");
                DefaultAction("Open links from other apps", mail: false);
                Choice("Email links open in", Prefs.EmailLinks, value => Prefs.EmailLinks = value,
                    "mailto webmail default mail app Gmail Outlook Fastmail Proton Mail");
                if (Prefs.EmailLinks != Webmail.WindowsDefault || query.Length != 0)
                    DefaultAction("Make Search open email links", mail: true);
                if (MatchRow("Bring things over", "general.import import browser migrate chrome firefox arc zen open tabs extensions passwords csv export settings"))
                    RowFrom("Bring things over", () =>
                    {
                        var bring = Design.Button(Design.Text("Bring Things Over…"), "Bring Things Over…",
                            browser.BringThingsOver, "Tile");
                        AutomationProperties.SetAutomationId(bring, "general.import");
                        return bring;
                    });
                Section("Sync and other devices", "\uE753");
                if (MatchRow("Sync devices through a folder", "shared folder bookmarks spaces pins settings"))
                    RowFrom("Sync devices through a folder", FolderSyncControl);
                Section("Downloads", "arrow.down.circle");
                Button("Download folder", "Change…", ChooseDownloads);
                if (!browser.PrivateWindow)
                {
                    if (MatchRow("Profile download folder", "save to " + ReleaseWords("downloads.folder")))
                        RowFrom("Profile download folder", () => DestinationControl(false));
                    if (Prefs.UsesSpaces && MatchRow("Space download folder", "save to " + ReleaseWords("downloads.folder")))
                        RowFrom("Space download folder", () => DestinationControl(true));
                }
                Toggle("Ask where to save each download", Prefs.AskToSaveDownloads, value => { Prefs.AskToSaveDownloads = value; Render(); });
                Advanced(category, query, () =>
                {
                    Section("Windows and startup", "\uE8A7");
                    Toggle("Restore windows and tabs at launch", Prefs.RestoreSession, value => Prefs.RestoreSession = value);
                    Toggle("Start Search in the notification area", Prefs.LaunchInTray, value => Prefs.LaunchInTray = value);
                    Toggle("Confirm before exiting Search", Prefs.ConfirmQuit, value => Prefs.ConfirmQuit = value);
                    Choice("When the window closes", Prefs.CloseButton, value => Prefs.CloseButton = value);
                    Section("Import and export", "\uE8B7");
                    Button("Bring Search settings over", "Import settings", ImportSettings);
                    Button("Export Search settings", "Export settings", ExportSettings);
                    Button("Bring Search spaces, pins, folders and tabs over", "Import spaces", browser.ImportSearchSpaces);
                    Button("Export spaces", "Export spaces", browser.ExportSpaces);
                    Section("Downloads and local files", "\uE896");
                    if (Prefs.AskToSaveDownloads || query.Length != 0)
                        Toggle("Remember the last download folder in each space", Prefs.RememberDownloadFolder, value => Prefs.RememberDownloadFolder = value);
                    if (!Prefs.AskToSaveDownloads || query.Length != 0)
                        Toggle("Warn before downloading a file again", Prefs.WarnDownloadingTwice, value => Prefs.WarnDownloadingTwice = value);
                    Toggle("Always show the downloads button", Prefs.AlwaysShowDownloads, value => Prefs.AlwaysShowDownloads = value);
                    Toggle("Show download speed", Prefs.ShowDownloadSpeed, value => Prefs.ShowDownloadSpeed = value);
                    Toggle("Icons for a download's buttons", Prefs.DownloadIcons, value => Prefs.DownloadIcons = value);
                    const string screenshotTitle = "Show screenshots in Downloads";
                    const string screenshotKeywords = Screenshots.SettingKey + " screen shot capture library drag upload image Snipping Tool";
                    Toggle(screenshotTitle, Prefs.ScreenshotsInDownloads, value => Prefs.ScreenshotsInDownloads = value,
                        keywords: screenshotKeywords, rerender: true);
                    if ((Prefs.ScreenshotsInDownloads || query.Length != 0) &&
                        (MatchRow(screenshotTitle, screenshotKeywords) || Found("Screenshots folder capture directory")))
                        AddRow("Screenshots folder", ScreenshotFolderRow);
                    Choice("Open Downloads", Prefs.DownloadsOpening, value => Prefs.DownloadsOpening = value);
                    Toggle("Preview Markdown files", Prefs.PreviewMarkdown, value => Prefs.PreviewMarkdown = value);
                    Section("Your earlier choices", "clock.arrow.circlepath");
                    foreach (var choice in earlierChoices)
                    {
                        if (!Found($"{choice.Title} earlier choices retired {choice.Id} {choice.Key} {choice.Words}")) continue;
                        var line = new TabSettingLine("earlier." + choice.Key, choice.Title, choice.Read(Prefs),
                            value => choice.Write(Prefs, value), choice.Words);
                        AddRow(choice.Title, () => BuildRow(choice.Title, TabLineToggle(line), false, false, null,
                            (choice.Icon, "On by default. Search keeps your earlier choice."), null));
                    }
                });
                break;
            case "Appearance":
                Section("Light and dark", "circle.lefthalf.filled");
                if (Found("Appearance Look Light Dark Auto System theme mode")) RowFrom("Appearance", LookCards, wide: true);
                var canDarken = Prefs.Look != Look.Light || Prefs.DarkenPages;
                if (canDarken || query.Length != 0)
                    Toggle("Darken pages that stay light", Prefs.DarkenPages, value => { Prefs.DarkenPages = value; Render(); },
                        "darken bright pages in dark mode dusk night pages.dusk", canDarken);
                Section("Window", "macwindow");
                var sideLayout = Prefs.Layout == TabLayout.Sidebar;
                var sideTitles = sideLayout && Prefs.Sidebar != SidebarState.Icons;
                var iconClose = sideLayout && (Prefs.Sidebar == SidebarState.Icons || Prefs.NarrowsToIcons);
                var needsIcons = iconClose ? null : "Only with Icons only or Narrow to icons";
                AddSwitchPanel("tabs.layout", "Tabs", query, Found,
                [
                    new("sidebar.icons.crossMiddle", "Close button in the middle of the icon", Prefs.IconCloseInMiddle,
                        value => Prefs.IconCloseInMiddle = value, "icons only center centre hover", needsIcons),
                    new("sidebar.icons.crossEvery", "Close button on every tab", Prefs.IconCloseOnEveryTab,
                        value => Prefs.IconCloseOnEveryTab = value, "icons only background tabs corner", needsIcons)
                ], PlacementCards, "tab placement top left right icons only compact vertical sidebar narrow favicons");
                if (sideLayout || query.Length != 0)
                    Toggle("Hide the column until the pointer reaches the edge", Prefs.HideSidebarUntilHover,
                        value => { Prefs.HideSidebarUntilHover = value; Render(); }, "auto hide sidebar", sideLayout);
                Toggle("Loading line along the page's top", Prefs.ShowLoadingLine, value => Prefs.ShowLoadingLine = value,
                    "progress bar spinner indicator load hidden sidebar folded arc");
                if ((sideLayout || query.Length != 0) && MatchRow("The page as a card", "rounded edge to edge margin"))
                    RowFrom("The page as a card", () => PageCards(sideLayout), wide: true);
                AddGlassSettings(query, Found);
                Section("Tabs", "textformat.size");
                AddLiquidTabs(query, Found);
                const string columnTitles = "Only with titles in the column";
                Toggle("Roomier tabs", Prefs.RoomyTabs, value => Prefs.RoomyTabs = value,
                    enabled: sideTitles, rerender: true, requirement: columnTitles);
                Toggle("Bigger pinned squares", Prefs.RoomySquares, value => Prefs.RoomySquares = value,
                    "small smaller favorites arc laptop", sideTitles && Prefs.RoomyTabs,
                    requirement: "Only with Roomier tabs on and titles in the column");
                if ((sideTitles || query.Length != 0) && MatchRow("Pinned square corners", "sharp boxy rounded round pin corners"))
                {
                    RowFrom("Pinned square corners", () =>
                    {
                        var corners = SettingSegments("Pinned square corners", Enum.GetNames<PinCorner>(),
                            (int)Prefs.PinCorner, index => { Prefs.PinCorner = (PinCorner)index; Changed(); });
                        corners.IsEnabled = sideTitles;
                        if (!sideTitles)
                        {
                            corners.Opacity = .45;
                            AutomationProperties.SetHelpText(corners, columnTitles);
                        }
                        return corners;
                    }, sideTitles ? null : columnTitles);
                }
                Pair("Pinned square size", "Compact", "Large", Prefs.PinSize == PinSize.Large,
                    large => Prefs.PinSize = large ? PinSize.Large : PinSize.Compact, "zen tiles essentials", sideTitles, columnTitles);
                Toggle("High contrast tab titles", Prefs.HighContrastTabs, value => Prefs.HighContrastTabs = value);
                Toggle("Show how far you've read", Prefs.ShowsReading, value => Prefs.ShowsReading = value,
                    "tabs.reading reading progress scroll fill grey");
                Pair("Tabs show", "Letters", "Site icons", Prefs.SiteIcons, value => Prefs.SiteIcons = value,
                    "glyph show site icons on tabs favicon monogram");
                Section("Address bar", "\uE721");
                Toggle("Always show the address bar", Prefs.AlwaysShowAddress, value => { Prefs.AlwaysShowAddress = value; Render(); });
                Toggle("Ctrl+L opens the floating address field", Prefs.FloatingAddressOnCommand,
                    value => Prefs.FloatingAddressOnCommand = value, "address bar command", Prefs.AlwaysShowAddress,
                    requirement: "Only with Always show the address bar on");
                Toggle("A click on the address bar opens the floating field", Prefs.FloatingAddressOnClick,
                    value => Prefs.FloatingAddressOnClick = value, "floating address", Prefs.AlwaysShowAddress,
                    requirement: "Only with Always show the address bar on");
                Pair("Address bar position", "Sidebar", "Above the page", Prefs.AddressAbovePage,
                    value => { Prefs.AddressAbovePage = value; Render(); }, "place the address bar above the page",
                    Prefs.AlwaysShowAddress && sideLayout, "Only with the tabs down a side and Always show the address bar on");
                Toggle("A toolbar on each page in Split View", Prefs.PaneToolbars, value => Prefs.PaneToolbars = value,
                    "split addresses navigation pane toolbars", Prefs.Toolbar,
                    requirement: "Only with Split View on and the address bar above the page");
                Toggle("A toolbar for the page beside the Side Panel", Prefs.PanelBeside,
                    value => { Prefs.PanelBeside = value; Render(); }, "address bar side panel websites", Prefs.Toolbar,
                    requirement: "Only with the address bar above the page");
                Toggle("Show Side Panel's toolbar", Prefs.PanelToolbar, value => Prefs.PanelToolbar = value,
                    "address bar side panel websites", Prefs.Toolbar && Prefs.PanelBeside,
                    requirement: "Only with A toolbar for the page beside the Side Panel on");
                Toggle("Show only the site in the address bar", !Prefs.ShowFullAddress, value => Prefs.ShowFullAddress = !value,
                    "domain hide full address", Prefs.AlwaysShowAddress);
                Toggle("The address bar in the page's colour", Prefs.PageColourAddress, value => Prefs.PageColourAddress = value,
                    "toolbar colour color tint blend theme page colour dark Safari", Prefs.AlwaysShowAddress);
                Pair("Address width", "Small", "Medium", Prefs.AddressWidth == AddressWidth.Medium,
                    value => Prefs.AddressWidth = value ? AddressWidth.Medium : AddressWidth.Small,
                    "address bar url width wide", Prefs.AlwaysShowAddress && !sideLayout,
                    "Only with the tabs across the top and Always show the address bar on");
                Section("Bookmarks and navigation", "\uE8A4");
                Toggle("Show the bookmarks bar", Prefs.ShowBookmarksBar, value => { Prefs.ShowBookmarksBar = value; Render(); });
                Toggle("Show the bookmarks bar in the sidebar", Prefs.BookmarksInSidebar,
                    value => { Prefs.BookmarksInSidebar = value; Render(); }, "bookmarks folders open inline",
                    Prefs.ShowBookmarksBar && sideLayout, requirement: "Only with the bookmarks bar shown and the tabs down a side");
                Toggle("Bookmarks go to their open tab", Prefs.SidebarBookmarksReuseTab,
                    value => Prefs.SidebarBookmarksReuseTab = value, "sidebar bookmarks switch to already open tab",
                    Prefs.SideBookmarks, requirement: "Only with the bookmarks bar in the sidebar");
                Advanced(category, query, () =>
                {
                    AddSwitchPanel("inspector.colors", InspectorTitle, query, Found,
                    [
                        new("inspector.chrome", "Chrome's colors in the Web Inspector", Prefs.InspectorChrome,
                            value => Prefs.InspectorChrome = value, "devtools console inspect chrome"),
                        new("inspector.dark", "Keep the Web Inspector dark", Prefs.InspectorDark,
                            value => Prefs.InspectorDark = value, "devtools console inspect dark")
                    ]);
                    AddColumnSettings(query, Found);

                    Section("Window", "macwindow");
                    AddExtensionPosition(Found);
                    Toggle(Scrollbars.Title, Prefs.ScrollbarsFade, value => Prefs.ScrollbarsFade = value,
                        "scrollbars.fade overlay hide auto hide when scrolling");
                    AddGlassAmount(GlassGrainTitle, "window.glass.grain", "noise texture speckle",
                        Prefs.GlassGrain, v => Prefs.GlassGrain = v, query, Found);

                    Section("Tabs across the top", "rectangle.topthird.inset.filled");
                    if (!sideLayout || query.Length != 0)
                    {
                        Toggle("Back, forward and reload on the left", Prefs.NavigationOnLeft,
                            value => Prefs.NavigationOnLeft = value, "toolbar buttons navigation", !sideLayout);
                        Toggle("Shorter tab bar", Prefs.CompactTabStrip, value => Prefs.CompactTabStrip = value,
                            "compact slim thin height padding toolbar", !sideLayout);
                    }

                    AddButtonSettings(Found);
                    Section("Bookmarks bar", "bookmark");
                    Toggle("Show icons only on the bookmarks bar", Prefs.BookmarksIconsOnly,
                        value => Prefs.BookmarksIconsOnly = value, "favorites toolbar favicons compact", Prefs.ShowBookmarksBar);
                    Toggle("Show the bookmarks bar only on new tabs", Prefs.BookmarksNewTabOnly,
                        value => Prefs.BookmarksNewTabOnly = value, "favorites toolbar hide blank", Prefs.ShowBookmarksBar && !Prefs.SideBookmarks);
                    AddMotionSettings(query, Found);
                });
                break;
            case "Themes":
                Section("Home background", "photo.artframe");
                BeginSection();
                HomeThemeSettings();
                break;
            case "Tabs":
                Section("New tabs", "plus.square");
                Toggle("Your sites on a new tab", Prefs.HomeTiles, value => { Prefs.HomeTiles = value; Render(); },
                    "tiles favorite sites blank page");
                Edit("Open this address in new tabs", Prefs.HomePage, value =>
                {
                    if (value.Length != 0 && !Address.TryNavigate(value, out _) && Address.LocalFile(value) == null)
                    { message.Text = "Enter an address or leave it empty."; return false; }
                    Prefs.HomePage = value;
                    return true;
                });
                Choice("Open new tabs", Prefs.NewTabPosition, value => Prefs.NewTabPosition = value);
                Toggle("New tab row on top", Prefs.NewTabRowOnTop, value => Prefs.NewTabRowOnTop = value,
                    "tabs sidebar row above position", Prefs.Layout == TabLayout.Sidebar,
                    requirement: "Only with the tabs down a side");
                Toggle("Ctrl+T opens after current too", Prefs.NewTabAfterCurrent, value => Prefs.NewTabAfterCurrent = value,
                    "new tab next to beside position order", Prefs.NewTabPosition == NewTabPlacement.BesideCurrent,
                    requirement: "Only with New tab position on After current");
                Toggle("Ctrl+T always opens another tab", Prefs.NewTabEveryTime, value => Prefs.NewTabEveryTime = value,
                    "empty blank reuse safari");
                Toggle("Open private tabs in a separate window", Prefs.PrivateTabsInSeparateWindow,
                    value => Prefs.PrivateTabsInSeparateWindow = value, "incognito private browsing Ctrl Shift N");
                Toggle("New tabs are private", Prefs.NewTabsPrivate, value => Prefs.NewTabsPrivate = value, "incognito private browsing");
                Toggle("Load background tabs when you go to them", Prefs.LazyTabs, value => Prefs.LazyTabs = value,
                    "lazy load wait until selected");
                Toggle("Group Ctrl-clicked links", Prefs.GroupControlLinks, value => Prefs.GroupControlLinks = value,
                    "command click cmd click tab groups dia");
                Section("Closing and switching", "xmark.square");
                Toggle("Closing a tab goes back to the one before", Prefs.CloseToPreviousTab, value => Prefs.CloseToPreviousTab = value);
                Toggle("Close the leftover tab when a link opens an app", Prefs.CloseTabAfterApp,
                    value => Prefs.CloseTabAfterApp = value, "tabs.closeAfterApp external app meeting link zoom teams");
                Section("The Ctrl+Tab switcher", "\uE8A7");
                Toggle("Ctrl+Tab goes to a link opened behind", Prefs.SwitcherBehindFirst,
                    value => Prefs.SwitcherBehindFirst = value, "tab switcher background most recent");
                Toggle("The Ctrl+Tab switcher leaves out pinned tabs", Prefs.SwitcherLeavesOutPins, value => Prefs.SwitcherLeavesOutPins = value);
                Choice("Pins counted by Next Tab, Previous Tab and number shortcuts", Prefs.TabKeyPins, value => Prefs.TabKeyPins = value);
                Toggle("Number shortcuts always stay on the tab", Prefs.TabNumberStays, value => Prefs.TabNumberStays = value,
                    "Ctrl 1 toggle pin number again goes back");
                Section("Memory", "moon.zzz");
                AddSleepSettings(query, Found);
                Toggle("Keep the Side Panel's website when it closes", Prefs.KeepClosedWebPanel,
                    value => Prefs.KeepClosedWebPanel = value, "side panel keep state faster website");
                Section("In the tab bar", "number");
                Toggle("Show the address on the tab you're on", Prefs.ShowAddressOnActiveTab, value => Prefs.ShowAddressOnActiveTab = value);
                Section("Windows", "macwindow.on.rectangle");
                Toggle("Same tabs in every window", Prefs.MirrorsTabs, value => { Prefs.MirrorsTabs = value; Render(); },
                    "mirrored tabs tabs.mirror");
                Toggle("Move the page to the window you're using", Prefs.MovesLivePages, value => Prefs.MovesLivePages = value,
                    "bring live pages here tabs.livePages", Prefs.MirrorsTabs);
                Toggle("Tabs dragged out open in a window without pins", Prefs.TabsOutPinless,
                    value => Prefs.TabsOutPinless = value, "move to new window hide pins tabs.outPinless");
                Advanced(category, query, () =>
                {
                    AddTabCloseSettings(query, Found);
                    AddTabMarks(query, Found);
                    AddTabClickSettings(query, Found);
                });
                break;
            case "Browsing":
                Section("Searching", "magnifyingglass");
                if (MatchRow("Search engine"))
                {
                    var options = SearchEngine.BuiltIn.Select<SearchEngine, (string, Action?)>(engine =>
                        (engine.Name, () => { Prefs.ChooseSearchEngine(engine); Changed(); Render(); })).ToList();
                    options.Add(("Custom", () => { Prefs.ChooseSearchEngine(Prefs.CustomEngine()); Changed(); Render(); }));
                    RowFrom("Search engine", () => Picker("Search engine", Prefs.Engine.IsCustom() ? "Custom" : Prefs.Engine.Name, options));
                }
                var customEngine = Prefs.CustomEngine();
                Edit("Custom search URL with %s", customEngine.Name == "Custom" ? "" : customEngine.Template, value =>
                {
                    var custom = value.Length == 0 ? SearchEngine.NewCustom() : SearchEngine.Custom(value);
                    if (custom == null) { message.Text = "Use an HTTP or HTTPS URL containing %s."; return false; }
                    Prefs.ChooseSearchEngine(custom with { Suggestions = Prefs.CustomEngine().Suggestions });
                    Render();
                    return true;
                });
                Edit("Custom suggestion URL with %s", customEngine.Suggestions ?? "", value =>
                {
                    value = SearchEngine.Written(value);
                    if (value.Length > 0 && EngineSuggest.Url("search", value) == null)
                    { message.Text = "Use an HTTPS URL containing %s."; return false; }
                    Prefs.ChooseSearchEngine(Prefs.CustomEngine() with { Suggestions = value.Length == 0 ? null : value });
                    Render();
                    return true;
                });
                if (MatchRow("Shift+Enter searches with", "an alternate search engine"))
                {
                    var options = SearchEngine.BuiltIn.Select<SearchEngine, (string, Action?)>(engine =>
                        (engine.Name, () => { Prefs.ChooseAlternateSearchEngine(engine); Changed(); Render(); })).ToList();
                    options.Add(("Custom", () => { Prefs.ChooseAlternateSearchEngine(Prefs.CustomEngine(alternate: true)); Changed(); Render(); }));
                    options.Insert(0, ("", null));
                    options.Insert(0, ("Off", () => { Prefs.ChooseAlternateSearchEngine(null); Changed(); Render(); }));
                    var active = Prefs.AlternateSearchEngine;
                    RowFrom("Shift+Enter searches with", () => Picker("Alternate search engine", active?.IsCustom() == true ? "Custom" : active?.Name ?? "Off", options));
                }
                var customAlternate = Prefs.CustomEngine(alternate: true);
                Edit("Custom Shift+Enter search URL with %s", customAlternate.Name == "Custom" ? "" : customAlternate.Template, value =>
                {
                    var custom = value.Length == 0 ? SearchEngine.NewCustom() : SearchEngine.Custom(value);
                    if (custom == null) { message.Text = "Use an HTTP or HTTPS URL containing %s."; return false; }
                    Prefs.ChooseAlternateSearchEngine(custom);
                    Render();
                    return true;
                });
                Toggle("Suggestions from your search engine", Prefs.SearchSuggestions, value => Prefs.SearchSuggestions = value);
                Toggle("Enter takes the top suggestion", Prefs.ReturnTakesTop, value => Prefs.ReturnTakesTop = value,
                    "return first row address history search");
                Button("Site shortcuts", "Add keyword", () => EditSiteSearch());
                foreach (var key in browser.Library.SiteSearches.Keys.ToList())
                    Button($"Site shortcut · {key}", "Edit " + key, () => EditSiteSearch(key));
                Section("Links", "link");
                if (MatchRow("Open links from other apps in", "external small window quick look browser tab"))
                    RowFrom("Open links from other apps in", () => Picker("Open links from other apps in",
                        Prefs.OpenLinksInLittle ? "A small window" : "A browser tab",
                        [("A small window", () => { Prefs.OpenLinksInLittle = true; Changed(); Render(); }),
                         ("A browser tab", () => { Prefs.OpenLinksInLittle = false; Changed(); Render(); })]));
                Toggle("Go to a tab that has the page", Prefs.LinksFindTabs, value => Prefs.LinksFindTabs = value,
                    "switch to tab already open duplicate existing tab");
                Section("Video", "play.rectangle");
                Choice("Auto-play", Prefs.Autoplay, value => Prefs.Autoplay = value, "autoplay sound videos");
                Pair("The floating video", "Search’s window", "Picture in picture", Prefs.FloatStyle == FloatStyle.System,
                    value => Prefs.FloatStyle = value ? FloatStyle.System : FloatStyle.Search, "picture in picture");
                Toggle("Float the video on its own", Prefs.FloatsOnLeave, value => Prefs.FloatsOnLeave = value,
                    "picture in picture when switching tabs");
                Toggle("Float video when Search is minimized", Prefs.FloatsAway, value => Prefs.FloatsAway = value,
                    "hidden out of sight video");
                Toggle("I scroll down the page", Prefs.FloatsScrolled, value => Prefs.FloatsScrolled = value,
                    "float video picture in picture scroll past comments");
                Toggle("Show YouTube’s Skip Ad in floating video", Prefs.FloatYouTubeSkipAd, value => Prefs.FloatYouTubeSkipAd = value);

                Section("Pages", "doc.richtext");
                if (MatchRow("Page zoom", "default size scale")) PageZoomSetting();
                // These live in Spelling and Grammar and remain searchable here.
                if (terms.Length > 0 && MatchRow("Correct spelling as you type", "automatic corrections typing Spelling and Grammar"))
                {
                    const string label = "Correct spelling as you type";
                    RowFrom(label, () =>
                    {
                        var spelling = Design.Toggle(label, Prefs.Autocorrect);
                        spelling.SetBinding(CheckBox.IsCheckedProperty, app.TypingControls.Bind(nameof(Typing.Autocorrect)));
                        spelling.Click += (_, _) => Changed();
                        return spelling;
                    });
                }
                if (terms.Length > 0 && MatchRow("Show inline predictions", "Windows keyboard typing Spelling and Grammar"))
                {
                    const string label = "Show inline predictions";
                    AddRow(label, () =>
                    {
                        var predictions = Design.Toggle(label, Prefs.InlinePredictions != false);
                        predictions.SetBinding(CheckBox.IsCheckedProperty, app.TypingControls.Bind(nameof(Typing.InlinePredictions)));
                        predictions.Click += (_, _) => Changed();
                        var system = Design.Button(Design.Text("Typing settings…"), "Open Windows typing settings",
                            () => App.OpenSystem(Typing.WindowsSettingsUri));
                        system.HorizontalAlignment = HorizontalAlignment.Left;
                        return BuildRow(label, predictions, false, false, null, null, null, system);
                    });
                }
                AddTranslationSettings(Found);
                if (MatchRow("Your own style for a site", "boost boosts CSS stylesheet customize custom CSS Arc theme"))
                    SiteStyleSettings();
                Section("Reading mode", "doc.plaintext");
                Toggle("Read the site's own Markdown", Prefs.ReadsTwins, value => Prefs.ReadsTwins = value,
                    "reading mode original article twin");
                Edit("Reading mode text size", Prefs.ReaderFontSize.ToString(CultureInfo.InvariantCulture),
                    value => SetNumber(value, 12, 32, number => Prefs.ReaderFontSize = number));
                Advanced(category, query, () =>
                {
                    Section("Pages", "doc.richtext");
                    if (MatchRow("Pages at 120 Hz", "Page refresh rate Never On power Always display pages.120"))
                    {
                        // Only query the display when the result reaches the viewport.
                        AddRow(FrameRate.Title, () =>
                        {
                            var mode = SettingSegments(FrameRate.Title, ["Never", "On power", "Always"],
                                Math.Clamp((int)Prefs.FastPages, 0, 2), index =>
                                {
                                    Prefs.FastPages = (FastPages)index;
                                    app.RefreshFrameRate();
                                    app.Dirty();
                                    message.Text = "Saved";
                                });
                            var status = FrameRateWindows.Read(new System.Windows.Interop.WindowInteropHelper(browser).Handle);
                            mode.IsEnabled = FrameRateWindows.Supported;
                            mode.ToolTip = FrameRate.Describe(status);
                            return BuildRow(FrameRate.Title, mode, false, false, null, ("speedometer", mode.IsEnabled
                                ? "Smoother scrolling on supported displays. Playing video always uses full refresh."
                                : "The installed WebView2 control manages refresh automatically."), null);
                        });
                    }
                    AddPageExtras(query, Found);
                    AddSwitchPanel("fullscreen.extras", "Full screen", query, Found,
                    [
                        new("fullscreen.inWindow", "Full screen in this window", Prefs.FullScreenInWindow,
                            value => { Prefs.FullScreenInWindow = value; Render(); }, "fullscreen video"),
                        new("fullscreen.keepsWindow", "Keep browsing in a separate window", Prefs.KeepsWindow,
                            value => Prefs.KeepsWindow = value, "fullscreen video",
                            Prefs.FullScreenInWindow ? "Only when Full screen in this window is off" : null),
                        new("fullscreen.escapeTwice", "Press Esc twice to leave full screen", Prefs.EscapeTwice,
                            value => Prefs.EscapeTwice = value, "escape fullscreen")
                    ]);
                });
                break;
            case "Spaces & Pins":
                Section("Coming from Arc?", "arrow.down.forward.square");
                if (MatchRow("Set Up Like Arc", "auto archive tabs after 12 hours floating new tab peek swipe back video pinned rows"))
                    ArcSetupRow();
                if (MatchRow("Bring Arc's spaces and pins over", "import Arc sidebar"))
                    RowFrom("Bring Arc's spaces and pins over", () => Design.Button(Design.Text("Bring Over…"),
                        "Import Arc sidebar", () => browser.ImportSpaces(false)));
                Section("Spaces and profiles", "rectangle.3.group");
                Toggle("Spaces", Prefs.UsesSpaces, app.SetSpacesEnabled, "workspaces profiles", rerender: true);
                var profilesFound = MatchRow("Profiles", "new space history sign-ins bookmarks");
                var separationFound = Found("Separate extensions by profile profiles.extensions password manager work personal webview2");
                var multipleProfiles = MultipleExtensionProfiles;
                var separationInProfiles = multipleProfiles && (separationFound || terms.Length == 0);
                if (profilesFound) ProfileRows(separationInProfiles);
                if (terms.Length > 0 && separationFound && (!profilesFound || !separationInProfiles)) ProfileExtensionsRow(multipleProfiles);
                if (Found("Shared sign-ins signins.manage cookies sessions spaces")) SharedSignInsRow();
                Toggle("Send links to a space", Prefs.SendsLinksToSpaces, on => { Prefs.SendsLinksToSpaces = on; Render(); },
                    "air traffic control open in space routing default space everything else", Prefs.UsesSpaces);
                if (Prefs.UsesSpaces && Prefs.SendsLinksToSpaces) RoutingSettings(Found);
                Section("Pins", "pin");
                Toggle("Pinned rows", Prefs.ListPins, value => { Prefs.ListPins = value; Render(); },
                    "arc back to pinned page reset pin favicon go home", Prefs.Layout == TabLayout.Sidebar);
                Toggle("Listed pins as tiles", Prefs.ListedPinTiles, value => Prefs.ListedPinTiles = value, "zen essentials bare tile", Prefs.ShowsPinRows);
                Button("New folder in pinned rows", "New Folder", () => browser.CreatePinFolder());
                Button("New live folder from an RSS or Atom feed", "New Live Folder", () => browser.AskForFeed());
                Button("Shared pins", "Manage shared pins", browser.ShowSharedPins);
                Toggle("New tab in a floating field", Prefs.FloatingNewTab, value => { Prefs.FloatingNewTab = value; Render(); },
                    "Ctrl+T float the address field in new tabs Arc");
                Section("Space options", "square.stack");
                Choice("When Search opens", Prefs.StartupMode, value => Prefs.StartupMode = value,
                    "restore session startup fresh window continue where you left off new tab page", Prefs.RestoreSession);
                Toggle("Profiles in one window", Prefs.ProfilesInOneWindow, value => Prefs.ProfilesInOneWindow = value,
                    "merge switch profiles keep spaces together");
                Toggle("Show a note after updates", Prefs.UpdateNote, value => Prefs.UpdateNote = value,
                    "what's new onboarding update release notes popup news.note");
                Button("Space color or gradient", "Change appearance", browser.ColorSpace);
                Button("Space icon", "Change icon", browser.PickSpaceIcon);
                Button("Use a named space for related tabs", "New space", () => browser.CreateSpace(false));
                Button("Start signed out with separate cookies", "New space with separate sign-ins", () => browser.CreateSpace(false, true));
                Section("Import and export", "\uE8B7");
                Button("Bring Zen's spaces, pins and open tabs", "Import Zen session", browser.ImportZenSession);
                Button("Bring Ardia's spaces and pins", "Import Ardia session", browser.ImportArdia);
                Button("Bring Yab's spaces and pins", "Import Yab spaces", browser.ImportYab);
                Button("Bring Dia's spaces and pins", "Import Dia SQLite export", browser.ImportDia);
                Button("Import bookmarks from another browser", "Import HTML or ZIP", browser.ImportBookmarks);
                Button("Import bookmarks from a folder", "Choose folder", browser.ImportBookmarkFolder);
                Button("Import browser bookmarks", "Choose browser file", browser.ImportBrowserBookmarks);
                Button("Export bookmarks", "Export HTML", browser.ExportBookmarks);
                Button("Import browsing history", "Import History…", browser.ImportHistory);
                Button("Export browsing history", "Export History…", browser.ExportHistory);
                Advanced(category, query, () =>
                {
                    AddSpaceSettings(query, Found);
                    AddPinSettings(query, Found);
                    AddFieldSettings(query, Found);
                });
                break;
            case "Passwords":
                Section("Your passwords", "key");
                if (Found("Your passwords Open passwords.open saved logins password manager"))
                    RowFrom("Your passwords", () => Design.Button(Design.Text("Open…"), "Open saved passwords", browser.OpenPasswords, "Tile"));
                Toggle("Offer to save sign-ins", Prefs.SavePasswords, value => Prefs.SavePasswords = value, rerender: true);
                Toggle("Fill in sign-ins", Prefs.FillsPasswords, value => Prefs.FillsPasswords = value,
                    "passwords.fill", rerender: true);
                PasswordProofSetting(Found);
                Toggle("Offer codes from Messages", Prefs.OffersMessageCodes, value => Prefs.OffersMessageCodes = value,
                    "passwords.messages paste copied verification code SMS Phone Link OTP 2FA");
                if (MatchRow("Offer passkeys"))
                {
                    var manage = Design.Button(Design.Text("Manage…"), "Manage Windows passkeys", () =>
                    {
                        try { App.OpenSystem("ms-settings:savedpasskeys"); }
                        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            message.Text = "Open Accounts in Windows Settings to manage passkeys.";
                        }
                    });
                    // Windows 11 added saved passkey management with the 22H2 Moment 4 update.
                    manage.IsEnabled = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22631) ||
                        (Environment.OSVersion.Version.Build == 22621 && Environment.OSVersion.Version.Revision >= 2361);
                    Row("Offer passkeys", manage, presentation: manage.IsEnabled ? null :
                        ("person.badge.key", "Windows handles sign-in. Managing saved passkeys requires a newer version of Windows."));
                }
                Toggle("Suggest strong passwords", Prefs.GeneratesPasswords, value => Prefs.GeneratesPasswords = value,
                    "passwords.generate generate new password sign up", Prefs.FillsPasswords && Prefs.SavePasswords);
                Section("Filling in forms", "character.cursor.ibeam");
                Toggle("Addresses and cards saved in Search", Prefs.FillsSavedAddresses, value => Prefs.FillsSavedAddresses = value,
                    "cards.fill checkout shipping billing address", rerender: true);
                if (Prefs.FillsSavedAddresses)
                    Button("Saved addresses and cards", "Manage addresses and cards…", () => SavedAddresses.Edit(browser, app.DataPath));
                Toggle("Use WebView2 form autofill", Prefs.NativeAutofill, value => Prefs.NativeAutofill = value,
                    "Offer to fill addresses and other form fields");
                Button("Clear saved passwords in this profile", "Clear passwords", () => _ = ClearPasswords());
                break;
            case "Privacy":
                Section("Blocking", "shield");
                Toggle("Block ads and trackers", Prefs.Shield, value => Prefs.Shield = value);
                ShieldSites(Found);
                Toggle("Use my own filters", Prefs.UsesCustomFilters, on =>
                {
                    Prefs.UsesCustomFilters = on;
                    Render();
                }, "custom filters uBlock Origin Adblock Plus subscriptions My filters");
                if (Prefs.UsesCustomFilters) ShieldFilters(Found);
                Toggle("Stop trackers following you between sites", !Prefs.KeepsSignIns, value => Prefs.KeepsSignIns = !value,
                    "private tabs cookies tracking cross-site intelligent tracking prevention itp");
                Toggle("Remove click trackers from links", Prefs.StripTracking, value => Prefs.StripTracking = value,
                    "privacy.clickIDs click id link tracking tracking parameters campaign fbclid gclid");
                Toggle("Send Global Privacy Control", Prefs.GlobalPrivacyControl, value => Prefs.GlobalPrivacyControl = value,
                    "privacy.gpc gpc do not sell do not track dnt global privacy control");
                Toggle("Try HTTPS first", Prefs.TriesHTTPSFirst, value => Prefs.TriesHTTPSFirst = value,
                    "secure web connections privacy.httpsFirst");
                Toggle("Notice Wi-Fi sign-ins", Prefs.DetectsCaptivePortals, value => Prefs.DetectsCaptivePortals = value,
                    "captive portal network.captivePortal privacy.httpsFirst");
                Section("Site permissions", "checkmark.shield");
                Toggle("Block automatic pop-ups", Prefs.BlockPopups, value => Prefs.BlockPopups = value);
                Toggle("Let sites ask to send notifications", Prefs.SiteNotifications, value => Prefs.SiteNotifications = value,
                    "alerts push");
                Toggle("Let sites ask to read a MIDI keyboard", Prefs.WebMIDI, value => Prefs.WebMIDI = value,
                    "sites.midi music instrument permission input");
                if (MatchRow("Camera, microphone, location and notifications", "permissions reset"))
                {
                    var records = new StackPanel();
                    Row("Camera, microphone, location and notifications", records, wide: true);
                    LoadSettingContent(records, () => ShowPermissions(records));
                }
                foreach (var site in Prefs.PopupSites.ToArray())
                    Button($"Pop-ups allowed for {site}", "Remove", () =>
                    {
                        Prefs.PopupSites.Remove(site);
                        Changed();
                        Render();
                    });
                foreach (var pair in Prefs.AppSites.OrderBy(pair => pair.Site).ThenBy(pair => pair.Name).ToArray())
                {
                    if (!MatchRow(pair.Site, $"Open {pair.Name} without asking privacy.appSites")) continue;
                    var remove = Design.Button("Remove", $"Remove {pair.Site} permission to open {pair.Name}", () =>
                    {
                        Prefs.AppSites.Remove(pair);
                        Changed();
                        Render();
                    }, "Tile");
                    Row(pair.Site, remove, presentation: ("link", $"Opens {pair.Name} without asking"));
                }
                Section("Network", "\uE774");
                AddProxySettings(Found("Proxy HTTP SOCKS5 network.proxy server port"),
                    Found("Private proxy HTTP SOCKS5 network.privateProxy server port"));
                Section("Privacy and history", "\uEA18");
                Toggle("Remember browsing history", Prefs.SaveHistory, value => Prefs.SaveHistory = value);
                Section("Clear", "trash");
                if (MatchRow("Clear browsing history", "clear browsing data export history"))
                {
                    var actions = new StackPanel { Orientation = Orientation.Horizontal };
                    actions.Children.Add(Design.ActionPill("Export…", "Export History…", browser.ExportHistory));
                    var clear = Design.ActionPill("Clear…", "Clear History…", browser.ShowClearHistory);
                    clear.Margin = new Thickness(8, 0, 0, 0);
                    actions.Children.Add(clear);
                    Row("Clear browsing history", actions);
                }
                Button("Cookies and sign-ins", "Clear cookies", () => _ = ClearCookies());
                Button("Cache", "Clear cache", () => _ = ClearCache());
                Button("Clear cookies, site data and cache", "Clear site data", () => _ = ClearData());
                Button("Reset all site permissions", "Reset permissions", () => _ = ResetPermissions());
                break;
            case "Keyboard & Mouse":
                Section("Mouse and trackpad", "computermouse");
                Toggle("Peek at a link", Prefs.PeekLinks, value => { Prefs.PeekLinks = value; Render(); },
                    "peek at links preview shift click middle click");
                if (Prefs.PeekLinks || query.Length != 0)
                    Choice("Peek at link modifier", Prefs.PeekModifier, value => Prefs.PeekModifier = value, enabled: Prefs.PeekLinks);
                Section("From any app", "macwindow.on.rectangle");
                Toggle("Open the address field from any app", Prefs.GlobalLauncher, value =>
                {
                    Prefs.GlobalLauncher = value;
                    Prefs.LauncherShortcut ??= "";
                    Render();
                }, "launcher global hotkey shortcut");
                if ((Prefs.GlobalLauncher || query.Length != 0) && MatchRow("launcher.key", "Launcher key hotkey global shortcut from any app"))
                {
                    var current = Prefs.LauncherShortcut;
                    var change = Design.Button(Design.Text(string.IsNullOrEmpty(current) ? "Choose shortcut…" : current), "Launcher key", () =>
                    {
                        if (browser.AskText("Launcher shortcut (clear to remove)", string.IsNullOrEmpty(current)
                            ? LauncherKey.Suggested : current)?.Trim() is not { } value) return;
                        if (value.Length > 0 && LauncherKey.Parse(value) == null)
                        {
                            message.Text = "Choose a shortcut such as Ctrl+Shift+Space.";
                            return;
                        }
                        Prefs.LauncherShortcut = value;
                        Changed();
                        Render();
                    }, "Tile");
                    ChoiceRow("Launcher key", change, Prefs.GlobalLauncher, "Only with the address field from any app on");
                }
                Toggle("Also with Search in front", Prefs.LauncherInSearch, value => Prefs.LauncherInSearch = value,
                    "launcher hotkey global shortcut", Prefs.GlobalLauncher,
                    requirement: "Only with the address field from any app on");
                Toggle("Open in a small window", Prefs.LauncherLittle, value => Prefs.LauncherLittle = value,
                    "launcher little window quick look", Prefs.GlobalLauncher);
                Section("Shortcuts", "keyboard");
                Toggle("Single-key navigation", Prefs.SingleKeyNavigation, value => { Prefs.SingleKeyNavigation = value; Render(); },
                    "single key keyboard shortcuts J K D V Space or / when a page doesn't use the key");
                AddShortcutEditor(query, Found);
                Advanced(category, query, () =>
                {
                    AddMouseHabits(query, Found);
                    Section("Peek and Split View", "\uE8A9");
                    var peeks = Prefs.PeekLinks || Prefs.PinsPeek;
                    if (peeks || query.Length != 0)
                    {
                        Toggle("Peek stays with its tab", Prefs.KeepPeeksOpen, value => Prefs.KeepPeeksOpen = value,
                            "stack return parked switch tabs", peeks);
                        Toggle("Mission Control for peeks", Prefs.PeekOverview, value => Prefs.PeekOverview = value,
                            "all previews cards overview grid", peeks);
                    }
                    Toggle("Alt-click a link opens it in Split View", Prefs.AltClickSplits, value => Prefs.AltClickSplits = value,
                        "option click split side by side");
                    Toggle("Controls over a page in Split View", Prefs.SplitControls, value => Prefs.SplitControls = value,
                        "split hover actions");
                    var sidebar = Prefs.Layout == TabLayout.Sidebar;
                    if (sidebar || query.Length != 0)
                        Toggle("Drop a tab onto another to split them", Prefs.SplitsOnDrop,
                            value => { Prefs.SplitsOnDrop = value; Render(); }, "drag split view", sidebar);
                    if (sidebar && Prefs.SplitsOnDrop || query.Length != 0)
                        Toggle("Splits side by side in the column", Prefs.SplitsSideBySide, value => Prefs.SplitsSideBySide = value,
                            "split view tab row one line", sidebar && Prefs.SplitsOnDrop);
                });
                break;
            case "Extensions":
                Section("Extensions", "puzzlepiece.extension");
                if (ProxyWindows.Active)
                {
                    if (Found("Extensions disabled proxy"))
                        Row("Extensions paused while using a proxy", Design.Button("Privacy", "Proxy settings", () => SwitchTo("Privacy"), "Tile"));
                    break;
                }
                if (!browser.ExtensionsAvailable)
                {
                    BeginSection();
                    var unavailable = Design.Text("Open a regular tab to manage extensions.", "Muted");
                    unavailable.Margin = new Thickness(13, 10, 13, 10);
                    rows.Add(unavailable);
                    break;
                }
                if (terms.Length == 0 && MultipleExtensionProfiles)
                    ProfileExtensionsRow(true);
                if (Found("Add from the Chrome Web Store install extension link id"))
                    AddStoreCard();
                Section("", "puzzlepiece.extension");
                if (Found("Install from Personal copy extensions profiles") && browser.CanInstallFromPersonal)
                    AddPersonalExtensions();
                Section("", "puzzlepiece.extension");
                if (MatchRow("From another browser", "Bring them over import extensions Chrome Arc Brave"))
                    RowFrom("From another browser", () => Design.ActionPill("Bring them over…", "Bring them over…", () => browser.BringThingsOver(true)));
                if (Found("Installed extensions site access compatibility extensions.sites"))
                {
                    var host = new StackPanel();
                    AutomationProperties.SetAutomationId(host, "InstalledExtensions");
                    Section("", "puzzlepiece.extension");
                    BeginSection();
                    rows.Add(host);
                    var library = browser.CurrentExtensions;
                    LoadSettingContent(host, () => FillExtensions(host, library));
                }
                Section("", "puzzlepiece.extension");
                Button("Load an unpacked extension", "Load unpacked", () => _ = LoadExtension());
                break;
            case "About":
                if (query.Length == 0) AddAboutHeader();
                Section("Search", "\uE946");
                Button("Search Website", "Open Search Website", browser.OpenSearchWebsite);
                Button("Search for Windows", "Open project", () => App.OpenSystem("https://github.com/amichyrpi/Search"));
                RenderWhatsNewAbout(query);
                Section("Updates", "arrow.triangle.2.circlepath");
                if (Found("Windows updates GitHub release notes update distribution available version check auto install updates.version updates.auto updates.notice"))
                    AddUpdateSettings();
                Toggle(app.Updates.UsesGitHub ? "Install updates automatically" : "Install updates on its own", Prefs.InstallsUpdates, value => Prefs.InstallsUpdates = value,
                    "updates.auto automatic install updates on its own update.install GitHub", app.Updates.SupportsAutomaticInstall,
                    requirement: "Automatic installation is unavailable in this build");
                Section("Developer", "hammer");
                Toggle("Enable developer tools", Prefs.EnableDeveloperTools, value => Prefs.EnableDeveloperTools = value,
                    "devtools F12 web inspector console elements network", rerender: true);
                Toggle("Developer Tools Lite", Prefs.DeveloperToolsLite, value => Prefs.DeveloperToolsLite = value,
                    "devtools device toolbar responsive emulation lighthouse audit performance recorder", Prefs.EnableDeveloperTools);
                Toggle("Developer Tools Full", Prefs.DeveloperToolsFull, app.SetDeveloperToolsFull,
                    "devtools performance memory application coverage css overview issues", Prefs.EnableDeveloperTools);
                Toggle("Developer Mode for local sites", Prefs.DeveloperLocal, value => Prefs.DeveloperLocal = value,
                    "developer.local localhost .test cache inspector");
                Toggle("Let coding agents use Search", app.AgentsEnabled, value =>
                {
                    if (!app.SetAgentsEnabled(value)) message.Text = "Search couldn't open the local agent connection.";
                    Render();
                }, "developer mcp codex claude agents isolated tabs", !browser.PrivateWindow);
                if (app.AgentsEnabled)
                {
                    Button("Connect a coding agent", "Copy command", () => browser.CopyAgentCommand());
                    if (app.HasAgent) Button("Coding agent", "Stop Agent", app.StopAgent);
                }
                Toggle("Allow local test plans", Prefs.EnableLocalAutomation, value =>
                {
                    Prefs.EnableLocalAutomation = value;
                    Render();
                }, "bench automation let a script drive Search testing isolated tabs");
                if (browser.CanStartLocalAutomation)
                    Button("Run a test plan", "Review plan…", browser.ChooseLocalAutomationPlan);
                if (browser.IsLocalAutomationRunning)
                    Button("Running test plan", "Stop", browser.CancelLocalAutomation);
                Button("Browser data", "Open folder", () => App.OpenSystem(app.DataPath));
                break;
        }

        // An unavailable dependent row is omitted from its page. Search still
        // exposes the saved choice and tells the user how to enable it.
        void ChoiceRow(string title, FrameworkElement control, bool enabled, string? requirement)
        {
            control.IsEnabled = enabled;
            if (!enabled && control is Border) control.Opacity = .45;
            if (!enabled && requirement != null)
            {
                AutomationProperties.SetHelpText(control, requirement);
                Row(title, control, presentation: (RowPresentation(title).Symbol, requirement));
            }
            else Row(title, control);
        }

        void Toggle(string title, bool value, Action<bool> set, string keywords = "", bool enabled = true,
            bool rerender = false, string? requirement = null)
        {
            if (!enabled && requirement != null && terms.Length == 0) return;
            if (!MatchRow(title, keywords)) return;
            RowFrom(title, () =>
            {
                var control = Design.Toggle(title, value);
                control.IsEnabled = enabled;
                if (!enabled && requirement != null) AutomationProperties.SetHelpText(control, requirement);
                control.Click += (_, _) =>
                {
                    set(control.IsChecked == true);
                    Changed();
                    if (rerender) Render();
                };
                return control;
            }, !enabled ? requirement : null);
        }

        void Pair(string title, string first, string second, bool right, Action<bool> set, string keywords,
            bool enabled = true, string? requirement = null)
        {
            if (!enabled && requirement != null && terms.Length == 0) return;
            if (!MatchRow(title, $"{first} {second} {keywords}")) return;
            RowFrom(title, () =>
            {
                var control = SettingSegments(title, first, second, right, value => { set(value); Changed(); });
                control.IsEnabled = enabled;
                if (!enabled)
                {
                    control.Opacity = .45;
                    if (requirement != null) AutomationProperties.SetHelpText(control, requirement);
                }
                return control;
            }, !enabled ? requirement : null);
        }

        void Choice<T>(string title, T value, Action<T> set, string keywords = "", bool enabled = true) where T : struct, Enum
        {
            if (terms.Length != 0 && !MatchRow(title, $"{keywords} {ChoiceLabels<T>.Words}")) return;
            RowFrom(title, () =>
            {
                var picker = Picker(title, Label(value), ChoiceLabels<T>.Values.Select<T, (string, Action?)>(item =>
                    (Label(item), () => { set(item); Changed(); Render(); })));
                picker.IsEnabled = enabled;
                return picker;
            });
        }

        void DefaultAction(string title, bool mail)
        {
            var name = mail ? "Make Search the default email handler" : "Make Search the default browser";
            var needsWebmail = mail && Prefs.EmailLinks == Webmail.WindowsDefault;
            if (!defaultHandlers.TryGetValue(mail, out var status))
                status = defaultHandlers[mail] = ReadDefaultHandler(mail);
            var (assigned, handler) = status;
            var (icon, detail) = RowPresentation(title);
            if (assigned) detail = mail ? "Email links from other apps open here" : "Search is the default browser on this PC";
            else if (handler != null) detail = $"Email links from other apps go to {handler} now";
            var words = mail ? "email mailto webmail Gmail Outlook Fastmail Proton Mail default email handler" : "default browser";
            if (!Found($"{title} {detail} {ReleaseWords(title)} {name} Windows Default apps {words}")) return;
            if (needsWebmail)
            {
                var action = Design.Button(Design.Text("Make default"), name, () => OpenDefaultApps(mail));
                ChoiceRow(title, action, false, "Only with a webmail chosen for email links");
                return;
            }
            FrameworkElement control = assigned
                ? new Border { Width = 24, Child = Symbols.Draw("checkmark", "Ink", 12) }
                : Design.Button(Design.Text("Make default"), name, () => OpenDefaultApps(mail));
            if (assigned)
                AutomationProperties.SetName(control, mail ? "Search is the default email handler" : "Search is the default browser");
            Row(title, control, primary: !assigned, presentation: (icon, detail));
        }

        void Button(string title, string name, Action action)
        {
            if (MatchRow(title, name)) RowFrom(title, () => Design.Button(Design.Text(name), name, action, "Tile"));
        }

        void Edit(string title, string value, Func<string, bool> save)
        {
            if (!MatchRow(title)) return;
            RowFrom(title, () =>
            {
                var input = Design.Entry(title, value);
                input.Width = 178;
                input.ToolTip = "Press Enter to save";
                input.PreviewKeyDown += (_, args) =>
                {
                    if (args.Key != Key.Enter) return;
                    if (save(input.Text.Trim())) Changed();
                    args.Handled = true;
                };
                var editor = new DockPanel();
                var button = Design.ActionPill("Save", "Save " + title, () => { if (save(input.Text.Trim())) Changed(); }, filled: true);
                button.Margin = new Thickness(8, 0, 0, 0);
                button.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(button, Dock.Right);
                editor.Children.Add(button);
                editor.Children.Add(input);
                return editor;
            });
        }
    }

    private static Button Picker(string title, string active, IEnumerable<(string, Action?)> options)
    {
        return SearchPicker.MenuButton(title, Design.Text(active, "Ink", 12), () =>
        {
            var menu = Design.Menu(options);
            if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Header, active)) is { } current)
                current.IsChecked = true;
            return menu;
        });
    }

    private FrameworkElement PlacementCards()
    {
        var choices = new WrapPanel();
        Preview("Top", TabLayout.AcrossTop, SidebarState.Full, false, Prefs.Layout == TabLayout.AcrossTop);
        Preview("Left", TabLayout.Sidebar, SidebarState.Full, false,
            Prefs.Layout == TabLayout.Sidebar && !Prefs.SidebarOnRight && Prefs.Sidebar == SidebarState.Full);
        Preview("Right", TabLayout.Sidebar, SidebarState.Full, true,
            Prefs.Layout == TabLayout.Sidebar && Prefs.SidebarOnRight && Prefs.Sidebar == SidebarState.Full);
        Preview("Icons only", TabLayout.Sidebar, SidebarState.Icons, Prefs.SidebarOnRight,
            Prefs.Layout == TabLayout.Sidebar && Prefs.Sidebar == SidebarState.Icons);
        return choices;

        void Preview(string label, TabLayout layout, SidebarState state, bool right, bool selected)
        {
            choices.Children.Add(LayoutPreview(label, layout, state, right, selected, () =>
            {
                Prefs.ChooseTabPlacement(layout, state, right);
                Changed();
                Render();
            }));
        }
    }

    private FrameworkElement PageCards(bool enabled)
    {
        var choices = new WrapPanel { IsEnabled = enabled };
        Preview("As a card", true);
        Preview("Edge to edge", false);
        return choices;

        void Preview(string label, bool card)
        {
            choices.Children.Add(PagePreview(label, card, Prefs.PageCard == card, () =>
            {
                Prefs.PageCard = card;
                Changed();
                Render();
            }));
        }
    }

    private void ArcSetupRow()
    {
        const string title = "Set Up Like Arc";
        if (Prefs.CanUndoArc())
        {
            Row(title, Design.Button(Design.Text("Undo"), "Undo Arc setup", () =>
            {
                var spacesWereEnabled = Prefs.UsesSpaces;
                if (!Prefs.UndoArc()) { Render(); return; }
                app.ApplySpacesAvailability(spacesWereEnabled);
                Changed();
                Render();
                message.Text = "Put back as it was";
            }));
        }
        else if (Prefs.LooksLikeArc()) Row(title, Design.Text("Set up", "Muted", 11));
        else Row(title, Design.Button(Design.Text("Set Up"), title, () =>
        {
            var changes = Prefs.SetUpLikeArc();
            Changed();
            Render();
            message.Text = changes.Count == 0 ? "Already set up like Arc" : "Turned on " + string.Join(", ", changes);
        }), primary: true);
    }

    private FrameworkElement LookCards()
    {
        var choices = new WrapPanel();
        foreach (var look in new[] { Look.Light, Look.Dark, Look.System })
        {
            var picture = Miniature();
            picture.Background = LookPictures.Value[look];
            choices.Children.Add(Picture(look == Look.System ? "Auto" : look.ToString(), picture,
                Prefs.Look == look, () =>
                {
                    Prefs.Look = look;
                    Changed();
                    Render();
                }));
        }
        return choices;
    }

    // The sample palettes do not depend on the app's current theme. Keep
    // immutable drawings, so repeated matches never rebuild their visual trees.
    private static readonly Lazy<Dictionary<Look, Brush>> LookPictures = new(() => new()
    {
        [Look.Light] = DrawLook(Look.Light), [Look.Dark] = DrawLook(Look.Dark), [Look.System] = DrawLook(Look.System)
    });

    private static Brush DrawLook(Look look)
    {
        var scene = new DrawingGroup();
        using (var dc = scene.Open())
        {
            if (look != Look.Dark) Window(false);
            if (look == Look.System) dc.PushClip(new RectangleGeometry(new Rect(38, 0, 38, 50)));
            if (look != Look.Light) Window(true);
            if (look == Look.System) dc.Pop();

            void Window(bool dark)
            {
                Brush Tone(byte light, byte dim, double opacity = 1)
                {
                    var v = dark ? dim : light;
                    return new SolidColorBrush(Color.FromRgb(v, v, v)) { Opacity = opacity };
                }
                dc.DrawRectangle(Tone(237, 43), null, new Rect(0, 0, 76, 50));
                dc.DrawRoundedRectangle(Tone(23, 237, .55), null, new Rect(6, 13, 14, 3.5), 1.75, 1.75);
                dc.DrawRoundedRectangle(Tone(23, 237, .20), null, new Rect(6, 19.5, 14, 3.5), 1.75, 1.75);
                dc.DrawRoundedRectangle(Tone(255, 28), null, new Rect(25, 5, 46, 40), 3, 3);
                dc.DrawRoundedRectangle(Tone(23, 237, .40), null, new Rect(30, 10, 20, 3), 1.5, 1.5);
                dc.DrawRoundedRectangle(Tone(23, 237, .18), null, new Rect(30, 15.5, 28, 2.5), 1.25, 1.25);
            }
        }
        var brush = new DrawingBrush(scene);
        brush.Freeze();
        return brush;
    }

    // Settings.swift draws all three pickers at 76 by 50 inside a separate selection ring.
    private static Canvas Miniature() => new()
    {
        Width = 76, Height = 50, Clip = new RectangleGeometry(new Rect(0, 0, 76, 50), 7, 7),
        IsHitTestVisible = false
    };

    private static Border Mark(Canvas view, double x, double y, double width, double height, double opacity,
        Brush? brush = null, double? radius = null)
    {
        var mark = new Border
        {
            Width = width, Height = height, Opacity = opacity, CornerRadius = new CornerRadius(radius ?? height / 2)
        };
        if (brush == null) Design.Use(mark, Border.BackgroundProperty, "Ink");
        else mark.Background = brush;
        Canvas.SetLeft(mark, x);
        Canvas.SetTop(mark, y);
        view.Children.Add(mark);
        return mark;
    }

    private static Button LayoutPreview(string label, TabLayout layout, SidebarState state, bool right,
        bool selected, Action choose)
    {
        var view = new LayoutScene(layout == TabLayout.AcrossTop, state == SidebarState.Icons, right)
        {
            Width = 76, Height = 50, Clip = new RectangleGeometry(new Rect(0, 0, 76, 50), 7, 7),
            IsHitTestVisible = false
        };
        Design.Use(view, Panel.BackgroundProperty, "Wash");
        Design.Use(view, LayoutScene.InkProperty, "Ink");
        Design.Use(view, LayoutScene.PaperProperty, "Ground");
        return Picture(label, view, selected, choose);
    }

    // These are tiny static illustrations. Draw each in one visual instead of
    // laying out every line and dot as a separate control on every keystroke.
    private sealed class LayoutScene(bool top, bool icons, bool right) : Canvas
    {
        internal static readonly DependencyProperty InkProperty = DependencyProperty.Register(
            "Ink", typeof(Brush), typeof(LayoutScene), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
        internal static readonly DependencyProperty PaperProperty = DependencyProperty.Register(
            "Paper", typeof(Brush), typeof(LayoutScene), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var ink = (Brush)GetValue(InkProperty);
            void Draw(double x, double y, double width, double height, double opacity, double? radius = null, bool paper = false)
            {
                var r = radius ?? height / 2;
                if (opacity < 1) dc.PushOpacity(opacity);
                dc.DrawRoundedRectangle(paper ? (Brush)GetValue(PaperProperty) : ink, null, new Rect(x, y, width, height), r, r);
                if (opacity < 1) dc.Pop();
            }
            if (top || !right || icons)
                for (var i = 0; i < 3; i++)
                    Draw(icons ? 7.5 : 5 + i * 4.5, icons ? 5 + i * 4.5 : top ? 5.5 : 5, 3, 3, .25);
            for (var i = 0; i < 3; i++)
            {
                var opacity = i == 0 ? .55 : .22;
                if (top) Draw(20 + 17 * i, 5, i == 2 ? 10 : 14, 4, opacity);
                else if (icons) Draw(6, 21 + i * 9, 6, 6, opacity, radius: 1.5);
                else Draw(right ? 54 : 6, 11 + i * 6.5, i == 2 ? 12 : 16, 3.5, opacity);
            }
            var x = top ? 5 : icons ? 17 : right ? 5 : 27;
            var y = top ? 13 : 5;
            Draw(x, y, top ? 66 : icons ? 54 : 44, top ? 32 : 40, 1, radius: 3, paper: true);
            Draw(x + 5, y + 5, 22, 3, .18);
            Draw(x + 5, y + 10.5, 30, 2.5, .10);
            Draw(x + 5, y + 15.5, 26, 2.5, .10);
        }
    }

    private static Button PagePreview(string label, bool card, bool selected, Action choose)
    {
        var view = Miniature();
        Design.Use(view, Panel.BackgroundProperty, card ? "Wash" : "Ground");
        for (var i = 0; i < 3; i++)
            Mark(view, 5, (card ? 13 : 8) + i * 6.5, i == 2 ? 11 : 15, 3.5, i == 0 ? .55 : .22);
        if (!card)
            Design.Use(Mark(view, 22, 0, 1, 50, 1, radius: 0), Border.BackgroundProperty, "Hairline");
        else
        {
            var page = Mark(view, 26, 5, 45, 40, 1, radius: 4);
            Design.Use(page, Border.BackgroundProperty, "Ground");
            if (!SystemParameters.HighContrast)
                page.Effect = new System.Windows.Media.Effects.DropShadowEffect
                    { BlurRadius = 3, Direction = 270, ShadowDepth = .5, Opacity = .12 };
        }
        return Picture(label, view, selected, choose);
    }

    private static Button Picture(string label, Canvas scene, bool selected, Action choose)
    {
        var edge = new Border { CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1) };
        Design.Use(edge, Border.BorderBrushProperty, "Hairline");
        var ring = new Border
        {
            Width = 82, Height = 56, Padding = new Thickness(1), BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(9.5), Child = new Grid { Children = { scene, edge } }
        };
        AutomationProperties.SetAutomationId(ring, "PictureRing");
        if (selected) Design.Use(ring, Border.BorderBrushProperty, "Ink");
        var title = Design.Text(label, selected ? "Ink" : "Muted", 11.5);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.Margin = new Thickness(0, 6, 0, 0);
        if (selected) title.FontWeight = FontWeights.Medium;
        var button = Design.Button(new StackPanel { Children = { ring, title } }, label, choose);
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 12, 3);
        AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
        return button;
    }

    private void Heading(string text)
    {
        pendingSection = null;
        sectionTitle = null;
        var label = Design.Text(text, "Ink", 13);
        label.Tag = Standalone;
        label.Margin = new Thickness(2, rows.Count == 0 ? 0 : 14, 0, 7);
        label.FontWeight = FontWeights.SemiBold;
        rows.Add(label);
    }

    private void AddAboutHeader()
    {
        var logo = new Image { Source = IconSource.Window(), Width = 34, Height = 34, Margin = new Thickness(0, 0, 14, 0) };
        var name = Design.Text("Search", "Ink", 15);
        name.FontWeight = FontWeights.SemiBold;
        var version = Design.Text($"by Office Commun · version {WindowsUpdater.RunningVersion}", "Muted", 12);
        version.Margin = new Thickness(0, 3, 0, 0);
        rows.Add(new DockPanel { Tag = Standalone, Children = { logo, new StackPanel { Children = { name, version } } } });
    }

    private Grid ScreenshotFolderRow()
    {
        var folder = app.ScreenshotDownloadsFolder(Prefs.ScreenshotFolder);
        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        choices.Children.Add(Design.ActionPill("Change…", "Change Screenshots folder", () =>
        {
            if (app.IsTest) return;
            var picker = new OpenFolderDialog { Title = "Screenshots folder", InitialDirectory = folder };
            if (picker.ShowDialog(browser) != true) return;
            Prefs.ScreenshotFolder = picker.FolderName;
            Changed();
            Render();
        }));
        if (!string.IsNullOrEmpty(Prefs.ScreenshotFolder))
            choices.Children.Add(Design.ActionPill("Reset", "Use the Windows Screenshots folder", () =>
            {
                Prefs.ScreenshotFolder = "";
                Changed();
                Render();
            }));
        if (choices.Children.Count > 1) ((Button)choices.Children[1]).Margin = new Thickness(8, 0, 0, 0);
        var status = Design.Text("", "Muted", 11.5);
        status.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(status, "ScreenshotFolderStatus");
        void RefreshStatus()
        {
            status.Text = app.ScreenshotWatchError ?? "";
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        status.Loaded += (_, _) => { app.ScreenshotWatchStatusChanged += RefreshStatus; RefreshStatus(); };
        status.Unloaded += (_, _) => app.ScreenshotWatchStatusChanged -= RefreshStatus;
        RefreshStatus();
        return BuildRow("Screenshots folder", choices, false, false, folder, null, null, status);
    }

    private FrameworkElement FolderSyncControl()
    {
        var sync = app.FolderSync;
        var panel = new StackPanel { MaxWidth = 235 };
        AutomationProperties.SetAutomationId(panel, "sync");
        var detail = Design.Text("", "Muted", 12);
        detail.TextWrapping = TextWrapping.Wrap;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(detail);
        panel.Children.Add(actions);
        void Offer(string label, Func<Task<bool>> action)
        {
            var button = Design.ActionPill(label, label, async () =>
            {
                actions.IsEnabled = false;
                try { await action(); }
                finally { actions.IsEnabled = true; RefreshStatus(); }
            });
            button.Margin = new Thickness(3, 2, 0, 2);
            actions.Children.Add(button);
        }
        void RefreshStatus()
        {
            detail.Text = sync.Summary;
            detail.Visibility = detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            actions.Children.Clear();
            Offer(sync.Enabled ? "Change folder…" : "Choose folder…", () => sync.ChooseFolderAsync(browser));
            if (!sync.Enabled) return;
            Offer("Sync now", sync.SyncNowAsync);
            Offer("Stop syncing", sync.DisableAsync);
        }
        panel.Loaded += (_, _) => { sync.Changed += RefreshStatus; RefreshStatus(); };
        panel.Unloaded += (_, _) => sync.Changed -= RefreshStatus;
        RefreshStatus();
        return panel;
    }

    private void AddExplanation(DockPanel heading, StackPanel labels, string title, string more)
    {
        TextBlock? explanation = null;
        var info = new Button
        {
            Template = Design.FilledPill.Value, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
            Tag = new CornerRadius(7), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = more, Width = 14, Height = 16, Margin = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(0), Opacity = SystemParameters.HighContrast ? 1 : .8
        };
        AutomationProperties.SetName(info, "More about " + title);
        info.Click += (_, _) => ToggleHelp();
        DockPanel.SetDock(info, Dock.Right);
        heading.Children.Add(info);
        ShowHelp(expandedHelp.Contains(title));

        void ToggleHelp()
        {
            var show = expandedHelp.Add(title);
            if (!show) expandedHelp.Remove(title);
            ShowHelp(show, animate: Design.MotionAllowed && info.IsVisible);
        }

        void ShowHelp(bool show, bool animate = false)
        {
            info.Content = Symbols.Draw(show ? "info.circle.fill" : "info.circle", "Muted", 10.5);
            AutomationProperties.SetItemStatus(info, show ? "Expanded" : "Collapsed");
            if (explanation == null)
            {
                if (!show) return;
                explanation = Design.Text(more, "Muted", 11.5);
                explanation.TextWrapping = TextWrapping.Wrap;
                explanation.TextTrimming = TextTrimming.None;
                explanation.Margin = new Thickness(0, 5, 0, 0);
                AutomationProperties.SetAutomationId(explanation, "SettingExplanation");
            }
            var attached = explanation.Parent == labels;
            var from = attached ? explanation.Opacity : 0;
            explanation.BeginAnimation(OpacityProperty, null);
            if (show && !attached) labels.Children.Add(explanation);
            if (!animate)
            {
                if (!show && attached) labels.Children.Remove(explanation);
                return;
            }
            var fade = QuickFade(from, show ? 1 : 0);
            if (!show) fade.Completed += (_, _) =>
            {
                if (!expandedHelp.Contains(title)) labels.Children.Remove(explanation);
            };
            explanation.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void Row(string title, FrameworkElement control, bool wide = false, bool primary = false, string? subrow = null,
        (string Symbol, string? Detail)? presentation = null, string? help = null, FrameworkElement? below = null)
    {
        AddRow(title, () => BuildRow(title, control, wide, primary, subrow, presentation, help, below));
    }

    private void RowFrom(string title, Func<FrameworkElement> control, string? requirement = null, bool wide = false) =>
        AddRow(title, () => BuildRow(title, control(), wide, false, null,
            requirement == null ? null : (RowPresentation(title).Symbol, requirement), null));

    private void AddRow(string title, Func<Grid> create)
    {
        if (sectionTitle == null) Section("", sectionIcon);
        BeginSection();
        if (deferRows) rows.Add(new SettingsPart(Title: title, Create: create));
        else rows.Add(create());
    }

    private Grid BuildRow(string title, FrameworkElement control, bool wide, bool primary, string? subrow,
        (string Symbol, string? Detail)? presentation, string? help, FrameworkElement? below = null)
    {
        var row = new Grid();
        AutomationProperties.SetAutomationId(row, "SettingsRow");
        AutomationProperties.SetName(row, title);
        var (symbol, detail) = presentation ?? RowPresentation(title);
        // Preserve the local presentation for Windows-only settings and for
        // controls with no corresponding symbol in the release index.
        var releaseIcon = ReleaseRow(title).Icon;
        if (Symbols.HasShape(releaseIcon)) symbol = releaseIcon;
        if (subrow != null) detail = subrow;
        var layout = new Grid { Margin = new Thickness(13, 10, 13, 10) };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.Children.Add(layout);
        var plate = new Border
        {
            Child = Symbols.Draw(symbol, "Ink", 12), Width = 26, Height = 26, CornerRadius = new CornerRadius(7),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center
        };
        if (!SystemParameters.HighContrast) plate.Child.Opacity = .78;
        AutomationProperties.SetAutomationId(plate, "SettingsRowIcon");
        Design.Use(plate, Border.BackgroundProperty, "SettingsIcon");
        if (subrow == null) layout.Children.Add(plate);
        if (control is Button button)
        {
            button.MinHeight = 24;
            button.MaxWidth = Math.Min(217, button.MaxWidth);
            if (button.Tag is not CornerRadius { TopLeft: 7 } && button.Content is TextBlock or string)
                Design.StyleActionPill(button, primary);
        }
        control.VerticalAlignment = VerticalAlignment.Center;
        var textAndControl = new Grid();
        textAndControl.ColumnDefinitions.Add(new ColumnDefinition());
        textAndControl.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(textAndControl, 1);
        layout.Children.Add(textAndControl);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var label = Design.Text(title, "Ink", 13);
        label.TextWrapping = TextWrapping.Wrap;
        var heading = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left };
        labels.Children.Add(heading);
        if (detail != null)
        {
            var summary = Design.Text(detail, "Muted", 11.5);
            summary.TextWrapping = TextWrapping.Wrap;
            // Keep the compact two-line summary. The full text remains available at narrow widths.
            summary.LineHeight = Math.Ceiling(summary.FontFamily.LineSpacing * summary.FontSize);
            summary.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            summary.MaxHeight = 2 * summary.LineHeight;
            summary.ToolTip = detail;
            summary.Margin = new Thickness(0, 2, 0, 0);
            labels.Children.Add(summary);
        }
        if (subrow == null && control.IsEnabled && (help ?? Explanation(title)) is { } more)
            AddExplanation(heading, labels, title, more);
        heading.Children.Add(label);
        if (wide)
        {
            control.Margin = new Thickness(0, 10, 0, 0);
            Grid.SetRow(control, 1);
            Grid.SetColumn(control, 1);
            layout.Children.Add(control);
        }
        else
        {
            control.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(control, 1);
            textAndControl.Children.Add(control);
            // At a narrow width, controls with longer captions go below the words.
            if (control is not CheckBox)
            {
                textAndControl.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                textAndControl.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                textAndControl.SizeChanged += (_, e) =>
                {
                    if (!e.WidthChanged) return;
                    var stacked = e.NewSize.Width < (control is Button ? 310 : 365);
                    Grid.SetRow(control, stacked ? 1 : 0);
                    Grid.SetColumn(control, stacked ? 0 : 1);
                    Grid.SetColumnSpan(control, stacked ? 2 : 1);
                    control.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
                    control.Margin = stacked ? new Thickness(0, 6, 0, 0) : new Thickness(12, 0, 0, 0);
                };
            }
        }
        textAndControl.Children.Add(labels);
        Design.ConnectSwitchRow(below == null ? row : textAndControl, control);
        if (below != null)
        {
            below.Margin = new Thickness(0, 8, 0, 0);
            Grid.SetRow(below, 1);
            Grid.SetColumn(below, 1);
            layout.Children.Add(below);
        }
        if (!control.IsEnabled && !SystemParameters.HighContrast) plate.Opacity = labels.Opacity = .5;
        return row;
    }

    // A preference change rebuilds the settings rows synchronously. Carry
    // the previous segment through that render so the new thumb can slide.
    private (string Name, int Index)? changingSegment;

    private Border SettingSegments(string name, string first, string second, bool right, Action<bool> choose) =>
        SettingSegments(name, [first, second], right ? 1 : 0, index => choose(index == 1));

    private Border SettingSegments(string name, IReadOnlyList<string> options, int selected, Action<int> choose) =>
        Design.Segmented(name, options, selected, index =>
        {
            changingSegment = (name, selected);
            selected = index;
            try { choose(index); }
            finally { changingSegment = null; }
        }, changingSegment is { } previous && previous.Name == name ? previous.Index : null);

    private void Changed()
    {
        ApplySettingsTheme();
        app.PreferencesChanged();
        message.Text = "Saved";
    }

    private static class ChoiceLabels<T> where T : struct, Enum
    {
        internal static readonly T[] Values = Enum.GetValues<T>();
        internal static readonly string Words = string.Join(" ", Values.Select(Label));
    }

    private static string Label<T>(T value) => value switch
    {
        SpotifyRowStyle.AlbumArt => "Album art",
        AutoplayChoice.All => "Allow All Auto-Play", AutoplayChoice.Muted => "Stop Media with Sound",
        FloatStyle.Search => "Search’s window", FloatStyle.System => "Picture in picture",
        AutoplayChoice.Never => "Never Auto-Play",
        TabLayout.AcrossTop => "Across the top", TabLayout.Sidebar => "Down the side",
        SidebarState.Icons => "Icons only", SidebarState.Hidden => "Hidden", SidebarState.Full => "Full",
        WindowAction.MinimizeToTray => "Hide to notification area", WindowAction.Close => "Close window",
        NewTabPlacement.End => "At the end", NewTabPlacement.BesideCurrent => "Beside the current tab",
        NewTabPlacement.Top => "At the top",
        StartupMode.ContinueLast => "Continue where you left off",
        StartupMode.NewTab => "Open a New Tab page",
        DownloadsOpening.Tab => "In a tab", DownloadsOpening.Floating => "Floating by the button",
        DownloadsOpening.SidePanel => "In the side panel",
        Webmail provider => provider.Title(),
        TabKeyPins.All => "All pinned tabs", TabKeyPins.Squares => "Pinned squares only", TabKeyPins.None => "No pinned tabs",
        _ => value?.ToString() ?? ""
    };

    private bool SetNumber(string text, double minimum, double maximum, Action<double> set)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value) || value < minimum || value > maximum)
        {
            message.Text = $"Enter a number between {minimum} and {maximum}.";
            return false;
        }
        set(value);
        return true;
    }

    private FrameworkElement DestinationControl(bool perSpace)
    {
        var path = perSpace ? Prefs.SpaceDownloadFolders?.GetValueOrDefault(browser.ActiveProfileSpace.Id)
            : Prefs.ProfileDownloadFolders?.GetValueOrDefault(browser.CurrentProfile);
        var label = perSpace ? "Space download folder" : "Profile download folder";
        var value = string.IsNullOrEmpty(path) ? (perSpace ? "Same as profile" : "Same as Settings") : path;
        var content = Design.Text(value, "Ink", 12);
        content.MaxWidth = 210;
        var button = SearchPicker.MenuButton(label, content, () =>
        {
            var options = new List<(string, Action?)> { ("Choose folder…", () => Choose(false)) };
            if (!string.IsNullOrEmpty(path))
                options.Add((perSpace ? "Same as profile" : "Same as Settings", () => Choose(true)));
            return Design.Menu(options);
        });
        if (!string.IsNullOrEmpty(path)) button.ToolTip = path;
        return button;
        void Choose(bool reset)
        {
            if (app.Fetches.SetDestination(browser, perSpace, reset)) Render();
        }
    }

    private void ChooseDownloads()
    {
        using var picker = new Forms.FolderBrowserDialog
        { Description = "Download folder", SelectedPath = Prefs.DownloadFolder.Length == 0 ? WindowsFolders.Downloads : Prefs.DownloadFolder };
        if (picker.ShowDialog() != Forms.DialogResult.OK) return;
        Prefs.DownloadFolder = picker.SelectedPath;
        Changed();
        Render();
    }

    private void OpenDefaultApps(bool mail)
    {
        try
        {
            if (mail) DefaultBrowser.OpenMailPicker();
            else DefaultBrowser.OpenPicker();
            if (!app.IsTest)
                message.Text = mail ? "Choose Search for MAILTO in Windows Default apps." :
                    "Choose Search for web links in Windows Default apps.";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or
                                      InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            message.Text = error.Message;
        }
    }

    private void ImportSettings()
    {
        var picker = new OpenFileDialog { Filter = "Search settings JSON|*.json", Title = "Import Search settings" };
        if (picker.ShowDialog(browser) != true) return;
        try
        {
            var transfer = SettingsTransfer.ReadFile(picker.FileName);
            if (!browser.ApplyImportedSettings(transfer, browser, () => !browser.IsClosed)) return;
            Render();
            message.Text = "Settings imported.";
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            message.Text = error.Message;
        }
    }

    private void ExportSettings()
    {
        try
        {
            if (browser.ExportSettingsFile(browser)) message.Text = "Settings exported.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            message.Text = error.Message;
        }
    }

    private void EditSiteSearch(string? existing = null)
    {
        var saved = browser.Library.SiteSearches;
        if (browser.AskText("Site shortcut keyword", existing ?? "")?.Trim() is not { } keyword) return;
        var title = existing == null ? "Search URL with %s" : "Search URL with %s (clear to remove)";
        if (browser.AskText(title, existing == null ? "" : saved[existing])?.Trim() is not { } template) return;
        if (template.Length == 0 && existing != null) saved.Remove(existing);
        else
        {
            if (Keyword.Problem(keyword, template, saved.Where(item => item.Key != existing)) is { } problem)
            {
                message.Text = problem;
                return;
            }
            if (existing != null) saved.Remove(existing);
            saved[keyword] = Keyword.Address(template);
        }
        Changed();
        Render();
    }

    private async Task ClearCache()
    {
        if (!Confirm("Clear cached files for the current browser profile?")) return;
        try
        {
            await browser.ClearBrowsingCacheAsync();
            message.Text = "Cached files cleared.";
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotImplementedException)
        {
            message.Text = error.Message;
        }
    }

    private async Task ClearPasswords()
    {
        var logicalProfile = browser.CurrentProfile;
        if (browser.PrivateWindow || !Confirm("Clear saved passwords for the current browser profile?")) return;
        try
        {
            if (await browser.BrowserProfile() is not { } profile) { message.Text = "Open a regular tab to manage its profile."; return; }
            if (browser.CurrentProfile != logicalProfile || profile.IsInPrivateModeEnabled) return;
            await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.PasswordAutosave);
            message.Text = browser.ClearSearchLogins(logicalProfile)
                ? "Saved passwords cleared." : "Windows logins cleared. Search couldn't clear its own saved logins.";
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { message.Text = error.Message; }
    }

    private async Task ClearData()
    {
        if (!Confirm("Clear site data and cache for the current browser profile? You may be signed out.")) return;
        try { await browser.ClearSiteData(); message.Text = "Site data and cache cleared."; }
        catch (Exception error) when (error is InvalidOperationException or COMException) { message.Text = error.Message; }
    }

    private async Task ResetPermissions()
    {
        if (!Confirm("Reset site permissions for the current browser profile?")) return;
        try { await browser.ClearPermissions(); Render(); message.Text = "Site permissions reset."; }
        catch (Exception error) when (error is InvalidOperationException or COMException) { message.Text = error.Message; }
    }

    private bool Confirm(string question) => MessageBox.Show(browser, question, "Search",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void AddPersonalExtensions()
    {
        var title = "Install from " + app.PersonalProfileName;
        var choices = new StackPanel();
        var list = new Expander { Header = title, Content = choices };
        AutomationProperties.SetAutomationId(list, "InstallExtensionsFromPersonal");
        var target = browser.CurrentExtensions;
        bool StillHere() => list.IsVisible && list.IsExpanded && browser.CurrentExtensions == target;
        list.Expanded += async (_, _) =>
        {
            try
            {
                if (await browser.BrowserProfile() is not { } profile || !StillHere()) return;
                var installed = (await profile.GetBrowserExtensionsAsync()).Select(extension => extension.Id).ToHashSet();
                if (!StillHere()) return;
                choices.Children.Clear();
                foreach (var source in browser.PersonalExtensions().OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    if (installed.Contains(source.Id))
                    {
                        if (browser.PersonalExtensionLinked(source) is not { } linked) continue;
                        var verb = linked ? "Unlink" : "Link";
                        var change = Design.ActionPill(linked ? verb : verb + "…", verb + " " + source.Name, () =>
                        {
                            if (browser.ChangePersonalExtensionLink(source, !linked, StillHere, Confirm)) Render();
                        });
                        choices.Children.Add(LabeledSettingLine(source.Name, change));
                        continue;
                    }
                    var add = Design.ActionPill("Install…", "Install " + source.Name, () => _ = Install(source));
                    choices.Children.Add(LabeledSettingLine(source.Name, add));
                }
                if (choices.Children.Count == 0)
                    choices.Children.Add(Design.Text($"No new extensions to install from {app.PersonalProfileName}.", "Muted", 12));
            }
            catch (Exception error) when (error is InvalidOperationException or COMException)
            {
                if (StillHere()) message.Text = error.Message;
            }
        };
        Row(title, list, wide: true, presentation: ("puzzlepiece.extension",
            "Linked copies share toolbar pin changes and update notices. Unlink to keep a copy independent. Data and permissions stay separate."));

        async Task Install(BrowserWindow.PersonalExtension source)
        {
            choices.IsEnabled = false;
            try
            {
                if (await browser.InstallFromPersonal(source, StillHere, Confirm, text => message.Text = text) && StillHere())
                {
                    Render();
                    message.Text = source.Name + " installed.";
                }
            }
            finally { choices.IsEnabled = true; }
        }
    }

    private void AddStoreCard()
    {
        Section("", "puzzlepiece.extension");
        BeginSection();
        if (deferRows) rows.Add(new SettingsPart(Create: StoreCard));
        else rows.Add(StoreCard());
    }

    private FrameworkElement StoreCard()
    {
        var body = new StackPanel { Margin = new Thickness(14) };
        var head = new DockPanel();
        var store = Design.ActionPill("Open the Store", "Open the Store", browser.OpenExtensionStore);
        DockPanel.SetDock(store, Dock.Right);
        head.Children.Add(store);
        var title = Design.Text("Add from the Chrome Web Store");
        title.TextWrapping = TextWrapping.Wrap;
        title.Margin = new Thickness(0, 0, 8, 0);
        head.Children.Add(title);
        body.Children.Add(head);

        const string hint = "Paste a link to an extension, or its id";
        var line = new DockPanel { Margin = new Thickness(0, 10, 0, 10) };
        var field = Design.Entry(hint);
        field.FontSize = 12.5;
        field.MinHeight = 0;
        field.Padding = new Thickness(0);
        field.Background = Brushes.Transparent;
        field.BorderThickness = new Thickness(0);
        var placeholder = Design.Placeholder(field, hint);
        placeholder.Opacity = .8;
        var entry = new Border
        {
            Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(9),
            Child = new Grid { Children = { field, placeholder } }
        };
        Design.Use(entry, Border.BackgroundProperty, "Wash");
        var add = new Button { Content = Design.Text("Add") };
        AutomationProperties.SetName(add, "Add extension from link");
        Design.StyleActionPill(add, filled: true);
        var busy = new Grid { Width = 12, Height = 12, Visibility = Visibility.Collapsed };
        var action = new Grid { Margin = new Thickness(8, 0, 0, 0), Children = { add, busy } };
        DockPanel.SetDock(action, Dock.Right);
        line.Children.Add(action);
        line.Children.Add(entry);
        body.Children.Add(line);
        const string guidance = "Or find it in the store and press Add to Search on its page.";
        var note = Design.Text(guidance, "Muted", 11.5);
        note.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(note, AutomationLiveSetting.Polite);
        body.Children.Add(note);
        add.Click += (_, _) => _ = Add();
        field.TextChanged += (_, _) => { note.Text = guidance; Update(); };
        field.PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            if (!args.IsRepeat && add.IsEnabled) _ = Add();
        };
        Update();
        return body;

        void Update()
        {
            add.IsEnabled = !field.IsReadOnly && ChromeExtensionPackage.StoreId(field.Text) != null;
        }

        async Task Add()
        {
            if (!add.IsEnabled || !body.IsVisible) return;
            field.IsReadOnly = true;
            Update();
            add.Visibility = Visibility.Hidden;
            busy.Children.Add(new Viewbox { Child = Design.LoadingRing(Prefs) });
            busy.Visibility = Visibility.Visible;
            try
            {
                if (await browser.InstallStoreLink(field.Text, () => body.IsVisible, text => note.Text = text))
                {
                    if (body.IsVisible) Render();
                }
                else if (note.Text == ExtensionStore.Downloading) note.Text = guidance;
            }
            catch (Exception error) when (error is InvalidOperationException or COMException)
            { note.Text = error.Message; }
            finally
            {
                field.IsReadOnly = false;
                busy.Visibility = Visibility.Collapsed;
                busy.Children.Clear();
                add.Visibility = Visibility.Visible;
                Update();
            }
        }
    }

    private void LoadSettingContent(FrameworkElement host, Func<Task> load)
    {
        host.Loaded += Start;
        void Start(object sender, RoutedEventArgs args)
        {
            host.Loaded -= Start;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, async () =>
            {
                if (host.IsLoaded && host.IsDescendantOf(contentRows) && !browser.IsClosed)
                    await load();
            });
        }
    }

    private async Task FillExtensions(StackPanel host, ExtensionCatalog library)
    {
        try
        {
            if (!browser.ExtensionsAvailable) return;
            var profile = await browser.BrowserProfile();
            if (profile is not { IsInPrivateModeEnabled: false } || !host.IsDescendantOf(contentRows) ||
                !browser.ExtensionsAvailable || browser.CurrentExtensions != library) return;
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!host.IsDescendantOf(contentRows) || !browser.ExtensionsAvailable || browser.CurrentExtensions != library) return;
            host.Children.Clear();
            if (installed.Count == 0)
            {
                var empty = Design.Text("No extensions yet.", "Muted");
                empty.Margin = new Thickness(14);
                host.Children.Add(empty);
            }
            foreach (var extension in installed)
            {
                if (host.Children.Count > 0)
                {
                    var divider = Design.Line();
                    divider.Margin = new Thickness(0);
                    host.Children.Add(divider);
                }
                host.Children.Add(InstalledExtension(host, library, extension));
            }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { message.Text = error.Message; }
    }

    private async Task RemoveExtension(CoreWebView2BrowserExtension extension, StackPanel host, ExtensionCatalog library)
    {
        try
        {
            if (!browser.ExtensionsAvailable || browser.CurrentExtensions != library) return;
            if (!Confirm($"Remove {extension.Name}?") || !browser.ExtensionsAvailable || browser.CurrentExtensions != library) return;
            await app.RemoveProfileExtension(extension, library);
            await FillExtensions(host, library);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or IOException or UnauthorizedAccessException)
        { message.Text = error.Message; }
    }

    private string ExtensionsDirectory => Path.Combine(app.DataPath, "Extensions");

    private async Task LoadExtension()
    {
        if (!browser.ExtensionsAvailable) return;
        var library = browser.CurrentExtensions;
        var section = current;
        using var dialog = new Forms.FolderBrowserDialog { Description = "Choose the extension folder containing manifest.json" };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        if (!File.Exists(Path.Combine(dialog.SelectedPath, "manifest.json")))
        { message.Text = "Choose a folder containing manifest.json."; return; }
        try
        {
            bool Current() => IsVisible && browser.CurrentExtensions == library && current == section;
            if (await browser.InstallUnpacked(dialog.SelectedPath, Current, Confirm, text => message.Text = text) && Current())
                Render();
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or InvalidDataException or
            IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        { message.Text = error.Message; }
    }
}
