namespace Search.Windows;

internal sealed partial class TabPage
{
    // Let Chromium handle scrolling, including inertia and scroll chaining.
    // Only animate the root after a wheel gesture has reached a document edge.
    internal const string PageBounce = """
          let bounceAnimation, bounceListener, reducedMotion, bounceLayout, pendingBounce;
          function configureBounce(enabled) {
            if (enabled === bounceListener) return;
            bounceListener = enabled;
            if (enabled) addEventListener('wheel', bounceAtEdge, {passive:true});
            else {
              removeEventListener('wheel', bounceAtEdge);
              bounceLayout?.disconnect();
              pendingBounce = null;
              bounceAnimation?.cancel();
            }
          }
          function bounceAtEdge(event) {
            if (!event.isTrusted || event.defaultPrevented || event.ctrlKey || event.shiftKey ||
                Math.abs(event.deltaX) >= Math.abs(event.deltaY) || document.hidden ||
                !document.documentElement || document.fullscreenElement || document.pointerLockElement ||
                bounceAnimation?.playState === 'running' ||
                (reducedMotion ??= matchMedia('(prefers-reduced-motion: reduce)')).matches) return;
            // Read scroll ranges after layout. Several wheel events can
            // arrive in one frame, and the composed path expires on dispatch.
            const queued = pendingBounce;
            pendingBounce = { event, path: event.composedPath() };
            if (queued) return;
            bounceLayout ??= new ResizeObserver(afterWheelLayout);
            bounceLayout.observe(document.documentElement);
          }
          function afterWheelLayout() {
            bounceLayout.disconnect();
            if (!pendingBounce) return;
            const { event, path } = pendingBounce;
            pendingBounce = null;
            if (event.defaultPrevented || document.hidden || document.fullscreenElement ||
                document.pointerLockElement || !bounceListener || reducedMotion.matches) return;
            const root = document.scrollingElement, down = event.deltaY > 0;
            const hasRoom = el => down ? el.scrollTop + el.clientHeight < el.scrollHeight - 1 : el.scrollTop > 1;
            if (!root || root.scrollHeight <= root.clientHeight + 1 || hasRoom(root) ||
                getComputedStyle(root).overscrollBehaviorY === 'none') return;
            for (const element of path) {
              if (element === root) break;
              if (!(element instanceof Element) || element.scrollHeight <= element.clientHeight + 1) continue;
              const style = getComputedStyle(element);
              if (/^(auto|scroll|overlay)$/.test(style.overflowY) &&
                  (hasRoom(element) || style.overscrollBehaviorY !== 'auto')) return;
            }
            const distance = Math.min(20, Math.max(4, Math.abs(event.deltaY) * .22));
            bounceAnimation = document.documentElement.animate([
              {translate:'0 0'}, {translate:'0 ' + (down ? -distance : distance) + 'px', offset:.32},
              {translate:'0 0'}
            ], {duration:230, easing:'ease-out', composite:'add'});
          }
        """;
}
