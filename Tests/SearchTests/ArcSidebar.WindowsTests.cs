using System.Reflection;
using System.Windows.Automation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseArcSidebar(App app, CancellationToken token)
    {
        Check(app.IsTest, "Arc sidebar visuals use a test profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.SidebarOnRight, prefs.Narrowed, prefs.ArcSidebar,
            prefs.ListPins, prefs.PinFolders, prefs.PinSize, prefs.PinColours, prefs.RoomyTabs, prefs.Look, prefs.UsesSpaces,
            prefs.SpaceButtons, prefs.SpaceDots, prefs.SpaceHeading, prefs.HideSidebarUntilHover, prefs.InstantMotion,
            prefs.HighContrastTabs, prefs.AlwaysShowAddress, prefs.NewTabPosition, prefs.HideNewTabButton);
        var savedFold = (prefs.FoldToIcons, prefs.IconsTurnedByFold);
        prefs.IconsTurnedByFold = false;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.SidebarWidth = 250;
        prefs.SidebarOnRight = prefs.Narrowed = prefs.RoomyTabs = prefs.PinColours = prefs.SpaceDots = prefs.HighContrastTabs =
            prefs.HideSidebarUntilHover = prefs.AlwaysShowAddress = prefs.HideNewTabButton = false;
        prefs.ArcSidebar = prefs.ListPins = prefs.PinFolders = prefs.UsesSpaces = prefs.SpaceButtons = prefs.SpaceHeading = prefs.InstantMotion = true;
        prefs.PinSize = PinSize.Compact;
        prefs.Look = Look.Light;
        prefs.NewTabPosition = NewTabPlacement.Top;

        Tab Page(string title) => new() { Name = title, Url = "http://127.0.0.1/" + Uri.EscapeDataString(title), Waiting = true };
        var pins = Enumerable.Range(1, 4).Select(index => Page("Favourite " + index)).ToArray();
        foreach (var pin in pins) pin.SetPin(true);
        var folder = new TabGroup { Name = "Folder", PinFolder = true };
        var child = new TabGroup { Name = "Nested folder", PinFolder = true, ParentId = folder.Id };
        var kept = Page("Nested pinned row");
        kept.SetPin(true, row: true, group: child.Id);
        var home = new Tab { Name = "Current tab" };
        var loose = Page("Loose tab");
        var profile = "Arc-" + Guid.NewGuid().ToString("N");
        var space = new Workspace { Name = "Arc visuals", Profile = profile, Tabs = [.. pins, home, loose, kept],
            Groups = [folder, child], ActiveId = home.Id };
        var another = new Workspace { Name = "Other space", Profile = profile };
        var window = app.OpenWindow(new WindowSession { Width = 1000, Height = 680, Spaces = [space, another], SpaceId = space.Id }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();

        Button Find(string name) => VisualChildren(window).OfType<Button>().Single(button =>
            button.IsVisible && AutomationProperties.GetName(button) == name);
        T Part<T>(string id) where T : FrameworkElement => VisualChildren(window).OfType<T>().Single(item =>
            AutomationProperties.GetAutomationId(item) == id);
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(default, window), element.RenderSize);
        static Border Face(Button button, string name = "Surface") => (Border)button.Template.FindName(name, button);
        static Color Fill(Button button) => ((SolidColorBrush)button.Background).Color;
        static void Hover(Button button, bool over) => button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
        {
            RoutedEvent = over ? Mouse.MouseEnterEvent : Mouse.MouseLeaveEvent
        });
        async Task Layout()
        {
            await Idle(window, token);
            window.UpdateLayout();
            await Idle(window, token);
        }

        try
        {
            await Layout();
            Check(!window.IsActive, "Arc geometry is measured in an inactive offscreen window.");
            var cards = pins.Select(tab => Bounds(Find(tab.Label))).ToArray();
            Check(cards.All(card => card.Height == 46) && cards[0].Top == cards[1].Top && cards[2].Top == cards[3].Top &&
                Math.Abs(cards[1].Left - cards[0].Right - 7) <= 1 && Math.Abs(cards[2].Top - cards[0].Bottom - 7) <= 1,
                "Four Arc tiles at the pinned release's width use two rows and seven-point gaps.");
            var selected = Find(home.Label);
            var favourite = Find(pins[0].Label);
            Check(favourite.Tag is CornerRadius { TopLeft: 12 } && selected.Tag is CornerRadius { TopLeft: 10 },
                "The Arc column uses separate twelve-point tiles and ten-point rows.");
            if (!SystemParameters.HighContrast)
            {
                Check(Fill(favourite).A == 115 && favourite.BorderBrush is SolidColorBrush { Color.A: 15, Color.R: 0 } &&
                    Face(favourite, "Edge").BorderThickness.Left == .5, "A resting light tile has a translucent face and a fine dark edge.");
                Hover(favourite, true);
                var letter = VisualChildren(favourite).OfType<TextBlock>().Single(mark => mark.Text == "F");
                Check(Fill(favourite).A == 184 && letter.Foreground == favourite.FindResource("PinHoverText"),
                    "The light hover fill replaces the resting tint and brightens the pin letter independently.");
                Hover(favourite, false);
                Check(Fill(favourite).A == 115, "The light tile restores its resting fill when the pointer leaves.");
                Check(Fill(selected).A == 235 && Face(selected).Effect is DropShadowEffect { BlurRadius: 4, Opacity: .07 },
                    "The active light tab is raised with the release's four-point shadow.");
                var other = Find(another.Name);
                Check(other.Content is TextBlock { Opacity: .85, Foreground: SolidColorBrush { Color.A: 140 } },
                    "An inactive Arc space draws with resting Arc ink.");
                Hover(other, true);
                Check(other.Content is TextBlock { Opacity: 1, Foreground: SolidColorBrush { Color.A: 224 } },
                    "Hover restores the brighter ink for the inactive space.");
                Hover(other, false);
            }
            var guides = VisualChildren(window).OfType<Border>().Where(part =>
                AutomationProperties.GetAutomationId(part) == "PinFolderGuide").ToArray();
            var nested = Find(child.Name);
            Check(guides.Length == 3 && guides.All(guide => !guide.IsHitTestVisible) &&
                !VisualChildren(nested).OfType<FrameworkElement>().Any(part => AutomationProperties.GetAutomationId(part) == "SectionDisclosure") &&
                Bounds(Find(kept.Label)).Left > Bounds(nested).Left + 15,
                "Nested headings and pin rows keep their guides, indentation and Arc folder marks.");
            Check(Bounds(Find(kept.Label)).Bottom < Bounds(Find("New tab (Ctrl+T)")).Top &&
                Bounds(Find("New tab (Ctrl+T)")).Bottom <= Bounds(Find(home.Label)).Top,
                "The top New tab action follows kept content and precedes loose tabs.");

            var grid = Part<Canvas>("PinGrid");
            var ghost = Part<Border>("PinDropSlot");
            var later = new Point(cards[3].Left - cards[0].Left + 10, cards[3].Top - cards[0].Top + 10);
            window.ProbeTabDrag(grid, pins[0], later, DragDrop.PreviewDragOverEvent);
            await Layout();
            Check(favourite.Visibility == Visibility.Hidden && ghost.IsVisible && Math.Abs(Bounds(ghost).Top - cards[3].Top) <= 1 &&
                Math.Abs(Bounds(Find(pins[1].Label)).Left - cards[0].Left) <= 1,
                "The carried tile opens its proposed slot and neighboring tiles move into the old place.");
            window.ProbeTabDrag(grid, pins[0], new Point(-20, -20), DragDrop.PreviewDragLeaveEvent);
            await Layout();
            Check(favourite.IsVisible && !ghost.IsVisible && Bounds(favourite) == cards[0],
                "Leaving the grid restores the pin layout without changing order.");
            window.ProbeTabDrag(grid, pins[0], later, DragDrop.PreviewDropEvent);
            await Layout();
            Check(pins.Skip(1).Append(pins[0]).SequenceEqual(space.Tabs.Where(tab => tab.Pinned && !tab.PinnedAsRow)),
                "The native drop lands the pin in the previewed slot.");

            prefs.SidebarWidth = 300;
            prefs.Look = Look.Dark;
            window.RefreshPreferences();
            await Layout();
            Check(pins.Select(tab => Bounds(Find(tab.Label)).Top).Distinct().Count() == 1,
                "Widening the column fits the four Arc tiles across one row.");
            if (!SystemParameters.HighContrast)
            {
                favourite = Find(pins[0].Label);
                Hover(favourite, true);
                Check(Fill(favourite).A == 36 && favourite.BorderBrush is SolidColorBrush { Color.A: 20, Color.R: 255 },
                    "The dark square uses its own hover wash and light edge.");
                Hover(favourite, false);
            }
            var bitmap = new RenderTargetBitmap(300, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var evidence = new PngBitmapEncoder();
            evidence.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(app.DataPath, "arc-sidebar.png"))) evidence.Save(stream);

            prefs.FoldToIcons = true;
            Check(window.RunShortcut(Key.S, ModifierKeys.Control), "Ctrl+S runs the folding command.");
            await Layout();
            Check(prefs.IconsTurnedByFold && prefs.IconColumn && Find(pins[0].Label).ActualHeight < 46,
                "Icons-only folding temporarily swaps out the titled Arc tiles.");
            prefs.FoldToIcons = false;
            window.RefreshPreferences();
            await Layout();
            Check(!prefs.IconColumn && !prefs.IconsTurnedByFold && Find(pins[0].Label).ActualHeight == 46,
                "Turning off icons-only folding restores the chosen titled column.");

            window.ShowSettingsCategory("Appearance");
            await Layout();
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            Check(!VisualChildren(settings).OfType<CheckBox>().Any(box => AutomationProperties.GetAutomationId(box) == "sidebar.arc"),
                "Arc starts in the collapsed Appearance Advanced settings.");
            var search = VisualChildren(settings).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Find a setting");
            search.Text = "Arc-style sidebar";
            await WaitForSettingsSearch(window, settings, search.Text, token);
            await Layout();
            var toggle = Part<CheckBox>("sidebar.arc");
            Check(toggle.IsEnabled && toggle.IsChecked == true && AutomationProperties.GetHelpText(toggle).Length is > 0 and <= 90 &&
                Find("Open Appearance at The column").IsVisible, "Settings finds the Arc switch under The column with its release detail.");
            var fullAddress = prefs.ShowFullAddress;
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!prefs.ArcSidebar && prefs.ShowFullAddress == fullAddress,
                "The Appearance toggle changes the Arc preference and preserves the full-address setting.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.SidebarOnRight, prefs.Narrowed, prefs.ArcSidebar,
                prefs.ListPins, prefs.PinFolders, prefs.PinSize, prefs.PinColours, prefs.RoomyTabs, prefs.Look, prefs.UsesSpaces,
                prefs.SpaceButtons, prefs.SpaceDots, prefs.SpaceHeading, prefs.HideSidebarUntilHover, prefs.InstantMotion,
                prefs.HighContrastTabs, prefs.AlwaysShowAddress, prefs.NewTabPosition, prefs.HideNewTabButton) = saved;
            (prefs.FoldToIcons, prefs.IconsTurnedByFold) = savedFold;
        }
    }
}

internal sealed partial class BrowserWindow
{
    internal void ProbeTabDrag(FrameworkElement target, Tab tab, Point point, RoutedEvent route)
    {
        var token = Guid.NewGuid().ToString("N");
        var data = new DataObject(TabDragFormat, token);
        // WPF's drag event has no public constructor. Route the same data and
        // grid-local position used by OLE without moving the system pointer.
        var constructor = typeof(DragEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var args = (DragEventArgs)constructor.Invoke([data, DragDropKeyStates.LeftMouseButton, DragDropEffects.Move, target, point]);
        args.RoutedEvent = route;
        activeTabDrag = (tab, token);
        try { target.RaiseEvent(args); }
        finally { activeTabDrag = null; }
    }
}
