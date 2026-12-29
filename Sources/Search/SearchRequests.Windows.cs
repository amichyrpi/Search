using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed class SearchRequestsWindows : IDisposable
{
    // Keep at most one idle helper per browser window between keystrokes.
    // Never share concurrent fetches, profiles, WebView2 environments or origins.
    private sealed record Helper(CoreWebView2Controller Controller, string Profile, string Authority,
        string Scheme, CoreWebView2Environment Environment, IntPtr Parent);
    private Helper? idle;
    private readonly System.Windows.Threading.DispatcherTimer expiry = new() { Interval = TimeSpan.FromSeconds(15) };
    // This bounds Search's own fetch, including proxy resolution. Chromium
    // schedules and runs extension PAC internally, outside the host process.
    private static readonly TimeSpan FetchDeadline = TimeSpan.FromSeconds(5);
    private CancellationTokenSource lifetime = new();
    private bool disposed;
    internal int ControllersCreated { get; private set; }

    internal SearchRequestsWindows() => expiry.Tick += (_, _) => DiscardIdle();

    private static void Close(CoreWebView2Controller? controller)
    {
        try { controller?.Close(); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
    }

    private void DiscardIdle()
    {
        expiry.Stop();
        var previous = idle;
        idle = null;
        Close(previous?.Controller);
    }

    internal void Reset()
    {
        DiscardIdle();
        lifetime.Cancel();
        lifetime.Dispose();
        if (!disposed) lifetime = new();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Reset();
    }

    internal async Task<SearchResponse?> Get(CoreWebView2Environment environment, IntPtr parent, string profile,
        Uri target, string? accept, int limit, CancellationToken cancellation, Func<bool>? isCurrent = null)
    {
        if (!target.IsAbsoluteUri || target.Scheme is not ("http" or "https") || target.UserInfo.Length != 0) return null;
        if (disposed || isCurrent?.Invoke() == false) return null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        var token = request.Token;
        CoreWebView2Controller? controller = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (idle is { } cached && profile == cached.Profile && target.Authority == cached.Authority &&
                target.Scheme == cached.Scheme && environment == cached.Environment && parent == cached.Parent)
            {
                expiry.Stop();
                idle = null;
                controller = cached.Controller;
                return await Query(controller);
            }
            DiscardIdle();
            ControllersCreated++;
            controller = await CreateController(environment, parent, profile, token);
            if (!await Initialize(controller, environment, profile, target, token)) return null;
            return await Query(controller);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or JsonException or FormatException or KeyNotFoundException)
        {
            return null;
        }
        finally { Close(controller); }

        async Task<SearchResponse?> Query(CoreWebView2Controller current)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(FetchDeadline);
            SearchResponse? result;
            try
            {
                result = await Read(current.CoreWebView2, target, accept, limit, budget.Token, isCurrent);
                budget.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
            {
                // Discard the controller in finally. Never reuse a stalled
                // request or retry it outside the profile's network context.
                return null;
            }
            if (result?.Status == 200 && idle == null && !disposed)
            {
                idle = new(current, profile, target.Authority, target.Scheme, environment, parent);
                controller = null;
                expiry.Start();
            }
            return result;
        }
    }

    private static async Task<bool> Initialize(CoreWebView2Controller controller, CoreWebView2Environment environment,
        string profile, Uri target, CancellationToken token)
    {
        controller.IsVisible = false;
        var core = controller.CoreWebView2;
        if (core.Profile.IsInPrivateModeEnabled ||
            !core.Profile.ProfileName.Equals(profile, StringComparison.OrdinalIgnoreCase)) return false;

        // A same-origin document served by the host lets us request JSON or XML from
        // a provider that doesn't offer CORS. No real page or service worker runs here.
        var bootstrap = new Uri(target, "/.well-known/search-request-" + Guid.NewGuid().ToString("N"));
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.NavigationStarting += (_, args) => args.Cancel = args.Uri != bootstrap.AbsoluteUri;
        core.NavigationCompleted += (_, args) => ready.TrySetResult(args.IsSuccess && core.Source == bootstrap.AbsoluteUri);
        core.AddWebResourceRequestedFilter(bootstrap.AbsoluteUri, CoreWebView2WebResourceContext.Document,
            CoreWebView2WebResourceRequestSourceKinds.Document);
        core.WebResourceRequested += (_, args) =>
        {
            if (args.Request.Uri != bootstrap.AbsoluteUri) return;
            args.Response = environment.CreateWebResourceResponse(
                new MemoryStream("<!doctype html><link rel=icon href=data:,>"u8.ToArray()), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
                "Content-Security-Policy: default-src 'none'; connect-src 'self'; img-src data:; base-uri 'none'");
        };

        using var bypass = await Call(core, "Network.setBypassServiceWorker", new { bypass = true }, token);
        core.Navigate(bootstrap.AbsoluteUri);
        return await ready.Task.WaitAsync(token);
    }

    private static async Task<CoreWebView2Controller> CreateController(CoreWebView2Environment environment, IntPtr parent,
        string profile, CancellationToken token)
    {
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.ProfileName = profile;
        var creation = environment.CreateCoreWebView2ControllerAsync(parent, options);
        try { return await creation.WaitAsync(token); }
        catch (OperationCanceledException)
        {
            _ = CloseWhenReady();
            throw;
        }

        async Task CloseWhenReady()
        {
            try { (await creation).Close(); }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
    }

    private static async Task<SearchResponse?> Read(CoreWebView2 core, Uri target, string? accept, int limit,
        CancellationToken token, Func<bool>? isCurrent)
    {
        // The helper uses the selected profile's Chromium network context, including its
        // proxy. Stop each response here; only the caller may authorize the next URL.
        var paused = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = core.GetDevToolsProtocolEventReceiver("Fetch.requestPaused");
        receiver.DevToolsProtocolEventReceived += Received;
        try
        {
            using var tree = await Call(core, "Page.getFrameTree", new { }, token);
            var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var world = await Call(core, "Page.createIsolatedWorld", new { frameId, worldName = "Search request" }, token);
            var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();
            var address = target.GetLeftPart(UriPartial.Query);
            var urlPattern = address.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("*", "\\*", StringComparison.Ordinal).Replace("?", "\\?", StringComparison.Ordinal);
            using var enabled = await Call(core, "Fetch.enable", new
            {
                patterns = new[] { new { urlPattern, resourceType = "Fetch", requestStage = "Response" } }
            }, token);

            var url = JsonSerializer.Serialize(address);
            var headers = JsonSerializer.Serialize(accept == null ? new() : new Dictionary<string, string> { ["Accept"] = accept });
            if (isCurrent?.Invoke() == false) return null;
            using var evaluation = await Call(core, "Runtime.evaluate", new
            {
                contextId,
                expression = $$"""
                    void fetch({{url}}, { headers: {{headers}}, credentials: 'omit', cache: 'no-store',
                        mode: 'same-origin', redirect: 'manual', referrerPolicy: 'no-referrer' }).catch(() => null)
                    """
            }, token);
            if (evaluation.RootElement.TryGetProperty("exceptionDetails", out _)) return null;
            using var reply = JsonDocument.Parse(await paused.Task.WaitAsync(token));
            var response = reply.RootElement;
            if (!response.TryGetProperty("responseStatusCode", out var status)) return null;
            var code = status.GetInt32();
            if (code != 200)
            {
                var location = Header(response, "location");
                return new SearchResponse(code, Uri.TryCreate(location, UriKind.RelativeOrAbsolute, out var next) ? next : null, []);
            }
            if (long.TryParse(Header(response, "content-length"), out var length) && length > limit) return null;

            using var stream = await Call(core, "Fetch.takeResponseBodyAsStream",
                new { requestId = response.GetProperty("requestId").GetString() }, token);
            var handle = stream.RootElement.GetProperty("stream").GetString();
            if (string.IsNullOrEmpty(handle)) return null;
            var bytes = await ReadStream(core, handle, limit, token);
            if (bytes == null) return null;
            // The document must never receive the intercepted response.
            // Terminate it and release the stream before leasing this helper again.
            using var failed = await Call(core, "Fetch.failRequest", new
            {
                requestId = response.GetProperty("requestId").GetString(), errorReason = "Aborted"
            }, token);
            using var disabled = await Call(core, "Fetch.disable", new { }, token);
            return new SearchResponse(code, null, bytes);
        }
        finally { receiver.DevToolsProtocolEventReceived -= Received; }

        void Received(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args) =>
            paused.TrySetResult(args.ParameterObjectAsJson);
    }

    // Fetch.takeResponseBodyAsStream returns decoded bytes. Bound the result even
    // for compressed or chunked transfers without a trustworthy Content-Length.
    internal static async Task<byte[]?> ReadStream(CoreWebView2 core, string handle, int limit, CancellationToken token)
    {
        try
        {
            using var body = new MemoryStream();
            while (true)
            {
                var size = (int)Math.Min(128 * 1024, limit - body.Length + 1);
                using var chunk = await Call(core, "IO.read", new { handle, size }, token);
                var part = chunk.RootElement;
                var data = part.GetProperty("data").GetString() ?? "";
                var bytes = part.TryGetProperty("base64Encoded", out var binary) && binary.GetBoolean()
                    ? Convert.FromBase64String(data) : Encoding.UTF8.GetBytes(data);
                if (body.Length + bytes.Length > limit) return null;
                body.Write(bytes);
                if (part.GetProperty("eof").GetBoolean()) return body.ToArray();
            }
        }
        finally
        {
            // Issue the close even on cancellation, but keep the caller's deadline.
            await core.CallDevToolsProtocolMethodAsync("IO.close", JsonSerializer.Serialize(new { handle })).WaitAsync(token);
        }
    }

    private static string? Header(JsonElement response, string name)
    {
        if (!response.TryGetProperty("responseHeaders", out var headers)) return null;
        foreach (var header in headers.EnumerateArray())
            if (string.Equals(header.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase))
                return header.GetProperty("value").GetString();
        return null;
    }

    private static async Task<JsonDocument> Call(CoreWebView2 core, string method, object arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(arguments)).WaitAsync(token));
    }
}
