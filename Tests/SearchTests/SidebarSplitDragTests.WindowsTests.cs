namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseRowCarry(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var saved = app.Prefs.SplitsOnDrop;
        app.Prefs.SplitsOnDrop = false;
        var across = app.Prefs.Layout == TabLayout.AcrossTop;
        try
        {
            foreach (var mode in new[] { "before", "after", "close", "regroup", "pin" })
            {
                var tabs = Enumerable.Range(1, 5).Select(i => new Tab { Name = $"Carry {i}" }).ToArray();
                var moving = tabs[3];
                if (mode == "pin") moving.SetPin(true);
                var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id, Splits = [[tabs[1].Id, tabs[2].Id]] };
                var window = present(space);
                try
                {
                    await Idle(window, token);
                    var first = TabRow(window, tabs[1]);
                    var last = TabRow(window, tabs[2]);
                    var page = window.DragStagePoint(.55, .5);
                    if (mode == "before")
                    {
                        Drag(window, tabs[2], route =>
                        {
                            var start = DragPoint(last, .5, .5);
                            void BeyondLeft(double distance)
                            {
                                var edge = window.PointToScreen(new Point(-distance, 0));
                                route.Over(null, new((int)Math.Round(edge.X), start.Y));
                            }
                            if (!across)
                            {
                                BeyondLeft(1);
                                Check(window.LiftedTab == null, "A slight overshoot still belongs to the sidebar.");
                            }
                            BeyondLeft(10);
                            Check(window.LiftedTab == tabs[2], "Leaving the side of the window lifts the tab, even level with its row.");
                            route.Over(window, page);
                            Check(window.LiftedTab == tabs[2] && DragChip(tabs[2]) != null,
                                "Pulling the second half of a split names that exact tab.");
                            route.Over(window, DragPoint(last, .5, .5));
                            Check(window.LiftedTab == null, "Returning to the row puts the floating tab back.");
                            route.Escape();
                        });
                    }
                    Drag(window, moving, route =>
                    {
                        route.Over(window, page);
                        Check(window.LiftedTab == (mode == "pin" ? null : moving),
                            "Only a loose tab lifts when dragged off its row.");
                        if (mode is "close" or "regroup" or "pin")
                        {
                            if (mode == "close") space.Tabs.Remove(moving);
                            if (mode == "regroup") space.Splits.Add([tabs[0].Id, moving.Id]);
                            route.Feedback();
                            Check(window.LiftedTab == null, "A removed row or new split never leaves its old picture floating.");
                            route.Escape();
                            return;
                        }
                        var at = DragPoint(first, across ? .8 : .5, across ? .5 : .8);
                        route.Over(window, at);
                        Check(window.LiftedTab == null && BrowserWindow.DragInsertionOn(first) == false,
                            $"Before the pair's middle, insert before the whole pair. Layout {app.Prefs.Layout}, " +
                            $"point {at}, lifted {window.LiftedTab?.Label}, marker {BrowserWindow.DragInsertionOn(first)}.");
                        if (mode == "after")
                        {
                            route.Over(window, DragPoint(last, across ? .2 : .5, across ? .5 : .2));
                            Check(BrowserWindow.DragInsertionOn(last) == true, "Past the pair's middle, insert after both tabs.");
                        }
                        route.Release();
                    });
                    if (mode is "before" or "after")
                        Check(space.Tabs.SequenceEqual(mode == "before" ? [tabs[0], moving, tabs[1], tabs[2], tabs[4]] : tabs) &&
                            space.Splits.Single().SequenceEqual([tabs[1].Id, tabs[2].Id]),
                            "The committed order matches the marker and keeps the split together.");
                    Check(window.LiftedTab == null && DragChip(moving) == null, "The drag picture has retired.");
                }
                finally { window.CloseRequested(); }
            }
        }
        finally { app.Prefs.SplitsOnDrop = saved; }
    }

    private static async Task ExerciseSidebarSplitDrag(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        foreach (var mode in new[] { "single", "pair", "middle", "moving", "self", "column" })
        {
            var tabs = Enumerable.Range(1, 4).Select(n => new Tab { Name = $"Sidebar drag {n}" }).ToList();
            var before = tabs.ToArray();
            var moving = mode == "self" ? before[0] : before[2];
            var space = new Workspace { Tabs = tabs, ActiveId = before[0].Id };
            if (mode == "pair") space.Splits.Add([before[2].Id, before[3].Id]);
            var window = present(space);
            var prior = app.TwinWindows.ToArray();
            try
            {
                await Idle(window, token);
                Drag(window, moving, route =>
                {
                    if (mode == "column")
                    {
                        route.Over(window, DragPoint(TabRow(window, before[3]), .5, .96));
                        route.Release();
                        return;
                    }
                    var edge = mode is "single" or "pair" or "self";
                    route.Over(window, window.DragStagePoint(edge ? .95 : .5, .5));
                    SettleTabDrag();
                    Check(window.Active == before[0] && window.ZonePreview.Edge ==
                        (mode is "single" or "pair" ? SplitEdge.Right : null),
                        $"The original page stays under a {mode} drag, with only eligible split edges highlighted.");
                    if (mode == "moving")
                        for (var n = 1; n <= 10; n++) route.Over(window, window.DragStagePoint(.5, .5 + n * .01));
                    route.Release();
                });
                var opened = app.TwinWindows.Except(prior).ToArray();
                if (mode is "single" or "pair")
                {
                    Guid[] expected = mode == "single" ? [before[0].Id, moving.Id] : [before[0].Id, moving.Id, before[3].Id];
                    Check(opened.Length == 0 && space.Splits.Single().SequenceEqual(expected) && window.Active == moving,
                        "The carried row joins the page with every member of its split and takes focus.");
                }
                else if (mode == "column")
                    Check(opened.Length == 0 && space.Splits.Count == 0 && space.Tabs.Last() == moving && window.Active == moving,
                        "A reorder within the column opens the dragged tab and moves it to the last row.");
                else
                    Check(opened.Length == 1 && opened[0].Active == moving && space.Splits.Count == 0 &&
                        space.Tabs.SequenceEqual(before.Where(tab => tab != moving)),
                        $"A {mode} release without a split preview moves just the carried page into one new window.");
            }
            finally
            {
                foreach (var child in app.TwinWindows.Except(prior).Where(other => other.Active == moving).ToArray())
                    child.CloseRequested();
                window.CloseRequested();
            }
        }
    }
}
