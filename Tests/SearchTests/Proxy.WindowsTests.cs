using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseProxy(CancellationToken token)
    {
        const string existing = "--enable-features=BlockMidiByDefault";
        WebProxy? proxy = null;
        var off = ProxyWindows.ConfigureAtStartup(new(), existing, "--proxy-auto-detect", value => proxy = value);
        Check(off == existing && proxy == null, "Proxy Off keeps startup arguments and the runtime's default transport.");
        const string inline = "--proxy-pac-url=data:application/x-ns-proxy-autoconfig;base64,";
        var script = inline + Convert.ToBase64String("function FindProxyForURL(url,host){return 'DIRECT';}"u8);
        Check(ProxyWindows.ConfigureAtStartup(new(), existing, script, value => proxy = value) == existing && proxy == null,
            "A bounded inline PAC override leaves the system transport intact.");
        foreach (var invalid in new[]
        {
            "--proxy-pac-url=https://pac.invalid/launch", "/PROXY-PAC-URL=file:///W:/local.pac",
            "--proxy-\"pac-url\"=\"http://127.0.0.1/pac\"", "--edge-webview-switches=\"--proxy-pac-url=https://pac.invalid\"",
            "--proxy-pac-url", inline + "!!", script + " --proxy-pac-url=https://pac.invalid/second"
        }) RequiresRefusal(new(), invalid);
        RequiresRefusal(new(), null, "--proxy-pac-url=https://pac.invalid/launch");

        var http = new ProxySettingsValue(ProxyMode.Http, "127.0.0.1", "80");
        var httpArgs = ProxyWindows.ConfigureAtStartup(http, existing, "--disable-background-networking", value => proxy = value);
        Check(httpArgs == existing + " --proxy-server=http://127.0.0.1:80 --proxy-bypass-list=\"<-loopback>\" " +
            "--host-resolver-rules=\"MAP * ~NOTFOUND, EXCLUDE 127.0.0.1\" " +
            "--webrtc-ip-handling-policy=disable_non_proxied_udp", "WebView2 gets one fixed HTTP endpoint and keeps existing flags.");
        Check(proxy is { Credentials: null } && proxy.Address == http.Endpoint, "The HTTP handler gets the same endpoint without credentials.");
        var privateOff = ProxyWindows.PrivateArguments(new(), existing);
        Check(privateOff == existing && ProxyWindows.PrivateRoute(http, new()) == http &&
            !ProxyWindows.PrivateBrowserOptions(privateOff).AreBrowserExtensionsEnabled,
            "A private tab inherits the manual or system route unless a separate server is chosen.");
        var privateHttp = ProxyWindows.PrivateArguments(new ProxySettingsValue(ProxyMode.Http, "127.0.0.1", "81"), "");
        Check(privateHttp.Contains("--proxy-server=http://127.0.0.1:81", StringComparison.Ordinal) &&
            !privateHttp.Contains("--proxy-server=http://127.0.0.1:80", StringComparison.Ordinal),
            "Private windows can use a distinct endpoint without changing the regular route.");
        Check(ProxyWindows.IsProxyAuthentication(http.Endpoint, "http://127.0.0.1/") &&
            !ProxyWindows.IsProxyAuthentication(http.Endpoint, "https://127.0.0.1/") &&
            !ProxyWindows.IsProxyAuthentication(http.Endpoint, "http://127.0.0.1:81/"),
            "The HTTP proxy challenge must match the configured endpoint.");
        var endpoint = http.Endpoint!;
        var page = new Uri("http://127.0.0.1:8080/");
        var basic = HttpAuthSpace.Parse(endpoint, "Basic realm=\"fixture\"")!;
        Check(ProxyWindows.CanAskForProxyLogin(endpoint, page, basic) &&
            !ProxyWindows.CanAskForProxyLogin(endpoint, endpoint, basic) &&
            !ProxyWindows.CanAskForProxyLogin(new Uri(endpoint, "/site"), page, basic) &&
            !ProxyWindows.CanAskForProxyLogin(new Uri(endpoint, "/?site"), page, basic) &&
            !ProxyWindows.CanAskForProxyLogin(endpoint, null, basic) &&
            !ProxyWindows.CanAskForProxyLogin(endpoint, page, basic with { Method = "NTLM" }),
            "Only a Basic challenge at the proxy root for another destination may ask for a proxy sign-in.");

        var socks = new ProxySettingsValue(ProxyMode.Socks5, "[::1]", "1080");
        var socksArgs = ProxyWindows.ConfigureAtStartup(socks, "", null, value => proxy = value);
        Check(socksArgs.StartsWith("--proxy-server=socks5://[::1]:1080 ", StringComparison.Ordinal) &&
            socksArgs.Contains("EXCLUDE *:*\"", StringComparison.Ordinal) && proxy?.Address == socks.Endpoint,
            "Both transports preserve the IPv6 SOCKS5 endpoint, including WebView2's resolver rule.");

        foreach (var conflicting in new[] { "--no-proxy-server", "--proxy-\"server\"=direct://", "/proxy-pac-url=unused", "--host-resolver-rules=unused" })
            RequiresRefusal(http, conflicting);
        RequiresRefusal(http with { Port = "0" }, null);
        RequiresRefusal(null, null);
        var privateInvalid = false;
        try { ProxyWindows.PrivateArguments(new ProxySettingsValue(ProxyMode.Http, "localhost/path", "80"), ""); }
        catch (InvalidOperationException) { privateInvalid = true; }
        Check(privateInvalid, "An invalid private route fails before runtime creation.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await CheckLoopbackProxy(ProxyMode.Http, deadline.Token);
        await CheckLoopbackProxy(ProxyMode.Socks5, deadline.Token);
        await CheckHttpConnect(deadline.Token);
        await ExerciseProxyProfiles(token);

        void RequiresRefusal(ProxySettingsValue? settings, string? flags, string supplied = existing)
        {
            var installed = false;
            var refused = false;
            try { ProxyWindows.ConfigureAtStartup(settings, supplied, flags, _ => installed = true); }
            catch (InvalidOperationException) { refused = true; }
            Check(refused && !installed, "An invalid setting or conflicting launch flag leaves both transports untouched.");
        }
    }

    private static async Task CheckLoopbackProxy(ProxyMode mode, CancellationToken token)
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        proxy.Start();
        var target = new Uri($"http://{origin.LocalEndpoint}/proxy-test");
        var proxyPort = ((IPEndPoint)proxy.LocalEndpoint).Port;
        using var client = ProxyTestClient(mode, proxyPort);
        var request = client.GetStringAsync(target, token);
        using (var socket = await proxy.AcceptTcpClientAsync(token))
        using (var stream = socket.GetStream())
        {
            if (mode == ProxyMode.Socks5) await AcceptSocksConnect(stream, target, token);
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(token);
            var path = mode == ProxyMode.Http ? target.AbsoluteUri : target.PathAndQuery;
            Check(requestLine == $"GET {path} HTTP/1.1", "The proxy receives the request for the isolated loopback origin.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\nproxied"u8.ToArray(), token);
            Check(await request == "proxied", "The app request receives the proxy fixture's reply.");
        }

        using var closedPort = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closedPort.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var unavailable = ProxyTestClient(mode, ((IPEndPoint)closedPort.LocalEndPoint!).Port);
        var failed = false;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(3));
        try { await unavailable.GetStringAsync(target, wait.Token); }
        catch (HttpRequestException) { failed = true; }
        Check(failed && !origin.Pending(), "An unreachable proxy fails while the loopback destination receives no direct request.");
    }

    private static async Task CheckHttpConnect(CancellationToken token)
    {
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        proxy.Start();
        using var client = ProxyTestClient(ProxyMode.Http, ((IPEndPoint)proxy.LocalEndpoint).Port);
        var request = client.GetStringAsync(new Uri($"https://{origin.LocalEndpoint}/proxy-test"), token);
        using var socket = await proxy.AcceptTcpClientAsync(token);
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Check(await reader.ReadLineAsync(token) == $"CONNECT {origin.LocalEndpoint} HTTP/1.1",
            "An HTTPS request asks the configured HTTP proxy for a tunnel to the loopback destination.");
        while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
        var refused = false;
        try { await request; }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.ProxyTunnelError) { refused = true; }
        Check(refused && !origin.Pending(), "An HTTP proxy that refuses a tunnel cannot cause a direct retry.");
    }

    private static HttpClient ProxyTestClient(ProxyMode mode, int port)
    {
        var handler = new HttpClientHandler();
        var settings = new ProxySettingsValue(mode, "127.0.0.1", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ProxyWindows.ConfigureAtStartup(settings, "", null, value => handler.Proxy = value);
        return new HttpClient(handler);
    }

    private static async Task AcceptSocksConnect(Stream stream, Uri target, CancellationToken token)
    {
        var greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting, token);
        Check(greeting[0] == 5 && greeting[1] > 0, "The client negotiates SOCKS5.");
        var methods = new byte[greeting[1]];
        await stream.ReadExactlyAsync(methods, token);
        Check(methods.SequenceEqual(new byte[] { 0 }), "The SOCKS client offers no authentication.");
        await stream.WriteAsync(new byte[] { 5, 0 }, token);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        Check(header[0] == 5 && header[1] == 1 && header[2] == 0, "The SOCKS client requests a TCP connection.");
        string hostname;
        if (header[3] == 1)
        {
            var address = new byte[4];
            await stream.ReadExactlyAsync(address, token);
            hostname = new IPAddress(address).ToString();
        }
        else
        {
            Check(header[3] == 3, "The SOCKS target is an IPv4 address or host name.");
            var length = new byte[1];
            await stream.ReadExactlyAsync(length, token);
            var address = new byte[length[0]];
            await stream.ReadExactlyAsync(address, token);
            hostname = Encoding.ASCII.GetString(address);
        }
        var port = new byte[2];
        await stream.ReadExactlyAsync(port, token);
        Check(hostname == target.Host && ((port[0] << 8) | port[1]) == target.Port,
            "The SOCKS connect target is the isolated loopback origin.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, token);
    }
}
