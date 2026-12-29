using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePopupGestures(App app, string origin, CancellationToken token)
    {
        var window = app.OpenWindow(new WindowSession());
        try
        {
            var first = window.OpenTab(origin + "/first-gesture");
            var page = window.GetPage(first);
            await WaitFor(page, "/first-gesture", token);
            var second = window.OpenTab(origin + "/second-gesture");
            var other = window.GetPage(second);
            await WaitFor(other, "/second-gesture", token);
            window.Select(first);
            await Idle(window, token);
            var result = await page.Execute($$"""
                (() => {
                  const listeners = {}, sent = [];
                  function addEventListener(type, cb) { listeners[type] = cb; }
                  function postGesture(value) { sent.push(value); }
                  {{PopupGestureRelay.Script}}
                  const link = {tagName:'A',href:'https://other.example/x'};
                  function fire(type, data) {
                    listeners[type]({type, isTrusted:true, ...data});
                  }
                  fire('mousedown', {button:0, composedPath:()=>[{},link]});
                  fire('mousedown', {button:0, composedPath:()=>[{}]});
                  fire('keydown', {key:'Enter', composedPath:()=>[link]});
                  fire('keydown', {key:'Enter', repeat:true});
                  fire('click', {detail:0});
                  fire('keyup', {key:'Enter'});
                  fire('contextmenu', {composedPath:()=>[link]});
                  link.href += 'x'.repeat(2000);
                  fire('contextmenu', {composedPath:()=>[link]});
                  for (const key of ['Control','Shift','Escape']) fire('keydown', {key});
                  for (const type of ['click','mousedown','keydown','contextmenu']) fire(type, {isTrusted:false});
                  fire('keydown', {key:'Enter',ctrlKey:true});
                  fire('keyup', {key:'Enter'});
                  fire('keydown', {key:'Enter',ctrlKey:true,shiftKey:true});
                  fire('keyup', {key:'Enter'});
                  fire('mousedown', {button:1,shiftKey:true});
                  fire('click', {detail:0});
                  return sent;
                })()
                """);
            var sent = System.Text.Json.JsonSerializer.Deserialize<string[]>(result ?? "[]")!;
            Check(sent.SequenceEqual(["input+mouse\nhttps://other.example/x", "input+mouse", "input\nhttps://other.example/x",
                "menu+mouse\nhttps://other.example/x", "menu+mouse", "input+cmd", "input+cmd+shift", "middle+shift+mouse", "click"]),
                "The translated relay preserves modifier, link and menu handling and ignores synthetic and repeated keys.");
            await page.Execute("""
                (() => {
                  const link = document.createElement('a');
                  link.href = '/one-click';
                  link.style.cssText = 'position:fixed;inset:0;z-index:9999;background:white';
                  link.addEventListener('click', e => { if(e.isTrusted) window.open('/one-click', '_blank'); });
                  document.body.replaceChildren(link);
                  link.dispatchEvent(new MouseEvent('mousedown', {bubbles:true,ctrlKey:true}));
                })()
                """);
            await Idle(window, token);
            Check(!page.Gesture.Recent(PopupGesture.Now), "Synthetic presses cannot activate a tab.");
            var count = window.CurrentTabs.Count();
            foreach (var action in new[] { "mousePressed", "mouseReleased" })
                await page.Core!.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                    $$"""{"type":"{{action}}","x":22,"y":22,"button":"left","modifiers":2,"clickCount":1}""").WaitAsync(token);
            for (var n = 0; n < 80 && !window.CurrentTabs.Any(t => t.Url == origin + "/one-click"); n++)
                await Task.Delay(25, token);
            await Idle(window, token);
            Check(page.Gesture.Spent(PopupGesture.Now) && page.Gesture.Behind && !other.Gesture.Recent(PopupGesture.Now),
                "Only the view receiving a real Ctrl-click consumes a permission.");
            Check(window.CurrentTabs.Count() == count + 1 && first == window.Active && first.Popups.Requests.Count == 0,
                "A Ctrl-click and the site's own window.open create one background tab without a blocked duplicate.");
            var opened = window.CurrentTabs.Single(t => t.Url == origin + "/one-click");
            var background = window.GetPage(opened);
            await background.StartAsync().WaitAsync(TimeSpan.FromSeconds(5), token);
            for (var n = 0; n < 100 && background.Source?.AbsolutePath != "/one-click"; n++) await Task.Delay(25, token);
            Check(background.Source?.AbsolutePath == "/one-click",
                "The background WebView committed the link while the opener remained in front. Source " + background.Source);
            await WaitFor(background, "/one-click", token);
            // WaitFor polls with ExecuteScriptAsync, which can itself grant transient activation.
            var core = page.Core!;
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Arrived(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                if (core.Source == origin + "/after-gesture") ready.TrySetResult(args.IsSuccess);
            }
            core.NavigationCompleted += Arrived;
            try
            {
                core.Navigate(origin + "/after-gesture");
                Check(await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token), "The next document loads.");
            }
            finally { core.NavigationCompleted -= Arrived; }
            Check(!page.Gesture.Recent(PopupGesture.Now), "Navigation revokes the interaction.");
            var prefs = app.Prefs;
            var filters = (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters);
            var input = (prefs.ScrollbarsFade, prefs.Autocorrect);
            try
            {
                prefs.Shield = prefs.UsesCustomFilters = true;
                prefs.CustomFilters = "/filtered-click$popup";
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
                await Idle(window, token);
                await page.ApplyCustomFilters().WaitAsync(token);
                Check(await PageScripts.EvaluatePassive(core, "navigator.userActivation.isActive", readValue: true) == "false",
                    "Loading a page and applying filters must not grant an unprompted page transient activation.");
                prefs.ScrollbarsFade = true;
                prefs.Autocorrect = false;
                await Task.WhenAll(app.ApplyScrollbarPreference(), app.ApplyWebTypingPreference()).WaitAsync(token);
                await PageScripts.EvaluatePassive(core, """
                    (() => {
                      const frame = document.createElement('iframe');
                      frame.id = 'child';
                      frame.src = '/gesture-child';
                      frame.onload = () => frame.dataset.ready = 'true';
                      document.body.append(frame);
                    })()
                    """);
                for (var n = 0; n < 100 && await PageScripts.EvaluatePassive(core,
                    "!!document.getElementById('child').dataset.ready", readValue: true) != "true"; n++)
                    await Task.Delay(25, token);
                await Idle(window, token);
                Check(await PageScripts.EvaluatePassive(core, """
                    (() => {
                      const child = document.getElementById('child');
                      return !!child.dataset.ready && !navigator.userActivation.hasBeenActive &&
                        !child.contentWindow.navigator.userActivation.hasBeenActive &&
                        child.contentWindow.getComputedStyle(child.contentDocument.documentElement).scrollbarWidth === 'none';
                    })()
                    """, readValue: true) == "true", "Frame preferences apply without activating the frame or its parent.");
                await page.Execute("""
                    document.body.innerHTML = '<a href="/filtered-click" style="position:fixed;inset:0">Open</a>';
                    """);
                foreach (var action in new[] { "mousePressed", "mouseReleased" })
                    await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                        $$"""{"type":"{{action}}","x":22,"y":22,"button":"left","modifiers":2,"clickCount":1}""").WaitAsync(token);
                for (var n = 0; n < 80 && first.Popups.Requests.Count == 0; n++) await Task.Delay(25, token);
                Check(first.Popups.Requests.Count == 1 && window.CurrentTabs.Count() == count + 1 &&
                    page.Source?.AbsolutePath == "/after-gesture", "Ctrl-click cannot bypass the site's popup filter.");
            }
            finally
            {
                (prefs.Shield, prefs.UsesCustomFilters, prefs.CustomFilters) = filters;
                (prefs.ScrollbarsFade, prefs.Autocorrect) = input;
                await Task.WhenAll(app.ApplyScrollbarPreference(), app.ApplyWebTypingPreference()).WaitAsync(token);
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
            }
        }
        finally { window.CloseRequested(); }
    }
}
