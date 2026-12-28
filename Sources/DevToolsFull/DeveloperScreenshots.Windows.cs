using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal CaptureSelection? StartInspectorArea(TabPage page)
    {
        if (!CanInspectPage(page) || page.Core == null || !page.View.IsVisible) return null;
        CancelPageCapture();
        page.CancelPicker();
        PageSelection = new CaptureSelection(this, page, areaOnly: true);
        PageSelection.Show();
        return PageSelection;
    }

    internal void SaveInspectorImage(CapturedPage image, string name)
    {
        if (app.IsTest || closed) return;
        var dialog = new SaveFileDialog { FileName = name, Filter = "PNG image|*.png", DefaultExt = ".png" };
        if (dialog.ShowDialog(this) != true) return;
        using var output = dialog.OpenFile();
        output.Write(image.Png);
    }
}

internal sealed partial class InspectorView
{
    private readonly BrowserWindow inspectorOwner;
    private readonly CancellationTokenSource screenshotStop = new();
    private CaptureSelection? areaCapture;
    private bool capturing;

    internal static string ScreenshotName(string? host, DateTime date)
    {
        var site = host ?? "";
        if (site.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) site = site[4..];
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        site = new string(site.Take(180).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        var stamp = date.ToString("yyyy-MM-dd 'at' HH.mm.ss", CultureInfo.InvariantCulture);
        return site.Length > 0 ? $"Screenshot {site} {stamp}.png" : $"Screenshot {stamp}.png";
    }

    private async Task SaveScreenshot(CaptureKind kind)
    {
        var name = ScreenshotName(Target.Source?.IdnHost, DateTime.Now);
        try
        {
            if (await InspectorScreenshot(kind) is { } image)
                inspectorOwner.SaveInspectorImage(image, name);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or COMException)
        {
            AddMessage("Couldn't save this screenshot.");
        }
    }

    internal async Task<CapturedPage?> InspectorScreenshot(CaptureKind kind)
    {
        if (dead || capturing || inspectedCore is not { } core || !inspectorOwner.CanInspectPage(Target)) return null;
        var document = Target.InspectorDocument;
        bool Current() => CurrentDocument(document) && Target.Core == core && inspectorOwner.CanInspectPage(Target);
        capturing = true;
        try
        {
            CancelPick();
            if (kind == CaptureKind.Area)
            {
                areaCapture = inspectorOwner.StartInspectorArea(Target);
                if (areaCapture == null) return null;
                var area = await areaCapture.Completion;
                return Current() ? area?.Page : null;
            }

            var rect = default(CaptureRect);
            if (kind == CaptureKind.Element)
            {
                if (elements.SelectedItem is not TreeViewItem { Tag: InspectorNode node })
                {
                    AddMessage("Pick a node in the Elements panel first.");
                    return null;
                }
                var box = await InspectorProtocol.Call(core, "DOM.getBoxModel", new { backendNodeId = node.BackendId });
                if (!Current()) return null;
                var border = box.GetProperty("model").GetProperty("border");
                if (border.GetArrayLength() != 8) return null;
                var xs = new double[4];
                var ys = new double[4];
                for (var i = 0; i < 4; i++)
                {
                    xs[i] = border[2 * i].GetDouble() * Target.CaptureZoom;
                    ys[i] = border[2 * i + 1].GetDouble() * Target.CaptureZoom;
                }
                rect = CaptureRect.Between(xs.Min(), ys.Min(), xs.Max(), ys.Max());
            }
            var image = await Target.CapturePage(kind, rect, screenshotStop.Token);
            if (!Current()) return null;
            if (image == null) AddMessage("Couldn't capture this page.");
            else if (image.Cropped) AddMessage("This page was too large. Only the first part was captured.");
            return image;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or FormatException or TimeoutException or NotSupportedException)
        {
            if (Current()) AddMessage("Couldn't capture this page.");
            return null;
        }
        finally
        {
            areaCapture = null;
            capturing = false;
        }
    }
}
