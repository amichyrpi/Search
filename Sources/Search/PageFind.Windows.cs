using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

/// <summary>A Find session belongs to one WebView2 document, including its isolated JavaScript world.</summary>
internal sealed class PageFindSession(CoreWebView2 core, CoreWebView2Environment environment, long? pdfSize = null)
{
    // Install the release engine once per document. The page cannot replace its RegExp,
    // Range or Selection functions. Search text is always a data argument, never script.
    private const int PdfStartupWindowMs = 2500;
    private const int PdfRetryIntervalMs = 150;
    private const string RendererMotion = """win.matchMedia("(prefers-reduced-motion: reduce)").matches""";
    private const string ElementTag = "const tag = element.localName;";
    private const string SealedFrameHasBox = "box.width > 1 && box.height > 1 && layout(element, doc)?.shown";
    private static readonly string Install =
        "globalThis.__searchFind = function({query,matchCase,wholeWords,center,reduceMotion,steps,limit,generation,part,place}) {\n" +
        PageFind.Script.Replace(RendererMotion, "reduceMotion || " + RendererMotion, StringComparison.Ordinal)
            // Hidden controls still have client rects in Chromium. Other hidden elements
            // must still be walked because their children can override visibility.
            .Replace(ElementTag, ElementTag + """

                    if (!box.shown && (tag === "input" || tag === "textarea")) return;
                    """, StringComparison.Ordinal)
            // A sealed frame can keep a box even when a parent makes it invisible.
            .Replace($"if ({SealedFrameHasBox}) {{ sealed = true; return; }}",
                $"if ({SealedFrameHasBox} && " +
                "element.checkVisibility({ opacityProperty: true })) { sealed = true; return; }",
                StringComparison.Ordinal)
            .Replace("sheet.replaceSync(", $"sheet.replaceSync('{PageScripts.BrowserSheetMarker}' + ", StringComparison.Ordinal) +
        "\n}; void 0";
    private int? context;
    private CoreWebView2Find? native;
    private long nativeGeneration;
    private long? pdfStartupDeadline;
    private Task<string?>? pdfText;
    private int[]? casePositions;
    private int caseIndex;
    private bool released;

    internal CoreWebView2 Core => core;
    internal PageFind.Requests Requests { get; } = new();
    internal bool Busy { get; set; }

