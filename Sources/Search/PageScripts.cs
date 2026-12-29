using System.Globalization;
using System.Text.Json;

namespace Search.Windows;

internal static class PageScripts
{
    // Keep this no-op rule first so Reader can recognize the sheet across WebView2 worlds.
    internal const string BrowserSheetSelector = "[data-office-browser-sheet]";
    internal const string BrowserSheetMarker = BrowserSheetSelector + " {}";

    internal static string DocumentStart(Preferences prefs, Library library, string privateHost,
        SitePreferences? privateSite, string channel, bool peekWindow = false)
    {
        var siteMap = privateSite is null && privateHost.Length == 0 ? library.Sites :
            privateSite is null ? new Dictionary<string, SitePreferences>() :
            new Dictionary<string, SitePreferences> { [privateHost] = privateSite };
        var options = JsonSerializer.Serialize(new
        {
            channel, reading = prefs.ShowsReading,
            // Zoom, styles and other site preferences need no entry in the page script.
            exceptions = siteMap.Where(entry => entry.Value.BlockAds is bool block && block != prefs.Shield)
                .ToDictionary(entry => entry.Key, entry => entry.Value.BlockAds),
            shield = prefs.Shield, paused = prefs.PausedShieldSites, youtubeAdFreeRequests = prefs.YouTubeAdFreeRequests,
            peek = prefs.PeekLinks, modifier = LinkModifier(prefs.PeekModifier), peekWindow,
            split = !peekWindow && prefs.AltClickSplits
        });
        return StartWithScroll.Replace("__SEARCH_OPTIONS__", options, StringComparison.Ordinal);
    }

    internal static string LinkModifier(LinkPeekKey modifier) => modifier switch
    {
        LinkPeekKey.Alt => "altKey", LinkPeekKey.Control => "ctrlKey", _ => "shiftKey"
    };

    internal static string CustomFilterStyles(Uri address, IReadOnlyList<string> selectors) => $$"""
        (() => {
          if (location.href !== {{JsonSerializer.Serialize(address.AbsoluteUri)}}) return;
          const next = document.adoptedStyleSheets.filter(sheet => !sheet.__searchCustomFilters);
          const selectors = {{JsonSerializer.Serialize(selectors)}};
          if (selectors.length) {
            const sheet = new CSSStyleSheet();
            sheet.__searchCustomFilters = true;
            for (const selector of selectors) {
              try { sheet.insertRule(selector + '{display:none!important}', sheet.cssRules.length); } catch {}
            }
            next.push(sheet);
          }
          document.adoptedStyleSheets = next;
        })()
        """;

    // Compile trusted, built-in selectors once. Keep independent rules so Chromium
    // can discard an unsupported selector without losing the rest of the sheet.
    private static string BuiltInRules(IReadOnlyList<string> selectors) =>
        JsonSerializer.Serialize(string.Concat(selectors.Select(selector => selector + "{display:none!important}")));

    private static readonly string StartWithScroll = Start.Replace("__SEARCH_BROWSER_SHEET__", BrowserSheetMarker, StringComparison.Ordinal)
        .Replace("__SEARCH_COSMETICS__", BuiltInRules(Shield.Cosmetics), StringComparison.Ordinal)
        .Replace("__SEARCH_YOUTUBE_COSMETICS__", BuiltInRules(Shield.YouTubeCosmetics), StringComparison.Ordinal)
        .Replace("__SEARCH_YOUTUBE_SHIELD__", WebShield.YouTubePlayer, StringComparison.Ordinal)
        .Replace("__SEARCH_KEPT_SCROLL__", KeptScroll.Script, StringComparison.Ordinal)
        .Replace("__SEARCH_READING_PROGRESS__", ReadingProgress, StringComparison.Ordinal)
        .Replace("__SEARCH_POPUP_GESTURE__", PopupGestureRelay.Script, StringComparison.Ordinal);

