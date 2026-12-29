using System.Text;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static bool ShieldOnly => Environment.GetEnvironmentVariable("SEARCH_SMOKE_SHIELD") == "1";
    internal const string ShieldBrowserArguments = """
        --disable-background-networking --no-proxy-server --host-resolver-rules="EXCLUDE *.localhost, MAP * ~NOTFOUND"
        """;
    private static MediaShieldFixture? mediaShieldFixture;

    internal static void AttachMediaShieldFixture(CoreWebView2 core, CoreWebView2Environment runtime)
    {
        if (mediaShieldFixture is { } fixture)
            core.WebResourceRequested += (_, args) => fixture.Reply(runtime, args);
    }

    private static async Task ExerciseMediaShield(App app, CancellationToken token)
    {
        var fixture = new MediaShieldFixture();
        mediaShieldFixture = fixture;
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730, Spaces = [space], SpaceId = space.Id }, show: false);
        window.ShowActivated = false;
        window.Show();
        const string adSlot = "getComputedStyle(document.querySelector('#sponsored')).display === 'none'";
        var saved = (app.Prefs.Shield, app.Prefs.PausedShieldSites);
        try
        {
            app.Prefs.Shield = true;
            app.Prefs.PausedShieldSites = [];
            var tab = window.OpenTab("https://www.youtube.com/shield-media");
            var page = window.GetPage(tab);
            await WaitFor(page, "/shield-media", token);
            var core = page.Core!;
            await Expect(core, $"window.initialAds === false && window.adStatus && ({adSlot}) && " +
                "getComputedStyle(document.querySelector('#regular')).display !== 'none'",
                "YouTube receives the status script and keeps regular tiles while hiding ads and pruning the initial response.");
            await core.ExecuteScriptAsync("""
                (async () => {
                    const ad = await fetch('/api/stats/qoe?adformat=audio');
                    const video = await fetch('/api/stats/qoe?video=demo');
                    const xhr = await new Promise(resolve => {
                        const req = new XMLHttpRequest();
                        req.open('GET', '/api/stats/ads');
                        req.onload = () => resolve([req.status, req.responseText]);
                        req.onerror = () => resolve(['failed']);
                        req.send();
                    });
                    const options = { method: 'POST', headers: {'Content-Type':'application/json'},
                        body: JSON.stringify({ playerRequest: { videoId: 'demo', params: 'CAE=' },
                            context: { client: { clientName: 'WEB' } } }) };
                    const response = await (await fetch('/youtubei/v1/get_watch', options)).json();
                    window.mediaRequests = [ad.status, await ad.text(), video.status, await video.text(), xhr,
                        response.playerResponse.videoDetails.videoId, Object.hasOwn(response.playerResponse, 'adSlots')];
                })().catch(error => window.mediaRequests = String(error));
                """).WaitAsync(token);
            await Expect(core, """JSON.stringify(window.mediaRequests) === '[200,"",200,"fixture",[200,""],"demo",false]'""",
                "YouTube ad reports are answered locally, video reports reach the server, and player data is stripped.");
            Check(fixture.Posts.Count == 2 && fixture.Posts.Last().Contains("\"params\":\"CAE=\"", StringComparison.Ordinal),
                "A refused no-ad request is retried once with the original player parameters.");
            using (var posted = System.Text.Json.JsonDocument.Parse(fixture.Posts.First()))
            {
                var parameters = posted.RootElement.GetProperty("playerRequest").GetProperty("params").GetString()!;
                Check(Convert.FromBase64String(parameters).SequenceEqual(new byte[] { 8, 1, 160, 1, 1, 162, 6, 1, 46 }),
                    "The altered player request keeps its original params and appends the no-ad fields.");
            }

            Check(await core.ExecuteScriptAsync("""
                (() => {
                    const player = document.createElement('div'), video = document.createElement('video');
                    player.classList.add('html5-video-player', 'ad-showing');
                    player.append(video);
                    document.body.append(player);
                    video.playbackRate = 1.25;
                    video.dispatchEvent(new Event('playing'));
                    const muted = video.muted;
                    player.classList.remove('ad-showing');
                    video.dispatchEvent(new Event('timeupdate'));
                    return muted && !video.muted && video.playbackRate === 1.25;
                })()
                """).WaitAsync(token) == "true", "The fallback mutes an ad and restores the video's sound and speed.");

            window.ShowWebPanel(tab);
            var panel = await Poll(() => VisualChildren(window).OfType<WebView2CompositionControl>()
                .FirstOrDefault(view => AutomationProperties.GetName(view) == "Side panel website")?.CoreWebView2, token,
                "The media website panel did not initialize.");
            await Expect(panel, $"window.initialAds === false && window.adStatus && ({adSlot})",
                "The website panel uses the same YouTube policy.");

            var publisher = window.GetPage(window.OpenTab("https://publisher.test/shield-publisher"));
            await WaitFor(publisher, "/shield-publisher", token);
            await Expect(publisher.Core!, $"initialAds && !adStatus && !({adSlot}) && " +
                """JSON.stringify(framesSeen['www.youtube-nocookie.com']) === '[false,true]' && """ +
                """JSON.stringify(framesSeen['www.youtube-nocookie.com?no-referrer']) === '[false,false]' && """ +
                """JSON.stringify(framesSeen['www.youtube-nocookie.com?cors']) === '[false,true]' && """ +
                """JSON.stringify(framesSeen['publisher.test?cors']) === '[true,false]' && """ +
                """JSON.stringify(framesSeen['publisher.test']) === '[true,false]'""",
                "Only a YouTube frame with a referrer or CORS origin receives the status script.");
            await Expect(publisher.Core!, """
                JSON.stringify(boxesSeen['soundcloud.com']) === '[true,true,false]' &&
                JSON.stringify(boxesSeen['publisher.test']) === '[true,false,false]'
                """, "Embedded ads honor generic selectors and each frame's own site rules without hiding normal content.");
            Check(fixture.StatusOrigins.Contains("https://www.youtube-nocookie.com") &&
                fixture.StatusOrigins.Contains("https://publisher.test"),
                "The two anonymous CORS scripts send frame origins without a referrer.");

            var soundcloud = window.GetPage(window.OpenTab("https://soundcloud.com/shield-media"));
            await WaitFor(soundcloud, "/shield-media", token);
            await WaitForDocumentCheck(soundcloud, "getComputedStyle(document.querySelector('.bannerAd')).display === 'none'",
                "SoundCloud's banner is hidden on SoundCloud.", token);
            await WaitForDocumentCheck(publisher, "getComputedStyle(document.querySelector('.bannerAd')).display !== 'none'",
                "The publisher's similarly named element remains visible.", token);
            string[] audioRequests = [
                "https://api-v2.soundcloud.com/audio-ads", "https://api-v2.soundcloud.com/tracks/demo",
                "https://delivery.adswizz.com/podcast", "https://htlbid.com/v3/soundcloud.com/htlbid.js"
            ];
            await CheckScriptLoads(soundcloud.Core!, audioRequests, "[false,true,false,false]");
            await CheckScriptLoads(publisher.Core!, audioRequests, "[false,true,true,true]");

            await CheckDomainRules();

            var shorts = window.GetPage(window.OpenTab("https://www.youtube.com/shield-media?shorts=1"));
            await WaitFor(shorts, "/shield-media?shorts=1", token);
            await shorts.Core!.ExecuteScriptAsync("""
                (() => {
                    JSON.parse('{"videoDetails":{"videoId":"short-demo"},"adSlots":[{}]}');
                    const player = document.createElement('div');
                    player.id = 'shorts-player';
                    player.getVideoData = () => ({video_id: 'short-demo'});
                    player.loadVideoById = input => { window.restartedShort = input.videoId; };
                    document.body.append(player);
                    history.pushState({}, '', '/shorts/short-demo');
                    document.dispatchEvent(new Event('yt-navigate-finish'));
                })();
                """).WaitAsync(token);
            await Expect(shorts.Core!, "window.restartedShort === 'short-demo'",
                "A held Short whose prefetch was stripped restarts through the Shorts player on in-page navigation.");

            app.Prefs.PausedShieldSites.Add("publisher.test");
            publisher.Reload();
            await WaitForDocumentCheck(publisher,
                """
                JSON.stringify(framesSeen['www.youtube-nocookie.com']) === '[true,true]' &&
                JSON.stringify(boxesSeen['soundcloud.com']) === '[false,false,false]'
                """, "Pausing a publisher also pauses player filtering and cosmetic rules in its embeds.", token);
            app.Prefs.PausedShieldSites.Clear();
            app.Prefs.Shield = false;
            page.Reload();
            await WaitForDocumentCheck(page, $"initialAds && !({adSlot})", "Switching Shield off restores YouTube's ordinary page behavior.", token);
        }
        finally
        {
            (app.Prefs.Shield, app.Prefs.PausedShieldSites) = saved;
            mediaShieldFixture = null;
            if (!window.IsClosed) window.CloseRequested();
        }

        async Task CheckDomainRules()
        {
            var prefs = app.Prefs;
            var filters = (prefs.UsesCustomFilters, prefs.CustomFilters);
            try
            {
                prefs.UsesCustomFilters = true;
                prefs.CustomFilters = """
                    ||ads.invalid^
                    @@||good.ads.invalid^
                    ||included.invalid^$domain=publisher.test
                    ||excluded.invalid^$domain=~publisher.test
                    """;
                await app.Filters.Update(prefs, cacheOnly: true).WaitAsync(token);
                foreach (var host in new[] { "publisher.test", "www.publisher.test", "notpublisher.test" })
                {
                    var site = window.GetPage(window.OpenTab($"https://{host}/shield-media"));
                    await WaitFor(site, "/shield-media", token);
                    var expected = host == "notpublisher.test" ? "[false,false,true,true,true,true,false]" :
                        "[false,false,true,true,true,false,true]";
                    await CheckScriptLoads(site.Core!, [
                        "https://ads.invalid/a", "https://sub.ads.invalid:8443/b", "https://notads.invalid/c",
                        "https://ads.invalid.evil.invalid/d", "https://good.ads.invalid/e",
                        "https://included.invalid/f", "https://excluded.invalid/g"
                    ], expected);
                }
            }
            finally
            {
                (prefs.UsesCustomFilters, prefs.CustomFilters) = filters;
                await app.Filters.Update(prefs, cacheOnly: true);
            }
        }

        async Task CheckScriptLoads(CoreWebView2 core, string[] urls, string expected)
        {
            await core.ExecuteScriptAsync($$"""
                window.scriptLoads = null;
                Promise.all({{System.Text.Json.JsonSerializer.Serialize(urls)}}.map(url => new Promise(resolve => {
                    const script = document.createElement('script');
                    script.src = url;
                    script.onload = () => resolve(true);
                    script.onerror = () => resolve(false);
                    document.head.append(script);
                }))).then(result => window.scriptLoads = result);
                """).WaitAsync(token);
            await Expect(core, $"JSON.stringify(window.scriptLoads) === '{expected}'",
                $"Expected script loads {expected} for {string.Join(", ", urls)} on {core.Source}.");
        }

        async Task Expect(CoreWebView2 core, string expression, string description)
        {
            for (var attempt = 0; attempt < 160; attempt++)
            {
                if (await core.ExecuteScriptAsync(expression).WaitAsync(token) == "true") return;
                await Task.Delay(25, token);
            }
            var state = await core.ExecuteScriptAsync("""
                ({url: location.href, initialAds: window.initialAds, adStatus: window.adStatus, mediaRequests: window.mediaRequests,
                    scriptLoads: window.scriptLoads, framesSeen: window.framesSeen,
                    sponsored: document.querySelector('#sponsored')?.checkVisibility()})
                """).WaitAsync(token);
            throw new InvalidOperationException($"{description} Page state: {state}. Status script referrers: {string.Join(", ", fixture.StatusReferrers)}. Origins without referrers: {string.Join(", ", fixture.StatusOrigins)}");
        }
    }

    private sealed class MediaShieldFixture
    {
        internal List<string> Posts { get; } = [];
        internal List<string> StatusReferrers { get; } = [];
        internal List<string> StatusOrigins { get; } = [];

        // Run after the production handler and supply only the responses it
        // lets through. The real origins exercise frame scope without DNS or
        // certificate changes, and no requests leave WebView2.
        internal void Reply(CoreWebView2Environment runtime, CoreWebView2WebResourceRequestedEventArgs args)
        {
            if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.IdnHost is not ("www.youtube.com" or "www.youtube-nocookie.com" or "static.doubleclick.net" or
                    "publisher.test" or "www.publisher.test" or "notpublisher.test" or "ads.invalid" or "sub.ads.invalid" or
                    "notads.invalid" or "ads.invalid.evil.invalid" or "good.ads.invalid" or "included.invalid" or "excluded.invalid" or
                    "soundcloud.com" or "api-v2.soundcloud.com" or "delivery.adswizz.com" or "htlbid.com")) return;
            if (url.AbsolutePath == "/instream/ad_status.js")
            {
                StatusReferrers.Add(args.Request.Headers.Contains("Referer") ? args.Request.Headers.GetHeader("Referer") : "(missing)");
                if (!args.Request.Headers.Contains("Referer") && args.Request.Headers.Contains("Origin"))
                    StatusOrigins.Add(args.Request.Headers.GetHeader("Origin"));
            }
            if (args.Response is not null) return;
            var status = 200;
            var script = args.ResourceContext == CoreWebView2WebResourceContext.Script;
            var type = script ? "application/javascript" : "text/plain";
            var body = script ? "void 0;" : "fixture";
            switch (url.AbsolutePath)
            {
                case "/shield-media":
                case "/shield-publisher":
                case "/shield-frame":
                    type = "text/html";
                    var referrerPolicy = url.Query switch
                    {
                        "?no-referrer" => " referrerpolicy=\"no-referrer\"",
                        "?cors" => " referrerpolicy=\"no-referrer\" crossorigin=\"anonymous\"",
                        _ => ""
                    };
                    body = $$"""
                            <!doctype html><meta charset="utf-8"><title>Local media policy test</title>
                            <script>
                            var ytInitialPlayerResponse = {playabilityStatus:{status:'OK'}, adSlots:[{}]};
                            var initialAds = Object.hasOwn(ytInitialPlayerResponse, 'adSlots');
                            var framesSeen = {}, boxesSeen = {};
                            addEventListener('message', event => {
                                framesSeen[event.data.host] = event.data.result;
                                boxesSeen[event.data.host] = event.data.hidden;
                            });
                            </script>
                            <script src="https://static.doubleclick.net/instream/ad_status.js"{{referrerPolicy}}></script>
                            <script>
                            var adStatus = window.google_ad_status === 1;
                            </script>
                            <ytd-rich-item-renderer id="sponsored"><div id="content"><ytd-ad-slot-renderer>Ad</ytd-ad-slot-renderer></div></ytd-rich-item-renderer>
                            <ytd-rich-item-renderer id="regular">Ordinary video</ytd-rich-item-renderer>
                            <div class="bannerAd">Banner</div>
                            <div class="ad-slot">Ad</div><div class="ad-slot-title">Title</div>
                            <script>
                            if (parent !== window) parent.postMessage({
                                host:location.hostname + location.search, result:[initialAds, adStatus],
                                hidden:['.ad-slot', '.bannerAd', '.ad-slot-title'].map(s => getComputedStyle(document.querySelector(s)).display === 'none')
                            }, '*');
                            </script>
                            """;
                    if (url.AbsolutePath == "/shield-publisher")
                        body += """
                            <iframe src="https://www.youtube-nocookie.com/shield-frame"></iframe>
                            <iframe src="https://www.youtube-nocookie.com/shield-frame?no-referrer"></iframe>
                            <iframe src="https://www.youtube-nocookie.com/shield-frame?cors"></iframe>
                            <iframe src="https://publisher.test/shield-frame?cors"></iframe>
                            <iframe src="https://publisher.test/shield-frame"></iframe>
                            <iframe src="https://soundcloud.com/shield-frame"></iframe>
                            """;
                    break;
                case "/instream/ad_status.js":
                    type = "application/javascript";
                    body = "window.google_ad_status = 1;";
                    break;
                case "/youtubei/v1/get_watch" when args.Request.Content is { } content:
                    using (var reader = new StreamReader(content, Encoding.UTF8, leaveOpen: true))
                    {
                        var post = reader.ReadToEnd();
                        Posts.Add(post);
                        if (!post.Contains("\"params\":\"CAE=\"", StringComparison.Ordinal)) status = 503;
                    }
                    type = "application/json";
                    body = """{"playerResponse":{"playabilityStatus":{"status":"OK"},"videoDetails":{"videoId":"demo"},"adSlots":[{}]}}""";
                    break;
            }
            var cors = url.AbsolutePath == "/instream/ad_status.js" ? "\r\nAccess-Control-Allow-Origin: *" : "";
            args.Response = runtime.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(body), writable: false),
                status, status == 200 ? "OK" : "Service Unavailable", $"Content-Type: {type}\r\nCache-Control: no-store{cors}");
        }
    }
}
