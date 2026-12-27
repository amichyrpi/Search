namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSplitZones(App app, string origin, CancellationToken token)
    {
        Check(SplitLayout.SideBand(1000) == 400 && SplitLayout.SideBand(600) == 240 &&
            SplitLayout.SideBand(250) == 120 && SplitLayout.SideBand(200) == 100 &&
            SplitLayout.SideBand(1400) >= 1400d / 3, "The outer two fifths stop at half on narrow pages.");
        var frame = new SplitFrame(200, 0, 1000, 600);
        SplitEdge? At(double x, SplitEdge? shown = null) => SplitLayout.DropEdge(frame, x, 300, shown);
        const SplitEdge left = SplitEdge.Left, right = SplitEdge.Right;
        Check(At(200) == left && At(533) == left && At(600) == left && At(601) == null &&
            At(700) == null && At(799) == null && At(800) == right && At(867) == right &&
            At(1200) == right && At(150) == null && At(1250) == null, "Edges include their exact limits.");
        Check(At(615, left) == left && At(621, left) == null && At(785, right) == right &&
            At(785, left) == null, "Only the previewed edge gets 20 points of slack.");
        var narrow = new SplitFrame(0, 0, 200, 600);
        Check(SplitLayout.DropEdge(narrow, 99, 300) == left && SplitLayout.DropEdge(narrow, 101, 300) == right,
            "The narrow page has no dead zone.");

        var first = new Tab { Url = origin + "/zones-first" };
        var carried = new Tab { Url = origin + "/zones-carried" };
        var settings = new Tab { Url = Address.Settings, Title = "Settings" };
        var space = new Workspace { Tabs = [first, carried, settings], ActiveId = first.Id };
        var window = app.OpenWindow(new WindowSession { Width = 1100, Height = 750, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            await WaitFor(window.GetPage(first), "/zones-first", token);
            await Idle(window, token);
            var over = DragDrop.PreviewDragOverEvent;
            var drop = DragDrop.PreviewDropEvent;
            void Drag(double x, RoutedEvent route) => window.ProbeSplitDrag(carried, x, route);
            var wait = TimeSpan.FromMilliseconds(SplitLayout.SettleMilliseconds + 100);
            async Task WaitForEdge(SplitEdge expected)
            {
                // A background DispatcherTimer can run after a resumed Task.Delay
                // when a busy UI thread processes both during the same turn.
                for (var attempt = 0; attempt < 80 && window.ZonePreview == (true, null); attempt++)
                    await Task.Delay(20, token);
                Check(window.ZonePreview == (true, expected),
                    $"Resting on {expected} should preview that edge. Saw {window.ZonePreview}.");
            }
            window.ProbeSplitDrag(first, .05, over);
            Check(window.ZonePreview == (false, null), "The carried page never offers itself as a target.");
            Drag(.5, over);
            await Task.Delay(wait, token);
            Check(window.ZonePreview == (true, null), "The middle shows hints without proposing a split.");
            Drag(.5, drop);
            Check(space.Splits.Count == 0 && window.ZonePreview == (false, null), "Releasing over the middle clears all hints.");
            Drag(.95, over);
            Check(window.ZonePreview == (true, null), "Passing through an edge does not split immediately.");
            await WaitForEdge(right);
            Drag(-.1, DragDrop.PreviewDragLeaveEvent);
            Check(window.ZonePreview == (false, null), "Leaving the page clears the preview.");
            Drag(.33, over);
            await WaitForEdge(left);
            Drag(.33, drop);
            Check(window.ZonePreview == (false, null) && space.Panes.SequenceEqual([carried.Id, first.Id]),
                "Releasing commits the proposed left split and removes the overlay.");
            window.ExecuteCommand("tabs.addPane");
            await Idle(window, token);
            var blank = window.Active!;
            Check(blank.Url == Address.Blank, "Adding a pane focuses its blank page.");
            Button? Choice() => VisualChildren(window).OfType<Button>().SingleOrDefault(item => item.IsVisible &&
                System.Windows.Automation.AutomationProperties.GetName(item) == "Bring " + settings.Label + " into Split View");
            var editor = VisualChildren(window).OfType<TextBox>().Single(item =>
                System.Windows.Automation.AutomationProperties.GetAutomationId(item) == "AddressEditor");
            Check(Choice() != null, "The blank pane offers an existing Settings tab.");
            editor.Text = "example";
            await Idle(window, token);
            Check(Choice() == null, "Typing hides the open tabs.");
            editor.Clear();
            await Idle(window, token);
            var bring = Choice();
            Check(bring is { ActualHeight: > 0 }, "Clearing restores the open tabs.");
            bring!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(!space.Tabs.Contains(blank) && window.Active == settings && space.Panes.Count == 3 &&
                space.Panes.Contains(settings.Id) && VisualChildren(window).OfType<WpfSettings>().Any(view => view.IsVisible),
                "Choosing Settings replaces the blank pane without duplicating the original tab.");
        }
        finally { window.CloseRequested(); }
    }
}

internal sealed partial class BrowserWindow
{
    internal (bool Hints, SplitEdge? Edge) ZonePreview => (stageDropOverlay?.Children.Count > 0, shownStageDrop?.Edge);
    internal void ProbeSplitDrag(Tab tab, double fraction, RoutedEvent route) =>
        ProbeTabDrag(stage, tab, new Point(stage.ActualWidth * fraction, stage.ActualHeight / 2), route);
}
