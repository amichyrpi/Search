namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseHiddenLifecycle(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback && !app.Windows.OfType<BrowserWindow>().Any(),
            "Hidden-window checks require a fresh, isolated fixture process.");
        CheckPackageRelaunch();
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.CloseButton, prefs.FloatsOnLeave, prefs.FloatsAway);
        prefs.SleepTabs = prefs.FloatsOnLeave = prefs.FloatsAway = false;
        prefs.CloseButton = WindowAction.MinimizeToTray;
        var first = app.OpenWindow(show: false);
        var other = app.OpenWindow(show: false);
        try
        {
            ShowCloakedFixture(first);
            ShowCloakedFixture(other);
            var panel = new Window { Owner = first, Width = 320, Height = 200, WindowStyle = WindowStyle.ToolWindow };
            var popover = new Window { Width = 80, Height = 60, WindowStyle = WindowStyle.None };
            try
            {
                ShowCloakedFixture(panel);
                popover.Owner = panel;
                ShowCloakedFixture(popover);
                await Idle(first, token);
                foreach (var window in new Window[] { first, other, panel, popover }) CheckCloakedFixture(window);
            }
            finally { popover.Close(); panel.Close(); }

            var quiet = other.OpenTab(origin + "/hush-quiet");
            var playing = first.OpenTab(origin + "/hush-playing");
            var page = first.GetPage(playing);
            await WaitFor(other.GetPage(quiet), "/hush-quiet", token);
            await WaitFor(page, "/hush-playing", token);
            DateTimeOffset SavedUse() => first.Capture().Spaces.SelectMany(space => space.Tabs)
                .Single(tab => tab.Id == playing.Id).LastUsed;
            playing.LastUsed = DateTimeOffset.UnixEpoch;
            var start = DateTimeOffset.UtcNow;
            Check(SavedUse() >= start && playing.LastUsed == DateTimeOffset.UnixEpoch,
                "A visible browser refreshes only the saved tab's timestamp.");
            await page.Execute("""
                const canvas = Object.assign(document.createElement('canvas'), {width:64, height:64});
                canvas.getContext('2d').fillRect(0,0,64,64);
                const video = document.createElement('video');
                video.muted = true;
                video.srcObject = canvas.captureStream();
                document.body.append(video);
                video.play();
                """);
            Check(await page.CheckSleep() is { Busy: "playing media" }, "The silent fixture is playing.");
            playing.PlayingAudio = true;
            first.Players.Picture(playing.Id, true);
            Check(!await page.HushHiddenPage(() => true) && !await other.GetPage(quiet).HushHiddenPage(() => true),
                "Neither a floated page nor a quiet one should receive a pause command.");
            first.Players.Picture(playing.Id, false);
            Check(!await page.HushHiddenPage(() => false), "A reopened window cancels an outstanding hush.");
            first.Close();
            await Idle(other, token);
            Check(SavedUse() == playing.LastUsed, "A hidden browser leaves its selected page's timestamp alone.");
            Check(!first.IsVisible && !first.IsClosed && other.IsVisible &&
                await page.CheckSleep() is { Busy: "playing media" }, "Another open window keeps playback alive.");
            other.Close();
            for (var n = 0; n < 100 && await page.CheckSleep() is not { Busy: null }; n++) await Task.Delay(30, token);
            Check(!other.IsVisible && !other.IsClosed && await page.CheckSleep() is { Busy: null } &&
                !page.Core!.IsSuspended, "Hiding the last window pauses audio in an earlier hidden sibling.");
            playing.PlayingAudio = false;
        }
        finally
        {
            if (!first.IsClosed) first.CloseRequested();
            if (!other.IsClosed) other.CloseRequested();
            (prefs.SleepTabs, prefs.CloseButton, prefs.FloatsOnLeave, prefs.FloatsAway) = previous;
        }
    }
}
