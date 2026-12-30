using System.Windows.Automation;
using System.Windows.Data;

namespace Search.Windows;

internal sealed partial class App
{
    internal void RefreshHomeWindows(string profile)
    {
        foreach (var window in windows.Where(window => !window.IsClosed && window.CurrentProfile == profile))
            window.UpdateHomeSites();
    }
}

internal sealed partial class BrowserWindow
{
    private static readonly Lazy<ControlTemplate> HomeFieldTemplate = new(() =>
        Design.ButtonTemplate(false, hoverWash: false, pressWash: false));

    private static readonly Thickness AddressTextPadding = new(2, 0, 4, 0);
    private static Thickness AddressFieldPadding(double scale) => new(18 * scale, 0, 18 * scale, 0);
    private double HomeSiteGap => Prefs.HomeTiles ? 14 : 10;

    private static void SetHomeLabel(TextBlock label, string draft)
    {
        label.Text = draft.Length > 0 ? draft : "Enter a web address";
        Design.Use(label, TextBlock.ForegroundProperty, draft.Length > 0 ? "Ink" : "AddressHint");
        label.Margin = new Thickness(AddressTextPadding.Left + (draft.Length > 0 ? 2 : Design.PlaceholderInset),
            0, AddressTextPadding.Right, 0);
    }

    private sealed class SitesPanel(Tab tab, TextBox? field, FrameworkElement surface) : StackPanel
    {
        internal Tab Tab { get; set; } = tab;
        internal FrameworkElement Surface { get; } = surface;
        internal TextBox? Field { get; } = field;
        internal List<Button> Stops { get; } = [];
        internal bool Editing { get; set; }
    }

