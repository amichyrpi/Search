using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class RemoteMarkdown
{
    private sealed class Navigation(Uri address, ulong id)
    {
        internal readonly Uri Address = address;
        internal readonly ulong Id = id;
        internal string? Mime;
        internal long Length = -1;
        internal bool Encoded;
        internal bool Attachment;
        internal bool Ready;
        internal CancellationTokenSource? Render;
    }

    private sealed class Observation
    {
        internal Navigation? Current;
    }

    private static readonly ConditionalWeakTable<TabPage, Observation> Responses = new();

    private static string ResponseUrl(Uri address) =>
        address.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped);

    private static bool SameResponse(Uri first, Uri second) =>
        ResponseUrl(first) == ResponseUrl(second);

    internal static string? ContentType(TabPage page, Uri address) =>
        Responses.TryGetValue(page, out var observation) && observation.Current is { } response &&
        response.Id == page.MarkdownNavigationId && SameResponse(response.Address, address) ? response.Mime : null;

    // PDF Find uses the same top-level response metadata to bound reads from the renderer.
    internal static long? PdfSize(TabPage? page, CoreWebView2 core) =>
        page?.Core == core && Responses.TryGetValue(page, out var observation) &&
        observation.Current is { Ready: true, Mime: "application/pdf", Attachment: false, Encoded: false } response &&
        response.Id == page.MarkdownNavigationId && Uri.TryCreate(core.Source, UriKind.Absolute, out var address) &&
        SameResponse(response.Address, address) ? response.Length : null;

    // Keep only the main navigation's metadata. The bytes are read from the document WebView2
    // already loaded, so a redirect or an authenticated export never needs a second request.
    internal static void Observe(TabPage page, CoreWebView2 core)
    {
        var observation = Responses.GetOrCreateValue(page);
        bool watching = false;
        void Watch(bool needed)
        {
            if (watching == needed) return;
            if (needed) core.WebResourceResponseReceived += Response;
            else core.WebResourceResponseReceived -= Response;
            watching = needed;
        }
        core.NavigationStarting += (_, args) =>
        {
            observation.Current?.Render?.Cancel();
            observation.Current = Uri.TryCreate(args.Uri, UriKind.Absolute, out var address)
                ? new Navigation(address, args.NavigationId) : null;
            Watch(observation.Current?.Address.Scheme is "http" or "https");
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (observation.Current is { } response && response.Id == args.NavigationId)
            {
                Watch(false);
                response.Ready = args.IsSuccess;
                if (response.Ready && !response.Attachment)
                    _ = DataPages.Display(page, core, response.Id, response.Address, response.Mime);
            }
        };
        void Response(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
        {
            if (page.IsDisposed || observation.Current is not { Ready: false, Mime: null } response) return;
            try
            {
                if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var url) || !SameResponse(response.Address, url) ||
                    args.Response.StatusCode is < 200 or >= 300) return;
                var requestHeaders = args.Request.Headers;
                if (requestHeaders.Contains("Sec-Fetch-Dest") &&
                    requestHeaders.GetHeader("Sec-Fetch-Dest") != "document") return;
                var headers = args.Response.Headers;
                if (headers.Contains("Content-Type"))
                    response.Mime = headers.GetHeader("Content-Type").Split(';', 2)[0].Trim().ToLowerInvariant();
                if (headers.Contains("Content-Length") && long.TryParse(headers.GetHeader("Content-Length"), out var length))
                    response.Length = length;
                if (response.Mime == "application/pdf")
                    response.Encoded = headers.Contains("Content-Encoding") || headers.Contains("Content-Range");
                if (headers.Contains("Content-Disposition"))
                    response.Attachment = headers.GetHeader("Content-Disposition").Split(';', 2)[0].Trim()
                        .Equals("attachment", StringComparison.OrdinalIgnoreCase);
                // No need to marshal every image, script and video segment after
                // receiving the document's headers.
                if (response.Mime != null) Watch(false);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException) { }
        }
    }

    internal static async Task Display(TabPage page, Uri address, bool dark, int statusCode = 200)
    {
        if (page.IsDisposed || address.Scheme is not ("https" or "http") || statusCode is < 200 or >= 300 ||
            page.Core is not { } core ||
            !Responses.TryGetValue(page, out var observation) ||
            observation.Current is not { Ready: true, Attachment: false, Render: null } response ||
            response.Id != page.MarkdownNavigationId || !SameResponse(response.Address, address) ||
            response.Length > LocalText.Limit ||
            response.Mime != null && !MarkdownDocument.AcceptsResponse(address, response.Mime, statusCode, response.Length))
            return;
        using var render = new CancellationTokenSource();
        response.Render = render;
        var cancellation = render.Token;
        var documentToken = Guid.NewGuid().ToString("N");
        var expected = ResponseUrl(address);
        try
        {
            using var tree = await Call("Page.getFrameTree", new { });
            var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = "Search.Markdown" });
            var context = world.RootElement.GetProperty("executionContextId").GetInt32();
            var raw = await Invoke(context, """
                function(expected, mime, hasExtension, limit, token) {
                    const url = new URL(location.href);
                    url.hash = '';
                    const type = document.contentType.toLowerCase();
                    if (url.href !== new URL(expected).href || (mime && mime !== type)) return null;
                    if (type !== 'text/markdown' && type !== 'text/x-markdown' &&
                        !(type === 'text/plain' && hasExtension)) return null;
                    const pre = document.body?.querySelector(':scope > pre');
                    const text = pre?.textContent;
                    if (text == null || text.length > limit) return null;
                    pre.searchMarkdownToken = token;
                    return text;
                }
                """, expected, response.Mime, MarkdownDocument.IsMarkdown(address), LocalText.Limit, documentToken);
            if (raw.ValueKind != JsonValueKind.String || raw.GetString() is not { } source) return;
            var fragment = await Task.Run(() => MarkdownDocument.RenderFragment(source, address, cancellation), cancellation);
            var sheet = MarkdownDocument.Style + (dark ? "\n:root { color-scheme: dark; }" : "\n:root { color-scheme: light; }");
            await Invoke(context, """
                function(expected, token, css, html, filename) {
                    const pre = document.body?.querySelector(':scope > pre');
                    const url = new URL(location.href);
                    url.hash = '';
                    if (url.href !== new URL(expected).href || pre?.searchMarkdownToken !== token) return;
                    const sheet = new CSSStyleSheet();
                    sheet.replaceSync(css);
                    document.adoptedStyleSheets.push(sheet);
                    const template = document.createElement('template');
                    template.innerHTML = html;
                    const main = document.createElement('main');
                    main.append(template.content);
                    pre.replaceWith(main);
                    document.title = main.querySelector('h1')?.textContent || filename;
                    const hash = location.hash.slice(1);
                    if (hash) {
                        try { document.getElementById(decodeURIComponent(hash))?.scrollIntoView(); }
                        catch { document.getElementById(hash)?.scrollIntoView(); }
                    }
                }
                """, expected, documentToken, sheet, fragment,
                Uri.UnescapeDataString(Path.GetFileName(address.AbsolutePath)));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or OperationCanceledException or
            COMException or InvalidOperationException or KeyNotFoundException or TimeoutException) { }
        finally { response.Render = null; }

        async Task<JsonDocument> Call(string method, object arguments)
        {
            cancellation.ThrowIfCancellationRequested();
            if (page.IsDisposed || page.Core != core || page.MarkdownNavigationId != response.Id) throw new OperationCanceledException();
            var result = await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(arguments))
                .WaitAsync(TimeSpan.FromSeconds(9), cancellation);
            return JsonDocument.Parse(result);
        }

        async Task<JsonElement> Invoke(int context, string function, params object?[] values)
        {
            using var reply = await Call("Runtime.callFunctionOn", new
            {
                functionDeclaration = function, executionContextId = context,
                arguments = values.Select(value => new { value }).ToArray(), returnByValue = true
            });
            return reply.RootElement.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
        }
    }
}
