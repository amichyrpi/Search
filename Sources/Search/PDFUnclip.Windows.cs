using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class PdfExport
{
    // One print operation owns a document's saved styles at a time. WebView2 calls
    // and their continuations run on the browser dispatcher.
    private static readonly HashSet<CoreWebView2> Printing = [];

    internal static async Task<bool> Save(CoreWebView2 core, string path)
    {
        if (!Printing.Add(core)) return false;
        int? context = null;
        bool changedDocument = false;
        void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args) => changedDocument = true;
        try
        {
            core.NavigationStarting += Starting;
            try
            {
                using var tree = await Call("Page.getFrameTree", new { });
                var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
                using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = "Search.PDF" });
                if (changedDocument) return false;
                context = world.RootElement.GetProperty("executionContextId").GetInt32();
                using var expanded = await Run(PDFUnclip.Script);
            }
            catch (Exception error) when (Unavailable(error))
            {
                // Some documents, including the built-in PDF viewer, have no scriptable body.
                // Keep WebView2's normal export available.
            }

            return !changedDocument && await core.PrintToPdfAsync(path);
        }
        finally
        {
            try
            {
                if (context.HasValue)
                {
                    // Only the isolated world that took the snapshot can restore it.
                    using var restored = await Run(PDFUnclip.Restore);
                }
            }
            catch (Exception error) when (Unavailable(error)) { }
            finally
            {
                Printing.Remove(core);
                try { core.NavigationStarting -= Starting; }
                catch (Exception error) when (Unavailable(error)) { }
            }
        }

        Task<JsonDocument> Run(string body) => Call("Runtime.callFunctionOn", new
        {
            executionContextId = context,
            functionDeclaration = "function() {\n" + body + "\n}",
            returnByValue = true
        });

        async Task<JsonDocument> Call(string method, object arguments) =>
            JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(arguments)));
    }

    private static bool Unavailable(Exception error) => error is InvalidOperationException or COMException
        or OperationCanceledException or ArgumentException or JsonException or KeyNotFoundException;
}
