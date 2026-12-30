using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Input;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseScrollMediaSettings(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.BouncePages, prefs.InstantMotion, prefs.FloatsScrolled, prefs.FloatsOnLeave, prefs.FloatStyle,
            prefs.Autoplay, prefs.ShowsPlayer, prefs.ExpandPlayers, prefs.Layout, prefs.Sidebar, prefs.Narrowed);
        prefs.BouncePages = prefs.FloatsScrolled = prefs.ShowsPlayer = prefs.ExpandPlayers = true;
        prefs.InstantMotion = prefs.FloatsOnLeave = prefs.Narrowed = false;
        prefs.FloatStyle = FloatStyle.Search;
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.Autoplay = AutoplayChoice.All;
        var space = new Workspace();
        var tab = new Tab { Url = origin + "/scroll-media-settings" };
        space.Tabs.Add(tab);
        space.ActiveId = tab.Id;
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        try
        {
            var page = window.GetPage(tab);
            await WaitFor(page, "/scroll-media-settings", token);
            var core = page.Core!;
            var downloadStarted = false;
            core.DownloadStarting += (_, _) => downloadStarted = true;
            await page.Execute("window.emptyAnswerMarker = 1; const emptyFrame = document.createElement('iframe'); " +
                "emptyFrame.src = '/fixture-empty-response'; document.body.append(emptyFrame);");
            core.Navigate(origin + "/fixture-empty-response");
            await Task.Delay(350, token);
            Check(!downloadStarted && await page.Execute("emptyAnswerMarker === 1") == "true",
                "Chromium keeps the original page and does not download the empty response.");
            await page.Execute("emptyFrame.remove()");
            async Task Wheel(int deltaY, int x = 70, int y = 55) =>
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    JsonSerializer.Serialize(new { type = "mouseWheel", x, y, deltaX = 0, deltaY })).WaitAsync(token);

            await page.Execute("""
                document.body.style.minHeight = '3800px';
                window.edgeBounces = 0;
                const animateRoot = document.documentElement.animate.bind(document.documentElement);
                document.documentElement.animate = (...args) => { ++edgeBounces; return animateRoot(...args); };
                """);
            if (Design.MotionAllowed && await page.Execute("!matchMedia('(prefers-reduced-motion: reduce)').matches") == "true")
            {
                await Wheel(-130);
                await WaitForDocumentCheck(page, "edgeBounces === 1", "An enabled overscroll gesture animates the top edge.", token);
                await page.Execute("""
                    const nested = document.createElement('div');
                    nested.style = 'position:fixed;left:45px;top:35px;width:180px;height:90px;overflow:auto;overscroll-behavior:contain';
                    nested.innerHTML = '<div style="height:600px"></div>';
                    document.body.append(nested);
                    """);
                await Task.Delay(260, token);
                await Wheel(-130);
                await Task.Delay(80, token);
                Check(await page.Execute("edgeBounces === 1") == "true", "The page does not animate when a nested scroller contains overscroll.");
                await page.Execute("nested.remove(); scrollTo(0, document.body.scrollHeight);");
                await Wheel(130);
                await WaitForDocumentCheck(page, "edgeBounces === 2", "An enabled overscroll gesture animates the bottom edge.", token);
                prefs.BouncePages = false;
                window.RefreshPreferences();
                await Task.Delay(280, token);
                await Wheel(130);
                await Task.Delay(80, token);
                Check(await page.Execute("edgeBounces === 2") == "true", "Turning off bounce removes the active listener.");
                await page.Execute("scrollTo(0,0)");
            }
            else throw new InvalidOperationException("The bounce fixture requires Windows animation effects.");

            Check(await page.Execute(LocalMovie) == "true", "The fixture creates a seekable local video.");
            await page.Execute("testMovie.muted = false; testMovie.play(); true");
            await WaitForDocumentCheck(page, "testMovie.readyState >= 2 && !testMovie.paused",
                "The local video is playing before the scroll gesture.", token);
            window.Activate();
            await Idle(window, token);
            // Real pointer movement over the test page would legitimately
            // reset the idle timer in the middle of the synthetic gesture.
            var left = window.Left;
            try
            {
                window.Left = SystemParameters.VirtualScreenLeft - window.ActualWidth - 200;
                await Idle(window, token);
                await page.CheckVideoCursor(token);
            }
            finally { window.Left = left; }
            await Idle(window, token);
            Check(window.IsActive, "The scroll-to-picture-in-picture test uses a foreground browser window.");
            await page.Execute("scrollTo(0, 1000)");
            await Task.Delay(450, token);
            Check(await page.Execute("!document.pictureInPictureElement") == "true", "A scripted scroll does not open a window.");
            await page.Execute("scrollTo(0,0)");
            await Task.Delay(150, token);
            await Wheel(950);
            await WaitForDocumentCheck(page, "document.pictureInPictureElement === testMovie",
                "Scrolling the playing video out of view opens Windows picture in picture.", token);
            Check(window.FloatingVideoWindow == null, "Scroll-to-picture-in-picture leaves the page visible in the original window.");
            await Wheel(-950);
            await WaitForDocumentCheck(page, "!document.pictureInPictureElement",
                "Scrolling back returns the video to the page.", token);
            await Task.Delay(220, token);

            tab.PlayingAudio = true;
            window.OpenTab();
            await Idle(window, token);
            await page.Execute("testMovie.play(); true");
            await WaitForDocumentCheck(page, "!testMovie.paused",
                "The local video is playing in the background tab.", token);
            var card = VisualChildren(window).OfType<StackPanel>()
                .First(item => AutomationProperties.GetAutomationId(item) == "ExpandableSidebarPlayer");
            var scrubber = VisualChildren(card).OfType<Slider>()
                .First(item => AutomationProperties.GetName(item) == "Playback position");
            Check(!scrubber.IsVisible, "The row stays compact before hover.");
            card.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            for (var i = 0; i < 80 && !scrubber.IsEnabled; i++) await Task.Delay(30, token);
            var sample = await page.ReadPlaybackPosition();
            var state = await page.Execute("[testMovie.currentTime, testMovie.duration, testMovie.seekable.length, testMovie.paused]");
            Check(scrubber.IsVisible && scrubber.IsEnabled && Math.Abs(scrubber.Maximum - 30) < .1,
                $"Hover exposes the real playback duration. Visible={scrubber.IsVisible}, enabled={scrubber.IsEnabled}, " +
                $"maximum={scrubber.Maximum}, sample={sample}, video={state}.");
            var volume = VisualChildren(card).OfType<Slider>().First(item => AutomationProperties.GetName(item) == "Volume");
            Check(volume.IsEnabled && volume.Maximum == 1, "The expanded row exposes the video's volume slider.");
            volume.Value = .25;
            await WaitForDocumentCheck(page, "testMovie.volume === .25", "The sidebar changes the actual video volume.", token);
            volume.Value = 0;
            await WaitForDocumentCheck(page, "testMovie.volume === 0", "The sidebar can silence the video.", token);
            tab.PlayingAudio = false;
            await Idle(window, token);
            Check(volume.IsVisible && volume.IsEnabled && (await page.ReadPlaybackPosition())?.Volume == 0,
                "The silent video still has its original working sidebar volume control.");
            volume.Value = .25;
            await WaitForDocumentCheck(page, "testMovie.volume === .25 && !testMovie.muted",
                "The same slider restores volume without selecting the tab.", token);
            tab.PlayingAudio = true;
            scrubber.Value = 12;
            await WaitForDocumentCheck(page, "testMovie.currentTime >= 11.9 && testMovie.currentTime < 16",
                "The sidebar slider seeks the actual video.", token);
            card.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
            await Task.Delay(250, token);
            Check(!scrubber.IsVisible, "The player collapses when the pointer leaves.");

            window.Select(tab, focus: false);
            await page.Execute("try { location.assign('chrome://extensions/'); } catch {}");
            await Task.Delay(180, token);
            Check(window.Active == tab && !space.Tabs.Any(item => Address.InternalRoot(item.Url) == Address.Settings),
                "A website cannot send its tab to Extensions settings.");
            window.Navigate(Address.Destination("chrome://extensions", prefs.Engine, []).AbsoluteUri, typed: true);
            Check(window.Active?.Url == "search://settings/extensions" && prefs.SettingsPage == "Extensions",
                "Explicit address entry opens the Extensions settings page.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.BouncePages, prefs.InstantMotion, prefs.FloatsScrolled, prefs.FloatsOnLeave, prefs.FloatStyle,
                prefs.Autoplay, prefs.ShowsPlayer, prefs.ExpandPlayers, prefs.Layout, prefs.Sidebar, prefs.Narrowed) = saved;
        }
    }
}