    private async Task<JsonDocument> Call(string method, object arguments)
    {
        var json = await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(arguments));
        return JsonDocument.Parse(json);
    }

    private async Task<bool> Prepare()
    {
        if (context.HasValue) return true;
        using var tree = await Call("Page.getFrameTree", new { });
        var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        if (released || frameId == null) return false;
        using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = "Search.Find" });
        var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();
        if (released) return false;
        using var setup = await Call("Runtime.evaluate", new { contextId, expression = Install });
        if (released || setup.RootElement.TryGetProperty("exceptionDetails", out _)) return false;
        context = contextId;
        return true;
    }

    private async Task<PageFind.Result> Evaluate(PageFind.Request request, bool center, bool reduceMotion)
    {
        var spec = request.Search;
        var value = new
        {
            query = spec.Query, matchCase = spec.MatchCase, wholeWords = spec.WholeWords, center, reduceMotion,
            // Windows steps through readable matches directly. A miss in a
            // document with sealed frames falls back to native WebView2 Find.
            // -3 is WebKit's separate count-across-frames protocol.
            steps = request.Steps, limit = PageFind.Limit, generation = request.Generation, part = false, place = -4
        };
        using var response = await Call("Runtime.callFunctionOn", new
        {
            executionContextId = context,
            functionDeclaration = "function(args) { return globalThis.__searchFind(args); }",
            arguments = new[] { new { value } },
            returnByValue = true
        });
        if (!response.RootElement.TryGetProperty("result", out var result) || !result.TryGetProperty("value", out var reply))
            return PageFind.Unavailable;
        return PageFind.Read(reply);
    }

    private static bool Disconnected(Exception error) => error is InvalidOperationException or COMException
        or OperationCanceledException or ArgumentException or JsonException or KeyNotFoundException or NotImplementedException;

    private bool Current(PageFind.Request request) => !released && request.Generation == Requests.Generation;

    internal async Task<PageFind.Result> Update(PageFind.Request request, bool center, bool reduceMotion)
    {
        try
        {
            if (request.Generation != nativeGeneration) StopNative();
            if (!await Prepare()) return released ? PageFind.Stale : PageFind.Unavailable;
            if (!Current(request)) return PageFind.Stale;
            var result = await Evaluate(request, center, reduceMotion);
            if (!Current(request)) return PageFind.Stale;
            var spec = request.Search;
            if (!result.NativeFallback || spec.WholeWords)
            {
                StopNative();
                return result;
            }

            // Chromium can search beyond the script's walk budget and inside frames that
            // this origin cannot inspect. Keep the release's whole-word behavior
            // when the script cannot determine word boundaries in that document.
            return await FindNative(request, result);
        }
        catch (Exception error) when (Disconnected(error))
        {
            StopNative();
            context = null;
            return Current(request) ? PageFind.Unavailable : PageFind.Stale;
        }
    }

    private async Task<PageFind.Result> FindNative(PageFind.Request request, PageFind.Result result)
    {
        var exactPdf = result.IsPdf && request.Search.MatchCase && PageFind.Result.HasCase(request.Search.Query);
        if (native == null)
        {
            var search = core.Find;
            var options = environment.CreateFindOptions();
            options.FindTerm = request.Search.Query;
            options.IsCaseSensitive = request.Search.MatchCase && !exactPdf;
            options.SuppressDefaultFindDialog = true;
            options.ShouldHighlightAllMatches = !exactPdf;

            // The first native search after an iframe is removed can still
            // see the previous frame tree. Retry a miss once after layout.
            var retryDocument = !result.IsPdf;
            if (result.IsPdf) pdfStartupDeadline ??= Environment.TickCount64 + PdfStartupWindowMs;
            while (Current(request))
            {
                native = search;
                nativeGeneration = request.Generation;
                await search.StartAsync(options);
                if (!Current(request)) return PageFind.Stale;
                if (search.MatchCount > 0)
                {
                    pdfStartupDeadline = 0;
                    break;
                }
                if (!retryDocument && (pdfStartupDeadline is not { } deadline || Environment.TickCount64 >= deadline)) break;
                retryDocument = false;

                // PDF navigation can finish before the viewer is ready for its first Find.
                // Starting while it loads can leave the search at zero until restarted.
                StopNative();
                await Task.Delay(PdfRetryIntervalMs);
            }
        }
        if (!Current(request) || native == null) return PageFind.Stale;
        var count = native.MatchCount;
        var steps = request.Steps;
        if (exactPdf)
        {
            if (count == 0) return result with { PdfCaseVerified = true };
            if (casePositions == null)
            {
                var text = await (pdfText ??= ReadPdfText());
                if (!Current(request) || native == null) return PageFind.Stale;
                if (text != null && count == native.MatchCount)
                    casePositions = PageFind.PdfCasePositions(text, request.Search.Query, count);
                if (casePositions is not { Length: > 0 })
                {
                    var verified = casePositions != null;
                    StopNative();
                    return result with { PdfCaseVerified = verified };
                }
                caseIndex = 0;
            }
            var target = (caseIndex + steps % casePositions.Length + casePositions.Length) % casePositions.Length;
            // With highlight-all off the viewer can stop at position zero on wrap.
            // Move directly between the two native positions, waiting for each reply.
            if (!await MovePdfSelection(request, native, casePositions[target]))
            {
                if (!Current(request)) return PageFind.Stale;
                StopNative();
                return result;
            }
            caseIndex = target;
            return result with { PdfCaseVerified = true, Found = true };
        }
        if (count > 0)
            for (var n = steps % count; n != 0; n -= Math.Sign(n))
                if (n < 0) native.FindPrevious(); else native.FindNext();
        return result with { Found = count > 0 };
    }

    private async Task<bool> MovePdfSelection(PageFind.Request request, CoreWebView2Find search, int target)
    {
        var current = search.ActiveMatchIndex;
        if (current < 1 || Math.Abs(target - current) > 256) return false;
        var deadline = Environment.TickCount64 + 2500;
        while (current != target && Current(request))
        {
            var next = current + Math.Sign(target - current);
            if (next > current) search.FindNext(); else search.FindPrevious();
            while (Current(request) && search.ActiveMatchIndex == current)
            {
                if (Environment.TickCount64 >= deadline) return false;
                await Task.Delay(10);
            }
            if (!Current(request) || search.ActiveMatchIndex != next) return false;
            current = next;
        }
        return Current(request);
    }

    private async Task<string?> ReadPdfText()
    {
        // Read only the already-loaded top-level resource. No second request, file,
        // or external parser process. Never guess at the size of a streaming PDF.
        if (pdfSize is not (> 0 and <= 8 * 1024 * 1024)) return null;
        try
        {
            using var tree = await Call("Page.getFrameTree", new { });
            if (released) return null;
            var frame = tree.RootElement.GetProperty("frameTree").GetProperty("frame");
            if (frame.GetProperty("mimeType").GetString() != "application/pdf") return null;
            var frameId = frame.GetProperty("id").GetString();
            var url = frame.GetProperty("url").GetString();
            using var response = await Call("Page.getResourceContent", new { frameId, url });
            if (released || !response.RootElement.GetProperty("base64Encoded").GetBoolean() ||
                response.RootElement.GetProperty("content").GetString() is not { } encoded ||
                encoded.Length != 4 * ((pdfSize.Value + 2) / 3)) return null;
            return await Task.Run(() =>
            {
                var data = Convert.FromBase64String(encoded);
                return data.Length == pdfSize && data.AsSpan().StartsWith("%PDF-"u8) ? PdfTextFilter.Read(data) : null;
            });
        }
        catch (Exception error) when (Disconnected(error) || error is FormatException or NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException or System.Reflection.TargetInvocationException)
        {
            return null;
        }
    }

    private void StopNative()
    {
        casePositions = null;
        if (native == null) return;
        try { native.Stop(); }
        catch (Exception error) when (Disconnected(error)) { }
        native = null;
    }

    internal async Task Clear()
    {
        if (released) return;
        released = true;
        pdfText = null;
        StopNative();
        if (context == null) return;
        Requests.Set(new(""));
        try { await Evaluate(Requests.Take()!, center: false, reduceMotion: true); }
        catch (Exception error) when (Disconnected(error)) { } // The outgoing renderer may already be gone.
    }
}

