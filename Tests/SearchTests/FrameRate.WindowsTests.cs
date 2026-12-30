using System.Text.Json;
using System.Windows.Interop;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal bool VideoPacingActive => videoPacing;
}

internal static partial class SmokeTest
{
    internal static async Task ExerciseFrameRate(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Page refresh tests require an isolated profile and a loopback fixture.");
        Check(FrameRateWindows.Read(0).DisplayRefreshHz is null, "A window without an HWND has no display reading.");

        var window = app.OpenWindow(new WindowSession());
        var original = window.Prefs.FastPages;
        try
        {
            const string path = "/page-refresh";
            var tab = window.OpenTab(origin + path);
            var page = window.GetPage(tab);
            await WaitFor(page, path, token);
            window.ShowSettingsCategory("Browsing");
            await Idle(window, token);
            var view = VisualChildren(window).OfType<WpfSettings>().Single();
            var disclosure = VisualChildren(view).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Advanced Browsing settings");
            if (AutomationProperties.GetItemStatus(disclosure) != "Expanded")
                disclosure.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var track = VisualChildren(view).OfType<Border>().Single(border =>
                AutomationProperties.GetName(border) == FrameRate.Title);
            Check(track.IsEnabled, "The pinned WebView2 runtime exposes frame pacing.");
            var status = FrameRateWindows.Read(new WindowInteropHelper(window).Handle);
            foreach (var (label, mode) in new[] { ("Never", FastPages.Never), ("On power", FastPages.OnPower), ("Always", FastPages.Always) })
            {
                var choice = VisualChildren(track).OfType<RadioButton>().Single(button =>
                    AutomationProperties.GetName(button) == label);
                choice.IsChecked = true;
                Check(window.Prefs.FastPages == mode && FrameRateWindows.Divider(page.FindView) == FrameRate.Divider(mode, status),
                    $"The {label} Settings choice reaches the live page's frame pacing policy.");
            }
            window.CloseSettings();
            await Idle(window, token);
            window.Select(tab);
            CheckFramePolicy(window, page.FindView);
            await CheckPageRefresh(window, page.Core!, token);
            await CheckVideoRefresh(window, page, token);
        }
        finally
        {
            window.Prefs.FastPages = original;
            app.RefreshFrameRate();
            window.CloseRequested();
        }
    }

    private static void CheckFramePolicy(BrowserWindow window, Microsoft.Web.WebView2.Wpf.WebView2CompositionControl view)
    {
        var original = window.Prefs.FastPages;
        try
        {
            foreach (var (mode, battery, pluggedIn) in new[]
            {
                (FastPages.Never, 2, 2),
                (FastPages.OnPower, 2, 1),
                (FastPages.Always, 1, 1),
            })
            {
                window.Prefs.FastPages = mode;
                FrameRateWindows.Apply(window, new(120, PagePowerSource.Battery, false));
                Check(FrameRateWindows.Divider(view) == battery,
                    $"{mode} applies its synthetic battery policy immediately.");
                FrameRateWindows.Apply(window, new(120, PagePowerSource.PluggedIn, false));
                Check(FrameRateWindows.Divider(view) == pluggedIn,
                    $"{mode} applies its synthetic plugged-in policy immediately.");
            }

            window.Prefs.FastPages = FastPages.Never;
            FrameRateWindows.Apply(window, new(120, PagePowerSource.Battery, false));
            Check(FrameRateWindows.Divider(view) == 2, "A synthetic move to a fast display updates the Never policy immediately.");
            FrameRateWindows.Apply(window, new(60, PagePowerSource.Battery, false));
            Check(FrameRateWindows.Divider(view) == 1, "A synthetic move to a 60 Hz display updates the divider immediately.");
            window.Prefs.FastPages = FastPages.Always;
            FrameRateWindows.Apply(window, new(60, PagePowerSource.Battery, false));
            Check(FrameRateWindows.Divider(view) == 1, "Always presents every available frame after a synthetic display change.");
        }
        finally
        {
            window.Prefs.FastPages = original;
            FrameRateWindows.RefreshAll();
        }
    }

