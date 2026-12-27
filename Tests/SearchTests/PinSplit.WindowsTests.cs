using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePinSplit(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Pinned Split View uses a disposable loopback profile.");
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
            prefs.ListPins, prefs.ListedPinTiles, prefs.PinCrossDeletes, prefs.MirrorsTabs, prefs.Welcomed);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.NarrowsToIcons = prefs.HideSidebarUntilHover = prefs.ListedPinTiles =
            prefs.PinCrossDeletes = prefs.MirrorsTabs = false;
        prefs.ListPins = prefs.Welcomed = true;
        var left = new Tab { Name = "First local pin", Url = origin + "/pin-split/first" };
        var right = new Tab { Name = "Second local pin", Url = origin + "/pin-split/second" };
        var loose = new Tab();
        Guid[] ids = [left.Id, right.Id];
        var space = new Workspace
        {
            Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [left, right, loose], ActiveId = right.Id, Splits = [[.. ids]]
        };
        space.SetSplitWidths(ids, [.7, .3]);
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        BrowserWindow? peer = null;
        try
        {
            Present(window);
            await WaitFor(window.GetPage(right), "/pin-split/second", token);
            await Idle(window, token);
            Choose(Row(window, right.Label), "Pin Split View");
            await Idle(window, token);
            Check(Row(window, left.Label).Tag is CornerRadius && !Rows(window, right.Label).Any(),
                "Pin Split View gives a pair one native square.");

            peer = app.OpenWindow(show: false);
            Present(peer);
            await Idle(peer, token);
            var other = peer.ActiveProfileSpace;
            var copies = other.Tabs.Where(tab => tab.Pinned).ToArray();
            Check(other.Id == space.Id && other.Profile == space.Profile && copies.Length == 2 &&
                  copies.Select(tab => tab.LivePinId).SequenceEqual(new Guid?[] { left.LivePinId, right.LivePinId }) &&
                  !copies.Any(tab => ids.Contains(tab.Id)) &&
                  other.Splits.Single().SequenceEqual(copies.Select(tab => tab.Id)) &&
                  Math.Abs(other.PaneShare(copies[1].Id) - .3) < 1e-8 &&
                  copies.All(tab => tab.Waiting && !peer.HasLivePage(tab)) && peer.Active?.Url == Address.Blank,
                "New Window keeps the local pinned pair and its geometry with independent sleeping pages.");

            Choose(Row(window, left.Label), "Show as Row");
            await Idle(window, token);
            Check(left.PinnedAsRow && right.PinnedAsRow, "Show as Row changes both pages.");
            Choose(Row(window, right.Label), "Show as Square");
            await Idle(window, token);
            Check(!left.PinnedAsRow && !right.PinnedAsRow && !Rows(window, right.Label).Any(),
                "Show as Square folds both pages into their single tile.");
            Choose(Row(window, left.Label), "Show as Row");
            await Idle(window, token);

            window.Select(loose);
            window.Select(right);
            await Idle(window, token);
            var leftPage = window.GetPage(left);
            var rightPage = window.GetPage(right);
            var minus = Cross(left, deletes: false);
            Check(Equals(minus.ToolTip, "Put down pin"), "A pinned split row uses the put-down control.");
            minus.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(window.Active == loose && left.PutDown && right.PutDown && leftPage.IsDisposed && rightPage.IsDisposed &&
                  space.Splits.Single().SequenceEqual(ids) && Rows(window, right.Label).Count() == 1,
                "Putting down the other pane returns to the loose page and leaves both sleeping rows together.");

            prefs.PinCrossDeletes = true;
            window.RefreshPreferences();
            await Idle(window, token);
            Cross(right, deletes: true).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(space.Tabs.SequenceEqual([loose]) && space.Splits.Count == 0,
                "The delete cross on a sleeping pane removes both local pins.");
        }
        finally
        {
            peer?.CloseRequested();
            window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.NarrowsToIcons, prefs.HideSidebarUntilHover,
                prefs.ListPins, prefs.ListedPinTiles, prefs.PinCrossDeletes, prefs.MirrorsTabs, prefs.Welcomed) = saved;
        }

        Button Cross(Tab tab, bool deletes) => VisualChildren(Row(window, tab.Label)).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == (deletes ? "Delete pin " : "Close ") + tab.Label);

        static IEnumerable<Button> Rows(BrowserWindow owner, string title) => VisualChildren(owner).OfType<Button>()
            .Where(button => button.IsVisible && AutomationProperties.GetName(button) == title);
        static Button Row(BrowserWindow owner, string title) => Rows(owner, title).Single();
        static void Choose(Button row, string command) => BrowserWindow.PrepareTabMenu(row)!.Items.OfType<MenuItem>()
            .Single(item => Equals(item.Header, command)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        static void Present(BrowserWindow owner)
        {
            owner.ShowActivated = owner.ShowInTaskbar = false;
            owner.WindowStartupLocation = WindowStartupLocation.Manual;
            owner.Left = owner.Top = -30000;
            owner.Show();
        }
    }
}