// Use the Windows.Data.Pdf text filter directly. Never select a third-party shell
// extension from a file name or ask a filter to open a path supplied by a document.
internal static class PdfTextFilter
{
    [DllImport("shlwapi.dll")]
    private static extern IStream SHCreateMemStream(byte[] data, uint length);

    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithStream
    {
        void Initialize(IStream stream, uint mode);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Chunk
    {
        internal uint Id, BreakType, Flags, Locale;
        internal Guid Set;
        internal uint Kind;
        internal IntPtr Property;
        internal uint Source, Start, Length;
    }

    [ComImport, Guid("89bcb740-6119-101a-bcb7-00dd010655af"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFilter
    {
        [PreserveSig] int Init(uint flags, uint count, IntPtr attributes, out uint options);
        [PreserveSig] int GetChunk(out Chunk chunk);
        [PreserveSig] int GetText(ref uint length, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text);
    }

    internal static string? Read(byte[] data)
    {
        var type = Type.GetTypeFromCLSID(new Guid("6C337B26-3E38-4F98-813B-FBA18BAB64F5"));
        if (type == null || Activator.CreateInstance(type) is not { } instance) return null;
        IStream? stream = null;
        try
        {
            if (instance is not IInitializeWithStream input || instance is not IFilter filter) return null;
            stream = SHCreateMemStream(data, (uint)data.Length);
            if (stream == null) return null;
            input.Initialize(stream, 0);
            if (filter.Init(0, 0, IntPtr.Zero, out _) < 0) return null;
            var text = new StringBuilder();
            var buffer = new StringBuilder(4097);
            for (var n = 0; n < 10000; n++)
            {
                var status = filter.GetChunk(out var chunk);
                if (status == unchecked((int)0x80041700)) return text.ToString(); // FILTER_E_END_OF_CHUNKS
                if (status < 0) return null;
                if ((chunk.Flags & 1) == 0) continue; // CHUNK_TEXT only, never properties.
                if (chunk.BreakType != 0 && text.Length != 0) text.Append(' ');
                do
                {
                    uint count = 4096;
                    buffer.Clear();
                    status = filter.GetText(ref count, buffer);
                    if (status == unchecked((int)0x80041701)) break; // FILTER_E_NO_MORE_TEXT
                    if (status < 0 || count == 0 || count > buffer.Length || text.Length + count > 2_000_000)
                        return null;
                    text.Append(buffer, 0, (int)count);
                } while (status == 0); // FILTER_S_LAST_TEXT completes this chunk.
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(instance);
            if (stream != null) Marshal.ReleaseComObject(stream);
        }
    }
}
