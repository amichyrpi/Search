using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class YouTubePiPSkip
{
    internal static bool Applies(Uri? page) => page is { IsAbsoluteUri: true, Scheme: "https",
        IdnHost: "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" or
            "youtube-nocookie.com" or "www.youtube-nocookie.com" };

    // Chromium on Windows activates an access key on Alt+character. Send
    // only that character to this WebView, never to the foreground window.
    internal static Task Activate(CoreWebView2 core) => core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent",
        """{"type":"char","modifiers":1,"key":"9","code":"Digit9","windowsVirtualKeyCode":57,"text":"9","unmodifiedText":"9"}""")
        .WaitAsync(TimeSpan.FromSeconds(1));

    internal const string Script = """
          let disarm;
          function offerSkip(video, arm) {
            if (window !== window.top || !video?.matches('video[data-office-float]') ||
                document.activeElement?.matches('iframe,frame') || document.querySelector('[accesskey~="9"]')) return false;
            const player = video.closest('.html5-video-player.ad-showing');
            if (!player) return false;
            for (const button of player.querySelectorAll('button.ytp-skip-ad-button, button.ytp-ad-skip-button-modern, button.ytp-ad-skip-button')) {
              if (button.closest('[hidden],[inert],[aria-hidden=true],[aria-disabled=true],:disabled') ||
                  getComputedStyle(button).pointerEvents === 'none') continue;
              const rect = button.getBoundingClientRect();
              if (!rect.width || !rect.height) continue;
              // Ignore visibility inherited from the floating player's own sheet.
              let hidden = false;
              for (let node = button; node && node !== player; node = node.parentElement)
                if (getComputedStyle(node).opacity === '0' || node.style.visibility === 'hidden') hidden = true;
              if (hidden) continue;
              if (!arm) return true;
              const previous = button.getAttribute('accesskey');
              function accepted(event) { if (event.isTrusted) restore(); }
              function restore() {
                clearTimeout(timeout);
                button.removeEventListener('click', accepted, true);
                disarm = null;
                if (button.getAttribute('accesskey') !== '9') return;
                if (previous === null) button.removeAttribute('accesskey');
                else button.setAttribute('accesskey', previous);
              }
              disarm?.();
              disarm = restore;
              button.setAttribute('accesskey', '9');
              button.addEventListener('click', accepted, true);
              const timeout = setTimeout(restore, 500);
              // WebView2 currently omits accessKeyLabel. If supplied, reject
              // an unexpected modifier rather than sending the wrong chord.
              const label = button.accessKeyLabel;
              if (label !== undefined && label !== 'Alt+9') { restore(); return false; }
              return true;
            }
            return false;
          }

        """;
}

internal sealed partial class TabPage
{
    internal bool InPicture => owner.Players.IsPictured(Tab.Id) || owner.Players.Holds.Held(Tab.Id);
    internal bool VideoSeen { get; private set; }
    internal bool MayHaveVideo => VideoSeen || noisy;

    private string PictureEvents() => "\n" + $$"""
        ;(() => {
          function plays(e) {
            if (!e.isTrusted || !(e.target instanceof HTMLVideoElement)) return;
            window.chrome.webview.postMessage("video-{{channel}}");
            document.removeEventListener('playing', plays, true);
          }
          document.addEventListener('playing', plays, true);
          window.addEventListener('pageshow', e => {
            if (e.persisted && document.querySelector('video')) window.chrome.webview.postMessage("video-{{channel}}");
          });
          if (window !== window.top) return;
          const picture = e => {
            if (e.isTrusted) window.chrome.webview.postMessage({channel:'{{channel}}', kind:'picture',
              value:e.type === 'enterpictureinpicture' ? 'entered' : 'left'});
          };
          document.addEventListener('enterpictureinpicture', picture, true);
          document.addEventListener('leavepictureinpicture', picture, true);
        })();
        """;

    internal Task<bool> PictureInPicture() => owner.ToggleFloatingVideo(this);

    private const string FloatWorld = "Search.FloatingVideo";

