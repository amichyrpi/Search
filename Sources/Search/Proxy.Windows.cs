using System.Net;
using System.Net.Http;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class ProxyWindows
{
    private const string EnvironmentArguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
    private static readonly string[] RoutingSwitches =
    [
        "no-proxy-server", "proxy-server", "proxy-bypass-list", "proxy-pac-url", "proxy-auto-detect",
        "use-system-proxy-resolver", "host-resolver-rules", "host-rules", "webrtc-ip-handling-policy"
    ];
    private static Uri? activeEndpoint;
    private static Uri? privateEndpoint;
    private static SessionCredentials? regularCredentials;
    internal static bool Active => activeEndpoint is not null;

    // A configured manual route wins over an extension's chrome.proxy
    // setting. An existing WebView2 process must not supply a different route.
    internal static CoreWebView2EnvironmentOptions BrowserOptions(ProxySettingsValue settings, string arguments) =>
        new()
        {
            AreBrowserExtensionsEnabled = !settings.IsEnabled,
            ExclusiveUserDataFolderAccess = settings.IsEnabled,
            AdditionalBrowserArguments = arguments
        };

    internal static CoreWebView2EnvironmentOptions PrivateBrowserOptions(string arguments) =>
        new()
        {
            AreBrowserExtensionsEnabled = false,
            ExclusiveUserDataFolderAccess = true,
            AdditionalBrowserArguments = arguments
        };

    // A private override must be explicit. Preserve the regular route (including
    // the Windows proxy when neither is configured) on upgrades and fresh installs.
    internal static ProxySettingsValue PrivateRoute(ProxySettingsValue regular, ProxySettingsValue separate) =>
        separate.IsEnabled ? separate : regular;

    internal static string PrivateArguments(ProxySettingsValue settings, string existingArguments)
    {
        // Validate and reject externally supplied routes before constructing
        // the private environment. Do not install its endpoint as a process
        // default for managed requests or regular profiles.
        var arguments = ConfigureAtStartup(settings, existingArguments,
            Environment.GetEnvironmentVariable(EnvironmentArguments), _ => { });
        privateEndpoint = settings.Endpoint;
        return arguments;
    }

    // Both transports use the settings loaded at startup. HttpClient handlers
    // can retain the default proxy as soon as they send their first request.
    internal static string ConfigureAtStartup(ProxySettingsValue? settings, string existingArguments) =>
        ConfigureAtStartup(settings, existingArguments, Environment.GetEnvironmentVariable(EnvironmentArguments), proxy =>
        {
            if (proxy.Address is { Scheme: "http" } endpoint)
                proxy.Credentials = regularCredentials = new SessionCredentials(endpoint);
            HttpClient.DefaultProxy = proxy;
            activeEndpoint = proxy.Address;
        });

    internal static string ConfigureAtStartup(ProxySettingsValue? settings, string existingArguments,
        string? environmentArguments, Action<WebProxy> install)
    {
        if (settings is null) throw new InvalidOperationException("Search's proxy setting is missing.");
        if (!settings.IsEnabled) return existingArguments;
        if (settings.Endpoint is not { } endpoint)
            throw new InvalidOperationException("Search's saved proxy setting is invalid. " + settings.Validation);

        // WebView2 appends external launch arguments to the app's arguments.
        if (OverridesRouting(existingArguments) || OverridesRouting(environmentArguments))
            throw new InvalidOperationException("WebView2 launch arguments conflict with Search's manual proxy.");

        var authority = FormattableString.Invariant($"{endpoint.Scheme}://{endpoint.Host}:{endpoint.Port}");
        // Subtract Chromium's implicit direct routes, including loopback.
        // Only the proxy needs local DNS. Match IPv6 literals regardless of
        // Chromium's canonical spelling, which can differ for mapped addresses.
        var resolverHost = endpoint.HostNameType == UriHostNameType.IPv6 ? "*:*" : endpoint.DnsSafeHost;
        var arguments = $"--proxy-server={authority} --proxy-bypass-list=\"<-loopback>\" " +
            $"--host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE {resolverHost}\" " +
            "--webrtc-ip-handling-policy=disable_non_proxied_udp";
        install(new WebProxy(endpoint, BypassOnLocal: false));
        return string.IsNullOrWhiteSpace(existingArguments) ? arguments : existingArguments + " " + arguments;
    }

    internal static bool IsProxyAuthentication(string address) =>
        IsProxyAuthentication(activeEndpoint, address) || IsProxyAuthentication(privateEndpoint, address);

    internal static bool IsProxyAuthentication(string address, bool privateRoute) =>
        IsProxyAuthentication(privateRoute ? privateEndpoint : activeEndpoint, address);

    internal static bool IsProxyAuthentication(Uri? endpoint, string address) =>
        endpoint?.Scheme == Uri.UriSchemeHttp && Uri.TryCreate(address, UriKind.Absolute, out var challenge) &&
        challenge.Scheme == endpoint.Scheme && challenge.Port == endpoint.Port &&
        string.Equals(challenge.IdnHost.TrimEnd('.'), endpoint.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    // WebView2 reports the proxy's URI for a 407. It doesn't expose an
    // IsProxy bit, so never autofill a browser challenge, even at this URI.
    // Reject site URLs on the proxy itself and schemes other than Basic.
    internal static bool CanAskForProxyLogin(Uri server, Uri? page, HttpAuthSpace space) =>
        space.Method == "BASIC" && server.Scheme == "http" && server.UserInfo.Length == 0 &&
        server.AbsolutePath == "/" && server.Query.Length == 0 && server.Fragment.Length == 0 &&
        page is { IsAbsoluteUri: true, Scheme: "http" or "https" } &&
        !IsProxyAuthentication(server, page.AbsoluteUri);

    // HttpClient captures its credentials provider when the handler starts.
    // Give only the regular manual proxy a session provider. A private window
    // never publishes its sign-in here, even when it inherits the same server.
    internal sealed class SessionCredentials(Uri endpoint) : ICredentials
    {
        private volatile NetworkCredential? login;

        private bool Matches(Uri uri) => uri == endpoint && uri.Scheme == "http" &&
            uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

        internal void Set(Uri server, NetworkCredential? value)
        {
            if (Matches(server)) login = value;
        }

        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            Matches(uri) && authType.Equals("Basic", StringComparison.OrdinalIgnoreCase) ? login : null;
    }

    internal static void SetRegularLogin(Uri server, NetworkCredential? login) =>
        regularCredentials?.Set(server, login);

    private static bool OverridesRouting(string? arguments)
    {
        if (arguments is null) return false;
        var unquoted = arguments.Replace("\"", "", StringComparison.Ordinal);
        return RoutingSwitches.Any(name => unquoted.Contains("-" + name, StringComparison.OrdinalIgnoreCase) ||
            unquoted.Contains("/" + name, StringComparison.OrdinalIgnoreCase));
    }
}

internal sealed partial class App
{
    private ProxySettingsValue privateRoute = new();
    private Task<CoreWebView2Environment>? privateProxyRuntime;

    internal Task<CoreWebView2Environment> PrivateProxyRuntime => privateProxyRuntime ??=
        CreatePrivateProxyRuntime();

    internal async Task<CoreWebView2Environment> RuntimeFor(bool isPrivate) =>
        isPrivate ? await PrivateProxyRuntime : Runtime;

    private Task<CoreWebView2Environment> CreatePrivateProxyRuntime()
    {
        var arguments = ProxyWindows.PrivateArguments(privateRoute, WebMIDIWindows.BrowserArguments);
        return CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(DataPath, "WebView2-Private"),
            options: ProxyWindows.PrivateBrowserOptions(arguments));
    }
}
