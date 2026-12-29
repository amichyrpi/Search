using System.Net;
using System.Net.Sockets;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseParkedPinSleep(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.SiteNotifications, prefs.UsesSpaces);
        prefs.SleepTabs = prefs.SiteNotifications = prefs.UsesSpaces = true;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Serve(listener, token);
        var otherOrigin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var quiet = new Tab { Url = origin + "/pin-quiet", Pinned = true };
        var notifying = new Tab { Url = origin + "/pin-inbox", Pinned = true };
        var otherPort = new Tab { Url = otherOrigin + "/pin-other-port", Pinned = true };
        var parked = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [quiet, notifying, otherPort], ActiveId = quiet.Id };
        var here = new Workspace { Profile = parked.Profile, Name = "Here" };
        var window = app.OpenWindow(new WindowSession { Spaces = [parked, here], SpaceId = parked.Id }, show: false);
        try
        {
            PresentTwinWindow(window);
            var quietPage = window.GetPage(quiet);
            await WaitFor(quietPage, "/pin-quiet", token);
            window.Select(notifying, focus: false);
            var inbox = window.GetPage(notifying);
            await WaitFor(inbox, "/pin-inbox", token);
            Check(await window.PutToSleep(quiet) == "pinned", "The clock spares pins in the space on screen.");
            Check(await window.PutToSleep(quiet, manual: true) == null && quietPage.Core!.IsSuspended,
                "A quiet pin in the space on screen sleeps by hand.");
            await inbox.Core!.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin,
                CoreWebView2PermissionState.Allow).WaitAsync(token);
            window.Select(otherPort, focus: false);
            var otherPage = window.GetPage(otherPort);
            await WaitFor(otherPage, "/pin-other-port", token);
            window.ChangeSpace(here);
            otherPort.PlayingAudio = true;
            Check(await window.PutToSleep(otherPort) == "playing sound" && !otherPage.Core!.IsSuspended,
                "A parked pin playing sound stays awake even without notification permission.");
            otherPort.PlayingAudio = false;
            // Stopping playback starts the paused-track grace period. Advance
            // the fixture clock past it before checking notification exemptions.
            var now = DateTimeOffset.UtcNow.AddHours(3);
            foreach (var tab in parked.Tabs)
            {
                tab.LastUsed = now.AddHours(-3);
                tab.LeftScreen = null;
            }
            await window.CheckInactive(now, false, MemoryPressure.Normal);
            Check(!inbox.Core.IsSuspended && otherPage.Core!.IsSuspended,
                "A notifying parked pin stays awake, while a pin at a different port can sleep.");
            prefs.SiteNotifications = false;
            await window.CheckInactive(now, false, MemoryPressure.Normal);
            Check(inbox.Core.IsSuspended, "Turning off site notifications allows the parked pin to sleep.");
            window.ChangeSpace(parked);
            window.Select(notifying, focus: false);
            Check(!inbox.Core.IsSuspended && !notifying.Waiting && window.GetPage(notifying) == inbox,
                "Returning to the parked pin wakes its existing page.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.SleepTabs, prefs.SiteNotifications, prefs.UsesSpaces) = previous;
        }
    }

    private static async Task ExerciseTypedSleep(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.SleepsSelfSaving, prefs.CloseAfterHours);
        prefs.SleepTabs = true;
        prefs.SleepsSelfSaving = false;
        prefs.CloseAfterHours = 12;
        var doc = new Tab { Url = origin + "/sleep-editor-launch" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [doc], ActiveId = doc.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
        try
        {
            PresentTwinWindow(window);
            var page = window.GetPage(doc);
            await WaitFor(page, "/sleep-editor-launch", token);
            var core = page.Core!;
            core.AddWebResourceRequestedFilter("https://docs.google.com/*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) => args.Response = app.Runtime.CreateWebResourceResponse(
                new MemoryStream("<!doctype html><title>Local editor fixture</title><textarea autofocus></textarea>"u8.ToArray()),
                200, "OK", "Content-Type: text/html; charset=utf-8");
            const string path = "/document/d/fixture/edit";
            page.Navigate(new Uri("https://docs.google.com" + path));
            await WaitFor(page, path, token);
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"local editor draft"}""").WaitAsync(token);
            Check(await page.CheckSleep() is { Typed: true }, "The intercepted editor has trusted draft text.");
            window.OpenTab();
            Check(await window.PutToSleep(doc) == "holding something typed", "The autosave exception is off by default.");
            prefs.SleepsSelfSaving = true;
            Check(await window.PutToSleep(doc) == null && core.IsSuspended, "A recognized editor can sleep with the opt-in.");
            var now = DateTimeOffset.UtcNow;
            doc.LastUsed = now.AddDays(-2);
            doc.LeftScreen = null;
            await window.CloseLeftAlone(now);
            Check(space.Tabs.Contains(doc) && window.Library.ArchivedTabs.Count == 0,
                "A suspended editor's draft still protects it from automatic closure.");
        }
        finally
        {
            window.CloseRequested();
            (prefs.SleepTabs, prefs.SleepsSelfSaving, prefs.CloseAfterHours) = previous;
        }
    }

    private static async Task ExerciseSignedScroll(BrowserWindow window, TabPage page, CancellationToken token)
    {
        var other = window.OpenTab();
        foreach (var (layout, axis, offset) in new[]
        {
            ("flex-direction:column-reverse", "scrollTop", -400),
            ("direction:rtl", "scrollLeft", -400),
            ("flex-direction:column", "scrollTop", 400)
        })
        {
            window.Select(page.Tab, focus: false);
            await Idle(window, token);
            var position = $"document.querySelector('#panel').{axis}";
            Check(await page.Execute($$"""
                (() => {
                  document.body.innerHTML = '<div id="panel" style="display:flex;width:90vw;height:90vh;overflow:auto;{{layout}}"><div style="flex:none;width:3000px;height:3000px"></div></div>';
                  if ({{offset}} > 0) {
                    const list = document.createElement('div');
                    list.hidden = true;
                    list.innerHTML = '<i></i>'.repeat(61000);
                    document.body.prepend(list);
                    window.sawScroll = false;
                    document.querySelector('#panel').addEventListener('scroll', () => window.sawScroll = true, {once:true});
                  }
                  {{position}} = {{offset}};
                  document.addEventListener('resume', () => {
                    const el = document.querySelector('#panel');
                    const next = el.cloneNode(true);
                    next.firstChild.style.cssText = 'flex:none;width:95vw;height:95vh';
                    el.replaceWith(next);
                  }, {once:true});
                  return {{position}} === {{offset}};
                })()
                """) == "true", $"Set signed offset for {layout}.");
            if (offset > 0)
                await WaitForDocumentCheck(page, "window.sawScroll", "Track a panel beyond the old DOM walk limit.", token);
            window.Select(other, focus: false);
            Check(await window.PutToSleep(page.Tab, manual: true) == null, $"Suspend {layout}.");
            window.Select(page.Tab, focus: false);
            await Task.Delay(350, token);
            Check(await page.Execute(position) == "0", $"Do not clamp {layout} into a short panel.");
            await page.Execute("document.querySelector('#panel').firstChild.style.cssText='flex:none;width:3000px;height:3000px'");
            await WaitForDocumentCheck(page, position + " === " + offset, $"Restore {layout} after panel growth.", token);
        }
    }

    private static async Task ExerciseSleepingWindows(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var previous = (prefs.MirrorsTabs, prefs.MovesLivePages, prefs.CloseAfterHours, prefs.UsesSpaces,
            prefs.SpacesSpread, prefs.Layout);
        prefs.MirrorsTabs = prefs.MovesLivePages = false;
        prefs.CloseAfterHours = 0;
        app.RefreshTwins();
        var profile = "Profile-" + Guid.NewGuid().ToString("N");
        var left = new Workspace { Profile = profile };
        var right = new Workspace { Id = left.Id, Profile = profile };
        var isolated = new Workspace { Profile = profile, SeparateSignIns = true, Name = "Separate sleep fixture" };
        var first = app.OpenWindow(new WindowSession { Spaces = [left], SpaceId = left.Id }, show: false);
        var second = app.OpenWindow(new WindowSession { Spaces = [right, isolated], SpaceId = right.Id }, show: false);
        try
        {
            PresentTwinWindow(first);
            PresentTwinWindow(second);
            var one = first.OpenTab(origin + "/sleep-window-one");
            var two = second.OpenTab(origin + "/sleep-window-two");
            var onePage = first.GetPage(one);
            var twoPage = second.GetPage(two);
            await WaitFor(onePage, "/sleep-window-one", token);
            await WaitFor(twoPage, "/sleep-window-two", token);
            const string prepare = """
                document.body.innerHTML = '<div id="panel" style="height:150px;overflow:auto"><div style="height:1500px"></div></div>';
                document.getElementById('panel').scrollTop = 410;
                sessionStorage.setItem('step', location.pathname);
                """;
            await onePage.Execute(prepare);
            await twoPage.Execute(prepare);
            first.OpenTab();
            second.OpenTab();
            Check(await first.PutToSleep(one, manual: true) == null && await second.PutToSleep(two, manual: true) == null &&
                onePage.Core!.IsSuspended && twoPage.Core!.IsSuspended, "Each window can suspend its own page.");
            first.Select(one, focus: false);
            Check(twoPage.Core!.IsSuspended, "Waking one window leaves the other window's background page asleep.");
            second.Select(two, focus: false);
            const string preserved = "sessionStorage.getItem('step') === location.pathname && document.getElementById('panel').scrollTop === 410";
            Check(await onePage.Execute(preserved) == "true" && await twoPage.Execute(preserved) == "true",
                "Each restored document keeps its own session storage and inner scroll.");

            await ExerciseSignedScroll(first, onePage, token);
            prefs.MirrorsTabs = prefs.MovesLivePages = true;
            prefs.CloseAfterHours = 12;
            app.RefreshTwins();
            var oneTwin = right.Tabs.Single(tab => tab.TwinId != null && tab.TwinId == one.TwinId);
            second.Select(oneTwin, focus: false);
            first.OpenTab();
            var now = DateTimeOffset.UtcNow;
            one.LastUsed = now.AddDays(-2);
            one.LeftScreen = null;
            await first.CloseLeftAlone(now);
            Check(one.Id != oneTwin.Id && left.Tabs.Contains(one) && second.Active == oneTwin &&
                first.Library.ArchivedTabs.Count == 0, "A twin shown in another window protects the original from retirement.");
            var mirror = second.GetPage(oneTwin);
            await WaitFor(mirror, "/sleep-window-one", token);
            await mirror.Execute("document.body.innerHTML = '<textarea></textarea>'; document.querySelector('textarea').focus();");
            await mirror.Core!.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"mirror draft"}""").WaitAsync(token);
            Check(await mirror.CheckSleep() is { Typed: true }, "The mirror holds a draft in its live page.");
            second.OpenTab();
            await first.CloseLeftAlone(now);
            Check(left.Tabs.Contains(one) && first.Library.ArchivedTabs.Count == 0,
                "A mirror's recent visit protects all copies after the mirror leaves the screen.");
            oneTwin.LastUsed = one.LastUsed;
            oneTwin.LeftScreen = null;
            await first.CloseLeftAlone(now);
            Check(left.Tabs.Contains(one) && first.Library.ArchivedTabs.Count == 0,
                "A draft in a background mirror protects all the copies.");
            await mirror.Execute("document.querySelector('textarea').value = ''");
            await first.CloseLeftAlone(now);
            app.FlushTwins();
            Check(!left.Tabs.Contains(one) && !right.Tabs.Contains(oneTwin) &&
                first.Library.ArchivedTabs.Single().Url == one.Url, "Once its twin is in the background, the old tab can enter the archive.");

            prefs.MirrorsTabs = prefs.MovesLivePages = false;
            prefs.UsesSpaces = prefs.SpacesSpread = true;
            prefs.Layout = TabLayout.Sidebar;
            app.RefreshTwins();
            Check(await second.PutToSleep(two, manual: true) == null && twoPage.Core!.IsSuspended,
                "The second document is asleep before moving it.");
            var oldStore = twoPage.RuntimeProfile;
            var approvals = 0;
            second.ConfirmMoveToSeparateSignInsForTest = () => ++approvals == 1;
            second.ShowSpacesSpread();
            await Idle(second, token);
            var tabRow = VisualChildren(second).OfType<DockPanel>().Single(row => row.ContextMenu != null &&
                row.Children.OfType<Button>().Any(button => AutomationProperties.GetName(button) == two.Label));
            var move = tabRow.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Move to Space"));
            move.Items.OfType<MenuItem>().Single(item => Equals(item.Header, isolated.Name))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Check(approvals == 1 && isolated.Tabs.Contains(two) && !right.Tabs.Contains(two) &&
                two.Waiting && !second.HasLivePage(two), "The move releases the suspended view before the destination is opened.");
            second.CloseSpacesSpread();
            second.ChangeSpace(isolated);
            second.Select(two, focus: false);
            var moved = second.GetPage(two);
            await WaitFor(moved, "/sleep-window-two", token);
            Check(moved != twoPage && moved.RuntimeProfile != oldStore && await moved.Execute(
                "sessionStorage.getItem('step') === null && scrollY === 0 && !document.getElementById('panel')") == "true",
                "A sleeping page rehomed to another sign-in store opens without its former storage or scroll.");
        }
        finally
        {
            second.CloseRequested();
            first.CloseRequested();
            (prefs.MirrorsTabs, prefs.MovesLivePages, prefs.CloseAfterHours, prefs.UsesSpaces,
                prefs.SpacesSpread, prefs.Layout) = previous;
            app.RefreshTwins();
        }
    }

    private static async Task ExerciseHiddenSleep(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.CloseButton);
        prefs.SleepTabs = true;
        prefs.CloseButton = WindowAction.MinimizeToTray;
        var window = app.OpenWindow(new WindowSession { Spaces = [new Workspace
            { Profile = "Profile-" + Guid.NewGuid().ToString("N") }] }, show: false);
        // The full suite keeps a browser open between fixtures. Move those windows
        // out of the way only after our own window is visible, to avoid pausing
        // their playback or allowing them to invalidate the last-window case.
        var existing = app.Windows.OfType<BrowserWindow>().Where(candidate =>
            candidate != window && candidate.IsVisible && !candidate.PrivateWindow &&
            !candidate.Transient && !candidate.IsTucked).ToArray();
        try
        {
            PresentTwinWindow(window);
            prefs.SleepTabs = false;
            foreach (var candidate in existing) candidate.Hide();
            prefs.SleepTabs = true;
            var tabs = new List<Tab>();
            foreach (var suffix in new[] { "one", "two", "three" })
            {
                var tab = window.OpenTab(origin + "/sleep-hide-" + suffix);
                await WaitFor(window.GetPage(tab), "/sleep-hide-" + suffix, token);
                tabs.Add(tab);
            }
            var starts = new List<(Tab Tab, int AlreadyAsleep)>();
            window.HiddenSleepStartedForTest = tab =>
            {
                if (tabs.Contains(tab)) starts.Add((tab, tabs.Count(item => item.Suspended)));
            };
            window.Hide();
            var interrupted = window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Normal);
            Check(!interrupted.IsCompleted && starts.Count == 1 && starts[0].AlreadyAsleep == 0,
                "The first hide starts just one live page before returning to the dispatcher.");
            window.Show();
            await interrupted.WaitAsync(token);
            await Idle(window, token);
            Check(starts.Count == 1 && tabs.All(tab => !window.GetPage(tab).Core!.IsSuspended),
                "Returning while the hidden-window pass starts cancels the rest of the pass.");

            var page = window.GetPage(tabs[2]);
            await page.Execute("""
                const canvas = Object.assign(document.createElement('canvas'), {width: 64, height: 64});
                canvas.getContext('2d').fillRect(0, 0, 64, 64);
                const video = document.createElement('video');
                video.muted = true;
                video.srcObject = canvas.captureStream();
                document.body.append(video);
                video.play();
                """);
            Check(await page.CheckSleep() is { Busy: "playing media" }, "The hidden-window fixture is playing.");
            tabs[2].PlayingAudio = true;
            window.Players.Picture(tabs[2].Id, true);
            Check(!await page.HushHiddenPage(() => true) && await page.CheckSleep() is { Busy: "playing media" },
                "The hush pass leaves a picture-in-picture tab playing.");
            window.Players.Picture(tabs[2].Id, false);

            prefs.SleepTabs = false;
            var other = app.OpenWindow(show: false);
            try
            {
                PresentTwinWindow(other);
                window.Close();
                Check(await page.CheckSleep() is { Busy: "playing media" },
                    "Hiding one of several regular windows leaves its playback alone.");
                window.Show();
            }
            finally { other.CloseRequested(); }

            Check(app.LastRegularWindowHidden(window), "The tray test has only its own regular window visible.");
            window.Close();
            Check(!window.IsVisible && !window.IsClosed, "The close button hides the window to the tray.");
            for (var n = 0; n < 100 && await page.CheckSleep() is not { Busy: null }; n++) await Task.Delay(20, token);
            Check(await page.CheckSleep() is { Busy: null } && !page.Core!.IsSuspended,
                "Closing the last window to the tray pauses its playback even when auto-sleep is disabled.");
            tabs[2].PlayingAudio = false;
            window.Show();
            prefs.SleepTabs = true;
            starts.Clear();
            window.Hide();
            var pass = window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Normal);
            Check(!pass.IsCompleted && ReferenceEquals(pass, window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Normal)),
                "Overlapping requests join the hidden-window pass.");
            await pass.WaitAsync(token);
            Check(starts.Select(item => item.AlreadyAsleep).SequenceEqual([0, 1, 2]) &&
                starts.Select(item => item.Tab).Distinct().Count() == tabs.Count &&
                tabs.All(tab => window.GetPage(tab).Core!.IsSuspended),
                "Each hidden page starts once, only after the previous one suspended.");
            starts.Clear();
            await window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Normal).WaitAsync(token);
            Check(starts.Count == 0, "A later idle pass skips the already suspended pages.");
            window.Show();
            Check(!page.Core!.IsSuspended && tabs.Take(2).All(tab => window.GetPage(tab).Core!.IsSuspended),
                "Only the page on screen wakes on return from the tray.");
        }
        finally
        {
            (prefs.SleepTabs, prefs.CloseButton) = previous;
            foreach (var candidate in existing)
                if (!candidate.IsClosed) candidate.Show();
            window.CloseRequested();
        }
    }
}
