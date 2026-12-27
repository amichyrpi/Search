namespace Search.Windows;

internal static partial class SmokeTest
{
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
