using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseRelativeClose(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.ClearKeepsFront, prefs.FloatingNewTab, prefs.ListPins);
        prefs.Sidebar = SidebarState.Full;
        prefs.HideSidebarUntilHover = prefs.FloatingNewTab = false;
        prefs.ClearKeepsFront = prefs.ListPins = true;
        try
        {
            foreach (var layout in new[] { TabLayout.Sidebar, TabLayout.AcrossTop })
            {
                prefs.Layout = layout;
                var top = layout == TabLayout.AcrossTop;
                var above = top ? "Close tabs to the left" : "Close tabs above";
                var below = top ? "Close tabs to the right" : "Close tabs below";
                var tabs = Enumerable.Range(0, 6).Select(i => new Tab { Name = $"Relative {i}", Url = origin + "/relative-" + i }).ToArray();
                tabs[0].SetPin(true);
                var pair = new[] { tabs[2].Id, tabs[3].Id };
                var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
                    Tabs = [.. tabs], ActiveId = tabs[5].Id, Splits = [[.. pair]] };
                var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id, Width = 1340 });
                MenuItem Item(Tab tab, string title) => BrowserWindow.PrepareTabMenu(TabRow(window, tab))!
                    .Items.OfType<MenuItem>().Single(item => Equals(item.Header, title));
                async Task Choose(Tab tab, string title)
                {
                    var item = Item(tab, title);
                    Check(item.IsEnabled, $"{layout} allows {title} on {tab.Label}.");
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await Idle(window, token);
                }
                try
                {
                    await WaitFor(window.GetPage(tabs[5]), "/relative-5", token);
                    await Idle(window, token);
                    Check(!Item(tabs[1], above).IsEnabled && !Item(tabs[5], below).IsEnabled &&
                        !Item(tabs[1], "Reopen Closed Tab").IsEnabled, $"{layout} disables empty close ranges and empty undo.");
                    await Choose(tabs[2], below);
                    Check(space.Tabs.SequenceEqual(tabs[..4]) && window.Active == tabs[2] &&
                        space.Splits.Single().SequenceEqual(pair) && !window.HasLivePage(tabs[4]) &&
                        !Item(tabs[3], below).IsEnabled, "Closing below a background pane keeps both halves and skips dormant pages.");
                    await Choose(tabs[3], "Reopen 2 Closed Tabs");
                    Check(space.Tabs.SequenceEqual(tabs) && window.Active == tabs[5], "One reopen restores order and the original focus.");
                    window.Select(tabs[3]);
                    window.ExecuteCommand("tabs.closeAbove");
                    await Idle(window, token);
                    Check(space.Tabs.SequenceEqual(tabs.Where(tab => tab != tabs[1])) && window.Active == tabs[3] &&
                        !Item(tabs[2], above).IsEnabled && tabs[0].Pinned, "Closing above keeps the split and all pins.");
                    await Choose(tabs[3], "Reopen Closed Tab");
                    window.Select(tabs[1]);
                    await Idle(window, token);
                    WithPinSelectionModifiers(ModifierKeys.Control, () =>
                        TabRow(window, tabs[4]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                    await Idle(window, token);
                    await Choose(tabs[4], "Close 2 Tabs");
                    Check(space.Tabs.SequenceEqual([tabs[0], tabs[2], tabs[3], tabs[5]]),
                        "A picked tab's menu closes the whole selection together.");
                    await Choose(tabs[5], "Reopen 2 Closed Tabs");
                    Check(space.Tabs.SequenceEqual(tabs) && window.Active == tabs[1], "A picked close reopens as one batch.");
                    if (top) continue;
                    WithPinSelectionModifiers(ModifierKeys.Control, () =>
                        TabRow(window, tabs[4]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                    await Idle(window, token);
                    Invoke(window, "Clear loose tabs");
                    await Idle(window, token);
                    Check(space.Tabs.SequenceEqual([tabs[0], tabs[1], tabs[4]]) && window.Active == tabs[1] &&
                        Item(tabs[4], "Close 2 Tabs").IsEnabled && Item(tabs[1], "Reopen 3 Cleared Tabs").IsEnabled,
                        "The first Clear keeps the foreground picks, with a named batch for the rest.");
                    Invoke(window, "Clear loose tabs");
                    await Idle(window, token);
                    Check(space.Tabs.Count == 2 && space.Tabs.Contains(tabs[0]) && window.Active?.Url == Address.Blank,
                        "The second Clear leaves the pin and a blank page.");
                }
                finally { window.CloseRequested(); }
            }
        }
        finally { (prefs.Layout, prefs.Sidebar, prefs.HideSidebarUntilHover, prefs.ClearKeepsFront, prefs.FloatingNewTab, prefs.ListPins) = saved; }
    }
}