    private const string ReadingProgress = """
        // A little window's preview depends on page length even when the reading
        // fill is off. Only an enabled fill needs a per-scroll listener.
        let reading = false, readingTimer = null, lastRead = -Infinity, lastPercent = -1, lastHeight = -1;
        function measureReading() {
          readingTimer = null;
          const page = document.scrollingElement;
          if (!page || config.peekWindow) return;
          lastRead = performance.now();
          const height = page.scrollHeight;
          const tenths = Math.round(10 * Math.max(1, height / Math.max(1, innerHeight)));
          if (tenths !== lastHeight) {
            lastHeight = tenths;
            send({ channel: config.channel, kind: 'pageHeight', value: String(tenths) });
          }
          if (!reading) return;
          const extent = height - page.clientHeight;
          const percent = extent > 0 ? Math.round(100 * Math.max(0, Math.min(1, page.scrollTop / extent))) : 0;
          if (percent === lastPercent) return;
          lastPercent = percent;
          send({ channel: config.channel, kind: 'readingProgress', value: String(percent) });
        }
        function scheduleReading() {
          if (readingTimer !== null || config.peekWindow) return;
          readingTimer = setTimeout(measureReading, Math.max(0, 100 - (performance.now() - lastRead)));
        }
        let readingSize;
        function setReading(enabled) {
          // A preview or side panel has no switcher card. A preview can later
          // become a regular tab without reloading its document.
          if (!config.peekWindow && !readingSize) {
            readingSize = new ResizeObserver(scheduleReading);
            if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', watchReadingSize, { once: true });
            else watchReadingSize();
            addEventListener('resize', scheduleReading);
          }
          enabled = enabled && !config.peekWindow;
          if (enabled === reading) return;
          reading = enabled;
          if (!reading) { removeEventListener('scroll', scheduleReading); return; }
          lastPercent = -1;
          addEventListener('scroll', scheduleReading, { passive: true });
          scheduleReading();
        }
        function watchReadingSize() {
          if (document.documentElement) readingSize.observe(document.documentElement);
          if (document.body) readingSize.observe(document.body);
          scheduleReading();
        }
        addEventListener('pageshow', event => {
          if (event.persisted) {
            lastHeight = lastPercent = -1;
            send({ channel: config.channel, kind: 'readingRestored', value: '' });
          }
          scheduleReading();
        });
        setReading(config.reading);
        """;

