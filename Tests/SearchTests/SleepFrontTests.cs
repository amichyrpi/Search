using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabSleep(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Tab sleep uses only the loopback test pages.");
        var prefs = app.Prefs;
        var previous = (prefs.SleepTabs, prefs.SleepAfterMinutes, prefs.SavePower, prefs.CloseAfterHours,
            prefs.KeepsSitesAwake, prefs.AwakeSites, prefs.SiteNotifications);
        const string sleepCommand = "tabs.sleep";
        var priorShortcut = prefs.Shortcuts.GetValueOrDefault(sleepCommand);
        prefs.Shortcuts.Remove(sleepCommand);
        prefs.SleepTabs = true;
        prefs.SleepAfterMinutes = 120;
        prefs.SavePower = prefs.KeepsSitesAwake = prefs.SiteNotifications = true;
        prefs.CloseAfterHours = 0;
        prefs.AwakeSites = [];
        var before = new Tab { Url = origin + "/sleep-before" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [before], ActiveId = before.Id };
        var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id });
        try
        {
            await WaitFor(window.GetPage(before), "/sleep-before", token);
            var front = window.OpenTab(origin + "/sleep-front");
            var page = window.GetPage(front);
            await WaitFor(page, "/sleep-front", token);
            await page.Execute("""
                document.body.innerHTML = '<div id="box" style="height:150px;overflow:auto"><div style="height:1400px">Text</div></div><textarea id="draft"></textarea>';
                document.getElementById('box').scrollTop = 188;
                sessionStorage.setItem('testSleep', 'kept');
                """);
            var core = page.Core!;
            prefs.KeepAwake(front, true);
            Check(await window.PutToSleep(front, manual: true, leaveFront: true) == "kept awake for this site" &&
                window.Active == front && !core.IsSuspended, "A kept-awake front tab stays in front.");
            prefs.KeepAwake(front, false);
            front.Pinned = true;
            await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin,
                CoreWebView2PermissionState.Allow).WaitAsync(token);
            try
            {
                Check(await window.PutToSleep(front, manual: true, leaveFront: true) ==
                    "pinned, and its site may send notifications" && window.Active == front,
                    "A notifying pin is exempt even when sleep is explicitly requested.");
            }
            finally
            {
                await core.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin,
                    CoreWebView2PermissionState.Default).WaitAsync(token);
                front.Pinned = false;
                front.LetGo = null;
            }
            await page.CaptureBrowserPreview().WaitAsync(token);
            var preview = page.PreviewImage ?? throw new InvalidOperationException("The tab should have a preview before suspension.");
            Check(preview is BitmapImage { StreamSource: MemoryStream png } && png.GetBuffer() is not { Length: > 0 },
                "The decoded thumbnail releases the full browser capture before the tab sleeps.");
            Check(KeptPicture.Store(app.DataPath, preview, isPrivate: true) == null,
                "A private tab cannot create a disk preview.");
            var command = window.Shortcuts.Single(item => item.Id == sleepCommand);
            Check(command.Title == "Put Tab to Sleep" && command.Key == Key.None && command.Default == "",
                "Put Tab to Sleep starts without a shortcut.");
            prefs.Shortcuts[sleepCommand] = "Ctrl+Shift+F9";
            Check(window.RunShortcut(Key.F9, ModifierKeys.Control | ModifierKeys.Shift),
                "The assigned Windows shortcut invokes Put Tab to Sleep.");
            await Poll(() => core.IsSuspended ? page : null, token, "The shortcut did not suspend the front page.");
            Check(window.Active == before && space.Tabs.Contains(front),
                "The shortcut leaves the front page for the previous one and keeps its tab row.");
            Check(await window.TabMemory(front) == null && core.IsSuspended, "Hover cannot wake a sleeping page.");
            var file = await Poll(() => page.SleepingPreviewFile, token, "The sleeping tab did not release its preview to disk.");
            Check(File.Exists(file) && page.PreviewImage is { PixelWidth: > 0 } && core.IsSuspended,
                "A preview can be read from its file without waking WebView2.");
            window.Select(front);
            await Idle(window, token);
            Check(page.SleepingPreviewFile == null && !File.Exists(file), "Waking discards the temporary file.");
            Check(!core.IsSuspended && await page.Execute("""
                document.getElementById('box').scrollTop === 188 && sessionStorage.getItem('testSleep') === 'kept'
                """) == "true", "Waking preserved the live document, inner scroll position and session state.");
            var memory = await window.TabMemory(front);
            Check(memory != null && (memory.EndsWith(" MB") || memory.EndsWith(" GB")), "A live renderer reports its memory.");

            window.Select(before);
            await Idle(window, token);
            await window.CheckInactive(DateTimeOffset.UtcNow, energySaver: false, MemoryPressure.Normal);
            Check(core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal,
                "A recent tab stays warm for quick switching.");
            front.LastUsed = DateTimeOffset.UtcNow.AddMinutes(-11);
            front.LeftScreen = null;
            await window.CheckInactive(DateTimeOffset.UtcNow, energySaver: false, MemoryPressure.Normal);
            Check(!core.IsSuspended && core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Low &&
                window.GetPage(before).Core!.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal &&
                await page.Execute("sessionStorage.getItem('testSleep') === 'kept'") == "true",
                "Only the idle tab reduces memory. Later leaves its live document and storage awake.");
            window.Select(front);
            await Idle(window, token);
            Check(core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal &&
                await page.Execute("document.getElementById('box').scrollTop === 188") == "true",
                "Selecting a reduced tab restores normal memory and preserves its scroll position.");
            window.Select(before);
            await Idle(window, token);
            front.LastUsed = DateTimeOffset.UtcNow.AddMinutes(-11);
            front.LeftScreen = null;
            prefs.KeepAwake(front, true);
            await window.CheckInactive(DateTimeOffset.UtcNow, energySaver: false, MemoryPressure.Normal);
            Check(core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal,
                "A kept-awake site retains its normal memory target.");
            prefs.KeepAwake(front, false);
            await window.CheckInactive(DateTimeOffset.UtcNow, energySaver: false, MemoryPressure.Normal);
            Check(core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Low,
                "A formerly protected tab can reduce memory before sleeping.");
            await window.CheckInactive(DateTimeOffset.UtcNow, energySaver: true, MemoryPressure.Normal);
            Check(core.IsSuspended, "Energy Saver caps Later at ten minutes.");
            window.Select(front);
            await Idle(window, token);
            Check(!core.IsSuspended && core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal,
                "A reduced tab can still suspend and resume normally.");
            window.Select(before);
            await Idle(window, token);
            var measuredAt = DateTimeOffset.UtcNow;
            front.LeftScreen = null;
            front.LastUsed = measuredAt.AddSeconds(-41);
            window.SleepAfterForTest = TimeSpan.FromSeconds(42);
            await window.CheckInactive(measuredAt, energySaver: true, MemoryPressure.Normal);
            Check(!core.IsSuspended, "The benchmark interval keeps the page awake for the first 41 seconds.");
            await window.CheckInactive(measuredAt.AddSeconds(2), energySaver: true, MemoryPressure.Normal);
            Check(core.IsSuspended, "An explicit 42-second benchmark interval takes precedence over Energy Saver.");
            window.SleepAfterForTest = null;
            window.Select(front);
            await Idle(window, token);
            await page.Execute("""
                const child = document.createElement('iframe');
                child.srcdoc = '<textarea></textarea>';
                document.body.appendChild(child);
                """);
            for (var n = 0; n < 60 && await page.Execute("!!document.querySelector('iframe').contentDocument.querySelector('textarea')") != "true"; n++)
                await Task.Delay(20, token);
            await page.Execute("document.querySelector('iframe').contentDocument.querySelector('textarea').focus()");
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"frame draft"}""").WaitAsync(token);
            Check(await page.CheckSleep() is { Typed: true }, "Trusted text in a child frame protects its entire tab.");
            await page.Execute("document.querySelector('iframe').remove()");
            for (var n = 0; n < 60 && await page.CheckSleep() is not { Typed: false }; n++)
                await Task.Delay(20, token);
            Check(await page.CheckSleep() is { Typed: false }, "Detaching a frame releases its draft guard.");
            await ExercisePageDrafts(window, page, before, origin, token);
            page.FocusPage();
            await page.Execute("document.getElementById('draft').focus()");
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", """{"text":"keep this draft"}""").WaitAsync(token);
            Check(await page.CheckSleep() is { Typed: true }, "The main textarea should contain test input.");
            window.ConfirmDraftSleepForTest = () => false;
            var declined = await window.PutToSleep(front, manual: true, leaveFront: true);
            Check(declined == "cancelled" && window.Active == front && !core.IsSuspended,
                "Declining the sleep warning leaves the draft in front. " + declined);

            window.ConfirmDraftSleepForTest = () => true;
            Check(window.RunShortcut(Key.F9, ModifierKeys.Control | ModifierKeys.Shift),
                "The assigned sleep command can request confirmation for the draft.");
            await Poll(() => core.IsSuspended ? page : null, token, "Approving the draft warning should suspend the page.");
            Check(window.Active == before, "The confirmed command returns to the preceding tab.");
            window.Select(front);
            await Idle(window, token);
            Check(await page.Execute("document.getElementById('draft').value") == "\"keep this draft\"",
                "The same draft is available when the approved tab wakes.");

            window.Select(before);
            await Idle(window, token);
            var age = DateTimeOffset.UtcNow.AddDays(-2);
            front.LastUsed = age;
            front.LeftScreen = null;
            var sibling = new Tab { Url = origin + "/sleep-sibling", LastUsed = age };
            space.Tabs.Add(sibling);
            space.Splits.Add([front.Id, sibling.Id]);
            prefs.CloseAfterHours = 12;
            await window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Critical);
            Check(!core.IsSuspended && space.Tabs.Contains(front) && space.Tabs.Contains(sibling) &&
                window.Library.ArchivedTabs.Count == 0, "A draft blocks both critical-pressure sleep and retirement of its whole split.");
            await page.Execute("document.getElementById('draft').value = ''");
            await window.CloseLeftAlone(DateTimeOffset.UtcNow);
            Check(!space.Tabs.Contains(front) && !space.Tabs.Contains(sibling) && window.Active == before &&
                window.Library.ArchivedTabs.Count == 2, "Once both halves are idle the split closes and both pages enter the archive.");
            app.ClearHistory(space.Profile);
            Check(window.Library.ArchivedTabs.Count == 0, "History clearing also empties the profile archive.");
            var source = window.GetPage(before);
            StartDownload(source, origin, "/slow-download");
            var active = await Poll(() => app.Fetches.Running(space.Profile).FirstOrDefault(item =>
                item.SourceTab == before.Id), token, "A test transfer must identify its source tab.");
            var stay = window.OpenTab(origin + "/sleep-stay");
            await WaitFor(window.GetPage(stay), "/sleep-stay", token);
            before.LeftScreen = null;
            before.LastUsed = age;
            await window.CheckInactive(DateTimeOffset.UtcNow, false, MemoryPressure.Critical);
            Check(!source.IsDisposed && !source.Core!.IsSuspended && space.Tabs.Contains(before),
                "The source of a running transfer cannot sleep or close.");
            app.Fetches.Dismiss(active);
            prefs.CloseAfterHours = 0;
            window.Hide();
            await Poll(() => source.Core?.IsSuspended == true && window.GetPage(stay).Core?.IsSuspended == true ? source : null,
                token, "Tray hide should immediately put eligible pages to sleep.");
            window.Show();
            await Idle(window, token);
            Check(window.GetPage(stay).Core?.IsSuspended == false && source.Core?.IsSuspended == true,
                "Only the pages on screen wake when the window returns.");
        }
        finally
        {
            if (priorShortcut == null) prefs.Shortcuts.Remove(sleepCommand);
            else prefs.Shortcuts[sleepCommand] = priorShortcut;
            (prefs.SleepTabs, prefs.SleepAfterMinutes, prefs.SavePower, prefs.CloseAfterHours,
                prefs.KeepsSitesAwake, prefs.AwakeSites, prefs.SiteNotifications) = previous;
            app.Fetches.ForgetFolder(space.Id);
            window.CloseRequested();
        }
        await ExerciseWarmBackgroundPages(app, origin, token);
        await ExerciseSleepActivity(app, origin, token);
        await ExerciseLoadingPinClose(app, origin, token);
        await ExerciseParkedPinSleep(app, origin, token);
        await ExerciseTypedSleep(app, origin, token);
        await ExerciseSleepingWindows(app, origin, token);
        await ExerciseHiddenSleep(app, origin, token);
    }

    private static async Task ExerciseWarmBackgroundPages(App app, string origin, CancellationToken token)
    {
        var enabled = app.Prefs.SleepTabs;
        app.Prefs.SleepTabs = true;
        var window = app.OpenWindow();
        try
        {
            var pages = new List<TabPage>();
            for (var n = 0; n < 5; n++)
            {
                var route = "/warm-" + n;
                var page = window.GetPage(window.OpenTab(origin + route));
                await WaitFor(page, route, token);
                pages.Add(page);
                if (n == 0) await page.Execute("window.unsavedDraft = 'kept'");
            }
            var first = pages[0];
            await Poll(() => first.Core?.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Low
                ? first : null, token, "The least recently used page should relinquish memory after the burst.");
            Check(!first.Core!.IsSuspended && pages.Skip(1).All(page =>
                page.Core?.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal),
                "The foreground page and three most recent background pages stay warm during quick switches.");
            await Poll(() => pages.Take(4).All(page => page.Core?.MemoryUsageTargetLevel ==
                CoreWebView2MemoryUsageTargetLevel.Low) ? first : null, token,
                "Once switching settles, recent hidden pages also relinquish memory.");
            Check(pages[^1].Core!.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal &&
                pages.All(page => !page.Core!.IsSuspended), "Trimming keeps the foreground hot and every document live.");
            window.Select(first.Tab);
            await Idle(window, token);
            Check(first.Core.MemoryUsageTargetLevel == CoreWebView2MemoryUsageTargetLevel.Normal &&
                await first.Execute("window.unsavedDraft === 'kept'") == "true",
                "Switching back restores the memory target without reloading or losing the draft.");
        }
        finally
        {
            app.Prefs.SleepTabs = enabled;
            window.CloseRequested();
        }
    }
}
