using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabSelectionDrag(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var layout = app.Prefs.Layout;
        var across = layout == TabLayout.AcrossTop;
        foreach (var mode in new[] { "picked", "unpicked", "split" })
        {
            var tabs = new[] { "One", "Two", "Three", "Four" }.Select(name => new Tab { Name = name }).ToArray();
            var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[3].Id };
            if (mode == "split") space.Splits.Add([tabs[0].Id, tabs[1].Id]);
            var window = present(space);
            try
            {
                await Idle(window, token);
                void Pick(int index, ModifierKeys modifier = ModifierKeys.Control)
                {
                    WithPinSelectionModifiers(modifier, () =>
                        TabRow(window, tabs[index]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                    window.UpdateLayout();
                }

                void ExpectSelection(params Tab[] picked) =>
                    Check(window.Active == tabs[3] && tabs.All(tab =>
                        (AutomationProperties.GetItemStatus(TabRow(window, tab)) == "Selected") == picked.Contains(tab)),
                        $"{layout} {mode} keeps the picked rows marked and Four in front.");

                async Task Move(Tab source, Tab target, bool after, bool cancel = false)
                {
                    // Across Top fits the strip on the dispatcher's Loaded pass
                    // after a selection change rebuilds its buttons.
                    await Idle(window, token);
                    var start = space.Tabs.ToArray();
                    var row = TabRow(window, target);
                    var edge = after ? .82 : .18;
                    Drag(window, source, route =>
                    {
                        var at = DragPoint(row, across ? edge : .5, across ? .5 : edge);
                        route.Over(window, at);
                        Check(space.Tabs.SequenceEqual(start) && BrowserWindow.DragInsertionOn(row) == after,
                            $"{layout} {mode} indicates the insertion edge before committing {source.Label} " +
                            $"beside {target.Label} (point {at}, after {after}, marker {BrowserWindow.DragInsertionOn(row)}).");
                        if (cancel) route.Escape();
                        else route.Release();
                    });
                    if (cancel) Check(space.Tabs.SequenceEqual(start), $"{layout} Escape leaves the block in place.");
                    window.UpdateLayout();
                }

                if (mode == "unpicked")
                {
                    Pick(1);
                    Pick(2);
                    ExpectSelection(tabs[1], tabs[2], tabs[3]);
                    await Move(tabs[0], tabs[2], after: true);
                    Check(space.Tabs.SequenceEqual([tabs[1], tabs[2], tabs[0], tabs[3]]),
                        $"{layout} dragging an unpicked tab carries it alone.");
                    continue;
                }

                var start = mode == "split" ? 1 : 0;
                var first = tabs[start];
                Pick(start);
                Pick(3);
                Pick(2);
                ExpectSelection(first, tabs[2]);
                await Move(first, tabs[3], after: true, cancel: true);
                ExpectSelection(first, tabs[2]);
                if (mode == "picked")
                {
                    await Move(first, tabs[2], after: true);
                    Check(space.Tabs.SequenceEqual([tabs[1], tabs[0], tabs[2], tabs[3]]),
                        $"{layout} dropping on another pick anchors the block beside the nearest unmoved row.");
                    ExpectSelection(first, tabs[2]);
                }
                await Move(first, tabs[3], after: true);
                ExpectSelection(first, tabs[2]);
                if (mode == "split")
                {
                    Check(space.Tabs.SequenceEqual([tabs[3], tabs[0], tabs[1], tabs[2]]) &&
                        space.Splits.Single().SequenceEqual([tabs[0].Id, tabs[1].Id]),
                        $"{layout} the second pane carries the entire split and the other picked row.");
                    Pick(3, ModifierKeys.Shift);
                    ExpectSelection(tabs);
                    continue;
                }
                Check(space.Tabs.SequenceEqual([tabs[1], tabs[3], tabs[0], tabs[2]]),
                    $"{layout} nonadjacent picks keep their order on release.");
                await Move(tabs[2], tabs[1], after: false);
                ExpectSelection(first, tabs[2]);
                Check(space.Tabs.SequenceEqual([tabs[0], tabs[2], tabs[1], tabs[3]]),
                    $"{layout} a second drag from the other end carries both picks.");
            }
            finally { window.CloseRequested(); }
        }
    }
}
