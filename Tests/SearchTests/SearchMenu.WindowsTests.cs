using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseSearchMenus(Window owner, CancellationToken token)
    {
        if (SystemParameters.HighContrast) return;

        var anchor = new Button { Content = "Menu", Width = 70, Height = 30 };
        var fixture = new Window
        {
            Owner = owner, ShowInTaskbar = false, WindowStyle = WindowStyle.ToolWindow,
            Width = 180, Height = 110, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = anchor
        };
        var menu = Design.Menu([("First action", () => { }), ("", null)]);
        anchor.ContextMenu = menu;
        var section = new MenuItem { Header = "Folder" };
        menu.Items.Add(section);
        for (var index = 0; index < 36; index++) menu.Items.Add(new MenuItem { Header = $"Action {index + 1}" });
        var invokes = 0;
        var toggle = new MenuItem { Header = "Toggle", IsCheckable = true, InputGestureText = "Ctrl+T" };
        toggle.Click += (_, _) => invokes++;
        Populate();
        section.SubmenuOpened += (_, args) =>
        {
            if (ReferenceEquals(args.OriginalSource, section)) Populate();
        };

        var look = Look.Light;
        using var tray = SearchMenu.CreateTray(() => look);
        var trayInvokes = 0;
        var trayAction = tray.Items.Add("Test action", null, (_, _) => trayInvokes++);
        tray.Items.Add(new Forms.ToolStripSeparator());
        var disabled = tray.Items.Add("Unavailable");
        disabled.Enabled = false;
        fixture.Show();
        try
        {
            await Settle();
            var origin = anchor.PointToScreen(new Point());
            var area = Forms.Screen.FromPoint(new Drawing.Point((int)origin.X, (int)origin.Y)).WorkingArea;
            var corner = anchor.PointFromScreen(new Point(area.Right - 2, area.Bottom - 2));
            menu.HorizontalOffset = corner.X;
            menu.VerticalOffset = corner.Y;

            foreach (var next in new[] { Look.Light, Look.Dark })
            {
                look = next;
                var dark = look == Look.Dark;
                Design.Apply(fixture, look);
                if (dark) menu.IsOpen = true;
                else Design.ShowMenu(anchor, menu, PlacementMode.RelativePoint);
                await Settle();

                var expected = dark ? Design.DarkGround : (byte)0xff;
                var surface = Part<Border>(menu, "MenuSurface");
                var scroll = Part<ScrollViewer>(menu, "MenuScroll");
                Check(menu.IsOpen && Gray(surface.Background, expected) && surface.CornerRadius.TopLeft == 9 &&
                    scroll.ViewportHeight > 0 && scroll.ScrollableHeight > 0 && Fits(surface, area),
                    $"The {look} menu has a themed scrollable surface inside the monitor work area.");
                var separator = (Separator)menu.Items[1];
                Check(VisualTreeHelper.GetChild(separator, 0) is Border { Height: 1, Background: SolidColorBrush } &&
                    Part<FrameworkElement>(section, "MenuArrow").Visibility == Visibility.Visible,
                    $"The {look} menu uses a single-line separator and a visible submenu chevron.");

                // A background desktop can exercise popups through UI Automation
                // even when WPF cannot give an item keyboard focus.
                var expand = (IExpandCollapseProvider)new MenuItemAutomationPeer(section);
                void Open()
                {
                    if (section.Focus() && section.IsKeyboardFocused) Press(section, Key.Right);
                    else expand.Expand();
                }
                Open();
                await Settle();
                var popup = Part<Popup>(section, "PART_Popup");
                Check(section.IsSubmenuOpen && popup.IsOpen && popup.Child is Border submenu &&
                    Gray(submenu.Background, expected) && Fits(submenu, area) &&
                    Part<ScrollViewer>(section, "SubmenuScroll").ScrollableHeight > 0 &&
                    Part<Border>(section, "Row").Background is SolidColorBrush { Color.A: 255 },
                    $"Expanding opens a themed submenu with room for its long list in {look} mode. " +
                    $"open={section.IsSubmenuOpen}/{popup.IsOpen}, highlighted={section.IsHighlighted}, " +
                    $"surface={(popup.Child as Border)?.Background}, scroll={Part<ScrollViewer>(section, "SubmenuScroll").ScrollableHeight}, " +
                    $"bounds={(popup.Child is Border { IsVisible: true } frame ? frame.PointToScreen(new Point()) : default)} " +
                    $"size={popup.Child.RenderSize} area={area}.");
                Check(Part<FrameworkElement>(toggle, "Check").Visibility == (toggle.IsChecked ? Visibility.Visible : Visibility.Hidden) &&
                    Part<TextBlock>(toggle, "Gesture").Text == "Ctrl+T",
                    $"A lazily populated {look} submenu retains its checkmark and gesture text.");
                var last = (MenuItem)section.Items[^1];
                last.BringIntoView();
                await Settle();
                Check(Part<ScrollViewer>(section, "SubmenuScroll").VerticalOffset > 0,
                    "Submenu items beyond the viewport can be brought into view.");
                if (toggle.Focus() && toggle.IsKeyboardFocused) Press(toggle, Key.Left);
                else expand.Collapse();
                await Settle();
                Check(menu.IsOpen && !section.IsSubmenuOpen, "Collapsing closes the submenu while keeping its parent open.");

                Open();
                await Settle();
                toggle.BringIntoView();
                await Settle();
                var submenuFrame = (Border)popup.Child;
                var commandCenter = toggle.TranslatePoint(new Point(toggle.ActualWidth / 2, toggle.ActualHeight / 2), submenuFrame);
                Check(submenuFrame.InputHitTest(commandCenter) is Visual hit &&
                    (ReferenceEquals(hit, toggle) || toggle.IsAncestorOf(hit)),
                    $"The {look} submenu command can receive pointer input inside the popup.");
                var keyInvoke = toggle.Focus() && toggle.IsKeyboardFocused;
                if (keyInvoke) Press(toggle, Key.Enter);
                else ((IInvokeProvider)new MenuItemAutomationPeer(toggle)).Invoke();
                await Settle();
                Check(invokes == (dark ? 2 : 1) && toggle.IsChecked == !dark && (!keyInvoke || !menu.IsOpen),
                    $"Invoking the {look} checkable command toggles it once, and Enter dismisses the menu.");
                menu.IsOpen = false;

                // Keep the synthetic bottom-right anchor on its intended monitor.
                tray.Show(new Drawing.Point(area.Right - 2, area.Bottom - 2), Forms.ToolStripDropDownDirection.AboveLeft);
                Check(tray.Visible && tray.BackColor.R == expected && !tray.ShowImageMargin &&
                    area.Contains(tray.Bounds), $"The {look} tray menu updates its palette and fits on screen. " +
                    $"Visible={tray.Visible} palette={tray.BackColor.R}/{expected} " +
                    $"margin={tray.ShowImageMargin} bounds={tray.Bounds} work area={area}.");
                trayAction.Select();
                Check(trayAction.Selected, "The tray renderer preserves item selection.");
                trayAction.PerformClick();
                Check(trayInvokes == invokes, $"The {look} tray action still invokes its command.");
                tray.Close();
            }
        }
        finally
        {
            menu.IsOpen = false;
            fixture.Close();
        }

        void Populate()
        {
            section.Items.Clear();
            section.Items.Add(toggle);
            for (var index = 0; index < 32; index++)
                section.Items.Add(new MenuItem { Header = $"Folder action {index + 1}" });
        }

        async Task Settle()
        {
            await fixture.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
            await Task.Delay(30, token);
        }
    }

    private static T Part<T>(Control control, string name) where T : FrameworkElement
    {
        control.ApplyTemplate();
        return (T)control.Template.FindName(name, control);
    }

    private static bool Gray(Brush brush, byte value) =>
        brush is SolidColorBrush solid && solid.Color == Color.FromRgb(value, value, value);

    private static bool Fits(FrameworkElement element, Drawing.Rectangle area)
    {
        var first = element.PointToScreen(new Point());
        var last = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return first.X >= area.Left - 1 && first.Y >= area.Top - 1 &&
            last.X <= area.Right + 1 && last.Y <= area.Bottom + 1;
    }
    private static void Press(UIElement target, Key key)
    {
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target),
            Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent });
    }
}
