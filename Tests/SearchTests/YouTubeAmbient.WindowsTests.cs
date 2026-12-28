using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseYouTubeAmbient(App app, TabPage page, CancellationToken token)
    {
        var core = page.Core!;
        Check(app.IsTest && new Uri(core.Source).IsLoopback, "Ambient mode uses a disposable, offline player fixture.");
        // Run the production listener against synthetic page objects. It must not
        // write a cookie or send any values over the web message channel.
        Check(await page.Execute($$$$"""
            (() => {
              function load(hostname, value, top = true) {
                const calls = [], listeners = {}, location = {protocol:'https:', hostname};
                const window = {}; window.top = top ? window : {};
                const globalThis = {chrome:{webview:{postMessage: message => calls.push(message)}}};
                const document = {
                  get cookie() { return value; },
                  set cookie(v) { throw new Error('page must not change any cookies'); },
                  addEventListener(name, callback) { listeners[name] = callback; }
                };
                {{{{YouTubeAmbientCookie.Script}}}}
                return {calls, listeners, change(v) { value = v; listeners['yt-navigate-start'](); }};
              }
              const eligible = load('www.youtube.com', 'other=2; PREF=f7=140; PREF=f7=150');
              const late = load('m.youtube.com', 'OTHER_PREF=f7=140');
              if (late.calls.length || eligible.calls.length !== 1) return false;
              late.change('PREF=f7=150');
              late.change('');
              return late.calls.length === 1 && eligible.calls[0] === '__SEARCH_PLAYER_KEY__:ambient' &&
                late.calls[0] === eligible.calls[0] && !load('www.youtube.com','PREF=f7=150',false).calls.length &&
                ['example.test','accounts.youtube.com','youtube-nocookie.com','www.youtube-nocookie.com'].every(host => {
                  const skipped = load(host,'PREF=f7=140');
                  return !skipped.calls.length && !skipped.listeners['yt-navigate-start'];
                });
            })()
            """) == "true", "The ambient listener acts on initial and updated PREF values only on main video pages.");

        // Only the cookie store sees these .test addresses. No requests are issued.
        var host = Guid.NewGuid().ToString("N") + ".test";
        var address = new Uri("https://www." + host + "/watch");
        var manager = core.CookieManager;
        var expires = DateTime.UtcNow.AddDays(30);
        var domain = Make("." + host, "tz=UTC&f7=140&f5=10");
        var local = Make(address.Host, "f7=150");
        var other = Make("." + host, "f7=150", "/other");
        try
        {
            await YouTubeAmbientCookie.Apply(manager, address, () => false).WaitAsync(token);
            Check((await Read(domain)).Value == domain.Value, "A navigation invalidates a pending preference update.");
            await YouTubeAmbientCookie.Apply(manager, address, () => true).WaitAsync(token);
            var changed = await Read(domain);
            Check(changed.Value == "tz=UTC&f7=10140&f5=10" && changed.IsSecure && !changed.IsHttpOnly &&
                changed.SameSite == CoreWebView2CookieSameSiteKind.Lax && Math.Abs((changed.Expires - expires).TotalSeconds) < 1 &&
                (await Read(local)).Value == "f7=150" && (await Read(other)).Value == "f7=150",
                "The domain preference wins while path, expiry, site policy, other keys and host-only values survive.");
            await YouTubeAmbientCookie.Apply(manager, address, () => true).WaitAsync(token);
            Check((await Read(local)).Value == "f7=150", "An existing domain choice cannot fall through to a host copy.");
            manager.DeleteCookie(changed);
            for (var n = 0; n < 60 && (await manager.GetCookiesAsync(address.AbsoluteUri).WaitAsync(token))
                .Any(item => item.Domain == domain.Domain && item.Path == "/"); n++) await Task.Delay(20, token);
            await YouTubeAmbientCookie.Apply(manager, address, () => true).WaitAsync(token);
            var updated = await Read(local);
            Check(updated.Value == "f7=18150" && (await Read(other)).Value == "f7=150",
                "A lone host preference supplies the watch-on choice without touching unrelated paths.");
            local.IsHttpOnly = true;
            manager.AddOrUpdateCookie(local);
            await YouTubeAmbientCookie.Apply(manager, address, () => true).WaitAsync(token);
            Check((await Read(local)).Value == "f7=150", "The page cannot change an HTTP-only preference.");
        }
        finally
        {
            foreach (var cookie in new[] { domain, local, other }) manager.DeleteCookie(cookie);
        }

        CoreWebView2Cookie Make(string scope, string value, string path = "/")
        {
            var cookie = manager.CreateCookie("PREF", value, scope, path);
            cookie.IsSecure = true;
            cookie.IsHttpOnly = false;
            cookie.SameSite = CoreWebView2CookieSameSiteKind.Lax;
            cookie.Expires = expires;
            manager.AddOrUpdateCookie(cookie);
            return cookie;
        }

        async Task<CoreWebView2Cookie> Read(CoreWebView2Cookie expected) =>
            (await manager.GetCookiesAsync(new Uri(address, expected.Path).AbsoluteUri).WaitAsync(token)).Single(
                item => item.Name == "PREF" && item.Domain == expected.Domain && item.Path == expected.Path);
    }
}
