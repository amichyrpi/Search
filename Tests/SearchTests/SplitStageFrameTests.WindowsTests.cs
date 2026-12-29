namespace Search.Windows;

internal static partial class SmokeTest
{
    // WPF keeps one grid for the stage. Test the first arrange of each new
    // child, before a dispatcher turn can hide an empty or stale frame.
    private static async Task ExerciseSplitStageFrame(App app, CancellationToken token)
    {
        var old = new Tab();
        var ahead = new Tab();
        var left = new Tab();
        var right = new Tab { Url = Address.Settings };
        var first = new Workspace { Tabs = [old], ActiveId = old.Id };
        var second = new Workspace { Tabs = [ahead], ActiveId = ahead.Id };
        var split = new Workspace { Tabs = [left, right], ActiveId = left.Id, Splits = [[left.Id, right.Id]] };
        var motion = app.Prefs.InstantMotion;
        app.Prefs.InstantMotion = true;
        var window = app.OpenWindow(new WindowSession { SpaceId = first.Id, Spaces = [first, second, split] }, show: false);
        try
        {
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Width = 1250;
            window.Show();
            await Idle(window, token);
            Border Page(Tab tab) => VisualChildren(window).OfType<Border>().Single(item => Equals(item.Tag, tab.Id) && item.Child is Grid);
            var original = Page(old);
            var originalHome = original.Child;
            var stage = (Grid)original.Parent;
            var known = original.RenderSize;
            Check(known.Width > 600 && known.Height > 0 && known == stage.RenderSize,
                "The first blank tab occupies the whole known frame.");

            void Switch(Workspace space)
            {
                window.ChangeSpace(space, precise: true);
                window.UpdateLayout();
            }

            Switch(second);
            var next = Page(ahead);
            Check(originalHome is FrameworkElement { Parent: null } &&
                (original == next || original.Parent == null) && next.Parent == stage && next.RenderSize == known,
                "The next blank tab fills the same stage in its first layout.");
            Switch(split);
            var hosts = ((Canvas)stage.Children[0]).Children.OfType<CardEdge>().ToArray();
            Check(hosts.Length == 2 && Equals(hosts[0].Tag, left.Id) && Equals(hosts[1].Tag, right.Id) &&
                Canvas.GetLeft(hosts[0]) == 0 && Canvas.GetLeft(hosts[1]) >= hosts[0].ActualWidth &&
                hosts.All(host => host.ActualWidth > 0 && host.ActualWidth < known.Width) &&
                Math.Abs(Canvas.GetLeft(hosts[1]) + hosts[1].ActualWidth - stage.ActualWidth) < 1,
                $"Split panes use their own bounds immediately. Stage {stage.RenderSize}, old {known}, frames " +
                string.Join(", ", hosts.Select(h => $"{h.Tag} x={Canvas.GetLeft(h)} width={h.ActualWidth}")));
            Switch(first);
            Check(stage.Children.Count == 1 && Page(old).RenderSize == known,
                "Returning from a split discards the pane frame on the first layout.");
        }
        finally
        {
            app.Prefs.InstantMotion = motion;
            window.Close();
        }
    }
}
