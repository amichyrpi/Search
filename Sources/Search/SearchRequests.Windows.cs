using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class SearchRequestsWindows
{
    internal static async Task<SearchResponse?> Get(CoreWebView2Environment environment, IntPtr parent, string profile,
        Uri target, string? accept, int limit, CancellationToken token, Func<bool>? isCurrent = null)
    {
        if (!target.IsAbsoluteUri || target.Scheme is not ("http" or "https") || target.UserInfo.Length != 0) return null;
        CoreWebView2Controller? controller = null;
        try
        {
            token.ThrowIfCancellationRequested();
            controller = await CreateController(environment, parent, profile, token);
            controller.IsVisible = false;
            var core = controller.CoreWebView2;
            if (core.Profile.IsInPrivateModeEnabled ||
                !core.Profile.ProfileName.Equals(profile, StringComparison.OrdinalIgnoreCase)) return null;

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
            if (!await ready.Task.WaitAsync(token)) return null;
            return await Read(core, target, accept, limit, token, isCurrent);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or JsonException or FormatException or KeyNotFoundException)
        {
            return null;
        }
        finally { controller?.Close(); }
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
            using var body = new MemoryStream();
            while (body.Length <= limit)
            {
                using var chunk = await Call(core, "IO.read", new { handle, size = 8192 }, token);
                var part = chunk.RootElement;
                var data = part.GetProperty("data").GetString() ?? "";
                var bytes = part.TryGetProperty("base64Encoded", out var binary) && binary.GetBoolean()
                    ? Convert.FromBase64String(data) : Encoding.UTF8.GetBytes(data);
                body.Write(bytes);
                if (part.GetProperty("eof").GetBoolean())
                    return body.Length <= limit ? new SearchResponse(code, null, body.ToArray()) : null;
            }
            return null;
        }
        finally { receiver.DevToolsProtocolEventReceived -= Received; }

        void Received(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs args) =>
            paused.TrySetResult(args.ParameterObjectAsJson);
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
