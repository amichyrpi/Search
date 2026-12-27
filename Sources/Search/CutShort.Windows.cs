using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    internal const string InterruptedNotice = "The connection was lost. Reload this page to try again.";
    private ulong? committedDocument;
    internal Task<bool>? PartialContentCheck { get; private set; }

    // A provisional failure can leave the preceding document loaded. Only inspect
    // the main document for a failure after that navigation committed.
    private static async Task<bool> HasPartialContent(CoreWebView2 core)
    {
        try
        {
            using var tree = await Call("Page.getFrameTree", new { });
            var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var world = await Call("Page.createIsolatedWorld", new { frameId, worldName = "Search.CutShort" });
            var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();
            using var check = await Call("Runtime.evaluate", new { contextId, expression = CutShort.Script, returnByValue = true });
            return check.RootElement.TryGetProperty("result", out var result) &&
                result.TryGetProperty("value", out var answer) && KeepsPartialPage(answer);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or COMException
            or JsonException or KeyNotFoundException or TimeoutException or OperationCanceledException)
        {
            return false;
        }

        async Task<JsonDocument> Call(string method, object arguments) =>
            JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(method,
                JsonSerializer.Serialize(arguments)).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    internal static bool KeepsPartialPage(JsonElement answer) => answer.ValueKind == JsonValueKind.True;
}
