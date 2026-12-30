using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class WebShield
{
    internal static Uri? RequestSource(CoreWebView2HttpRequestHeaders headers) =>
        Shield.RequestSource(headers.Contains("Referer") ? headers.GetHeader("Referer") : null,
            headers.Contains("Origin") ? headers.GetHeader("Origin") : null);

    internal static bool BlocksDestination(App app, Uri target, Uri source, string type) =>
        Shield.Blocks(target, source) || app.Prefs.UsesCustomFilters && app.Filters.Rules.Evaluate(target, source, type).Blocked;

    internal static void Filter(App app, CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs args,
        CoreWebView2WebResourceContext context, Uri request, Uri page)
    {
        Uri? frame = null;
        if (context == CoreWebView2WebResourceContext.Script && Shield.IsYouTubeStatusScript(request))
        {
            // WebView2 gives us no initiating frame ID here. Never infer the
            // requesting frame from the top-level page, even on YouTube.
            frame = RequestSource(args.Request.Headers);
        }
        if (!Shield.Blocks(request, page, frame))
        {
            if (!app.Prefs.UsesCustomFilters) return;
            var resource = context switch
            {
                CoreWebView2WebResourceContext.Document => "subdocument",
                CoreWebView2WebResourceContext.XmlHttpRequest or CoreWebView2WebResourceContext.Fetch => "xhr",
                CoreWebView2WebResourceContext.Script => "script",
                CoreWebView2WebResourceContext.Image => "image",
                CoreWebView2WebResourceContext.Stylesheet => "stylesheet",
                CoreWebView2WebResourceContext.Media => "media",
                CoreWebView2WebResourceContext.Font => "font",
                CoreWebView2WebResourceContext.Ping => "ping",
                CoreWebView2WebResourceContext.Websocket => "websocket",
                _ => "other"
            };
            var decision = app.Filters.Rules.Evaluate(request, page, resource);
            if (decision.Response is { } response)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(args.Request.Method == "HEAD" ? "" : response.Body);
                args.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false),
                    200, "OK", $"Content-Type: {response.Mime}\r\nCache-Control: no-store");
                return;
            }
            if (!decision.Blocked) return;
        }
        args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked by Search", "Cache-Control: no-store");
    }

    internal static string YouTubePlayer { get; } = LoadPlayer();

    private static string LoadPlayer()
    {
        using var resource = typeof(WebShield).Assembly.GetManifestResourceStream("Search.Windows.Assets.YouTubeShield.js")
            ?? throw new InvalidOperationException("The Search YouTube player script is missing.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }
}
