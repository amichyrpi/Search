using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSiteCardPlacement(BrowserWindow window, App app, string origin, CancellationToken token)
    {
        var bar = new Rect(600, 100, 340, 28);
        var work = new Rect(0, 0, 1200, 1000);
        var card = new Size(300, 400);
        Check(BrowserWindow.SiteCardPlacement(card, bar, work, trailing: true) == new Rect(640, 140, 300, 400) &&
            BrowserWindow.SiteCardPlacement(card, bar, work, trailing: false) == new Rect(588, 140, 300, 400),
            "Top address bars align at the trailing edge and column cards start twelve DIPs before their address.");
        Check(BrowserWindow.SiteCardPlacement(card, new Rect(20, 900, 100, 28), work, trailing: true) ==
            new Rect(8, 488, 300, 400), "At the bottom left, the card hugs the work-area inset and flips above the field.");
        Check(BrowserWindow.SiteCardPlacement(new Size(400, 900), new Rect(-260, 100, 200, 28),
            new Rect(-300, 0, 300, 500), trailing: false) == new Rect(-292, 140, 284, 352),
            "An oversized card is scrollable within the available work area on a monitor left of the primary.");

        var prefs = app.Prefs;
        prefs.Layout = TabLayout.AcrossTop;
        prefs.Sidebar = SidebarState.Full;
        prefs.AlwaysShowAddress = prefs.CompactTabStrip = prefs.InstantMotion = true;
        prefs.PaneToolbars = prefs.HideSidebarUntilHover = prefs.Narrowed = false;
        prefs.AddressWidth = AddressWidth.Medium;
        var page = window.GetPage(window.OpenTab(origin + "/site-card-placement"));
        await WaitFor(page, "/site-card-placement", token);
        await VerifyCard(trailing: true);

        prefs.Layout = TabLayout.Sidebar;
        prefs.AddressAbovePage = true;
        await VerifyCard(trailing: true);

        prefs.AddressAbovePage = false;
        await VerifyCard(trailing: false);

        async Task VerifyCard(bool trailing)
        {
            window.RefreshPreferences();
            await Idle(window, token);
            var line = VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetAutomationId(button) == "AddressLine");
            var settings = VisualChildren(line).OfType<Button>().Single(button => Equals(button.ToolTip, "Site Settings"));
            settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            var menu = VisualChildren(window).OfType<Border>().Single(border =>
                border.IsVisible && AutomationProperties.GetAutomationId(border) == "SiteCard");
            var lineStart = line.TranslatePoint(new Point(), window);
            var cardStart = menu.TranslatePoint(new Point(), window);
            var expected = trailing ? lineStart.X + line.ActualWidth - menu.ActualWidth : Math.Max(8, lineStart.X - 12);
            Check(Math.Abs(cardStart.X - expected) < 2 && Math.Abs(cardStart.Y - lineStart.Y - line.ActualHeight - 12) < 2,
                $"The visible site card follows its address line ({prefs.Layout}, above page: {prefs.AddressAbovePage}).");
            window.RunShortcut(Key.Escape, ModifierKeys.None);
        }
    }

    private static void ExerciseArcAddressPillLabel()
    {
        var url = new Uri("https://paypal.com.secure-account-login.evil.example/signin");
        var label = new AtRestLabel("ArcAddressFixture") { FontSize = 13 };
        label.SetText(Address.Displayed(url, siteOnly: true), AtRest.Of(url), preserveEnd: true);
        var site = label.Fitted(102).Name;
        Check(site.StartsWith('\u2026') && site.EndsWith("evil.example", StringComparison.Ordinal) &&
            AutomationProperties.GetName(label) == url.Host,
            "The narrow pill keeps the end of the host and exposes the whole host to accessibility.");
        label.SetText(Address.Displayed(url), AtRest.Of(url));
        var full = label.Fitted(115).Name;
        Check(full.StartsWith("https:", StringComparison.Ordinal) && full.Contains('\u2026') &&
            full.EndsWith("signin", StringComparison.Ordinal), "The full URL still elides the middle.");
    }

    internal static void ExerciseSiteCardControls()
    {
        var card = new StackPanel { Width = 318 };
        Design.Apply(card, Look.Light);
        var commands = 0;
        var command = SiteCardMenu.Command("Copy Address", () => commands++, "Ctrl+Shift+C");
        card.Children.Add(command);
        var separator = SiteCardMenu.Separator();
        card.Children.Add(separator);
        var changes = new List<bool>();
        SiteCardMenu.AddSwitch(card, "Developer Mode", false, toggle => changes.Add(toggle.IsChecked == true),
            SiteCardMenu.Shortcut("Ctrl+Alt+Shift+I"));
        SiteCardMenu.AddSwitch(card, "Block Ads and Trackers", false, _ => { },
            help: "Shield is paused in Privacy settings.", enabled: false);
        var zoom = 1.0;
        var steps = new ZoomControls("Zoom out", "Actual size", "Zoom in", () => zoom,
            direction => zoom = direction == 0 ? 1 : zoom + direction * .1, siteCard: true);
        card.Children.Add(SiteCardMenu.Row("Zoom", trailing: steps));

        card.Measure(new Size(318, double.PositiveInfinity));
        card.Arrange(new Rect(card.DesiredSize));
        card.UpdateLayout();
        var developer = (DockPanel)card.Children[2];
        var toggle = developer.Children.OfType<CheckBox>().Single();
        Check(command.ActualHeight == 24 && developer.ActualHeight == 24 && separator.ActualHeight == 11 &&
            command.Template.FindName("Surface", command) is Border { CornerRadius.TopLeft: 6 },
            "The site card uses compact menu rows and a rounded highlight.");
        Check(toggle.Template.FindName("Track", toggle) is Border { ActualWidth: 30, ActualHeight: 18 } &&
            toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), card).X == card.ActualWidth - 16 &&
            AutomationProperties.GetName(toggle) == "Developer Mode",
            "The site card aligns its accessible capsule switch at the trailing inset.");
        var shield = ((DockPanel)card.Children[3]).Children.OfType<CheckBox>().Single();
        Check(!shield.IsEnabled && ToolTipService.GetShowOnDisabled(shield) &&
            AutomationProperties.GetHelpText(shield) == "Shield is paused in Privacy settings.",
            "A paused shield explains why the site switch is disabled.");

        var automation = (IToggleProvider)new CheckBoxAutomationPeer(toggle).GetPattern(PatternInterface.Toggle);
        automation.Toggle();
        automation.Toggle();
        Check(changes.SequenceEqual([true, false]), "The site switch reports each change, including through accessibility.");
        Press(command);
        Check(commands == 1, "The site card menu button invokes its command once.");

        var minus = (Button)steps.Children[0];
        var reset = (Button)steps.Children[1];
        var plus = (Button)steps.Children[2];
        Check(minus.ActualWidth == 22 && reset.ActualWidth == 44 && plus.ActualWidth == 22 && plus.ActualHeight == 18,
            "The site card zoom steps and percent use the compact menu sizes.");
        Press(plus);
        Check(reset.Content is TextBlock { Text: "110%" }, "Zoom in updates the visible percent.");
        Press(reset);
        Check(reset.Content is TextBlock { Text: "100%" }, "Pressing the percent restores actual size.");

        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}
