using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private const string ScrolledBinding = "__searchScrolledPast";
    private SemaphoreSlim? scrolledSetup;
    private string? scrolledRegistration;
    private bool scrolledBindingReady;

    private bool OffersScrolledVideo => !disposed && app.Prefs.FloatsScrolled &&
        !Tab.Private && !owner.Transient && !IsPeek && !popup;

    private async Task RefreshScrolledVideo(CoreWebView2 core)
    {
        if (!OffersScrolledVideo && scrolledRegistration == null && scrolledSetup is not { CurrentCount: 0 }) return;
        var setup = scrolledSetup ??= new SemaphoreSlim(1);
        await setup.WaitAsync();
        try
        {
            if (disposed || Core != core || core.IsSuspended) return;
            if (!OffersScrolledVideo)
            {
                if (scrolledRegistration is not { } old) return;
                await Call("Page.removeScriptToEvaluateOnNewDocument", new { identifier = old });
                scrolledRegistration = null;
                var tree = await Call("Page.getFrameTree", new { });
                var frameId = tree.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
                var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = FloatWorld });
                await Call("Runtime.evaluate", new
                {
                    contextId = world.GetProperty("executionContextId").GetInt32(),
                    expression = "window.__searchScrolledVideo?.stop()"
                });
                return;
            }
            if (scrolledRegistration != null) return;
            if (!scrolledBindingReady)
            {
                await Call("Runtime.addBinding", new { name = ScrolledBinding, executionContextName = FloatWorld });
                core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled").DevToolsProtocolEventReceived +=
                    (_, args) => ReadScrolledVideo(core, args);
                scrolledBindingReady = true;
            }
            var registered = await Call("Page.addScriptToEvaluateOnNewDocument", new
            {
                worldName = FloatWorld, source = FloatWatch + FloatObserver + ScrolledWatch, runImmediately = true
            });
            scrolledRegistration = registered.GetProperty("identifier").GetString();
        }
        catch (Exception error) when (VideoError(error)) { }
        finally { setup.Release(); }

        async Task<JsonElement> Call(string method, object arguments)
        {
            using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method,
                JsonSerializer.Serialize(arguments)).WaitAsync(TimeSpan.FromSeconds(3)));
            return result.RootElement.Clone();
        }
    }

    private void ReadScrolledVideo(CoreWebView2 core, CoreWebView2DevToolsProtocolEventReceivedEventArgs args)
    {
        if (Core != core || !OffersScrolledVideo || Source is not { Scheme: "http" or "https" }) return;
        try
        {
            using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
            var message = json.RootElement;
            if (message.GetProperty("name").GetString() != ScrolledBinding) return;
            var context = message.GetProperty("executionContextId").GetInt32();
            var past = message.GetProperty("payload").GetString() == "past";
            control.Dispatcher.BeginInvoke(() =>
            {
                if (OffersScrolledVideo && Core == core) owner.ScrolledVideo(this, context, past);
            });
        }
        catch (Exception error) when (VideoError(error)) { }
    }

    private const string ScrolledWatch = """
        (() => {
          if (window !== window.top || !/^https?:$/.test(location.protocol) || window.__searchScrolledVideo ||
              typeof __searchScrolledPast !== 'function') return;
          const send = __searchScrolledPast, abort = new AbortController();
          let video, seen, out, told, timer, pageY, scrollLayout;
          let scrolled = -Infinity, input = -Infinity;
          const observer = new IntersectionObserver(entries => {
            const last = entries.at(-1);
            if (last.target !== video) return;
            out = !last.isIntersecting || last.intersectionRatio < .55;
            if (!out) seen = true;
            settle();
          }, {threshold:.55});
          // A sustained scroll can produce hundreds of callbacks. Keep one
          // timer and extend its deadline instead of replacing it each frame.
          let deadline;
          function settle() {
            if ((out && seen) === told) {
              if (timer !== undefined) { clearTimeout(timer); timer = undefined; }
              return;
            }
            deadline = performance.now() + 250;
            if (timer !== undefined) return;
            timer = setTimeout(function check() {
              const remaining = deadline - performance.now();
              if (remaining > 0) { timer = setTimeout(check, remaining); return; }
              timer = undefined;
              const past = out && seen;
              if (!video || past === told || document.hidden) return;
              if (past && (performance.now() - scrolled > 800 || video.paused || video.ended ||
                  !video.getClientRects().length)) return;
              told = past;
              send(past ? 'past' : 'visible');
            }, 250);
          }
          function pick(event) {
            if (event && !(event.target instanceof HTMLVideoElement)) return;
            if (video && document.pictureInPictureElement === video) return;
            const candidate = window.__searchFloat.candidate(true);
            if (!candidate || candidate === video) return;
            clearTimeout(timer);
            timer = undefined;
            observer.disconnect();
            if (!video) watchScroll();
            video = candidate;
            seen = out = told = false;
            observer.observe(video);
          }
          // Pages without an eligible player need no scroll or wheel measurements.
          function watchScroll() {
            pageY = scrollY;
            const record = event => {
              if (event.isTrusted && !event.defaultPrevented) input = performance.now();
            };
            const passive = {passive:true, signal:abort.signal};
            // The scroll listener below confirms actual downward movement.
            // Reading the document height here forces layout on busy feeds.
            addEventListener('wheel', event => {
              if (event.deltaY > Math.abs(event.deltaX) && !event.ctrlKey && !event.shiftKey &&
                  video.isConnected && !video.paused) record(event);
            }, passive);
            addEventListener('touchmove', record, passive);
            addEventListener('keydown', event => {
              if (!event.shiftKey && ['PageDown','ArrowDown','End',' ','Spacebar'].includes(event.key) &&
                  !event.composedPath().some(el => el.isContentEditable || /^(INPUT|TEXTAREA|SELECT|BUTTON)$/.test(el.tagName ?? '')))
                record(event);
            }, {signal:abort.signal});
            // A feed can invalidate layout inside its scroll handlers. Sample
            // the offset after layout, once per frame, even on a fixed-size root.
            scrollLayout = new ResizeObserver(() => {
              scrollLayout.disconnect();
              const y = scrollY;
              if (y > pageY && performance.now() - input < 800) { scrolled = performance.now(); settle(); }
              pageY = y;
            });
            addEventListener('scroll', () => {
              if (document.documentElement) scrollLayout.observe(document.documentElement);
            }, passive);
          }
          for (const event of ['playing','volumechange'])
            document.addEventListener(event, pick, {capture:true, signal:abort.signal});
          document.addEventListener('leavepictureinpicture', () => {
            // A manual dismissal stays dismissed until the video is visible again.
            if (out) seen = false;
          }, {capture:true, signal:abort.signal});
          window.__searchScrolledVideo = {
            pastVideo: () => told && out && seen && !video?.paused && video?.isConnected ? video : null,
            stop: () => {
              clearTimeout(timer);
              abort.abort();
              observer.disconnect();
              scrollLayout?.disconnect();
              delete window.__searchScrolledVideo;
            }
          };
          pick();
        })();
        """;
}