    private const string Start = """
        (() => {
          "use strict";
          if (!/^https?:$/.test(location.protocol)) return;
          const host = location.hostname.toLowerCase();
          const mainFrame = window === window.top;
          const youtubeHosts = ['youtube.com', 'www.youtube.com', 'm.youtube.com', 'music.youtube.com',
            'youtube-nocookie.com', 'www.youtube-nocookie.com'];
          const youtube = youtubeHosts.includes(host);
          if (!mainFrame && !youtube) return;
          const config = __SEARCH_OPTIONS__;
          function shieldEnabled(siteHost) {
            const cleanHost = siteHost.replace(/^\.+|\.+$/g, '');
            const paused = config.paused.some(s => s === cleanHost || (s.includes('.') && cleanHost.endsWith('.' + s)));
            return !paused && (Object.hasOwn(config.exceptions, siteHost) ? config.exceptions[siteHost] : config.shield);
          }
          const outerOrigin = !mainFrame && location.ancestorOrigins[location.ancestorOrigins.length - 1];
          const topHost = mainFrame ? host : /^https?:\/\//.test(outerOrigin) ? new URL(outerOrigin).hostname : null;
          const shield = topHost && shieldEnabled(topHost);
          if (youtube && shield) {
            __SEARCH_YOUTUBE_SHIELD__
          }
          if (!mainFrame) return;
          __SEARCH_KEPT_SCROLL__
          const sheet = new CSSStyleSheet();
          let css = '__SEARCH_BROWSER_SHEET__';
          if (shield) {
            css += __SEARCH_COSMETICS__;
            const hide = selector => { css += selector + '{display:none!important}'; };
            const matches = domain => host === domain || host.endsWith('.' + domain);
            if (matches('reddit.com')) hide('shreddit-ad-post, shreddit-comments-page-ad, shreddit-sidebar-ad, shreddit-dynamic-ad-link, comment-tree-ad, .promotedlink');
            if (matches('as.com') || matches('elpais.com')) hide('.ad');
            if (matches('theguardian.com')) hide('.top-fronts-banner-ad-container');
            if (matches('independent.co.uk') || matches('the-independent.com')) hide('#billboard-wrapper');
            if (matches('cnn.com')) hide('.ad-slot-header__wrapper');
            if (matches('albumoftheyear.org')) hide('.headerAd, .homePageAdSquare');
            if (matches('soundcloud.com')) hide('.bannerAd');
            if (matches('youtube.com')) css += __SEARCH_YOUTUBE_COSMETICS__;
          }
          sheet.replaceSync(css);
          document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
          const send = chrome.webview.postMessage.bind(chrome.webview);
          __SEARCH_READING_PROGRESS__
          const postGesture = value => send({channel: config.channel, kind: 'press', value});
          __SEARCH_POPUP_GESTURE__
          const releasePointer = document.exitPointerLock?.bind(document);
          const pointer = () => send({channel:config.channel, kind:'pointer', value: document.pointerLockElement ? 'held' : 'released'});
          document.addEventListener('pointerlockchange', pointer, true);
          addEventListener('click', event => {
            if (!event.isTrusted || event.defaultPrevented || event.button !== 0 || config.peekWindow ||
                event.metaKey || !(event.ctrlKey || event.altKey && !event.shiftKey)) return;
            const link = event.composedPath().find(part => part instanceof HTMLAnchorElement);
            if (!link || link.hasAttribute('download') || !/^https?:/.test(link.href) || link.username || link.password) return;
            event.preventDefault();
            const kind = event.ctrlKey ? (event.shiftKey ? 'frontLink' : 'controlLink') : config.split ? 'splitLink' : 'followLink';
            send({ channel: config.channel, kind, value: link.href });
          });
          let pinMode = 'off';
          const heldMedia = new Set();
          let holding = false;
          function holdMedia(media) {
            if (!(media instanceof HTMLMediaElement) || media.paused) return;
            heldMedia.add(media);
            media.pause();
          }
          document.addEventListener('play', event => { if (holding) holdMedia(event.target); }, true);
          chrome.webview.addEventListener('message', event => {
            if (event.data?.type === 'holdPeek') {
              holding = event.data.hold;
              if (holding) document.querySelectorAll('audio,video').forEach(holdMedia);
              else {
                for (const media of heldMedia) if (media.isConnected) media.play().catch(() => {});
                heldMedia.clear();
              }
            }
            if (event.data?.type === 'searchPinMode') {
              pinMode = event.data.mode;
              config.peekWindow = event.data.peekWindow;
              config.peek = event.data.peek;
              config.modifier = event.data.modifier;
              config.split = event.data.split;
              setReading(!!event.data.reading);
            }
            if (event.data?.type === 'releasePointer' && document.pointerLockElement) releasePointer?.();
          });
          addEventListener('click', event => {
            if (pinMode === 'off' || !event.isTrusted || event.defaultPrevented || event.button !== 0 ||
                event.ctrlKey || event.altKey || event.shiftKey || event.metaKey) return;
            const link = event.composedPath().find(part => part instanceof HTMLAnchorElement || part instanceof HTMLAreaElement);
            if (!link || link.hasAttribute('download') || !/^https?:/.test(link.href) || link.username || link.password) return;
            const target = link.target || document.querySelector('base[target]')?.target || '_self';
            if (!['_self', '_top', '_parent'].includes(target.toLowerCase())) return;
            if (link.href.split('#')[0] === location.href.split('#')[0]) return;
            // Let WebView2 start the link with its original referrer and request. The host
            // ties the first request and any HTTP redirects to this click's navigation ID.
            send({ channel: config.channel, kind: 'pinLink', value: link.href });
          });
          addEventListener('click', event => {
            if (!config.peek || !event.isTrusted || event.defaultPrevented || event.button !== 0 ||
                !event[config.modifier] || event.metaKey || event.ctrlKey && config.modifier !== 'ctrlKey' ||
                config.split && event.altKey && !event.shiftKey && !event.ctrlKey) return;
            const link = event.composedPath().find(part => part instanceof HTMLAnchorElement);
            if (!link || link.hasAttribute('download') || !/^https?:/.test(link.href) || link.username || link.password) return;
            event.preventDefault();
            event.stopImmediatePropagation();
            send({ channel: config.channel, kind: 'peek', value: link.href });
          }, true);
        })()
        """;

    internal static string Reader(Look look, double size) => IconSource.Text("Reader.js")
        .Replace("__SEARCH_READER_LOOK__", look.ToString().ToLowerInvariant(), StringComparison.Ordinal)
        .Replace("18px/1.72", Math.Clamp(size, 12, 32).ToString("0.#", CultureInfo.InvariantCulture) + "px/1.72", StringComparison.Ordinal);
}
