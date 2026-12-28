namespace Search.Windows;

internal static class KeptScroll
{
    internal const string Script = """
        (function () {
          var kept = null;
          // WebView2 preserves the document while a tab sleeps. Some applications
          // rebuild their scroll container on resume. Keep a weak reference and
          // a fallback path in this document only, never in the browser session.
          let asleep, cancel;
          // Remember the panels that actually moved, without forcing a layout
          // while the user scrolls or keeping detached page trees alive.
          const panels = new Map(), ids = new WeakMap();
          let serial = 0, last;
          document.addEventListener('scroll', event => {
            const el = event.target;
            if (!event.isTrusted || !(el instanceof Element) || last?.deref() === el) return;
            let id = ids.get(el);
            if (!id) ids.set(el, id = ++serial);
            panels.delete(id);
            panels.set(id, last = new WeakRef(el));
            if (panels.size > 64) panels.delete(panels.keys().next().value);
          }, { capture: true, passive: true });
          document.addEventListener('freeze', event => {
            if (!event.isTrusted) return;
            cancel?.();
            asleep = null;
            if (!document.body) return;
            let area = innerWidth * innerHeight / 4, panel;
            function consider(el) {
              if (!el || !document.body.contains(el) || (!el.scrollTop && !el.scrollLeft)) return;
              const size = el.clientWidth * el.clientHeight;
              if (size >= area) { panel = el; area = size; }
            }
            for (const candidate of panels.values()) consider(candidate.deref());
            // A script can scroll and immediately hide a tab before the
            // renderer dispatches scroll. Bound the fallback work at freeze.
            if (!panel) {
              const walk = document.createTreeWalker(document.body, NodeFilter.SHOW_ELEMENT);
              for (let n = 0, el; n < 2048 && (el = walk.nextNode()); ++n) consider(el);
            }
            if (!panel) return;
            const path = [];
            for (let el = panel; el && path.length < 64; el = el.parentElement) {
              if (el.id && el.id.length <= 256 && document.querySelectorAll('#' + CSS.escape(el.id)).length === 1) {
                path.unshift('#' + CSS.escape(el.id));
                break;
              }
              let i = 1;
              for (let prev = el.previousElementSibling; prev; prev = prev.previousElementSibling)
                if (prev.tagName === el.tagName) i++;
              path.unshift(CSS.escape(el.localName) + ':nth-of-type(' + i + ')');
            }
            asleep = { ref: new WeakRef(panel), url: location.href, path: path.join(' > '),
              top: panel.scrollTop, left: panel.scrollLeft };
          });
          document.addEventListener('resume', event => {
            if (!event.isTrusted || !asleep) return;
            const { ref, url, path, top, left } = asleep;
            asleep = null;
            const start = performance.now(), inputs = ['wheel', 'keydown', 'pointerdown', 'touchstart'];
            let stable = 0;
            const stop = () => {
              clearInterval(timer);
              for (const kind of inputs) removeEventListener(kind, person, true);
              cancel = null;
            };
            const person = e => { if (e.isTrusted) stop(); };
            const timer = setInterval(() => {
              const now = performance.now();
              if (now - start > 8000 || location.href !== url) return stop();
              let el = ref.deref();
              if (!el?.isConnected) el = document.querySelector(path);
              if (!el) return;
              if (el.scrollTop === top && el.scrollLeft === left) {
                if (!stable) stable = now;
                if (now - stable > 1500) stop();
                return;
              }
              // Do not override the page's own new position or allow a
              // half-grown reversed/RTL list to clamp a signed coordinate.
              if (el.scrollTop || el.scrollLeft) return stop();
              stable = 0;
              if (el.scrollHeight - el.clientHeight >= Math.abs(top) &&
                  el.scrollWidth - el.clientWidth >= Math.abs(left))
                el.scrollTo({ top, left, behavior: 'instant' });
            }, 100);
            cancel = stop;
            for (const kind of inputs) addEventListener(kind, person, true);
          });
          addEventListener('pagehide', function (e) {
            kept = e.persisted && history.scrollRestoration === 'manual'
              ? [window.scrollX, window.scrollY] : null;
          });
          addEventListener('pageshow', function (e) {
            var was = kept;
            kept = null;
            if (!e.persisted || !was || !(was[0] || was[1])) return;
            if (window.scrollX === 0 && window.scrollY === 0) window.scrollTo(was[0], was[1]);
          });
        })();
        """;
}
