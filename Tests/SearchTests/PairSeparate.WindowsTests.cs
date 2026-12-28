using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePairSeparation(App app, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var saved = app.Prefs.SplitsOnDrop;
        app.Prefs.SplitsOnDrop = true;
        try
        {
            foreach (var mode in new[] { "direct", "moving", "return", "cancel", "rest" })
            {
                var tabs = Enumerable.Range(1, 4).Select(i => new Tab { Name = $"Parting {i}" }).ToArray();
                var pair = new[] { tabs[1].Id, tabs[2].Id };
                var space = new Workspace { Tabs = [.. tabs], ActiveId = tabs[0].Id, Splits = [[.. pair]] };
                var window = present(space);
                try
                {
                    await Idle(window, token);
                    var mate = TabRow(window, tabs[1]);
                    var held = TabRow(window, tabs[2]);
                    var end = TabRow(window, tabs[3]);
                    var opacity = mate.Opacity;
                    var at = DragPoint(end, .5, .88);
                    void Preview(RoutedOleDrag route)
                    {
                        route.Over(window, at);
                        Check(mate.Opacity == opacity && BrowserWindow.DragInsertionOn(end) == true,
                            "Passing over another row moves the whole pair.");
                        WaitForDragTimer(SplitLayout.PartingMilliseconds + 70);
                        Check(mate.Opacity < opacity && space.Splits.Single().SequenceEqual(pair) &&
                            space.Tabs.SequenceEqual(tabs), "The resting preview dims the remaining pane without committing.");
                    }
                    Drag(window, tabs[2], route =>
                    {
                        if (mode == "direct")
                        {
                            route.Over(window, DragPoint(end, .5, .15));
                            Check(mate.Opacity == opacity, "A quick drop before the next row shows no separation.");
                            route.Release();
                            return;
                        }
                        if (mode == "moving")
                        {
                            // Deliver motion at input priority, as the mouse would.
                            // A background dispatcher callback can wait behind
                            // rendering and accidentally turn movement into a hold.
                            var frame = new DispatcherFrame();
                            var pulse = new DispatcherTimer(DispatcherPriority.Input)
                                { Interval = TimeSpan.FromMilliseconds(SplitLayout.PartingMilliseconds / 6) };
                            var step = 0;
                            var parted = false;
                            route.Over(window, DragPoint(end, .2, .88));
                            pulse.Tick += (_, _) =>
                            {
                                parted |= mate.Opacity != opacity;
                                route.Over(window, DragPoint(end, ++step % 2 == 0 ? .2 : .8, .88));
                                if (step == 8) frame.Continue = false;
                            };
                            pulse.Start();
                            try { Dispatcher.PushFrame(frame); }
                            finally { pulse.Stop(); }
                            Check(!parted && mate.Opacity == opacity, "Continuous motion never starts a separation preview.");
                        }
                        else Preview(route);
                        if (mode == "cancel") { route.Escape(); return; }
                        if (mode == "return")
                        {
                            route.Over(window, DragPoint(held, .5, .5));
                            Check(mate.Opacity == opacity, "Returning to the held pane withdraws the preview.");
                        }
                        route.Release();
                    });
                    Check(mate.Opacity == opacity && held.Opacity == 1 && DragChip(tabs[2]) == null,
                        "A finished drag clears the parting hint and the carried chip.");
                    if (mode == "moving")
                    {
                        Check(space.Splits.Single().SequenceEqual(pair) && space.Tabs.SequenceEqual([tabs[0], tabs[3], tabs[1], tabs[2]]),
                            "The pair reorders together after continuous movement.");
                        continue;
                    }
                    if (mode is "cancel" or "return" or "direct")
                    {
                        WaitForDragTimer(SplitLayout.PartingMilliseconds + 70);
                        Check(space.Splits.Single().SequenceEqual(pair) && space.Tabs.SequenceEqual(tabs) && mate.Opacity == opacity,
                            "Returning or cancelling leaves the original pair in place without rearming the timer.");
                        if (mode != "cancel") continue;
                        Drag(window, tabs[2], route => { Preview(route); route.Release(); });
                    }
                    Check(space.Splits.Count == 0 && space.Tabs.SequenceEqual([tabs[0], tabs[1], tabs[3], tabs[2]]),
                        "Release after a pause moves just the held second pane.");
                }
                finally { window.CloseRequested(); }
            }
        }
        finally { app.Prefs.SplitsOnDrop = saved; }
    }
}
