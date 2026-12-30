using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class App
{
    private readonly List<WeakReference<WebScrollbars>> webScrollbars = [];

    private (bool Fade, bool Motion) appliedScrollbars;

    internal void InstallScrollbars()
    {
        appliedScrollbars = (Prefs.ScrollbarsFade, Design.MotionAllowed);
        ChromeScrollbars.Install(Resources, Prefs.ScrollbarsFade);
        SystemParameters.StaticPropertyChanged += ScrollbarSystemSettingsChanged;
        Exit += (_, _) => SystemParameters.StaticPropertyChanged -= ScrollbarSystemSettingsChanged;
    }

    private void ScrollbarSystemSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast))
            ChromeScrollbars.UpdateTheme(Resources);
    }

    internal Task AttachScrollbars(CoreWebView2 core)
    {
        var target = new WebScrollbars(core, () => Prefs.ScrollbarsFade);
        webScrollbars.RemoveAll(reference => !reference.TryGetTarget(out _));
        webScrollbars.Add(new(target));
        return target.Apply();
    }

    internal Task ApplyScrollbarPreference()
    {
        appliedScrollbars = (Prefs.ScrollbarsFade, Design.MotionAllowed);
        ChromeScrollbars.SetFade(Resources, Prefs.ScrollbarsFade);
        var updates = new List<Task>();
        webScrollbars.RemoveAll(reference =>
        {
            if (!reference.TryGetTarget(out var target)) return true;
            updates.Add(target.Apply());
            return false;
        });
        return Task.WhenAll(updates);
    }
}

internal sealed class WebScrollbars
{
    private readonly CoreWebView2 core;
    private readonly Func<bool> enabled;
    private readonly SemaphoreSlim updates = new(1, 1);
    private readonly HashSet<CoreWebView2Frame> frames = [];
    private string? registration;
    private bool installed;
    private bool instant;

    internal WebScrollbars(CoreWebView2 core, Func<bool> enabled)
    {
        this.core = core;
        this.enabled = enabled;
        core.FrameCreated += FrameCreated;
        core.NavigationCompleted += (_, args) =>
        {
            if (installed && args.IsSuccess) _ = UpdateDocuments(enabled() ? Install : Remove);
        };
    }

    internal async Task Apply()
    {
        await updates.WaitAsync();
        try
        {
            var on = enabled();
            if (registration is { } id && (!on || instant != !Design.MotionAllowed))
            {
                core.RemoveScriptToExecuteOnDocumentCreated(id);
                registration = null;
            }
            if (on && registration is null)
            {
                instant = !Design.MotionAllowed;
                registration = await core.AddScriptToExecuteOnDocumentCreatedAsync(Install);
                installed = true;
            }
            if (!installed) return;
            await UpdateDocuments(on ? Install : Remove);
        }
        catch (Exception error) when (Unavailable(error)) { } // The view closed or its renderer changed.
        finally { updates.Release(); }
    }

    private Task UpdateDocuments(string script) =>
        Task.WhenAll(frames.ToArray().Select(frame => Execute(frame.ExecuteScriptAsync, script))
            .Append(PageScripts.EvaluatePassive(core, script)));