    private async Task InstallFloatObserver(CoreWebView2 core)
    {
        core.SourceChanged += (_, e) => { if (e.IsNewDocument) VideoSeen = false; };
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.addScriptToEvaluateOnNewDocument",
                JsonSerializer.Serialize(new { worldName = FloatWorld, source = FloatWatch }));
            await RefreshScrolledVideo(core);
        }
        catch (Exception error) when (VideoError(error)) { }
    }

    private static bool VideoError(Exception error) => error is InvalidOperationException or COMException or
        TimeoutException or OperationCanceledException or KeyNotFoundException or JsonException or ArgumentException;

    // Media elements stay in their original frame. Only playback state and a
    // bounded opening still cross into the host. A site cannot open a panel
    // using a web message or substitute a command handler in its own world.
    internal sealed class Movie(TabPage page, CoreWebView2 core, ulong navigation, string source)
    {
        private readonly string id = Guid.NewGuid().ToString("N");
        private int context;
        internal TabPage Page => page;
        internal bool Current => !page.disposed && page.Core == core && navigation == page.currentNavigationId &&
            string.Equals(source, core.Source, StringComparison.Ordinal);
        internal bool Native { get; private set; }
        internal bool Meeting { get; private set; }
        internal bool EndedNative { get; private set; }
        internal bool Playing { get; private set; }
        internal bool SkipAd { get; private set; }
        internal double Progress { get; private set; }
        internal bool Available { get; private set; }
        internal bool HasPicture { get; private set; }
        private BitmapSource? openingStill;
        internal BitmapSource? TakeOpeningStill()
        {
            var still = openingStill;
            openingStill = null;
            return still;
        }

        private static BitmapSource? DecodeStill(string value)
        {
            const string prefix = "data:image/jpeg;base64,";
            if (value.Length > 256 * 1024 || !value.StartsWith(prefix, StringComparison.Ordinal)) return null;
            try
            {
                using var buffer = new MemoryStream(Convert.FromBase64String(value[prefix.Length..]));
                var image = new JpegBitmapDecoder(buffer, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
                return image.PixelWidth <= 480 && image.PixelHeight <= 270 ? image : null;
            }
            catch (Exception e) when (e is FormatException or IOException or NotSupportedException || VideoError(e))
            {
                return null;
            }
        }
        internal bool InContext(int executionContext) => context == executionContext;

        private async Task<JsonDocument> Call(string method, object parameters) =>
            JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters))
                .WaitAsync(TimeSpan.FromSeconds(3)));

        private async Task<JsonElement> Run(string expression, bool gesture = false)
        {
            if (page.Core != core || context == 0) return default;
            using var reply = await Call("Runtime.evaluate", new
            {
                contextId = context, expression, awaitPromise = true, returnByValue = true, userGesture = gesture
            });
            return reply.RootElement.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
        }

        internal async Task<bool> Find(bool automatic, bool system, bool meeting, Func<bool> pending, int scrollContext)
        {
            if (scrollContext != 0)
            {
                if (!pending() || !Current) return false;
                context = scrollContext;
                var options = JsonSerializer.Serialize(new { automatic = true, system = true, meeting = false, scrolled = true, id });
                var result = await Run("window.__searchFloat?.find(" + options + ")", gesture: true);
                return Native = result.ValueKind == JsonValueKind.String && result.GetString() == "native";
            }
            using var tree = await Call("Page.getFrameTree", new { });
            if (!pending() || !Current) return false;
            static IEnumerable<string> Frames(JsonElement tree)
            {
                if (tree.GetProperty("frame").GetProperty("id").GetString() is { } id) yield return id;
                if (!tree.TryGetProperty("childFrames", out var children)) yield break;
                foreach (var child in children.EnumerateArray())
                    foreach (var frame in Frames(child)) yield return frame;
            }
            // First try the top document. Only descend into embedded players
            // when the main document did not have a video to offer.
            var frames = Frames(tree.RootElement.GetProperty("frameTree")).Take(meeting ? 1 : 32);
            foreach (var frameId in frames)
            {
                if (!pending() || !Current) break;
                try
                {
                    using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = FloatWorld });
                    // A stale probe must never run find(), which would first
                    // dismantle a newer picture in the same isolated world.
                    if (!pending() || !Current) break;
                    context = world.RootElement.GetProperty("executionContextId").GetInt32();
                    var flags = JsonSerializer.Serialize(new { automatic, system, meeting, id });
                    var result = await Run(FloatWatch + FloatObserver + "\nwindow.__searchFloat.find(" + flags + ")",
                        !automatic && system);
                    if (result.ValueKind != JsonValueKind.String) continue;
                    switch (result.GetString())
                    {
                        case "exit": EndedNative = true; return true;
                        case "native": Native = true; return true;
                        case "meeting": Meeting = true; return true;
                        case "video": return true;
                        case string frame when frame.StartsWith("data:image/jpeg;", StringComparison.Ordinal):
                            openingStill = DecodeStill(frame);
                            return true;
                    }
                }
                catch (Exception error) when (VideoError(error)) { }
            }
            return false;
        }

        internal async Task Refresh(string command = "")
        {
            if (!Current) { Available = false; return; }
            try
            {
                var skip = page.app.Prefs.FloatYouTubeSkipAd && YouTubePiPSkip.Applies(page.Source);
                var args = JsonSerializer.Serialize(new { command, skip, id });
                var state = await Run("window.__searchFloat?.state(" + args + ")", command == "playPause");
                Available = state.ValueKind == JsonValueKind.Object && state.GetProperty("available").GetBoolean();
                if (!Available) return;
                HasPicture = Meeting || state.GetProperty("picture").GetBoolean();
                Playing = state.GetProperty("playing").GetBoolean();
                SkipAd = state.GetProperty("skip").GetBoolean();
                Progress = state.GetProperty("progress").GetDouble();
                if (command == "skip" && SkipAd && Current && page.owner.IsFloating(this) &&
                    page.app.Prefs.FloatYouTubeSkipAd && YouTubePiPSkip.Applies(page.Source))
                {
                    try { await YouTubePiPSkip.Activate(core); }
                    catch (Exception error) when (VideoError(error)) { }
                }
            }
            catch (Exception error) when (VideoError(error)) { Available = false; }
        }

        internal async Task Return()
        {
            try { await Run("window.__searchFloat?.land('" + id + "')"); }
            catch (Exception error) when (VideoError(error)) { }
        }
    }

    internal async Task<Movie?> LiftMovie(bool automatic, bool system, bool meeting, Func<bool> pending, int scrollContext = 0)
    {
        if (disposed || IsPeek || Loading || Core is not { IsSuspended: false, ContainsFullScreenElement: false } core ||
            owner.PageFillsScreen(this) || control.Parent != container) return null;
        var movie = new Movie(this, core, currentNavigationId, core.Source);
        try { return await movie.Find(automatic, system, meeting, pending, scrollContext) ? movie : null; }
        catch (Exception error) when (VideoError(error)) { return null; }
    }

    private FrameworkElement? floatingPlaceholder;

    internal void PresentMovie(Grid layer, bool meeting, Action back)
    {
        container.Children.Remove(control);
        layer.Children.Insert(0, control);
        control.IsHitTestVisible = control.Focusable = meeting;
        control.Visibility = Visibility.Visible;
        var button = Design.Button("Return video to tab", "Return video to tab", back, "Tile");
        button.HorizontalAlignment = HorizontalAlignment.Center;
        button.VerticalAlignment = VerticalAlignment.Center;
        floatingPlaceholder = button;
        container.Children.Add(button);
    }

    internal void ReturnMovie(Grid layer)
    {
        layer.Children.Remove(control);
        if (floatingPlaceholder != null) container.Children.Remove(floatingPlaceholder);
        floatingPlaceholder = null;
        if (disposed) return;
        control.IsHitTestVisible = control.Focusable = true;
        if (control.Parent == null) container.Children.Insert(0, control);
        control.Visibility = visible ? Visibility.Visible : Visibility.Hidden;
    }

    // Install in a DevTools isolated world in each frame. Media and styles
    // are never copied between origins. Restoring drops only our sheets and
    // markers, preserving site handlers, scroll position and inline styles.
    private const string FloatWatch = """
        (() => {
          if (window.__searchWatched) return;
          const heard = new WeakSet();
          let unseen = new WeakSet();
          // A pause that survives seeing the page again was intentional.
          // Never carry it over into the next hidden interval.
          document.addEventListener('visibilitychange', () => {
            if (!document.hidden) unseen = new WeakSet();
          }, true);
          const watch = e => {
            const v = e.target;
            if (!e.isTrusted || !(v instanceof HTMLVideoElement)) return;
            if (e.type === 'emptied') { heard.delete(v); unseen.delete(v); return; }
            if (v.paused) {
              if (e.type === 'pause' && document.hidden) unseen.add(v);
              return;
            }
            unseen.delete(v);
            if (!v.muted && v.volume > 0) heard.add(v);
          };
          for (const name of ['playing','play','volumechange','pause','emptied'])
            document.addEventListener(name,watch,true);
          window.__searchWatched = {heard, unseen: v => unseen.has(v)};
        })();
        """;

    private const string FloatObserver = """
        (() => {
          if (window.__searchFloat) return;
          const {heard,unseen} = window.__searchWatched;
          let video, native, meeting, missing, reason, active, rollback = [];
          function real(v) {
            if (v.srcObject instanceof MediaStream || (!heard.has(v) && (v.muted || !v.volume))) return false;
            if (Number.isFinite(v.duration) && v.duration > 0 && v.duration < 10) return false;
            const r = v.getBoundingClientRect();
            if (r.width * r.height < 320 * 180) return false;
            for (let p = v; p && p !== document.body; p = p.parentElement) {
              if (p.matches('a[href]')) return false;
              const s = [p.tagName,p.id,p.className].join(' ');
              if (/(^|[\s_-])(preview|thumbnail)(?=$|[\s_-])/i.test(s) ||
                  /(^|[\s_-])(preview|thumbnail)[A-Z]/.test(s)) return false;
            }
            return true;
          }
          function candidate(automatic, paused = false) {
            if (document.featurePolicy?.allowsFeature('picture-in-picture') === false) return;
            let best, area = 0;
            for (const v of document.querySelectorAll('video')) {
              if (v.disablePictureInPicture || v.ended || v.error || v.readyState < 2 ||
                  !paused && v.paused && !(document.hidden && unseen(v)) || !v.videoWidth || !v.videoHeight) continue;
              const rect = v.getBoundingClientRect(), size = rect.width * rect.height;
              if (size <= area || automatic && !real(v)) continue;
              const style = getComputedStyle(v);
              if (style.visibility !== 'visible' || style.opacity === '0') continue;
              best = v;
              area = size;
            }
            return best;
          }
          function inCall() {
            return window === window.top && location.origin === 'https://meet.google.com' &&
              !!document.querySelector('[data-participant-id], [data-is-muted], [data-requested-participant-id]') &&
              Array.from(document.querySelectorAll('video')).some(v =>
                v.srcObject instanceof MediaStream && v.srcObject.active);
          }
          function isolate(item) {
            const doc = item.ownerDocument;
            const sheet = new doc.defaultView.CSSStyleSheet();
            sheet.replaceSync(
              'html,body{background:black!important;overflow:hidden!important}' +
              'html,body,body *{visibility:hidden!important}' +
              'html,body,[data-office-player-parent]{transform:none!important;contain:none!important;' +
                'filter:none!important;perspective:none!important;overflow:visible!important;' +
                'clip-path:none!important;will-change:auto!important;content-visibility:visible!important}' +
              'html,body{overflow:hidden!important}' +
              '[data-office-float]{visibility:visible!important;position:fixed!important;inset:0!important;' +
                'width:100vw!important;height:100vh!important;max-width:none!important;max-height:none!important;' +
                'min-width:0!important;min-height:0!important;border:none!important;margin:0!important;' +
                'padding:0!important;object-fit:contain!important;transform:none!important;' +
                'opacity:1!important;z-index:2147483647!important;background:black!important}');
            const tag = (el,key) => {
              if (el.hasAttribute(key)) return;
              el.setAttribute(key,'');
              rollback.push(() => el.removeAttribute(key));
            };
            tag(item,'data-office-float');
            for (let p = item.parentElement; p && p !== doc.body; p = p.parentElement) tag(p,'data-office-player-parent');
            doc.adoptedStyleSheets = [...doc.adoptedStyleSheets,sheet];
            rollback.push(() => { doc.adoptedStyleSheets = doc.adoptedStyleSheets.filter(s => s !== sheet); });
          }
          function clear() {
            disarm?.();
            for (const restore of rollback.reverse()) try { restore(); } catch {}
            rollback = [];
          }
          function alone(v) {
            try {
              let w = window;
              const chain = [v];
              while (w !== w.top) {
                if (!w.frameElement) return false;
                chain.push(w.frameElement);
                w = w.parent;
              }
              for (const item of chain) isolate(item);
              return true;
            } catch { clear(); return false; }
          }
          function land(id) {
            if (active !== id) return;
            clear();
            if (native && document.pictureInPictureElement === video)
              document.exitPictureInPicture().catch(() => {});
            active = video = native = meeting = reason = null;
          }
          // A detached canvas samples just the chosen video. Respect the
          // browser's origin checks and never capture calls or protected video.
          function still(v) {
            if (v.srcObject || v.mediaKeys || v.readyState < 2 || !v.videoWidth || !v.videoHeight) return;
            try {
              const scale = Math.min(1,480/v.videoWidth,270/v.videoHeight);
              const canvas = document.createElement('canvas');
              canvas.width = Math.max(1,Math.round(v.videoWidth*scale));
              canvas.height = Math.max(1,Math.round(v.videoHeight*scale));
              canvas.getContext('2d',{alpha:false}).drawImage(v,0,0,canvas.width,canvas.height);
              const frame = canvas.toDataURL('image/jpeg',.8);
              if (frame.startsWith('data:image/jpeg;base64,') && frame.length <= 262144) return frame;
            } catch {}
          }
          async function find(options) {
            if (document.fullscreenElement || window.documentPictureInPicture?.window) return;
            if (options.scrolled && (!window.__searchScrolledVideo?.pastVideo() || document.pictureInPictureElement)) return;
            if (active) land(active);
            active = options.id;
            if (document.pictureInPictureElement) {
              if (options.automatic) return;
              await document.exitPictureInPicture();
              return 'exit';
            }
            if (options.meeting && inCall()) { meeting = true; return 'meeting'; }
            if (options.meeting && options.automatic) return;
            const v = options.scrolled ? window.__searchScrolledVideo?.pastVideo() :
              candidate(options.automatic) || (!options.automatic && options.system && candidate(false,true));
            if (!v) return;
            if (options.system && document.pictureInPictureEnabled) {
              try {
                await v.requestPictureInPicture();
                if (active !== options.id) return;
                if (document.pictureInPictureElement === v) {
                  video = v; native = true; return 'native';
                }
              } catch {}
            }
            // WebView2 may require a fresh page gesture for native PiP. Do
            // not synthesise one for a tab switch. Use the existing surface.
            if (!options.scrolled && active === options.id && alone(v)) {
              video = v;
              return still(v) || 'video';
            }
          }
        """ + YouTubePiPSkip.Script + """
          function state({command,skip,id}) {
            if (id !== active) return;
            if (meeting) return {available:inCall(),playing:true,skip:false,progress:0};
            if (!video || native && document.pictureInPictureElement !== video) return;
            let cause = !video.isConnected || video.error || !video.readyState ||
              !video.getClientRects().length ? 'gone' : video.ended ? 'ended' : null;
            if (cause && !native) {
              clear();
              const next = candidate(true);
              if (next && next !== video && alone(next)) { video = next; cause = null; }
              else if (video.isConnected) alone(video);
            }
            if (cause !== reason) { reason = cause; missing = performance.now(); }
            if (cause && performance.now() - missing >= (cause === 'ended' ? 10000 : 1000)) return;
            if (command === 'playPause') {
              if (video.paused) video.play().catch(() => {});
              else video.pause();
            }
            if ((command === 'back' || command === 'forward') && Number.isFinite(video.duration))
              video.currentTime = Math.max(0,Math.min(video.duration,video.currentTime+(command === 'back' ? -15 : 15)));
            const available = skip && !native && !cause && offerSkip(video,command === 'skip');
            return {available:true,picture:!cause && video.readyState >= 2 && video.videoWidth > 0 && video.videoHeight > 0,
              playing:!video.paused,skip:available,
              progress:Number.isFinite(video.duration) && video.duration > 0 ? video.currentTime / video.duration : 0};
          }
          addEventListener('pagehide',() => land(active),true);
          window.__searchFloat = {find,land,state,candidate};
        })();
        """;
}