    // Rebuilding a pane can briefly leave focus on its container. Recheck
    // after layout so a real handoff to a tile, editor or menu always wins.
    private void RecoverHomeKeys(object sender, KeyboardFocusChangedEventArgs args)
    {
        if (address != sender || args.NewFocus is not (null or BrowserWindow or Panel or Decorator) ||
            Mouse.LeftButton == MouseButtonState.Pressed || Keyboard.IsKeyDown(Key.Tab)) return;
        var tab = Active;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (closed || !IsActive || Active != tab || tab?.Url != Address.Blank || sender != address ||
                address is not { IsVisible: true } field || field.ContextMenu?.IsOpen == true ||
                Keyboard.FocusedElement != args.NewFocus || app.GlobalField != null || spaceCreation != null) return;
            field.Focus();
        });
    }

    internal bool KeepsHomeKeys => Active?.Url == Address.Blank && ActivePage == null && FloatingAddressVisible &&
        !launching && !switchMode && peek == null && !Keyboard.IsKeyDown(Key.Tab) &&
        Mouse.LeftButton != MouseButtonState.Pressed;

    // Escape, clicking the wallpaper, or closing another tab can leave Home
    // without an editor. Use unhandled, composed text so the first character
    // survives the handoff and keyboard shortcuts and other editors keep priority.
    private void TypeInHomeField(object sender, TextCompositionEventArgs args)
    {
        if (Active is not { Url: Address.Blank } tab || args.OriginalSource is not (BrowserWindow or Button) ||
            args.Text.Length == 0 || args.Text.Any(char.IsControl) || closed || Welcoming || peek != null ||
            spreadSurface != null || spaceCreation != null || homeSiteEditor != null || switchMode ||
            paneBorders.FirstOrDefault(pane => Equals(pane.Tag, tab.Id))?.Child is not Grid { Tag: Button, IsVisible: true })
            return;
        if (address == null)
        {
            if (overlay.IsVisible) return;
            FocusAddress(true);
        }
        if (address is not { } field) return;
        field.AppendText(args.Text);
        field.CaretIndex = field.Text.Length;
        field.Focus();
        args.Handled = true;
    }

    // Keep at most one plain, empty Home between visits to a web page.
    // A chrome rebuild or bookmark change invalidates its captured UI state.
    private (Grid View, Guid Tab)? spareHome;

    private bool CanKeepHome(Grid view) =>
        !PrivateWindow && !Prefs.FieldOnWindow && CurrentTheme == HomeTheme.Off &&
        !view.IsKeyboardFocusWithin && !view.IsMouseCaptureWithin &&
        view.Tag is Button { Visibility: Visibility.Visible } &&
        view.Children.OfType<SitesPanel>().FirstOrDefault() is
            { Editing: false, Tab: { Private: false, Url: Address.Blank, Draft.Length: 0 } } sites &&
        (sites.Children.Count == 0 || sites.Children.Count == 1 && sites.Children[0] is Button);

    // Only on a same-column selection or insertion. Settings, themes, profile
    // changes and splits still build a new surface. Keep the existing layout
    // and tile controls when moving between two empty, ordinary drafts.
    private bool RebindHome(Grid home, Guid old, Tab next)
    {
        if (next.Private || next.Draft.Length != 0 || FloatingAddressVisible || home.IsKeyboardFocusWithin ||
            home.IsMouseCaptureWithin || home.Tag is not Button { Visibility: Visibility.Visible } ||
            home.Children.OfType<SitesPanel>().FirstOrDefault() is not { Editing: false } sites ||
            sites.Tab.Id != old || sites.Tab.Private || sites.Tab.Url != Address.Blank ||
            sites.Tab.Draft.Length != 0) return false;
        sites.Tab = next;
        return true;
    }

    private FrameworkElement MakeHome(Tab tab)
    {
        var home = new Grid { ClipToBounds = true, Cursor = Cursors.Arrow };
        var wall = HomeWall();
        if (HomeCoversChrome(wall != null)) home.Background = Brushes.Transparent;
        else
        {
            Design.Use(home, Panel.BackgroundProperty, "Ground");
            if (wall != null) home.Children.Add(new Border { Background = wall, IsHitTestVisible = false });
        }
        var high = Prefs.NewTabFieldHigh && browser.Space.Panes.Count == 1;
        var tuning = wall == null || high ? null : Prefs.HomeTuning;
        var label = Design.Text("", "Ink", Omnibox.FieldFontSize * (tuning?.Scale ?? 1));
        SetHomeLabel(label, tab.Draft);
        SitesPanel sites = null!;
        var resting = Design.Button(label, "New tab field", () => { Select(sites.Tab, focus: false); FocusAddress(true); }, "Ground");
        resting.Template = HomeFieldTemplate.Value;
        resting.Cursor = Cursors.IBeam;
        Design.Use(resting, Control.BorderBrushProperty, "FieldEdge");
        AddressMotion.FormatText(resting);
        resting.HorizontalAlignment = HorizontalAlignment.Center;
        resting.HorizontalContentAlignment = HorizontalAlignment.Left;
        resting.VerticalAlignment = VerticalAlignment.Top;
        resting.Padding = AddressFieldPadding(tuning?.Scale ?? 1);
        resting.Tag = new CornerRadius(14 * (tuning?.Scale ?? 1));
        if (tuning != null) resting.Background = HomeFieldBrush(tuning.FieldClarity);
        home.Tag = resting;
        var hidden = tab == Active && FloatingAddressVisible;
        if (hidden) resting.Visibility = Visibility.Hidden;
        // Position all three layers together. The resting field never moves
        // independently of its shadow and glow, even with window centering.
        var layers = new Grid
        {
            HorizontalAlignment = resting.HorizontalAlignment, VerticalAlignment = resting.VerticalAlignment,
            IsHitTestVisible = false
        };
        layers.SetBinding(VisibilityProperty, new Binding(nameof(Visibility)) { Source = resting });
        if (!SystemParameters.HighContrast)
        {
            if (wall == null) layers.Children.Add(AddressMotion.FieldGlow(Prefs));
            var shadow = AddressMotion.FieldShadow(24, .06 * (1 - (tuning?.FieldClarity ?? 0)), 8);
            shadow.CornerRadius = (CornerRadius)resting.Tag;
            shadow.IsHitTestVisible = false;
            layers.Children.Add(shadow);
            AddressMotion.HoverField(resting, shadow: shadow);
        }
        home.Children.Add(layers);
        home.Children.Add(resting);

        sites = new SitesPanel(tab, null, resting)
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            ClipToBounds = true
        };
        home.Children.Add(sites);
        // The focused editor has its own interactive tiles. Its dismissal
        // populates the resting row from the latest bookmarks and draft.
        if (hidden) sites.Visibility = Visibility.Collapsed;
        else PopulateHomeSites(sites);
        home.SizeChanged += (_, _) =>
        {
            var field = HomeBackground.Field(home.ActualWidth, home.ActualHeight, tuning, high);
            layers.Width = resting.Width = sites.Width = field.Width;
            layers.Height = resting.Height = field.Height;
            layers.Margin = resting.Margin = new Thickness(0, field.Top, 0, 0);
            // WPF snaps the top and the height independently. Anchor the chips
            // to the same edge even when a themed field is 62.5 DIPs tall.
            var scale = VisualTreeHelper.GetDpi(home).DpiScaleY;
            var bottom = home.UseLayoutRounding
                ? (Math.Round(field.Top * scale) + Math.Round(field.Height * scale)) / scale
                : field.Bottom;
            var y = bottom + HomeSiteGap;
            sites.Margin = new Thickness(0, y, 0, 0);
            sites.MaxHeight = Math.Max(0, home.ActualHeight - y - 16);
        };
        if (Prefs.FieldOnWindow && browser.Space.Panes.Count == 1) home.LayoutUpdated += (_, _) =>
        {
            if (!home.IsDescendantOf(root) || !double.IsFinite(resting.Width)) return;
            var x = Prefs.FieldOnWindow && browser.Space.Panes.Count == 1
                ? Omnibox.WindowCentreOffset(root.ActualWidth, home.TranslatePoint(new Point(), root).X,
                    home.ActualWidth, resting.Width)
                : 0;
            if (layers.Margin.Left == x) return;
            layers.Margin = resting.Margin = new Thickness(x, layers.Margin.Top, -x, 0);
            sites.Margin = new Thickness(x, sites.Margin.Top, -x, 0);
        };
        return home;
    }

    private void InstallHomeSites(StackPanel stack, TextBox box)
    {
        if (switchMode || !addressFloating || addressSurface == null || Active is not { } tab ||
            tab.Url != Address.Blank && !(launching && Prefs.HomeTiles)) return;
        var sites = new SitesPanel(tab, box, addressSurface)
        {
            Margin = new Thickness(0, launching ? 12 : HomeSiteGap, 0, 0)
        };
        AutomationProperties.SetName(sites, "Sites");
        stack.Children.Add(sites);
        PopulateHomeSites(sites);
        // Keep the choices inside the editor overlay so a press on a row
        // does not first dismiss the editor and replace the pressed button.
        if (!launching && browser.Space.Panes.Count > 1 && SplitOpenTabs(tab) is { } choices)
        {
            choices.HorizontalAlignment = HorizontalAlignment.Stretch;
            choices.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(choices);
            void Place()
            {
                if (address != box || !choices.IsLoaded ||
                    paneBorders.FirstOrDefault(pane => Equals(pane.Tag, tab.Id)) is not { } pane) return;
                var top = choices.TranslatePoint(new Point(), pane).Y;
                choices.MaxHeight = Math.Max(0, pane.ActualHeight - top - 8);
            }
            void ShowChoices() => choices.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowChoices();
            void ResizeChoices(object? sender, SizeChangedEventArgs args) => Place();
            choices.Loaded += (_, _) =>
            {
                Place();
                stage.SizeChanged += ResizeChoices;
            };
            choices.Unloaded += (_, _) => stage.SizeChanged -= ResizeChoices;
            stack.SizeChanged += ResizeChoices;
            box.TextChanged += (_, _) => ShowChoices();
        }
        box.TextChanged += (_, _) =>
        {
            if (previewingOffer) return;
            if (box.Text.Length != 0) sites.Visibility = Visibility.Collapsed;
            else PopulateHomeSites(sites);
        };
    }

    private SitesPanel? FieldSites => addressStack?.Children.OfType<SitesPanel>().FirstOrDefault();

    private IEnumerable<SitesPanel> RestingSites() => paneBorders.Select(pane => pane.Child).OfType<Grid>()
        .SelectMany(grid => grid.Children.OfType<SitesPanel>());

    private void ShowRestingSites(Tab tab, bool show)
    {
        foreach (var sites in RestingSites().Where(panel => panel.Tab == tab))
        {
            if (show) PopulateHomeSites(sites);
            else sites.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshHomeSites()
    {
        Library.PruneTileIcons();
        app.RefreshHomeWindows(CurrentProfile);
    }

    internal void UpdateHomeSites()
    {
        spareHome = null;
        foreach (var sites in RestingSites().Append(FieldSites))
        {
            if (sites == null || sites.Editing) continue;
            if (sites.Field == null && sites.Tab == Active && FloatingAddressVisible)
                sites.Visibility = Visibility.Collapsed;
            else PopulateHomeSites(sites);
        }
    }

    private bool FocusHomeSite(Key key, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.None && !(key == Key.Tab && modifiers == Shift) ||
            addressOffers is not { } offers || addressDraft.Length != 0 ||
            FieldSites is not { IsVisible: true, Editing: false, Stops.Count: > 0 } sites) return false;
        var noPick = offers.SelectedIndex < 0 || launching && offers.SelectedIndex == 0;
        var index = key switch
        {
            Key.Tab => modifiers == Shift ? sites.Stops.Count - 1 : 0,
            Key.Down when offers.SelectedIndex == offers.Items.Count - 1 => 0,
            Key.Up or Key.Left when noPick => sites.Stops.Count - 1,
            Key.Right when noPick => 0,
            _ => -1
        };
        if (index < 0) return false;
        offers.SelectedIndex = -1;
        SetCompletion(null);
        ShowOfferPreview(null);
        sites.Stops[index].Focus();
        return true;
    }

    private void PopulateHomeSites(SitesPanel sites)
    {
        sites.Children.Clear();
        sites.Stops.Clear();
        sites.Editing = false;
        var tab = sites.Tab;
        var blank = tab.Url == Address.Blank;
        var typed = sites.Field == address && sites.Field != null ? addressDraft : sites.Field?.Text ?? tab.Draft;
        if (Prefs.HomeTiles && HomeTiles.Showing(true, blank, launching && sites.Field != null, false, typed))
            AddHomeTiles(sites);
        else if (!Prefs.HomeTiles && Prefs.HomeBookmarks && HomeGrid.ShowsSites(blank, typed))
            AddHomeGrid(sites);

        if (tab.Private && blank && typed.Length == 0)
        {
            var notice = Design.Text("Private tab", "Muted", 14);
            notice.HorizontalAlignment = HorizontalAlignment.Center;
            notice.Margin = new Thickness(0, 8, 0, 0);
            sites.Children.Add(notice);
        }
        sites.Visibility = sites.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AddHomeGrid(SitesPanel sites)
    {
        var pages = HomeGrid.Sites(Library);
        if (pages.Count == 0) return;
        var grid = new Grid { Height = HomeGrid.Height(pages.Count) };
        var overTheme = !SystemParameters.HighContrast && CurrentTheme != HomeTheme.Off;
        for (var index = 0; index < HomeGrid.Columns; index++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (var index = 0; index < pages.Count; index++)
        {
            var item = pages[index];
            var col = index % HomeGrid.Columns;
            if (col == 0)
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HomeGrid.RowHeight + (index == 0 ? 0 : HomeGrid.Gap)) });
            var button = Design.Button(Design.Text(item.Label, "Muted", 12), item.Label, () =>
            {
                if (sites.Tab != Active) Select(sites.Tab, focus: false);
                PickBookmark(item);
            });
            button.Padding = new Thickness(10, 0, 10, 0);
            button.Tag = new CornerRadius(14);
            button.Height = HomeGrid.RowHeight;
            button.Margin = new Thickness(col * 2, index < HomeGrid.Columns ? 0 : HomeGrid.Gap, (3 - col) * 2, 0);
            button.BorderThickness = new Thickness(1);
            Design.Use(button, Control.BorderBrushProperty, "Hairline");
            if (overTheme) button.Background = HomeFieldBrush(.15);
            Grid.SetRow(button, index / HomeGrid.Columns);
            Grid.SetColumn(button, col);
            grid.Children.Add(button);
        }
        sites.Children.Add(grid);
    }
}
