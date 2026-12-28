using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class SearchRequestsFixture
{
    internal static async Task Run(BrowserWindow window, string directory, CancellationToken token)
    {
        using var requests = new SearchRequestsWindows();
        using var origin = new Server("direct");
        using var proxy = new Server("profile proxy");
        using var host = new HwndSource(new HwndSourceParameters("Search request fixture"));
        var target = new Uri(origin.Address);
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(directory, "webview"),
            options: new CoreWebView2EnvironmentOptions
            {
                AreBrowserExtensionsEnabled = true,
                AdditionalBrowserArguments = "--disable-background-networking --disable-component-update --disable-sync"
            }).WaitAsync(token);

        var options = environment.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "Routed";
        var profile = await environment.CreateCoreWebView2ControllerAsync(host.Handle, options).WaitAsync(token);
        try
        {
            var core = profile.CoreWebView2;
            var cookie = core.CookieManager.CreateCookie("browser", "signed-in", "127.0.0.1", "/");
            core.CookieManager.AddOrUpdateCookie(cookie);
            var extensionFolder = Directory.CreateDirectory(Path.Combine(directory, "proxy-extension")).FullName;
            File.WriteAllText(Path.Combine(extensionFolder, "manifest.json"), """
                {"manifest_version":3,"name":"Search proxy fixture","version":"1.0","permissions":["proxy"]}
                """);
            File.WriteAllText(Path.Combine(extensionFolder, "proxy.html"), "<!doctype html>");
            var extension = await core.Profile.AddBrowserExtensionAsync(extensionFolder).WaitAsync(token);
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.NavigationCompleted += (_, args) => loaded.TrySetResult(args.IsSuccess);
            core.Navigate($"chrome-extension://{extension.Id}/proxy.html");
            Require(await loaded.Task.WaitAsync(token), "The proxy fixture opens in the routed profile.");
            var stamp = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new
            {
                awaitPromise = true,
                returnByValue = true,
                expression = $$"""
                    (async () => {
                      await chrome.proxy.settings.set({ value: {
                        mode: 'fixed_servers', rules: {
                          singleProxy: { scheme: 'http', host: '127.0.0.1', port: {{proxy.Port}} },
                          bypassList: ['<-loopback>']
                        }
                      }, scope: 'regular' });
                      return (await chrome.proxy.settings.get({})).levelOfControl;
                    })()
                    """
            })).WaitAsync(token);
            using var setting = JsonDocument.Parse(stamp);
            Require(setting.RootElement.GetProperty("result").TryGetProperty("value", out var value) &&
                value.GetString() == "controlled_by_this_extension", "The proxy extension controls the routed profile.");

            var live = await window.SearchRequests("Default", () => true)(
                new Uri(target, "/host"), "application/json", 512 * 1024, token);
            Require(live is { Status: 200 } && Encoding.UTF8.GetString(live.Body) == "direct",
                "The browser's real composition window can also create a search helper.");

            var routed = await Fetch("Routed", "/suggest?q=coffee");
            var ordinary = await Fetch("Default", "/suggest?q=coffee");
            Require(routed is { Status: 200 } && Encoding.UTF8.GetString(routed.Body) == "profile proxy",
                "The routed profile sends the provider request through its extension proxy.");
            Require(ordinary is { Status: 200 } && Encoding.UTF8.GetString(ordinary.Body) == "direct",
                "The other profile uses its own route.");

            foreach (var server in new[] { origin, proxy })
            {
                Require(server.Requests.All(request => !request.Line.Contains("/.well-known/search-request-")),
                    "The helper document is served locally.");
                var (line, headers) = server.Requests.Single(request => request.Line.Contains("/suggest?q=coffee"));
                Require(line.StartsWith("GET ") && headers.GetValueOrDefault("Accept") == "application/json" &&
                    !headers.ContainsKey("Cookie") && !headers.ContainsKey("Referer") && !headers.ContainsKey("Authorization"),
                    "Provider requests carry only the configured query and no browser cookies, credentials or referrer.");
            }
            var cookies = await core.CookieManager.GetCookiesAsync(target.AbsoluteUri).WaitAsync(token);
            Require(cookies.Any(item => item.Name == "browser") && cookies.All(item => item.Name != "response"),
                "The provider cannot persist a cookie in the browser's profile.");

            var redirect = await Fetch("Routed", "/redirect");
            Require(redirect is { Status: 302, Location.OriginalString: "/outside" } &&
                proxy.Requests.All(request => !request.Line.Contains("/outside")) &&
                origin.Requests.All(request => !request.Line.Contains("/outside")),
                "A redirect exposes its Location without requesting it.");
            Require(await Fetch("Routed", "/oversized", 24) == null, "The transport refuses oversized responses.");
            var compressed = await Fetch("Routed", "/gzip");
            Require(compressed is { Status: 200 } && Encoding.UTF8.GetString(compressed.Body) == "profile proxy",
                "A compressed provider body is decoded before parsing.");
            var before = requests.ControllersCreated;
            var answer = await EngineSuggest.Ask(new Uri(target, "/engine?q=coffee"), "coffee",
                (url, accept, limit, pending) => requests.Get(environment, host.Handle, "Routed", url, accept, limit, pending),
                token, testing: true);
            Require(before == requests.ControllersCreated, "Typing another query reuses the idle same-origin controller.");
            Require(answer?.SequenceEqual(["café near me"]) == true,
                "A profile-routed suggestion is parsed within the field's request deadline.");
            Require(await requests.Get(environment, host.Handle, "Routed", new Uri(target, "/stale"), null,
                64 * 1024, token, () => false) == null && proxy.Requests.All(request => !request.Line.Contains("/stale")),
                "A superseded request cannot leave the profile while its helper starts.");
        }
        finally { profile.Close(); }

        async Task<SearchResponse?> Fetch(string name, string path, int limit = 512 * 1024)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            return await requests.Get(environment, host.Handle, name, new Uri(target, path),
                "application/json", limit, timeout.Token);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal sealed class Server : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        internal ConcurrentQueue<(string Line, Dictionary<string, string> Headers)> Requests { get; } = new();
        internal int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        internal string Address => $"http://127.0.0.1:{Port}/";

        internal Server(string marker)
        {
            listener.Start();
            _ = Serve(marker, stop.Token);
        }

        private async Task Serve(string marker, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                    _ = Respond(await listener.AcceptTcpClientAsync(token), marker, token);
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException) { }
        }

        private async Task Respond(TcpClient client, string marker, CancellationToken token)
        {
            using (client)
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                if (await reader.ReadLineAsync(token) is not { } line) return;
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
                {
                    var colon = header.IndexOf(':');
                    if (colon > 0) headers[header[..colon]] = header[(colon + 1)..].Trim();
                }
                Requests.Enqueue((line, headers));
                var redirect = line.Contains("/redirect");
                var text = redirect ? "" : line.Contains("/oversized") ? new string('x', 64) :
                    line.Contains("/engine") ? """["coffee",["coffee","café near me"]]""" : marker;
                var body = Encoding.UTF8.GetBytes(text);
                var gzip = line.Contains("/gzip");
                if (gzip)
                {
                    using var buffer = new MemoryStream();
                    using (var compressor = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
                        compressor.Write(body);
                    body = buffer.ToArray();
                }
                var status = redirect ? "302 Found\r\nLocation: /outside" : "200 OK";
                var message = $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n" +
                    (gzip ? "Content-Encoding: gzip\r\n" : "") + "Set-Cookie: response=ignored; Path=/\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(message), token);
                await stream.WriteAsync(body, token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }

        internal void Stop()
        {
            stop.Cancel();
            listener.Stop();
        }

        public void Dispose()
        {
            Stop();
            stop.Dispose();
        }
    }
}
