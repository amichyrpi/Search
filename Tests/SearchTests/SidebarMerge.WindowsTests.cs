namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSidebarMerge(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.SplitsOnDrop, prefs.SplitsSideBySide);
        try
        {
            prefs.SplitsOnDrop = false;
            prefs.SplitsSideBySide = true;
            Check(!prefs.SplitsInOneLine, "Side-by-side rows require drops onto tabs.");
            prefs.SplitsOnDrop = true;
            foreach (var paired in new[] { false, true })
            {
                prefs.SplitsSideBySide = paired;
                var tabs = Enumerable.Range(1, 4).Select(n => new Tab { Name = $"Sidebar merge {n}" }).ToArray();
                var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id };
                if (paired) space.Splits.Add([tabs[0].Id, tabs[1].Id]);
                var window = present(space);
                try
                {
                    await Idle(window, token);
                    var target = TabRow(window, tabs[1]);
                    var original = target.Content;
                    Drag(window, tabs[3], route =>
                    {
                        route.Over(window, DragPoint(target, .75, .5));
                        SettleTabDrag();
                        var right = target.Content;
                        Check(right != original && space.Tabs.SequenceEqual(tabs),
                            "Holding over the row previews the right half without moving any tab.");
                        if (!paired)
                        {
                            var moved = route.Over(window, DragPoint(target, .25, .5));
                            Check(target.Content != original && target.Content != right,
                                $"Crossing the midpoint switches the preview immediately (effect={moved}, " +
                                $"original={target.Content == original}, loaded={target.IsLoaded}, width={target.ActualWidth}).");
                        }
                        route.Release();
                    });
                    Guid[] expected = paired ? [tabs[0].Id, tabs[1].Id, tabs[3].Id] : [tabs[3].Id, tabs[1].Id];
                    Check(space.Splits.Single().SequenceEqual(expected) && space.Active == tabs[3],
                        "A drop beside the chosen pane preserves the other panes and selects the carried page.");
                }
                finally { window.CloseRequested(); }
            }
        }
        finally { (prefs.SplitsOnDrop, prefs.SplitsSideBySide) = saved; }
    }
}
