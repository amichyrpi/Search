namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseNativePiP(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a disposable local video for the system player.");
        var prefs = app.Prefs;
        var saved = (prefs.Autoplay, prefs.FloatStyle, prefs.FloatsOnLeave, prefs.FloatsAway, prefs.FloatFrame);
        var video = new Tab { Url = origin + "/native-picture" };
        var other = new Tab { Url = origin + "/native-other" };
        var space = new Workspace { Tabs = [video, other], ActiveId = video.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        try
        {
            prefs.Autoplay = AutoplayChoice.All;
            prefs.FloatStyle = FloatStyle.System;
            prefs.FloatsOnLeave = prefs.FloatsAway = false;
            window.ShowActivated = false;
            window.Show();
            var page = window.GetPage(video);
            await WaitFor(page, "/native-picture", token);
            var controller = page.Core;
            Check(await page.Execute(LocalMovie) == "true", "The local video was created.");
            await WaitForDocumentCheck(page, "!testMovie.paused && testMovie.readyState >= 2",
                "The local video plays before requesting system picture in picture.", token);
            var enabled = await page.Execute("document.pictureInPictureEnabled");
            Check(await page.PictureInPicture().WaitAsync(token), "The command presents the selected video.");
            var native = await page.Execute("document.pictureInPictureElement === testMovie") == "true";
            File.WriteAllText(Path.Combine(app.DataPath, "picture-mode.txt"), $"enabled={enabled}, native={native}");
            Check(page.InPicture && window.Players.IsPictured(video.Id) &&
                (native ? window.FloatingVideoWindow == null : window.FloatingVideoWindow is FloatingVideo),
                "Exactly one player holds the tab, with Search taking over when system PiP is unavailable.");
            Check(await page.Execute("!document.fullscreenElement") == "true", "Picture in picture leaves fullscreen alone.");
            if (native)
            {
                await page.Execute("testMovie.pause()");
                window.Select(other, focus: false);
                await Idle(window, token);
                Check(page.InPicture && page.Core == controller && controller is { IsSuspended: false },
                    "A paused system player keeps its background page alive.");
                window.Select(video, focus: false);
                await WaitForDocumentCheck(page, "!document.pictureInPictureElement",
                    "Returning to the video tab dismisses the system player.", token);
                Check(!page.InPicture, "Reselecting the page releases the background video hold.");
                await page.Execute("testMovie.play(); true");
                await WaitForDocumentCheck(page, "!testMovie.paused", "The video resumed.", token);
                Check(await page.PictureInPicture().WaitAsync(token) &&
                    await page.Execute("document.pictureInPictureElement === testMovie") == "true",
                    "A second explicit request opens system picture in picture.");
            }
            Check(await page.PictureInPicture().WaitAsync(token), "The command also dismisses the player.");
            await WaitForDocumentCheck(page, "!document.pictureInPictureElement",
                "The system video returned to its original document.", token);
            Check(!page.InPicture && window.FloatingVideoWindow == null && page.Core == controller,
                "The player released its hold without reloading the tab.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.Autoplay, prefs.FloatStyle, prefs.FloatsOnLeave, prefs.FloatsAway, prefs.FloatFrame) = saved;
        }
    }
}
