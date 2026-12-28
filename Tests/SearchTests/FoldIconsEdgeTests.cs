using System.Windows.Automation;
using System.Windows.Shell;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseFoldedColumn(App app, string origin, CancellationToken token)
    {
        var p = app.Prefs;
        var before = (p.Sidebar, p.Layout, p.PageCard, p.FloatingColumn, p.SquareFolded, p.SlidesColumn,
            p.FoldStaysPut, p.HideSidebarUntilHover, p.InstantMotion, p.SidebarOnRight, p.FoldToIcons, p.Narrowed, p.ShowSidebarButton, p.AddressAbovePage);
        p.Layout = TabLayout.Sidebar;
        p.Sidebar = SidebarState.Hidden;
        p.SquareFolded = true;
        p.SlidesColumn = p.HideSidebarUntilHover = p.FoldStaysPut = p.Narrowed = false;
        var tab = new Tab { Url = origin + "/fold" };
        var space = new Workspace { Tabs = [tab], ActiveId = tab.Id, Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        // This fixture drives reveal and dismissal explicitly. A real mouse
        // leaving the animated column would legitimately dismiss it as well.
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var view = window.GetPage(tab);
            await WaitFor(view, "/fold", token);
            await Idle(window, token);
            await view.Execute("""
                document.body.innerHTML = '<button style="position:fixed;left:0;top:0;width:45px;height:60px">Site</button>';
                """);
            Check(await window.PageHasEdgeTarget(view.View.TranslatePoint(new Point(10, 25), window)) == true &&
                await window.PageHasEdgeTarget(view.View.TranslatePoint(new Point(10, 175), window)) == false,
                "The wider edge leaves an interactive button to the website and detects blank space.");

            p.PageCard = false;
            p.HideSidebarUntilHover = true;
            foreach (var right in new[] { false, true })
            {
                p.SidebarOnRight = right;
                window.RefreshPreferences();
                await Idle(window, token);
                var edge = new Point(right ? window.ActualWidth - 1 : 1, 150);
                Task Sample(Point point, long now, bool onWindow = true, bool pressed = false) =>
                    window.UpdateFoldPointer(point, right ? window.ActualWidth - point.X : point.X,
                        Core.Fold.HiddenEdge, onWindow, false, pressed, now);
                await Sample(edge, 0, onWindow: false);
                await Sample(edge, 60, onWindow: false);
                await Sample(edge, 80, pressed: true);
                await Sample(edge, 150, pressed: true);
                Check(!window.IsFloatingColumn, "A covered or pressed edge does not reveal the column.");
                await Sample(edge, 200);
                await Sample(edge + new Vector(0, 5), 225);
                Check(!window.IsFloatingColumn, "The pointer must dwell in the reveal band.");
                await Sample(edge + new Vector(0, 10), 260);
                Check(!window.IsActive && window.IsFloatingColumn,
                    "Moving within either edge does not restart the dwell, even in an inactive window.");
                await Sample(edge, 280);
                var outside = new Point(window.ActualWidth / 2, 150);
                var root = SearchMenu.Create();
                root.PlacementTarget = window;
                var group = new MenuItem { Header = "Move to" };
                group.Items.Add(new MenuItem { Header = "Other space" });
                root.Items.Add(group);
                Check(!SearchMenu.IsOpen, "Building the menu leaves pointer tracking enabled.");
                try
                {
                    root.IsOpen = true;
                    await Idle(window, token);
                    Check(SearchMenu.IsOpen, "Opening a context menu pauses pointer tracking.");
                    group.IsSubmenuOpen = true;
                    await Idle(window, token);
                    Check(group.IsSubmenuOpen, "The child menu opened.");
                    await Sample(outside, 281, false);
                    await Sample(outside, 581, false);
                    Check(window.IsFloatingColumn, "Entering a submenu keeps the column visible.");
                    group.IsSubmenuOpen = false;
                    await Idle(window, token);
                    await Sample(outside, 600, false);
                    await Sample(outside, 900, false);
                    Check(SearchMenu.IsOpen && window.IsFloatingColumn,
                        "Closing the child menu leaves the parent in control.");
                }
                finally { root.IsOpen = false; }
                await Idle(window, token);
                await Poll(() => !SearchMenu.IsOpen ? root : null, token, "The last menu is closed.");
                await Sample(outside, 300);
                await Sample(outside, 375);
                Check(!window.IsFloatingColumn, "Leaving the revealed column dismisses it after a short grace period.");

                await Idle(window, token);
                var side = right ? "right" : "left";
                await view.Execute($"document.querySelector('button').style.cssText = 'position:fixed;{side}:0;top:0;width:45px;height:60px'");
                var near = right ? view.View.ActualWidth - 11 : 11;
                var siteButton = view.View.TranslatePoint(new Point(near, 25), window);
                var emptyPage = view.View.TranslatePoint(new Point(near, 175), window);
                await Sample(siteButton, 400);
                await Sample(siteButton, 460);
                Check(!window.IsFloatingColumn, "An interactive WebView target keeps the wider hover band.");
                await Sample(emptyPage, 500);
                await window.UpdateFoldPointer(emptyPage, right ? window.ActualWidth - emptyPage.X : emptyPage.X,
                    Core.Fold.HiddenEdge, true, false, false, 560, () => true);
                Check(!window.IsFloatingColumn, "A click during the page hit test cancels the pending reveal.");
                await Sample(emptyPage, 600);
                await Sample(emptyPage, 660);
                Check(window.IsFloatingColumn, $"Blank space in the wider {side} WebView band reveals the column at {emptyPage}.");
                window.ShowEdgeColumn(false);
            }
            p.HideSidebarUntilHover = false;

            async Task<Rect> Bounds()
            {
                await Idle(window, token);
                return new Rect(view.View.TranslatePoint(new Point(), window), view.View.RenderSize);
            }
            Border Card() => VisualChildren(window).OfType<Border>().Single(item =>
                AutomationProperties.GetAutomationId(item) == "FoldedColumn");

            const string floating = "view.floatingSidebar";
            var previousKey = p.Shortcuts.GetValueOrDefault(floating);
            try
            {
                Check(window.Shortcuts.Single(s => s.Id == floating).Key == Key.None, "Floating has no default shortcut.");
                p.Shortcuts[floating] = "Ctrl+Shift+F8";
                bool Toggle() => window.RunShortcut(Key.F8, ModifierKeys.Control | ModifierKeys.Shift);
                p.FoldStaysPut = true;
                window.RefreshPreferences();
                var foldedBounds = await Bounds();
                Check(Toggle(), "An assigned shortcut reaches a manually folded sidebar.");
                await Idle(window, token);
                await window.UpdateFoldPointer(new Point(), 900, 2, false, false, false, 0);
                await window.UpdateFoldPointer(new Point(), 900, 2, false, false, false, 900);
                Check(window.IsFloatingColumn && p.Sidebar == SidebarState.Hidden && foldedBounds == await Bounds(),
                    "The keyboard reveal stays held over the page when the pointer leaves.");
                Check(Toggle(), "The second press dismisses it.");
                await Idle(window, token);
                Check(!window.IsFloatingColumn && p.Sidebar == SidebarState.Hidden, "The stored fold remains.");
                p.InstantMotion = true;
                Check(Toggle(), "The reduced motion path accepts the shortcut.");
                await Idle(window, token);
                Check(window.RunShortcut(Key.Escape, ModifierKeys.None), "Escape handles a keyboard reveal.");
                await Idle(window, token);
                Check(!window.IsFloatingColumn && p.Sidebar == SidebarState.Hidden, "Escape leaves the sidebar folded.");
                p.FoldStaysPut = false;
                window.RefreshPreferences();
                window.ShowEdgeColumn(true);
                Check(Toggle(), "A floating shortcut can hold an existing hover reveal.");
                await Idle(window, token);
                Check(window.IsFloatingColumn, "The existing reveal stays up.");
                window.ExecuteCommand("sidebar");
                await Idle(window, token);
                Check(!window.IsFloatingColumn && p.Sidebar == SidebarState.Full && !Toggle(), "Docking releases the shortcut.");
                p.Sidebar = SidebarState.Hidden;
                p.Layout = TabLayout.AcrossTop;
                window.RefreshPreferences();
                Check(!Toggle(), "Top tabs leave the shortcut to the page.");
            }
            finally
            {
                if (previousKey == null) p.Shortcuts.Remove(floating); else p.Shortcuts[floating] = previousKey;
                p.Layout = TabLayout.Sidebar;
                p.Sidebar = SidebarState.Hidden;
                p.FoldStaysPut = false;
                p.InstantMotion = before.InstantMotion;
                window.RefreshPreferences();
            }

            foreach (var right in new[] { false, true })
            foreach (var cards in new[] { false, true })
            {
                p.PageCard = cards;
                p.SidebarOnRight = right;
                p.FloatingColumn = !cards;
                window.RefreshPreferences();
                var bounds = await Bounds();
                Check(window.HasSquareCorners && WindowChrome.GetWindowChrome(window)!.CornerRadius.TopLeft == 0,
                    "The folded window has square corners by request.");
                window.ShowEdgeColumn(true);
                Check(bounds == await Bounds() && window.IsFloatingColumn && Card().CornerRadius.TopLeft > 0,
                    "A card revealed over the page does not move or resize it.");
                Check((Card().TranslatePoint(new Point(), window).X > window.ActualWidth * .4) == right,
                    "The card opens at the chosen side.");
                window.ShowEdgeColumn(false);
                Check(!window.IsFloatingColumn && bounds == await Bounds(), "Leaving the card restores the edge.");
            }
            p.PageCard = p.FloatingColumn = false;
            p.SidebarOnRight = false;
            window.RefreshPreferences();
            window.ShowEdgeColumn(true);
            Check(Card().CornerRadius.TopLeft == 0 && Card().Margin.Left == 0 &&
                Card().BorderThickness == new Thickness(0, 0, 1, 0), "The flush folded column separates only its inner edge.");
            window.ShowEdgeColumn(false);
            window.ExecuteCommand("sidebar");
            Check(!window.HasSquareCorners && p.Sidebar == SidebarState.Full, "Ctrl+S restores normal corners.");
            var docked = await Bounds();
            p.HideSidebarUntilHover = p.FoldStaysPut = true;
            window.RefreshPreferences();
            var hidden = await Bounds();
            Check(hidden.Width > docked.Width && !window.IsFloatingColumn && p.Sidebar == SidebarState.Full,
                "Automatic hiding gives the full width to the page without changing tab placement.");
            window.ShowEdgeColumn(true);
            Check(hidden == await Bounds() && window.IsFloatingColumn,
                "A saved manual-fold restriction does not prevent automatic edge reveal.");
            window.ShowEdgeColumn(false);
            Check(window.RunShortcut(Key.S, ModifierKeys.Control), "Ctrl+S handles a column hidden until hover.");
            await Idle(window, token);
            Check(docked == await Bounds() && !window.IsFloatingColumn && p.HideSidebarUntilHover,
                "Ctrl+S keeps the column out without changing the saved preference.");
            Check(window.RunShortcut(Key.S, ModifierKeys.Control), "A second Ctrl+S returns to automatic hiding.");
            await Idle(window, token);
            Check(hidden == await Bounds(), "The whole page width returns after undocking.");
            p.PageCard = p.InstantMotion = true;
            foreach (var right in new[] { false, true })
            {
                p.SidebarOnRight = right;
                window.RefreshPreferences();
                var inset = await Bounds();
                var pageCard = VisualChildren(window).OfType<CardEdge>().Single(item =>
                    AutomationProperties.GetAutomationId(item) == "PageCard");
                Check(pageCard.Margin == new Thickness(Design.CardGap) && pageCard.HasCard && pageCard.Child?.Clip != null,
                    "A sidebar hidden until hover leaves a rounded page inset on all four sides.");
                window.ShowEdgeColumn(true);
                Check(inset == await Bounds() && pageCard.HasCard && Card().CornerRadius.TopLeft > 0,
                    "Revealing the sidebar leaves the same page card in place.");
                window.ShowEdgeColumn(false);
                Check(inset == await Bounds(), "Hiding the overlay leaves the same page bounds.");
            }
            p.PageCard = p.SidebarOnRight = false;
            p.HideSidebarUntilHover = p.FoldStaysPut = false;
            p.ShowSidebarButton = true;
            p.AddressAbovePage = false;
            void ToggleButton()
            {
                var control = VisualChildren(window).OfType<Button>().Single(button => button.IsVisible &&
                    AutomationProperties.GetName(button) == "Fold or show tabs (Ctrl+S)");
                if (p.Sidebar == SidebarState.Hidden)
                    Check(control.ActualWidth - control.Padding.Left - control.Padding.Right >= 14 &&
                        control.ActualHeight == control.ActualWidth, "The restore button has room for its whole sidebar glyph.");
                control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            foreach (var compact in new[] { false, true })
            {
                p.FoldToIcons = compact;
                window.RefreshPreferences();
                await Bounds();
                ToggleButton();
                var folded = await Bounds();
                window.ShowEdgeColumn(true, pointerFold: true);
                Check(!window.IsFloatingColumn && folded == await Bounds() &&
                    p.Sidebar == (compact ? SidebarState.Icons : SidebarState.Hidden),
                    "A click keeps the column folded even when the pointer stays at the edge.");
                ToggleButton();
                await Bounds();
                Check(p.Sidebar == SidebarState.Full, "The same button opens a manually folded column.");
                ToggleButton();
                await Bounds();
                window.RunShortcut(Key.S, ModifierKeys.Control);
                await Bounds();
                Check(p.Sidebar == SidebarState.Full && !p.FoldStaysPut, "Ctrl+S restores a button fold without changing preferences.");
            }
            foreach (var right in new[] { false, true })
            {
                p.ShowSidebarButton = right;
                p.SidebarOnRight = right;
                window.RefreshPreferences();
                Check(window.RunShortcut(Key.S, ModifierKeys.Control), "Ctrl+S handles a manual icon fold.");
                var folded = await Bounds();
                Check(p.Sidebar == SidebarState.Icons && p.IconsTurnedByFold, "Ctrl+S leaves a compact rail.");
                window.RefreshPreferences();
                var point = new Point(right ? window.ActualWidth - 3 : 3, 150);
                foreach (var time in new[] { 0, 100, 500 })
                    await window.UpdateFoldPointer(point, 3, Metrics.iconColumn, true, false, false, time);
                window.ShowEdgeColumn(true, pointerFold: true);
                Check(!window.IsFloatingColumn && folded == await Bounds(), "Hover cannot expand the Ctrl+S rail after a redraw.");
                window.RunShortcut(Key.S, ModifierKeys.Control);
                await Bounds();
                Check(p.Sidebar == SidebarState.Full && !p.IconsTurnedByFold, "A second Ctrl+S restores the full column.");
            }
            p.ChooseTabPlacement(TabLayout.Sidebar, SidebarState.Icons, right: false);
            window.RefreshPreferences();
            var strip = await Bounds();
            Check(p.Sidebar == SidebarState.Icons && strip.Left > 0, "Explicit icon mode leaves the page beside the tiles.");
            window.ShowEdgeColumn(true);
            Check(strip == await Bounds() && Card().ActualWidth > strip.Left, "Titles open over the page beside icons.");
            window.ShowEdgeColumn(false);
            p.FoldStaysPut = true;
            window.RefreshPreferences();
            window.ShowEdgeColumn(true);
            Check(!window.IsFloatingColumn && strip == await Bounds(), "Manual-only icons ignore edge hover.");

            p.FoldStaysPut = p.FoldToIcons = false;
            p.Layout = TabLayout.AcrossTop;
            p.Sidebar = SidebarState.Hidden;
            window.RefreshPreferences();
            var top = await Bounds();
            window.ShowEdgeColumn(true);
            Check(top == await Bounds() && Card().ActualWidth > window.ActualWidth * .9, "The hidden strip overlays the page.");
            window.ShowEdgeColumn(false);
            p.Layout = TabLayout.Sidebar;
            p.SlidesColumn = true;
            p.InstantMotion = false;
            window.RefreshPreferences();
            window.ShowEdgeColumn(true);
            window.ShowEdgeColumn(false);
            window.ShowEdgeColumn(true);
            // Let the old slide-out finish, then check the new slide has
            // settled even if the compositor was slow to deliver its last frame.
            await Task.Delay(320, token);
            for (var frame = 0; frame < 25 && window.IsFloatingColumn &&
                (Card().RenderTransform != Transform.Identity || Card().Opacity < 1); frame++)
                await Task.Delay(20, token);
            Check(window.IsFloatingColumn && Card().IsHitTestVisible && Card().Opacity == 1 &&
                Card().RenderTransform == Transform.Identity, "Reopening cancels a previous slide-out.");
            p.InstantMotion = true;
            window.ShowEdgeColumn(false);
            Check(!window.IsFloatingColumn && !VisualChildren(window).OfType<Border>().Any(item =>
                AutomationProperties.GetAutomationId(item) == "FoldedColumn"), "Reduce animations is immediate.");

            var storedWidth = p.SidePanelWidth;
            try
            {
                p.SidePanelWidth = 340;
                p.SidebarOnRight = false;
                window.ShowWebPanel(tab);
                foreach (var right in new[] { false, true })
                {
                    p.SidebarOnRight = right;
                    window.RefreshPreferences();
                    await Idle(window, token);
                    var grip = VisualChildren(window).OfType<Thumb>().Single(item =>
                        AutomationProperties.GetName(item) == "Resize website side panel");
                    var panel = (DockPanel)grip.Parent;
                    var width = panel.Width;
                    void Start() => grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    void Pull(double dx) => grip.RaiseEvent(new DragDeltaEventArgs(right ? dx : -dx, 0)
                        { RoutedEvent = Thumb.DragDeltaEvent });
                    void Finish(bool cancel) => grip.RaiseEvent(new DragCompletedEventArgs(0, 0, cancel)
                        { RoutedEvent = Thumb.DragCompletedEvent });
                    Start();
                    Pull(14);
                    Pull(30);
                    window.UpdateLayout();
                    Check(Math.Abs(panel.Width - width - 30) < 1 && p.SidePanelWidth == width,
                        "Two changes before layout count the pointer once and leave the preference untouched.");
                    Pull(8);
                    window.UpdateLayout();
                    Check(Math.Abs(panel.Width - width - 38) < 1 && p.SidePanelWidth == width,
                        "The moving grip carries its initial position across layouts.");
                    Finish(false);
                    Check(Math.Abs(p.SidePanelWidth - width - 38) < 1, "The side panel commits its width on release.");
                    Start();
                    Pull(-50);
                    Finish(true);
                    Check(panel.Width == p.SidePanelWidth && Math.Abs(p.SidePanelWidth - width - 38) < 1,
                        "Cancel restores the committed panel size.");
                }
            }
            finally
            {
                window.CloseWebPanel();
                p.SidePanelWidth = storedWidth;
            }
        }
        finally
        {
            if (!window.IsClosed) window.CloseRequested();
            app.ClearHistory(space.Profile);
            (p.Sidebar, p.Layout, p.PageCard, p.FloatingColumn, p.SquareFolded, p.SlidesColumn,
                p.FoldStaysPut, p.HideSidebarUntilHover, p.InstantMotion, p.SidebarOnRight, p.FoldToIcons, p.Narrowed, p.ShowSidebarButton, p.AddressAbovePage) = before;
            app.PreferencesChanged();
        }
    }
}
