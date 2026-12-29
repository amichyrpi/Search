using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class WebShield
{
    internal static bool Blocks(CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2WebResourceContext context,
        Uri request, Uri page)
    {
        Uri? frame = null;
        if (context == CoreWebView2WebResourceContext.Script && Shield.IsYouTubeStatusScript(request))
        {
            // WebView2 gives us no initiating frame ID here. Never infer the
            // requesting frame from the top-level page, even on YouTube.
            var headers = args.Request.Headers;
            frame = Shield.StatusScriptFrame(headers.Contains("Referer") ? headers.GetHeader("Referer") : null,
                headers.Contains("Origin") ? headers.GetHeader("Origin") : null);
        }
        return Shield.Blocks(request, page, frame);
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
