using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class WebShield
{
    internal static bool Blocks(CoreWebView2WebResourceRequestedEventArgs args, CoreWebView2WebResourceContext context,
        Uri request, Uri page)
    {
        // WebView2 gives us no initiating frame ID here. The top-level page
        // cannot vouch for a script loaded by one of its subframes.
        Uri? frame = null;
        if (context == CoreWebView2WebResourceContext.Script && Shield.IsYouTubeStatusScript(request) &&
            args.Request.Headers.Contains("Referer"))
            Uri.TryCreate(args.Request.Headers.GetHeader("Referer"), UriKind.Absolute, out frame);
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
