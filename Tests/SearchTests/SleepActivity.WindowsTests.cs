using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal string CaptureFixturePrefix => sleepProbe + ":capture:";
}


internal static partial class SmokeTest
{
    private static async Task ExerciseSleepActivity(App app, string origin, CancellationToken token)
    {
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        var tab = new Tab { Url = origin + "/sleep-call" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.CloseAfterHours);
        prefs.SleepTabs = true;
        prefs.CloseAfterHours = 12;
        try
        {
            var page = window.GetPage(tab);
            await WaitFor(page, "/sleep-call", token);
            await CheckSyntheticCapture(page);
            await page.Execute("""
                const frame = document.createElement('iframe');
                frame.srcdoc = '<p>Silent call fixture</p>';
                document.body.append(frame);
                """);
            const string frameLoaded = "!!document.querySelector('iframe').contentDocument.querySelector('p')";
            for (var attempt = 0; attempt < 60 && await page.Execute(frameLoaded) != "true"; attempt++)
                await Task.Delay(20, token);
            Check(await page.Execute(frameLoaded) == "true", "The call fixture frame loaded.");
            await CheckCaptureBadge(window, page, tab, token);
            var idle = page.SleepState;
            await page.Execute("""
                (() => {
                  const child = document.querySelector('iframe').contentWindow;
                  const peer = child.testPeer = new child.RTCPeerConnection({ iceServers: [] });
                  // Supply negotiated state without opening devices, adding tracks or connecting a peer.
                  Object.defineProperty(peer, 'connectionState', { value: 'connected', configurable: true });
                  peer.getTransceivers = () => [{ currentDirection: 'recvonly', sender: { track: null },
                    receiver: { track: { readyState: 'live', muted: true } } }];
                  peer.dispatchEvent(new child.Event('connectionstatechange'));
                })()
                """);
            await Poll(() => page.SleepState != idle ? page : null, token, "The iframe reported its new activity.");
            Check((await page.ReadSwitcherState(false)).Recording, "The switcher recognises a silent child-frame call.");
            Check(page.SleepDocument == idle.Navigation, "A call invalidates the sleep check within the same document.");
            Check(await window.PutToSleep(tab, manual: true, leaveFront: true) == "on a call" && window.Active == tab,
                "Putting the front tab to sleep keeps a silent child-frame call in front.");

            var other = window.OpenTab(origin + "/sleep-call-other");
            await WaitFor(window.GetPage(other), "/sleep-call-other", token);
            tab.LastUsed = old;
            tab.LeftScreen = null;
            await window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Critical);
            Check(space.Tabs.Contains(tab) && page.Core is
                { IsSuspended: false, MemoryUsageTargetLevel: CoreWebView2MemoryUsageTargetLevel.Normal },
                "A silent child-frame call protects a background tab from reduced memory, sleep and auto-close.");

            var active = page.SleepState;
            await page.Execute("""
                (() => {
                  const peer = document.querySelector('iframe').contentWindow.testPeer;
                  delete peer.connectionState;
                  peer.close();
                })()
                """);
            await Poll(() => page.SleepState != active ? page : null, token, "The iframe reported the call ending.");
            // The renderer reports idle before Chromium finishes closing its
            // peer connection. Retry only a declined native suspend, never a
            // positive call check, navigation or a change of document.
            var reason = await window.PutToSleep(tab);
            for (var n = 0; n < 20 && reason == "the page is still busy"; n++)
            {
                await Task.Delay(50, token);
                reason = await window.PutToSleep(tab);
            }
            Check(reason == null && page.Core?.IsSuspended == true,
                $"A tab can sleep once its call ends. Reason: {reason}, suspended: {page.Core?.IsSuspended}.");
            await window.CloseLeftAlone(DateTimeOffset.UtcNow);
            Check(!space.Tabs.Contains(tab), "Once the call ends an idle tab can retire.");
        }
        finally
        {
            (prefs.SleepTabs, prefs.CloseAfterHours) = previous;
            window.CloseRequested();
        }
        await ExercisePageMemoryBudget(app, origin, token);
    }

    private static async Task ExercisePageMemoryBudget(App app, string origin, CancellationToken token)
    {
        var prefs = app.Prefs;
        var previousChoice = prefs.OpenPageMemoryBudget;
        var previousSleep = prefs.SleepTabs;
        var windows = new List<BrowserWindow>();
        var targets = new List<(BrowserWindow Window, Tab Tab, TabPage Page)>();
        try
        {
            prefs.SleepTabs = true;
            prefs.OpenPageMemoryBudget = PageMemoryBudget.Quarter;
            for (var index = 0; index < 2; index++)
            {
                var target = new Tab { Url = origin + "/sleep-budget-target-" + index };
                var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
                    Tabs = [target], ActiveId = target.Id };
                var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
                windows.Add(window);
                PresentTwinWindow(window);
                var page = window.GetPage(target);
                await WaitFor(page, "/sleep-budget-target-" + index, token);
                window.OpenTab();
                target.LastUsed = DateTimeOffset.UtcNow.AddMinutes(-6);
                target.LeftScreen = target.LastUsed;
                targets.Add((window, target, page));
            }

            await app.EnforcePageMemoryBudget(DateTimeOffset.UtcNow, prefs.OpenPageMemoryBudget, ulong.MaxValue);
            Check(targets.All(item => item.Page.Core?.IsSuspended == false), "An ample memory budget leaves both pages awake.");
            await app.EnforcePageMemoryBudget(DateTimeOffset.UtcNow, prefs.OpenPageMemoryBudget, 1);
            Check(targets.All(item => item.Page.Core?.IsSuspended == true) &&
                targets.All(item => item.Window.Active != item.Tab),
                "The page memory budget repeats its oldest-first pass until eligible renderers sleep, leaving the selected blank tabs awake.");
        }
        finally
        {
            foreach (var window in windows) window.CloseRequested();
            (prefs.OpenPageMemoryBudget, prefs.SleepTabs) = (previousChoice, previousSleep);
        }
    }

    private static async Task CheckCaptureBadge(BrowserWindow window, TabPage page, Tab tab, CancellationToken token)
    {
        Border? Badge() => VisualChildren(window).OfType<Border>().FirstOrDefault(b =>
            AutomationProperties.GetAutomationId(b) == "TabCaptureIndicator-" + tab.Id);
        var prefix = page.CaptureFixturePrefix;
        await page.Execute($$"""
            window.chrome.webview.postMessage("{{prefix}}1");
            const recorder = document.createElement('iframe');
            recorder.id = 'recorder';
            recorder.srcdoc = '<script>window.chrome.webview.postMessage("{{prefix}}2");</script>';
            document.body.append(recorder);
            """);
        await Poll(() => tab.Capture == (CaptureDevices.Camera | CaptureDevices.Microphone) ? page : null,
            token, "Two documents reported simultaneous live streams.");
        await Idle(window, token);
        Check(Badge() is { IsVisible: true, ActualWidth: 6 } green && green.Background == Brushes.LimeGreen,
            "The live camera dot takes priority when the microphone is in use.");
        await page.Execute($"window.chrome.webview.postMessage('{prefix}0')");
        await Poll(() => tab.Capture == CaptureDevices.Microphone ? page : null, token, "Child stream survives the main stream.");
        Check(Badge() is { IsVisible: true } amber && amber.Background == Brushes.Orange,
            "The microphone dot stays visible when the camera stops.");
        await page.Execute("document.getElementById('recorder').remove()");
        await Poll(() => tab.Capture == CaptureDevices.None ? page : null, token, "Frame teardown clears the last stream.");
        Check(Badge()?.Visibility == Visibility.Collapsed, "The dot disappears after the last stream.");
        await page.Execute($"window.chrome.webview.postMessage('{prefix}8')");
        Check(tab.Capture == CaptureDevices.None, "Unknown stream bits are ignored.");
    }

    private static async Task CheckSyntheticCapture(TabPage page)
    {
        var result = await page.Execute($$"""
            (() => {
              class Track extends EventTarget {
                kind = 'video';
                readyState = 'live';
                enabled = false;
                stop() { this.readyState = 'ended'; }
                clone() { return new Track(); }
              }
              class Devices {
                getUserMedia() {
                  return {then: (resolve, reject) => {
                    this.complete = resolve;
                    this.reject = reject;
                  } };
                }
                getDisplayMedia() { return {then: resolve => resolve({getTracks: () => [screen]})}; }
              }
              const events = [];
              const chrome = {webview:{postMessage: m => {
                if (m.startsWith('sleepFixture:capture:')) events.push(Number(m.split(':')[2]));
              } } };
              const globalThis = { chrome, __officeDrafts: () => false, MediaDevices: Devices, MediaStreamTrack: Track };
              {{TabPage.SleepProbeScript("sleepFixture")}}
              const devices = new Devices(), device = new Track(), screen = new Track();
              const reason = () => globalThis.sleepFixture()[1];
              const result = [];
              devices.getUserMedia();
              result.push(reason());
              devices.reject();
              result.push(reason());
              devices.getUserMedia();
              result.push(reason());
              devices.complete({getTracks: () => [device]});
              result.push(reason());
              const mic = new Track();
              mic.kind = 'audio';
              devices.getUserMedia();
              devices.complete({getTracks: () => [mic]});
              mic.stop();
              const clone = device.clone();
              device.stop();
              result.push(reason());
              clone.stop();
              result.push(reason());
              devices.getDisplayMedia();
              result.push(reason());
              screen.readyState = 'ended';
              screen.dispatchEvent(new Event('ended'));
              result.push(reason());
              return [...result,events];
            })()
            """);
        Check(result == """["a question waiting",null,"a question waiting","on a call","on a call",null,"recording the screen",null,[1,3,1,0,4,0]]""",
            "Only pending and live capture, including muted and cloned tracks, protect the tab.");
    }
}