    private void FrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs args)
    {
        var frame = args.Frame;
        frames.Add(frame);
        frame.FrameCreated += FrameCreated;
        frame.Destroyed += (_, _) => frames.Remove(frame);
        frame.DOMContentLoaded += (_, _) =>
        {
            if (installed) _ = Execute(frame.ExecuteScriptAsync, enabled() ? Install : Remove);
        };
    }

    private static async Task Execute(Func<string, Task<string>> run, string script)
    {
        try { await run(script); }
        catch (Exception error) when (Unavailable(error)) { } // The frame may have navigated or closed.
    }

    private static bool Unavailable(Exception error) =>
        error is COMException or InvalidOperationException or ArgumentException or TaskCanceledException;

    private const string Remove = """
        globalThis[Symbol.for('Search.fadeScrollbars')]?.()
        """;

    // The overlay handles presentation and thumb dragging. Chromium still owns
    // scrolling, including wheel, touch, keyboard, anchoring and scroll events.
    // This document script receives no WebView message channel or host objects.
    private string Install => instant ? StaticThumbs : FadingThumbs;
    private static readonly string StaticThumbs = Script(true);
    private static readonly string FadingThumbs = Script(false);
    private static string Script(bool instant) => $$"""
        (() => {
            const key = Symbol.for('Search.fadeScrollbars');
            if (document.contentType !== 'text/html') return;
            const instant = {{(instant ? "true" : "false")}};
            if (globalThis[key]) { globalThis[key].instant = instant; return; }

            const lifetime = new AbortController();
            const sheet = new CSSStyleSheet();
            sheet.replaceSync('{{PageScripts.BrowserSheetMarker}} * { scrollbar-width: none !important; scrollbar-gutter: auto !important; }');
            document.adoptedStyleSheets.push(sheet);

            const host = document.createElement('div');
            host.setAttribute('data-search-scrollbars', '');
            host.setAttribute('aria-hidden', 'true');
            host.style.setProperty('all', 'initial', 'important');
            host.style.setProperty('display', 'contents', 'important');
            const shadow = host.attachShadow({mode: 'open'});
            const appearance = new CSSStyleSheet();
            appearance.replaceSync(`
                i {
                    position: fixed; box-sizing: border-box; z-index: 2147483647;
                    left: 0; top: 0; will-change: transform;
                    background: rgba(128, 128, 128, .7); border: none;
                    border-radius: 999px; touch-action: none; user-select: none;
                }
                @media (forced-colors: active) { i { background: CanvasText; } }
            `);
            shadow.adoptedStyleSheets.push(appearance);
            const active = new Map();
            const listen = {signal: lifetime.signal};
            const thickness = {{Scrollbars.Thickness}};

            function apply(thumb, target) {
                const style = thumb.node.style;
                if (thumb.visible !== thumb.show) {
                    style.display = thumb.show ? '' : 'none';
                    thumb.visible = thumb.show;
                }
                if (!thumb.show) {
                    thumb.follow?.cancel();
                    thumb.follow = null;
                    return;
                }
                if (thumb.size !== thumb.length) {
                    style.width = (thumb.vertical ? thickness : thumb.size) + 'px';
                    style.height = (thumb.vertical ? thumb.size : thickness) + 'px';
                    thumb.length = thumb.size;
                }
                // Follow the compositor's scroll position even when site scripts
                // are busy. Only rebuild the animation when the track changes.
                const transform = at => 'translate(' + (thumb.x + (thumb.vertical ? 0 : at)) + 'px,' +
                    (thumb.y + (thumb.vertical ? at : 0)) + 'px)';
                if (thumb.follow && thumb.left === thumb.x && thumb.top === thumb.y &&
                    thumb.span === thumb.travel && !thumb.reverse) return;
                thumb.follow?.cancel();
                thumb.follow = null;
                if (!thumb.manual && !thumb.reverse && thumb.travel > 0) {
                    try {
                        const timeline = new ScrollTimeline({source:target, axis:thumb.vertical ? 'y' : 'x'});
                        thumb.follow = thumb.node.animate(
                            {transform:[transform(0), transform(thumb.travel)]}, {timeline, fill:'both'});
                        thumb.left = thumb.x;
                        thumb.top = thumb.y;
                        thumb.span = thumb.travel;
                        return;
                    } catch { thumb.manual = true; }
                }
                style.transform = transform(thumb.at);
            }

            function bar(target, vertical, entry) {
                const node = document.createElement('i');
                node.dataset.axis = vertical ? 'vertical' : 'horizontal';
                const thumb = {node, vertical, travel: 0, range: 0, drag: null,
                    manual: typeof ScrollTimeline !== 'function'};
                const coordinate = event => vertical ? event.clientY : event.clientX;
                node.addEventListener('pointerdown', event => {
                    if (event.button !== 0 || !thumb.travel) return;
                    event.preventDefault();
                    node.setPointerCapture(event.pointerId);
                    thumb.drag = {pointer: event.pointerId, start: coordinate(event),
                        offset: vertical ? target.scrollTop : target.scrollLeft};
                    reveal(entry);
                });
                node.addEventListener('pointermove', event => {
                    const drag = thumb.drag;
                    if (!drag || drag.pointer !== event.pointerId || !thumb.travel) return;
                    const value = drag.offset + (coordinate(event) - drag.start) * thumb.range / thumb.travel;
                    target.scrollTo({[vertical ? 'top' : 'left']: value, behavior: 'instant'});
                });
                node.addEventListener('lostpointercapture', () => { thumb.drag = null; reveal(entry); });
                shadow.append(node);
                return thumb;
            }

            function measure(target, entry) {
                const root = target === document.scrollingElement;
                const bounds = root ? {left: 0, top: 0} : target.getBoundingClientRect();
                const scaleX = root ? 1 : bounds.width / Math.max(1, target.offsetWidth);
                const scaleY = root ? 1 : bounds.height / Math.max(1, target.offsetHeight);
                const clientWidth = root ? innerWidth : target.clientWidth;
                const clientHeight = root ? innerHeight : target.clientHeight;
                const width = clientWidth * scaleX, height = clientHeight * scaleY;
                const x = bounds.left + (root ? 0 : target.clientLeft * scaleX);
                const y = bounds.top + (root ? 0 : target.clientTop * scaleY);
                const style = getComputedStyle(target);
                const rtl = style.direction === 'rtl';
                const scrollable = (mode, range) => range > 0 &&
                    (mode === 'auto' || mode === 'scroll' || mode === 'overlay' || (root && mode === 'visible'));
                const extentX = target.scrollWidth, extentY = target.scrollHeight;
                const rangeX = extentX - clientWidth, rangeY = extentY - clientHeight;
                const showX = scrollable(style.overflowX, rangeX);
                const showY = scrollable(style.overflowY, rangeY);
                const visible = x < innerWidth && y < innerHeight && x + width > 0 && y + height > 0;
                update(entry.vertical, visible && showY, rangeY, height - (showX ? thickness : 0), extentY, height);
                update(entry.horizontal, visible && showX, rangeX, width - (showY ? thickness : 0), extentX, width);

                function update(thumb, show, range, track, extent, viewport) {
                    thumb.show = show && track >= thickness;
                    if (!thumb.show) return;
                    const offset = thumb.vertical ? target.scrollTop : target.scrollLeft + (rtl ? range : 0);
                    thumb.size = Math.min(track, Math.max({{Scrollbars.MinimumThumb}}, track * viewport / extent));
                    const travel = thumb.travel = track - thumb.size;
                    thumb.range = range;
                    thumb.at = travel * Math.max(0, Math.min(1, offset / range));
                    thumb.reverse = !thumb.vertical && rtl;
                    thumb.x = thumb.vertical ? (rtl ? x : x + width - thickness) : x + (showY && rtl ? thickness : 0);
                    thumb.y = thumb.vertical ? y : y + height - thickness;
                }
            }

            function discard(entry) {
                stopFade(entry);
                entry.vertical.follow?.cancel();
                entry.horizontal.follow?.cancel();
                sizes.unobserve(entry.target);
                entry.vertical.node.remove();
                entry.horizontal.node.remove();
                active.delete(entry.source);
            }

            function stopFade(entry) {
                clearTimeout(entry.timer);
                entry.fade?.forEach(animation => {
                    animation.onfinish = null;
                    animation.cancel();
                });
                entry.fade = null;
            }

            function reveal(entry) {
                entry.until = performance.now() + {{Scrollbars.IdleMilliseconds}};
                if (entry.timer) return;
                if (entry.fade) stopFade(entry);
                entry.timer = setTimeout(function fade() {
                    const remaining = entry.until - performance.now();
                    if (remaining > 0) { entry.timer = setTimeout(fade, remaining); return; }
                    entry.timer = 0;
                    if (entry.vertical.drag || entry.horizontal.drag) return;
                    const visible = [entry.vertical, entry.horizontal].filter(thumb => thumb.visible);
                    if (!visible.length || globalThis[key]?.instant) { discard(entry); return; }
                    entry.fade = visible.map(thumb =>
                        thumb.node.animate({opacity: [1, 0]}, {duration: {{Scrollbars.FadeMilliseconds}}, fill: 'forwards'}));
                    entry.fade[0].onfinish = () => discard(entry);
                }, {{Scrollbars.IdleMilliseconds}});
            }

            // ResizeObserver runs after the site's animation callbacks and
            // layout. Measuring in our own animation callback can instead
            // force a second layout of a busy feed on the same frame.
            const sizes = new ResizeObserver(() => {
                const now = performance.now();
                for (const entry of active.values())
                    if (entry.target.isConnected) measure(entry.target, entry);
                for (const entry of active.values()) {
                    if (!entry.target.isConnected) { discard(entry); continue; }
                    apply(entry.vertical, entry.target);
                    apply(entry.horizontal, entry.target);
                    entry.linked = (!entry.vertical.show || entry.vertical.follow) &&
                        (!entry.horizontal.show || entry.horizontal.follow);
                    entry.measured = now;
                }
            });

            // Re-observing requests a fresh measurement even if only the
            // overflow or viewport position changed. Deliveries are batched.
            function layout() {
                for (const {target} of active.values()) {
                    sizes.unobserve(target);
                    sizes.observe(target);
                }
            }
            function scrolled(event) {
                const source = event.target;
                let entry = active.get(source);
                if (!entry) {
                    const target = source === document ? document.scrollingElement : source;
                    if (!(target instanceof HTMLElement) || !document.documentElement) return;
                    if (!host.isConnected) (document.fullscreenElement || document.documentElement).append(host);
                    entry = {target, source};
                    entry.vertical = bar(target, true, entry);
                    entry.horizontal = bar(target, false, entry);
                    active.set(source, entry);
                    sizes.observe(target);
                }
                reveal(entry);
                // Overflow can grow without resizing the container. Sample it
                // periodically. A parent scroll can also reposition a nested track.
                if (entry.measured === undefined) return;
                if (!entry.linked || performance.now() - entry.measured >= 200) { layout(); return; }
                // The compositor moves the thumbs. Moving a nested list
                // doesn't move its parent or any neighbouring lists.
                if (active.size > 1) {
                    for (const other of active.values()) {
                        if (other !== entry && entry.target.contains(other.target)) { layout(); break; }
                    }
                }
            }

            document.addEventListener('scroll', scrolled, {...listen, capture: true, passive: true});
            window.addEventListener('resize', layout, listen);
            document.addEventListener('fullscreenchange', () => {
                if (host.isConnected) (document.fullscreenElement || document.documentElement).append(host);
                layout();
            }, listen);
            globalThis[key] = () => {
                lifetime.abort();
                sizes.disconnect();
                for (const entry of active.values()) discard(entry);
                host.remove();
                const index = document.adoptedStyleSheets.indexOf(sheet);
                if (index >= 0) document.adoptedStyleSheets.splice(index, 1);
                delete globalThis[key];
            };
            globalThis[key].instant = instant;
        })()
        """;
}
