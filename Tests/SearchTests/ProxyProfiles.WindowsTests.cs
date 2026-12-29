using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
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
                {"manifest_version":3,"name":"Search PAC fixture","version":"1.0",
                 "permissions":["proxy","webRequest","webRequestAuthProvider"],
                 "host_permissions":["http://pac.search.test/*"]}
                """);
            File.WriteAllText(Path.Combine(directory, "proxy.html"), "<!doctype html>");
            var extension = await core.Profile.AddBrowserExtensionAsync(directory).WaitAsync(token);
            Check(await Navigate(core, $"chrome-extension://{extension.Id}/proxy.html"), "Open the local PAC extension.");
            using var stalled = new TcpListener(IPAddress.Loopback, 0);
            stalled.Start();
            await SetPac(core, $$"""
                function FindProxyForURL(url, host) {
                    if (host === '{{mappedHost}}' && url.indexOf('/search-stall') !== -1)
                        return 'PROXY {{stalled.LocalEndpoint}}';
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
                // Simulate an unresponsive PAC-selected hop without ever
                // executing an unbounded script in the shared browser process.
                var previous = requests.ControllersCreated;
                using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
                guard.CancelAfter(TimeSpan.FromSeconds(15));
                var pending = requests.Get(environment, host.Handle, profile, new Uri(pacTarget + "/search-stall"),
                    "application/json", 1024, guard.Token);
                using var connection = await stalled.AcceptTcpClientAsync(guard.Token);
                using var reader = new StreamReader(connection.GetStream(), Encoding.ASCII);
                Check(await reader.ReadLineAsync(guard.Token) == $"GET {pacTarget}/search-stall HTTP/1.1",
                    "The stalled request must reach the chosen proxy.");
                while (await reader.ReadLineAsync(guard.Token) is { Length: > 0 }) { }
                Check(await pending == null && !guard.IsCancellationRequested,
                    "The helper bounds its own fetch even with a longer caller deadline.");
                var disconnected = false;
                try { disconnected = await reader.ReadLineAsync(guard.Token) == null; }
                catch (IOException) { disconnected = true; }
                Check(disconnected && !origin.Requests.Any(r => r.Line.Contains("/search-stall")) &&
                    !proxy.Requests.Any(r => r.Line.Contains("/search-stall")),
                    "A timeout closes the transport without a direct or alternate request.");
                var recovered = await requests.Get(environment, host.Handle, profile, new Uri(pacTarget + "/after-stall"),
                    "application/json", 1024, token);
                Check(recovered is { Status: 200 } && recovered.Body.AsSpan().SequenceEqual("proxy"u8) &&
                    requests.ControllersCreated == previous + 1,
                    "The next suggestion uses a fresh helper and the original profile's proxy.");
            }

            await CheckProxyChallenges(core);
            using (var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                await SetPac(core, $$"""
                    function FindProxyForURL(url, host) {
                        if (host !== '{{mappedHost}}') return 'DIRECT';
                        var first = 'PROXY {{reserved.LocalEndPoint}}';
                        return shExpMatch(url, '*/ordered') ? first + '; PROXY 127.0.0.1:{{proxy.Port}}' : first;
                    }
                    """, dataUrl: true);
                await CheckRoute(environment, profile, pacTarget, "/ordered", throughProxy: true);
                await CheckRoute(environment, profile, pacTarget, "/no-direct", throughProxy: null);
            }
            await SetPac(core, "function FindProxyForURL(url, host) {");
            await CheckRoute(environment, profile, pacTarget, "/mandatory", throughProxy: null);
            await extension.RemoveAsync().WaitAsync(token);
            await CheckRoute(environment, profile, pacTarget, "/released", throughProxy: false);
            Check(origin.Requests.All(request => !request.Headers.ContainsKey("Proxy-Authorization") &&
                !request.Headers.ContainsKey("Authorization")), "Direct requests never carry proxy credentials.");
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

        async Task CheckProxyChallenges(CoreWebView2 core)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var pending = timeout.Token;
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var endpoint = new Uri($"http://{listener.LocalEndpoint}/");
            var login = new NetworkCredential("fixture", Guid.NewGuid().ToString("N"));
            var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes(login.UserName + ":" + login.Password));
            var destination = new Uri(origin.Address + "managed-auth");
            var credentials = new ProxyWindows.SessionCredentials(endpoint);
            using var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new WebProxy(endpoint, false) { Credentials = credentials }
            });
            credentials.Set(destination, login);
            Check(credentials.GetCredential(endpoint, "Basic") == null, "Reject a sign-in for another endpoint.");
            credentials.Set(endpoint, login);
            Check(credentials.GetCredential(destination, "Basic") == null && credentials.GetCredential(endpoint, "NTLM") == null,
                "The session sign-in is scoped to Basic and to the configured proxy.");
            var managedRequest = client.GetAsync(destination, pending);
            await Challenge(destination);
            using var result = await managedRequest;
            Check(result.IsSuccessStatusCode, "The managed proxy answers a 407 challenge.");
            credentials.Set(endpoint, null);
            Check(credentials.GetCredential(endpoint, "Basic") == null, "Clear a session sign-in.");

            var settings = new ProxySettingsValue(ProxyMode.Http, endpoint.Host,
                endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var manualRuntime = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "manual-auth"),
                options: ProxyWindows.BrowserOptions(settings, ProxyWindows.ConfigureAtStartup(settings, flags, null, _ => { })))
                .WaitAsync(pending);
            var manualBrowser = await Open(manualRuntime, profile);
            try
            {
                var manualTarget = new Uri(origin.Address + "manual-auth");
                var answered = false;
                manualBrowser.CoreWebView2.BasicAuthenticationRequested += (_, args) =>
                {
                    if (answered || !ProxyWindows.IsProxyAuthentication(endpoint, args.Uri) ||
                        !Uri.TryCreate(args.Uri, UriKind.Absolute, out var server) ||
                        HttpAuthSpace.Parse(server, args.Challenge) is not { Realm: "fixture" } space ||
                        !ProxyWindows.CanAskForProxyLogin(server, manualTarget, space))
                    {
                        args.Cancel = true;
                        return;
                    }
                    args.Response.UserName = login.UserName;
                    args.Response.Password = login.Password;
                    answered = true;
                };
                var manualNavigation = Navigate(manualBrowser.CoreWebView2, manualTarget.AbsoluteUri);
                await Challenge(manualTarget);
                await manualNavigation;
                Check(answered, "WebView2 identifies the manual proxy in its challenge.");
            }
            finally { manualBrowser.Close(); }

            // The manual profile may still open speculative connections.
            // Use a separate port for the extension's authentication cache.
            using var pacListener = new TcpListener(IPAddress.Loopback, 0);
            pacListener.Start();
            var pacPort = ((IPEndPoint)pacListener.LocalEndpoint).Port;
            var address = new Uri(pacTarget + "/pac-auth");
            await SetPac(core, $$"""
                function FindProxyForURL(url, host) {
                    if (dnsDomainIs(host, '.search.test') && shExpMatch(url, '*/pac-auth'))
                        return 'PROXY 127.0.0.1:{{pacPort}}';
                    return 'DIRECT';
                }
                """);
            var installed = await core.ExecuteScriptAsync($$"""
                (() => {
                    chrome.webRequest.onAuthRequired.addListener((details, answer) => {
                        if (!details.isProxy || details.statusCode !== 407 || details.scheme !== 'basic' ||
                            details.challenger.host !== '127.0.0.1' || details.challenger.port !== {{pacPort}} ||
                            details.realm !== 'fixture' || details.url !== '{{address.AbsoluteUri}}')
                            return answer({cancel:true});
                        answer({authCredentials:{username:'fixture',password:'{{login.Password}}'} });
                    }, {urls:['http://pac.search.test/pac-auth']}, ['asyncBlocking']);
                    return true;
                })()
                """).WaitAsync(pending);
            Check(installed == "true", "The local PAC extension listens for its proxy challenge.");
            var browser = await Open(environment, profile);
            try
            {
                browser.CoreWebView2.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
                var navigation = Navigate(browser.CoreWebView2, address.AbsoluteUri);
                await Challenge(address, pacListener);
                Check(await navigation, "The extension answers a real PAC proxy challenge.");
            }
            finally { browser.Close(); }
            Check(!origin.Requests.Any(request => request.Line.Contains("-auth HTTP/", StringComparison.Ordinal)),
                "Neither proxy challenge retried directly.");

            async Task Challenge(Uri target, TcpListener? proxyListener = null)
            {
                var attempt = 0;
                while (attempt < 2)
                {
                    using var socket = await (proxyListener ?? listener).AcceptTcpClientAsync(pending);
                    using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    // WebView2 can preconnect or make unrelated runtime requests.
                    // Close them without issuing a challenge or forwarding traffic.
                    using var firstLine = CancellationTokenSource.CreateLinkedTokenSource(pending);
                    firstLine.CancelAfter(TimeSpan.FromSeconds(1));
                    try
                    {
                        if (await reader.ReadLineAsync(firstLine.Token) != $"GET {target.AbsoluteUri} HTTP/1.1") continue;
                    }
                    catch (OperationCanceledException) when (!pending.IsCancellationRequested) { continue; }
                    catch (IOException) { continue; }
                    string? authorization = null;
                    while (await reader.ReadLineAsync(pending) is { Length: > 0 } header)
                    {
                        Check(!header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase),
                            "A proxy response never uses an origin credential.");
                        if (header.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
                            authorization = header[(header.IndexOf(':') + 1)..].Trim();
                    }
                    Check(authorization == (attempt == 0 ? null : expected),
                        "The proxy receives its synthetic credential only after a challenge.");
                    var status = attempt == 0 ? "407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"fixture\"" : "200 OK";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), pending);
                    attempt++;
                }
            }
        }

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

        async Task SetPac(CoreWebView2 core, string script, bool dataUrl = false)
        {
            var source = dataUrl ? "data:application/x-ns-proxy-autoconfig;base64," +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(script)) : script;
            var stamp = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
            {
                awaitPromise = true,
                returnByValue = true,
                expression = $$"""
                    (async () => {
                      await chrome.proxy.settings.set({ value: {
                        mode: 'pac_script', pacScript: { {{(dataUrl ? "url" : "data")}}: {{JsonSerializer.Serialize(source)}}, mandatory: true }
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
