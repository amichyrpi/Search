using System.Net;
using System.Net.Sockets;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseOwnPageMouseButtons(App app, CancellationToken token)
    {
        Check(app.IsTest, "Mouse navigation requires the isolated smoke profile.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(35));
        token = limit.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = Serve(listener, token);
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.UsesSpaces, prefs.ProfilesInOneWindow, prefs.WrapSpaces,
            prefs.Sidebar, prefs.SettingsPage);
        prefs.Layout = TabLayout.Sidebar;
        prefs.UsesSpaces = true;
        prefs.ProfilesInOneWindow = prefs.WrapSpaces = false;
        prefs.Sidebar = SidebarState.Full;
        const string settings = Address.Settings + "privacy";
        var tab = new Tab { Url = settings, Title = "Settings" };
        var web = new Tab { Url = origin + "/regular" };
        var first = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab, web], ActiveId = tab.Id };
        var split = new Tab { Url = Address.History };
        var second = new Workspace { Profile = first.Profile, Name = "Next", Tabs = [split], ActiveId = split.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = first.Id, Spaces = [first, second] }, show: false);
        try
        {
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            await Idle(window, token);
            UIElement Page(Tab item) => VisualChildren(window).OfType<Border>()
                .Single(border => Equals(border.Tag, item.Id) && border.Child is not Grid { Tag: Guid }).Child!;
            ScrollViewer Tabs() => VisualChildren(window).OfType<ScrollViewer>()
                .Single(view => AutomationProperties.GetName(view) == "Tab list");
            static bool Press(UIElement target, MouseButton button)
            {
                var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent };
                target.RaiseEvent(args);
                return args.Handled;
            }

            window.Navigate(Address.Settings + "general");
            window.Navigate(settings);
            Check(!window.CanStep(true) && !Press(Page(tab), MouseButton.XButton1),
                "Changing the Settings section does not create another history step.");
            window.Navigate(Address.History);
            await Idle(window, token);
            Check(window.Active == tab && tab.Url == Address.History && first.Tabs.Count == 2 &&
                  window.CanStep(true) && !window.CanStep(false), "A History address stays in the Settings tab.");
            Check(Press(Page(tab), MouseButton.XButton1) && tab.Url == settings && tab.Title == "Settings" &&
                  !Press(Page(tab), MouseButton.XButton1), "Back restores the Settings address and stops at the start.");
            Check(Press(Page(tab), MouseButton.XButton2) && tab.Url == Address.History && tab.Title == "History" &&
                  !Press(Page(tab), MouseButton.XButton2), "Forward returns to History and stops at the end.");
            await Idle(window, token);

            Check(Press(Tabs(), MouseButton.XButton2) && window.Active == split, "The tab strip still switches spaces.");
            await Idle(window, token);
            window.Navigate(Address.Settings);
            window.ExecuteCommand("split");
            window.Select(split);
            await Idle(window, token);
            Check(window.CanStep(true) && second.Panes.Count == 2 && !Press(Page(split), MouseButton.XButton1) &&
                  split.Url == Address.Settings, "A split leaves the thumb buttons alone even with a back entry.");
            Check(Press(Tabs(), MouseButton.XButton1) && window.Active == tab && tab.Url == Address.History,
                "Returning through the strip preserves the original tab.");
            await Idle(window, token);
            window.Navigate(Address.Settings + "general");
            Check(prefs.SettingsPage == "General" && Press(Page(tab), MouseButton.XButton1) && tab.Url == Address.History,
                "The latest Settings section is a different entry across History.");
            window.ExecuteCommand("back");
            Check(tab.Url == settings && prefs.SettingsPage == "Privacy" && window.CanStep(false),
                "Back restores the earlier section of the cached Settings view, sharing the mouse stack.");
            window.Navigate(Address.Bookmarks);
            Check(!window.CanStep(false) && !Press(Page(tab), MouseButton.XButton2),
                "Following another internal address discards the old forward path.");
            window.Navigate(Address.Downloads);
            Check(Press(Page(tab), MouseButton.XButton1) && tab.Url == Address.Bookmarks && tab.Title == "Bookmarks",
                "Back restores the previous internal title.");
            window.ExecuteCommand("forward");
            Check(tab.Url == Address.Downloads && tab.Title == "Downloads", "Forward restores Downloads.");
            var history = window.OpenTab(Address.History);
            window.Select(tab);
            window.Navigate(Address.History);
            Check(history != tab && window.Active == history && tab.Url == Address.Downloads && first.Tabs.Count == 3,
                "An explicit new page is reused when already open.");

            window.Select(web);
            var page = window.GetPage(web);
            await WaitFor(page, "/regular", token);
            window.Navigate(origin + "/next");
            await WaitFor(page, "/next", token);
            Check(page.Core?.CanGoBack == true && !Press(page.View, MouseButton.XButton1) &&
                  !Press(page.View, MouseButton.XButton2) && web.Url == origin + "/next",
                "WPF leaves web navigation to WebView2, even with live back history.");
        }
        finally
        {
            limit.Cancel();
            window.CloseRequested();
            (prefs.Layout, prefs.UsesSpaces, prefs.ProfilesInOneWindow, prefs.WrapSpaces,
                prefs.Sidebar, prefs.SettingsPage) = saved;
            try { await serving; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
