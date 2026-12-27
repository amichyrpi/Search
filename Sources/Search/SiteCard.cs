using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed record SiteConnection(string Title, string Detail, byte[]? Certificate = null)
{
    internal static readonly SiteConnection Plain = new("Connection is not secure",
        "Don't enter passwords or credit card numbers here. Anything sent to this site can be read on the way.");
    internal static readonly SiteConnection Unknown = new("Connection details unavailable",
        "Search couldn’t confirm the security of this page. Wait for it to finish loading or reload it before sharing personal information.");

    internal void DisplayCertificate(Window owner)
    {
        if (Certificate == null) return;
        using var certificate = new X509Certificate2(Certificate);
        X509Certificate2UI.DisplayCertificate(certificate, new WindowInteropHelper(owner).Handle);
    }

    // Read the browser's own security verdict. A second connection to the
    // same host could use a different server, certificate or proxy.
    internal static SiteConnection Read(Uri site, JsonElement state)
    {
        if (site.Scheme == "http") return Plain;
        if (site.Scheme != "https") return Unknown;
        try
        {
            var level = state.GetProperty("securityState").GetString();
            if (!state.TryGetProperty("certificateSecurityState", out var tls))
                return level == "insecure" ? new("Connection is not secure", "WebView2 reported an insecure connection.") : Unknown;
            var chain = tls.GetProperty("certificate");
            if (chain.GetArrayLength() == 0) return Unknown;
            var leaf = chain[0].GetBytesFromBase64();
            using var certificate = new X509Certificate2(leaf);
            if (!certificate.MatchesHostname(site.IdnHost)) return Unknown;
            if (tls.TryGetProperty("certificateNetworkError", out var error) && !string.IsNullOrEmpty(error.GetString()))
                return new("Connection is not secure", "WebView2 reported a problem with this site's certificate.", leaf);
            if (level == "secure" && state.GetProperty("securityStateIssueIds").GetArrayLength() == 0)
                return new("Connection is secure", "Information you send to this site is encrypted in transit.", leaf);
            return new("Connection is not secure",
                "WebView2 reported a security issue with this page. Avoid entering sensitive information.", leaf);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException
            or FormatException or ArgumentException or CryptographicException)
        {
            return Unknown;
        }
    }
}

internal sealed partial class TabPage
{
    private JsonElement? connectionState;
    private ulong? connectionNavigation;
    private string? connectionOrigin;
    internal SiteConnection Connection(Uri uri)
    {
        if (uri.Scheme == "http") return SiteConnection.Plain;
        if (disposed || Loading || currentNavigationId != committedDocument || connectionNavigation != committedDocument ||
            Source != uri || connectionOrigin != uri.GetLeftPart(UriPartial.Authority) || connectionState is not { } state)
            return SiteConnection.Unknown;
        return SiteConnection.Read(uri, state);
    }

    private async Task ObserveConnection(CoreWebView2 core)
    {
        try
        {
            core.NavigationStarting += (_, _) => { connectionState = null; connectionNavigation = null; };
            core.GetDevToolsProtocolEventReceiver("Security.visibleSecurityStateChanged").DevToolsProtocolEventReceived += (_, args) =>
            {
                if (disposed || Core != core) return;
                using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
                var state = json.RootElement.GetProperty("visibleSecurityState");
                connectionNavigation = currentNavigationId;
                connectionOrigin = Source?.GetLeftPart(UriPartial.Authority);
                connectionState = state.Clone();
                // Only local fixtures can have a neutral HTTPS document without TLS.
                var level = state.GetProperty("securityState").GetString();
                messageCodeSecurePage = state.GetProperty("securityStateIssueIds").GetArrayLength() == 0 &&
                    (level == "secure" || level == "neutral" && app.IsTest && Source?.IsLoopback == true);
                if (!messageCodeSecurePage) messageCodeMenu++;
            };
            await core.CallDevToolsProtocolMethodAsync("Security.enable", "{}");
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            connectionState = null;
        }
    }
}

internal sealed partial class BrowserWindow
{
    private void ShowConnection(TabPage target, Uri uri, FrameworkElement? anchor, bool trailing)
    {
        if (target.IsDisposed || target.Source != uri || target != (peek ?? ActivePage)) return;
        var info = target.Connection(uri);
        var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };
        panel.Children.Add(SiteCardMenu.Row(uri.IdnHost));
        panel.Children.Add(SiteCardMenu.Row(info.Title));
        var details = Design.Text(info.Detail, "Muted", 11.5);
        details.TextWrapping = TextWrapping.Wrap;
        details.Margin = new Thickness(SiteCardMenu.TextInset, 0, SiteCardMenu.TextInset, 6);
        panel.Children.Add(details);
        panel.Children.Add(SiteCardMenu.Separator());
        if (info.Certificate is { } bytes)
        {
            panel.Children.Add(SiteCardMenu.Command("Show Certificate…", () =>
            {
                DismissOverlay();
                if (target.IsDisposed || target != (peek ?? ActivePage) || target.Connection(uri).Certificate is not { } current ||
                    !bytes.AsSpan().SequenceEqual(current)) return;
                try { info.DisplayCertificate(this); }
                catch (CryptographicException) { Status("Windows couldn't open this certificate."); }
            }));
        }
        panel.Children.Add(SiteCardMenu.Command("Back", () => ShowSiteCard(anchor, trailing)));
        DismissOverlay();
        ShowCard(panel, anchor, 320, trailing: trailing, padding: 0);
    }
}