    private static async Task CheckVideoRefresh(BrowserWindow window, TabPage page, CancellationToken token)
    {
        window.Prefs.FastPages = FastPages.Never;
        FrameRateWindows.Apply(window, new(120, PagePowerSource.Battery, false));
        Check(FrameRateWindows.Divider(page.FindView) == 2, "The page starts at reduced capture cadence.");
        await page.Core!.ExecuteScriptAsync("""
            (() => {
                const canvas = document.createElement('canvas');
                const video = document.createElement('video');
                video.muted = true;
                document.body.append(video);
                video.srcObject = canvas.captureStream(10);
                const timer = setInterval(() => canvas.getContext('2d').fillRect(0,0,20,20), 80);
                video.play();
                window.stopProbe = () => {
                    clearInterval(timer);
                    video.pause();
                    video.srcObject.getTracks().forEach(track => track.stop());
                    video.remove();
                };
            })()
            """).WaitAsync(token);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        // A monitor refresh can also produce a divider of one. Wait for the
        // real media notification before simulating the next display change.
        while (!page.VideoPacingActive) await Task.Delay(20, limit.Token);
        Check(FrameRateWindows.Divider(page.FindView) == 1, "Muted playback removes the capture divider.");
        Check(!page.Tab.PlayingAudio, "Muted video gets full capture cadence without claiming audio.");
        FrameRateWindows.Apply(window, new(240, PagePowerSource.Battery, false));
        Check(FrameRateWindows.Divider(page.FindView) == 1, "Playback keeps full cadence across display changes.");
        await page.Core.ExecuteScriptAsync("window.stopProbe()").WaitAsync(token);
        while (page.VideoPacingActive) await Task.Delay(20, limit.Token);
        Check(FrameRateWindows.Divider(page.FindView) == 4, "Stopping playback restores the new display policy.");
    }

    private static async Task CheckPageRefresh(BrowserWindow window, CoreWebView2 core, CancellationToken token)
    {
        var handle = new WindowInteropHelper(window).Handle;
        Check(handle != 0, "The page refresh status uses the browser window's HWND.");

        const string start = """
            (() => {
                if (!Function.prototype.toString.call(window.requestAnimationFrame).includes('[native code]') ||
                    !Function.prototype.toString.call(window.cancelAnimationFrame).includes('[native code]')) return false;
                const field = document.createElement('input');
                field.value = 'typing';
                document.body.prepend(field);
                field.focus();
                field.setSelectionRange(2, 4);
                let frames = 0;
                let visibilityChanges = 0;
                let animation;
                function draw() {
                    field.style.borderColor = 'hsl(' + (++frames % 360) + ' 80% 50%)';
                    animation = requestAnimationFrame(draw);
                }
                function visibilityChanged() { ++visibilityChanges; }
                document.addEventListener('visibilitychange', visibilityChanged);
                animation = requestAnimationFrame(draw);
                window.searchFrameRateProbe = {
                    read: () => [frames, document.visibilityState, visibilityChanges,
                        document.activeElement === field, field.selectionStart, field.selectionEnd],
                    stop: () => {
                        cancelAnimationFrame(animation);
                        document.removeEventListener('visibilitychange', visibilityChanged);
                        field.remove();
                        delete window.searchFrameRateProbe;
                    }
                };
                return document.activeElement === field && document.visibilityState === 'visible';
            })()
            """;

        try
        {
            Check(await core.ExecuteScriptAsync(start).WaitAsync(token) == "true",
                "The visible page has native animation APIs and can focus a field.");
            var startFrame = await Frame();
            var status = FrameRateWindows.Read(handle);
            Check(status.DisplayRefreshHz is null or > 1, "The display reading is a real refresh rate or unavailable.");
            Check(FrameRate.Describe(status).Contains("WebView2 and Windows manage page refresh.", StringComparison.Ordinal),
                "The status attributes page cadence to the runtime and Windows.");

            var frame = startFrame;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            while (frame <= startFrame)
            {
                await Task.Delay(30, wait.Token);
                frame = await Frame().WaitAsync(wait.Token);
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
                await core.ExecuteScriptAsync("window.searchFrameRateProbe?.stop()").WaitAsync(token);
        }

        async Task<int> Frame()
        {
            var json = await core.ExecuteScriptAsync("window.searchFrameRateProbe.read()").WaitAsync(token);
            using var result = JsonDocument.Parse(json);
            var state = result.RootElement;
            Check(state.ValueKind == JsonValueKind.Array && state[1].GetString() == "visible" &&
                state[2].GetInt32() == 0 && state[3].GetBoolean() &&
                state[4].GetInt32() == 2 && state[5].GetInt32() == 4,
                "Reading refresh status preserves the live document, visibility, focus and selection.");
            return state[0].GetInt32();
        }
    }
}
