using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class SiteDataReload
{
    internal const string Command = "view.clearSiteAndReload";
    internal const string Title = "Clear Site Data and Reload…";

    internal static string? Site(Uri? url) => url is { IsAbsoluteUri: true, Scheme: "https" or "http" } &&
        url.IdnHost.Length != 0 ? Domain(url.IdnHost) : null;

    internal static bool Includes(string host, string site) => Domain(host) == site;

    private static string Domain(string host) =>
        Registrable.Domain(host.Trim('[', ']', '.'), Registrable.PublicSuffix);

    internal static string Origin(Uri address) =>
        address.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
}

internal sealed partial class TabPage
{
    internal Uri? ResetAddress => !disposed && pending == null && !Loading &&
        Source is { Scheme: "http" or "https" } url && Uri.TryCreate(Tab.Url, UriKind.Absolute, out var shown) &&
        url == shown ? url : null;
    internal ulong ResetNavigation => currentNavigationId;
}

internal sealed partial class BrowserWindow
{
    internal IEnumerable<TabPage> SiteDataPages() =>
        web.Values.Concat(peekStacks.Values.SelectMany(stack => stack));

    internal async Task<bool> ClearSiteAndReload(Func<string, bool>? confirm = null)
    {
        if ((peek ?? ActivePage) is not { ResetAddress: { } address, Core: { } core } page ||
            SiteDataReload.Site(address) is not { } site) return false;
        var navigation = page.ResetNavigation;
        var store = page.RuntimeProfile;
        if (!app.SiteResets.Add(store)) return false;
        bool StillHere() => !closed && (peek ?? ActivePage) == page && page.Core == core &&
            page.ResetNavigation == navigation && page.ResetAddress == address;
        try
        {
            var question = $"Clear data for {site} and reload?";
            if (!(confirm?.Invoke(question) ?? (MessageBox.Show(this,
                question + "\n\nThis clears cookies and site storage. You may lose unsaved work or have to sign in again, even in other tabs.",
                SiteDataReload.Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)))
                return false;
            if (!StillHere() || !await app.ResetSite(page, core, address, site, StillHere) || !StillHere()) return false;
            await page.ReloadFromOrigin();
            return true;
        }
        catch (Exception error) when (SessionCookieArchive.Unavailable(error))
        {
            if (confirm != null) throw;
            if (!closed) MessageBox.Show(this, $"Search couldn't finish clearing data for {site}.",
                "Search", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally { app.SiteResets.Remove(store); }
    }
}

internal sealed partial class App
{
    internal readonly HashSet<string> SiteResets = new(StringComparer.OrdinalIgnoreCase);

    internal async Task<bool> ResetSite(TabPage page, CoreWebView2 core, Uri address, string site, Func<bool> stillHere)
    {
        // Serialize with the archive and shared sign-ins so neither can bring
        // a cookie back between pruning the file and deleting the live copy.
        var store = page.RuntimeProfile;
        var profile = core.Profile;
        var persistent = !profile.IsInPrivateModeEnabled;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        await SignInGate.WaitAsync(token);
        try
        {
            if (persistent && sessionCookieRestores.TryGetValue(store, out var restore)) await restore.WaitAsync(token);
            await sessionCookieSaves.WaitAsync(token);
            try
            {
                if (!stillHere()) return false;
                var manager = profile.CookieManager;
                var cookies = (await manager.GetCookiesAsync(null).WaitAsync(token))
                    .Where(c => SiteDataReload.Includes(c.Domain, site)).ToArray();
                if (!stillHere()) return false;

                // Chromium's storage API takes origins, including port and scheme.
                // Keep discovery in this store. Never issue a profile-wide clear.
                var origins = new HashSet<string>(StringComparer.Ordinal) { SiteDataReload.Origin(address) };
                var pages = windows.Where(w => !w.IsClosed).SelectMany(w => w.SiteDataPages()).Append(page)
                    .Where(p => !p.IsDisposed && p.RuntimeProfile == store && SiteDataReload.Site(p.Source) == site)
                    .Distinct().ToArray();
                foreach (var other in pages) origins.Add(SiteDataReload.Origin(other.Source!));
                if (persistent)
                    foreach (var visit in Library(page.Profile).History)
                        if (Uri.TryCreate(visit.Url, UriKind.Absolute, out var url) && SiteDataReload.Site(url) == site)
                            origins.Add(SiteDataReload.Origin(url));
                foreach (var host in cookies.Select(c => c.Domain.TrimStart('.')).Append(site).Distinct())
                {
                    if (Uri.CheckHostName(host) == UriHostNameType.Unknown) continue;
                    foreach (var scheme in new[] { "https", "http" })
                        origins.Add(SiteDataReload.Origin(new UriBuilder(scheme, host).Uri));
                }
                if (persistent) CookieArchive.ForgetSite(store, site);
                foreach (var cookie in cookies) manager.DeleteCookie(cookie);
                foreach (var origin in origins)
                    await core.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin",
                        JsonSerializer.Serialize(new { origin, storageTypes = "all" })).WaitAsync(token);

                // Session storage is scoped to the top-level browsing context.
                // Send an origin-bound operation, never script the next document.
                foreach (var other in pages)
                {
                    if (other.Core is not { } target || other.Source is not { } url || SiteDataReload.Site(url) != site) continue;
                    var storageId = new { securityOrigin = SiteDataReload.Origin(url), isLocalStorage = false };
                    await target.CallDevToolsProtocolMethodAsync("DOMStorage.clear",
                        JsonSerializer.Serialize(new { storageId })).WaitAsync(token);
                }
                return true;
            }
            finally { sessionCookieSaves.Release(); }
        }
        finally { SignInGate.Release(); }
    }
}
