using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSharedPinSplit(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Shared Split View uses a disposable loopback profile.");
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.UsesSpaces, prefs.PinsSameTab, prefs.ProfilesInOneWindow, prefs.Welcomed);
        prefs.Layout = TabLayout.Sidebar;
        prefs.UsesSpaces = prefs.Welcomed = true;
        prefs.PinsSameTab = prefs.ProfilesInOneWindow = false;
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var left = new Tab { Name = "Shared split first", Url = origin + "/shared-split/first", Pinned = true };
        var right = new Tab { Name = "Shared split second", Url = origin + "/shared-split/second", Pinned = true };
        var ids = new List<Guid> { left.Id, right.Id };
        var source = new Workspace { Profile = profile, Tabs = [left, right], ActiveId = right.Id, Splits = [ids] };
        source.SetSplitWidths(ids, [.72, .28]);
        var parked = new Workspace { Profile = profile, SeparateSignIns = true };
        var there = new Workspace { Profile = profile };
        var window = Show(source, parked);
        var peer = Show(there);
        try
        {
            await WaitFor(window.GetPage(right), "/shared-split/second", token);
            await Idle(window, token);
            Choose(Tile(window, left.Label), "Keep in Every Space");
            await Idle(window, token);
            await Idle(peer, token);

            var pins = window.Library.SharedPins.ToArray();
            Check(pins.Length == 2 && parked.Splits.Count == 1 && there.Splits.Count == 1 &&
                source.Panes.SequenceEqual(ids) && there.Tabs.All(tab => !ids.Contains(tab.Id)),
                "The whole split reaches the parked space and second window with independent pages.");
            var title = left.Label + " / " + right.Label;
            var tile = Tile(peer, title);
            tile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitFor(peer.GetPage(there.Active!), "/shared-split/first", token);
            await Idle(peer, token);
            Check(Grips(window).Single().IsVisible && Grips(peer).Single().IsVisible,
                "One shared tile opens both native panes.");
            Grips(window).Single().ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Even Out")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(peer, token);
            Check(there.PaneShare(there.Panes[0]) == .5 && parked.PaneShare(parked.Splits[0][0]) == .5,
                "A divider edit reaches the parked row and the visible peer.");
            Check(Math.Abs(peer.GetPage(there.Tabs[0]).View.ActualWidth - peer.GetPage(there.Tabs[1]).View.ActualWidth) < 2,
                "The second window applies the shared divider geometry to its WebViews.");

            peer.OpenSharedPin(pins[1], focusPane: true);
            window.ChangeSpace(parked);
            window.OpenSharedPin(pins[0]);
            Check(window.Active?.SharedPinId == pins[0].Id && peer.Active?.SharedPinId == pins[1].Id,
                "Each space retains its own selected pane.");
            await Idle(peer, token);
            Grips(peer).Single().ContextMenu!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, "Separate Split Tabs")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(window, token);
            await Idle(peer, token);
            Check(new[] { source, parked, there }.All(space => space.Splits.Count == 0 &&
                space.Tabs.Count(tab => tab.SharedPinId != null) == 2),
                "Separating a shared split removes the split everywhere and preserves its pins.");
            Check(peer.UndoSplitChange() && there.Splits.Count == 1 && parked.Splits.Count == 1,
                "Undo puts the split back in every space.");
            await Idle(peer, token);
            var sharedTile = VisualChildren(peer).OfType<Button>().Single(button => button.IsVisible &&
                AutomationProperties.GetAutomationId(button) == "SharedPin-" + pins[0].Key);
            Choose(sharedTile, "Only in This Space");
            await Idle(window, token);
            Check(there.Splits.Count == 1 && there.Tabs.Count(tab => tab.Pinned) == 2 &&
                  source.Splits.Count == 0 && parked.Splits.Count == 0 && window.Library.SharedPins.Count == 0,
                "Only in This Space keeps both live panes here and removes their copies from the other spaces.");
        }
        finally
        {
            peer.CloseRequested();
            window.CloseRequested();
            (prefs.Layout, prefs.UsesSpaces, prefs.PinsSameTab, prefs.ProfilesInOneWindow, prefs.Welcomed) = before;
        }

        BrowserWindow Show(params Workspace[] spaces)
        {
            var result = app.OpenWindow(new WindowSession { SpaceId = spaces[0].Id, Spaces = spaces.ToList() }, show: false);
            result.ShowActivated = result.ShowInTaskbar = false;
            result.WindowStartupLocation = WindowStartupLocation.Manual;
            result.Left = result.Top = -30000;
            result.Width = 1380;
            result.Show();
            return result;
        }

        static Button Tile(BrowserWindow owner, string title) => VisualChildren(owner).OfType<Button>()
            .First(button => button.IsVisible && AutomationProperties.GetName(button) == title);
        static IEnumerable<GridSplitter> Grips(BrowserWindow owner) => VisualChildren(owner).OfType<GridSplitter>()
            .Where(item => AutomationProperties.GetName(item) == "Resize split pages");
        static void Choose(Button tile, string verb) =>
            BrowserWindow.PrepareTabMenu(tile)!.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, verb)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }
}
