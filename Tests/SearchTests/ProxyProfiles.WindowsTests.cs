using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Server = Search.Windows.SearchRequestsFixture.Server;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseProxyProfiles(CancellationToken token)
    {
        if (Application.Current is not App { IsTest: true } app)
            throw new InvalidOperationException("Proxy fixtures require a disposable profile.");

        const string flags = "--disable-background-networking --disable-component-update --disable-sync";
        const string mappedHost = "pac.search.test";
        var root = Path.Combine(app.DataPath, "proxy-" + Guid.NewGuid().ToString("N"));
        using var host = new HwndSource(new HwndSourceParameters("Search proxy fixture"));
        using var origin = new Server("direct");
        using var proxy = new Server("proxy");
        using var privateProxy = new Server("private-proxy");
        var managedDefault = HttpClient.DefaultProxy;
        var privateProfile = "Private-" + Guid.NewGuid().ToString("N");
        var profile = "Profile-" + Guid.NewGuid().ToString("N");

        // Chromium bypasses PAC for literal loopback targets. Resolve a .test
        // host inside this disposable WebView2 process and block all other DNS.
        var pacFlags = flags + " --host-resolver-rules=\"MAP " + mappedHost +
            " 127.0.0.1, MAP * ~NOTFOUND, EXCLUDE 127.0.0.1\"";
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "pac"),
            options: ProxyWindows.BrowserOptions(new(), pacFlags)).WaitAsync(token);
        var pacTarget = $"http://{mappedHost}:{origin.Port}";
        var owner = await Open(environment, profile);
        try
        {
            var core = owner.CoreWebView2;
            var directory = Directory.CreateDirectory(Path.Combine(root, "extension")).FullName;
            File.WriteAllText(Path.Combine(directory, "manifest.json"), """
                {"manifest_version":3,"name":"Search PAC fixture","version":"1.0","permissions":["proxy"]}
                """);
            File.WriteAllText(Path.Combine(directory, "proxy.html"), "<!doctype html>");
            var extension = await core.Profile.AddBrowserExtensionAsync(directory).WaitAsync(token);
            Check(await Navigate(core, $"chrome-extension://{extension.Id}/proxy.html"), "Open the local PAC extension.");
            await SetPac(core, $$"""
                function FindProxyForURL(url, host) {
                    if (host === '{{mappedHost}}' && url.indexOf('/direct') === -1)
                        return 'PROXY 127.0.0.1:{{proxy.Port}}';
                    return 'DIRECT';
                }
                """);
            await CheckRoute(environment, profile, pacTarget, "/routed", throughProxy: true);
            await CheckRoute(environment, profile, pacTarget, "/direct", throughProxy: false);
            await CheckRoute(environment, "Default", pacTarget, "/other-profile", throughProxy: false);
            await CheckRoute(environment, privateProfile, pacTarget, "/private", throughProxy: false, inPrivate: true);

            using (var requests = new SearchRequestsWindows())
            {
                var suggestion = await requests.Get(environment, host.Handle, profile, new Uri(pacTarget + "/suggest"),
                    "application/json", 1024, token);
                Check(suggestion is { Status: 200 } && suggestion.Body.AsSpan().SequenceEqual("proxy"u8) &&
                    !origin.Requests.Any(request => request.Line.Contains("/suggest HTTP/", StringComparison.Ordinal)),
                    "Search suggestions follow the profile's extension PAC script.");
            }

            await SetPac(core, "function FindProxyForURL(url, host) {");
            await CheckRoute(environment, profile, pacTarget, "/mandatory", throughProxy: null);
            await extension.RemoveAsync().WaitAsync(token);
            await CheckRoute(environment, profile, pacTarget, "/released", throughProxy: false);
        }
        finally { owner.Close(); }

        // Use the startup options with a local transport callback. No fixture
        // installs a process proxy or changes the Windows proxy configuration.
        var manual = new ProxySettingsValue(ProxyMode.Http, "127.0.0.1",
            proxy.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WebProxy? managed = null;
        var arguments = ProxyWindows.ConfigureAtStartup(manual, flags, null, value => managed = value);
        var options = ProxyWindows.BrowserOptions(manual, arguments);
        Check(!options.AreBrowserExtensionsEnabled && options.ExclusiveUserDataFolderAccess,
            "Manual proxy mode excludes competing extensions.");
        var fixedEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "fixed"),
            options: options).WaitAsync(token);
        var directEnvironment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "direct"),
            options: ProxyWindows.BrowserOptions(new(), flags)).WaitAsync(token);
        var target = origin.Address.TrimEnd('/');
        await CheckRoute(fixedEnvironment, profile, target, "/manual", throughProxy: true);
        await CheckRoute(directEnvironment, profile, target, "/regular-direct", throughProxy: false);
        var privateEnvironment = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(root, "private"),
            options: ProxyWindows.PrivateBrowserOptions(ProxyWindows.PrivateArguments(ProxyWindows.PrivateRoute(manual, new()), flags))).WaitAsync(token);
        await CheckRoute(privateEnvironment, privateProfile, target, "/private-inherited", throughProxy: true, inPrivate: true);
        await CheckRoute(fixedEnvironment, privateProfile + "-other", target, "/regular-isolated", throughProxy: true, inPrivate: true);
        Check(!ProxyWindows.PrivateBrowserOptions(flags).AreBrowserExtensionsEnabled,
            "Private proxy routing is isolated from extensions in every profile.");
        var privateManual = new ProxySettingsValue(ProxyMode.Http, "127.0.0.1",
            privateProxy.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var privateManualEnvironment = await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(root, "private-manual"),
            options: ProxyWindows.PrivateBrowserOptions(ProxyWindows.PrivateArguments(ProxyWindows.PrivateRoute(manual, privateManual), flags))).WaitAsync(token);
        await CheckRoute(privateManualEnvironment, privateProfile, target, "/private-manual", throughProxy: true,
            inPrivate: true, expectedProxy: privateProxy);
        privateProxy.Stop();
        await CheckRoute(privateManualEnvironment, privateProfile, target, "/private-unavailable", throughProxy: null,
            inPrivate: true, expectedProxy: privateProxy);
        using var client = new HttpClient(new HttpClientHandler { Proxy = managed });
        Check(await client.GetStringAsync(target + "/managed", token) == "proxy" &&
            ReferenceEquals(HttpClient.DefaultProxy, managedDefault),
            "The isolated managed transport uses the manual route without changing the app's default.");
        proxy.Stop();
        await CheckRoute(fixedEnvironment, privateProfile, target, "/manual-unavailable", throughProxy: null, inPrivate: true);

        async Task<CoreWebView2Controller> Open(CoreWebView2Environment runtime, string name, bool inPrivate = false)
        {
            var options = runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = name;
            options.IsInPrivateModeEnabled = inPrivate;
            var controller = await runtime.CreateCoreWebView2ControllerAsync(host.Handle, options).WaitAsync(token);
            controller.IsVisible = false;
            return controller;
        }

        async Task CheckRoute(CoreWebView2Environment runtime, string name, string address, string path,
            bool? throughProxy, bool inPrivate = false, Server? expectedProxy = null)
        {
            expectedProxy ??= proxy;
            var controller = await Open(runtime, name, inPrivate);
            try
            {
                var core = controller.CoreWebView2;
                Check(core.Profile.IsInPrivateModeEnabled == inPrivate && core.Profile.ProfileName == name,
                    "The controller must use the requested profile and privacy mode.");
                var completed = await Navigate(core, address + path);
                bool Received(Server server) => server.Requests.Any(request =>
                    request.Line.Contains(path + " HTTP/", StringComparison.Ordinal));
                Check(completed == throughProxy.HasValue && Received(expectedProxy) == (throughProxy == true) &&
                    Received(origin) == (throughProxy == false),
                    $"Unexpected route for {path}. Completed={completed}, proxy={Received(expectedProxy)}, direct={Received(origin)}.");
            }
            finally { controller.Close(); }
        }

        async Task<bool> Navigate(CoreWebView2 core, string address)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Finished(object? sender, CoreWebView2NavigationCompletedEventArgs args) => done.TrySetResult(args.IsSuccess);
            core.NavigationCompleted += Finished;
            try
            {
                core.Navigate(address);
                return await done.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            }
            finally { core.NavigationCompleted -= Finished; }
        }

        async Task SetPac(CoreWebView2 core, string script)
        {
            var stamp = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
            {
                awaitPromise = true,
                returnByValue = true,
                expression = $$"""
                    (async () => {
                      await chrome.proxy.settings.set({ value: {
                        mode: 'pac_script', pacScript: { data: {{JsonSerializer.Serialize(script)}}, mandatory: true }
                      }, scope: 'regular' });
                      return (await chrome.proxy.settings.get({})).levelOfControl;
                    })()
                    """
            })).WaitAsync(token);
            using var setting = JsonDocument.Parse(stamp);
            Check(setting.RootElement.GetProperty("result").TryGetProperty("value", out var value) &&
                value.GetString() == "controlled_by_this_extension",
                "The local extension must control its own profile's PAC settings.");
        }
    }
}
