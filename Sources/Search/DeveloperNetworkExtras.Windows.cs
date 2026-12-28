using System.Buffers.Binary;
using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly CheckBox networkScreenshots = Design.Tick("Screenshots", false);
    private readonly StackPanel networkShots = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer networkStrip = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Visibility = Visibility.Collapsed
    };
    private readonly Image networkPreview = new() { Visibility = Visibility.Collapsed, Stretch = Stretch.Uniform };
    private readonly DispatcherTimer networkFrameTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
    private int networkFrameGeneration;
    private bool capturingNetworkFrame;

    private void BuildNetworkScreenshots(DockPanel actions)
    {
        AutomationProperties.SetAutomationId(networkScreenshots, "WebInspectorNetworkScreenshots");
        AutomationProperties.SetAutomationId(networkShots, "WebInspectorNetworkFrames");
        networkScreenshots.ToolTip = "Capture this tab while requests load. Clear removes the screenshots.";
        networkScreenshots.Margin = new Thickness(5, 0, 3, 0);
        networkScreenshots.IsEnabled = !Target.Tab.Private;
        networkScreenshots.Click += (_, _) => ScheduleNetworkFrames();
        actions.Children.Add(networkScreenshots);
        networkStrip.Content = networkShots;
        DockPanel.SetDock(networkStrip, Dock.Top);
        networkPane.Children.Add(networkStrip);
        networkFrameTimer.Tick += (_, _) => _ = CaptureNetworkFrame();
    }

    private bool CanCaptureNetworkFrame => !dead && networkScreenshots.IsChecked == true &&
        !Target.Tab.Private && tool == InspectorTool.Network && recordNetwork && importedRequests == null &&
        Target.CanUseInspector && networkShots.Children.Count < 60;

    private void ScheduleNetworkFrames()
    {
        if (CanCaptureNetworkFrame && NetworkRequests.Any(request => request.IsRunning))
        {
            if (networkFrameTimer.IsEnabled) return;
            networkFrameTimer.Start();
            _ = CaptureNetworkFrame();
        }
        else networkFrameTimer.Stop();
    }

    private async Task CaptureNetworkFrame()
    {
        if (!CanCaptureNetworkFrame || inspectedCore is not { } core || !NetworkRequests.Any(request => request.IsRunning))
        {
            networkFrameTimer.Stop();
            return;
        }
        if (capturingNetworkFrame) return;
        var generation = networkFrameGeneration;
        var document = Target.InspectorDocument;
        var time = DateTime.Now;
        capturingNetworkFrame = true;
        try
        {
            using var output = new MemoryStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, output);
            if (output.Length > 16 * 1024 * 1024) return;
            var preview = await Task.Run(() => DeveloperPerformanceCapture.Preview(output.ToArray()));
            if (preview == null || !CanCaptureNetworkFrame || !CurrentDocument(document) || generation != networkFrameGeneration) return;
            var image = new Image { Source = preview, Height = 38, Margin = new Thickness(2) };
            image.ToolTip = new StackPanel
            {
                Children = { new Image { Source = preview }, Design.Text(time.ToString("HH:mm:ss.fff"), "Ink", 12) }
            };
            AutomationProperties.SetName(image, $"Network screenshot at {time:HH:mm:ss.fff}");
            networkShots.Children.Add(image);
            networkStrip.Visibility = Visibility.Visible;
            networkStrip.ScrollToRightEnd();
        }
        catch (Exception error) when (InspectorProtocol.Unavailable(error) ||
            error is IOException or NotSupportedException or FormatException or OperationCanceledException) { }
        finally { capturingNetworkFrame = false; }
    }

    private void ResetNetworkFrames()
    {
        networkFrameGeneration++;
        networkFrameTimer.Stop();
        networkShots.Children.Clear();
        networkStrip.Visibility = Visibility.Collapsed;
    }

    internal static string NetworkMediaType(string? mime, string url)
    {
        var kind = (mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (kind.StartsWith("audio/")) return "Audio";
        if (kind.StartsWith("video/")) return "Video";
        if (kind.StartsWith("image/")) return "Image";
        if (kind.StartsWith("font/") || kind.StartsWith("application/font-") || kind.StartsWith("application/x-font-") ||
            kind == "application/vnd.ms-opentype") return "Font";
        if (kind is not ("" or "application/octet-stream" or "binary/octet-stream") ||
            !Uri.TryCreate(url, UriKind.Absolute, out var address)) return "Resource";
        return Path.GetExtension(address.AbsolutePath).ToLowerInvariant() switch
        {
            ".mp3" or ".m4a" or ".aac" or ".wav" or ".oga" or ".opus" or ".flac" or ".weba" or ".aif" or ".aiff" => "Audio",
            ".mp4" or ".m4v" or ".mov" or ".webm" or ".ogv" or ".ogg" => "Video",
            ".woff" or ".woff2" or ".ttf" or ".ttc" or ".otf" or ".otc" => "Font",
            ".jpg" or ".jpeg" or ".png" => "Image",
            _ => "Resource"
        };
    }

    // Draw the first channel of a PCM wave from the recorded bytes. Never
    // replay a request, load active content, or write private media to disk.
    internal static DrawingImage? WavePreview(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 44 or > 4 * 1024 * 1024 || !data[..4].SequenceEqual("RIFF"u8) || !data[8..16].SequenceEqual("WAVEfmt "u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[20..]) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(data[34..]) != 16) return null;
        var stride = BinaryPrimitives.ReadUInt16LittleEndian(data[32..]);
        if (stride < 2) return null;
        for (var offset = 12; offset + 8 <= data.Length;)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data[(offset + 4)..]);
            if (length < 0 || length > data.Length - offset - 8) return null;
            if (!data.Slice(offset, 4).SequenceEqual("data"u8)) { offset += 8 + length + (length % 2); continue; }
            var samples = length / stride;
            if (samples == 0) return null;
            var drawing = new DrawingGroup();
            using (var context = drawing.Open())
            {
                context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 512, 120));
                var pen = new Pen(Brushes.DodgerBlue, 1);
                for (var x = 0; x < 512; x++)
                {
                    var peak = 0;
                    for (int i = x * samples / 512; i <= (x + 1) * samples / 512 && i < samples; i++)
                        peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(data[(offset + 8 + i * stride)..])));
                    var height = Math.Max(.5, peak * 60.0 / 32768);
                    context.DrawLine(pen, new(x, 60 - height), new(x, 60 + height));
                }
            }
            var result = new DrawingImage(drawing);
            result.Freeze();
            return result;
        }
        return null;
    }
}
