namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseHiddenLifecycle(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback && !app.Windows.OfType<BrowserWindow>().Any(),
            "Hidden-window checks require a fresh, isolated fixture process.");
        CheckPackageRelaunch();
        await ExerciseWakeLatency(app, token);
        await ExerciseSitePanelScripts(app, origin, token);
        await ExerciseNotificationTarget(app, origin, token);
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.CloseButton, prefs.FloatsOnLeave, prefs.FloatsAway, prefs.Autoplay);
        prefs.SleepTabs = prefs.FloatsOnLeave = prefs.FloatsAway = false;
        prefs.Autoplay = AutoplayChoice.All;
        prefs.CloseButton = WindowAction.MinimizeToTray;
        var first = app.OpenWindow(new WindowSession(), show: false);
        var other = app.OpenWindow(new WindowSession(), show: false);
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
                // Muted canvas video can be paused by Chromium's visibility
                // policy. Play a looping, all-zero PCM audio buffer instead.
                const bytes = new Uint8Array(44 + 16000);
                const wave = new DataView(bytes.buffer);
                const stringAt = (offset, text) => bytes.set(new TextEncoder().encode(text), offset);
                stringAt(0,'RIFF'); wave.setUint32(4,bytes.length-8,true); stringAt(8,'WAVEfmt ');
                wave.setUint32(16,16,true); wave.setUint16(20,1,true); wave.setUint16(22,1,true);
                wave.setUint32(24,8000,true); wave.setUint32(28,16000,true);
                wave.setUint16(32,2,true); wave.setUint16(34,16,true);
                stringAt(36,'data'); wave.setUint32(40,16000,true);
                const fixture = new Audio(URL.createObjectURL(new Blob([bytes], {type:'audio/wav'})));
                fixture.loop = true;
                document.body.append(fixture);
                """);
            await page.Core!.CallDevToolsProtocolMethodAsync("Runtime.evaluate", """
                {"expression":"document.querySelector('audio').play().then(() => window.playbackStarted = true)",
                 "userGesture":true,"awaitPromise":true}
                """).WaitAsync(token);
            await WaitForDocumentCheck(page, "window.playbackStarted === true", "The silent fixture must start.", token);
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
            Check(!first.IsVisible && !first.IsClosed && other.IsVisible && !app.LastRegularWindowHidden(first),
                "Only the first browser should be hidden in the tray.");
            var state = await page.Execute("Array.from(document.querySelectorAll('audio'), a => [a.paused,a.ended,a.readyState])");
            var probe = await page.CheckSleep();
            Check(await page.Execute("!document.querySelector('audio').paused && !document.querySelector('audio').ended") == "true" &&
                probe is { Busy: "playing media" }, $"Another open window keeps playback alive. DOM={state}, busy={probe?.Busy ?? "quiet"}, " +
                $"answered={probe.HasValue}, suspended={page.Core?.IsSuspended}, playing={playing.PlayingAudio}.");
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
            (prefs.SleepTabs, prefs.CloseButton, prefs.FloatsOnLeave, prefs.FloatsAway, prefs.Autoplay) = previous;
        }
    }
}
