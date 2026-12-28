using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePdfBehindFit(App app, BrowserWindow window, TabPage shown, string origin,
        CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a synthetic PDF in a disposable profile.");
        var lazy = app.Prefs.LazyTabs;
        try
        {
            app.Prefs.LazyTabs = false;
            await Idle(window, token);
            var size = shown.FindView.RenderSize;
            Check(window.Active == shown.Tab && size.Width > 200 && size.Height > 100, "A visible document seeds the page size.");
            var tab = window.OpenTab(origin + "/find-pdf", foreground: false);
            Check(window.HasLivePage(tab) && window.Active == shown.Tab, "The PDF starts in a background tab.");
            var page = window.GetPage(tab);
            var firstSize = new TaskCompletionSource<Size>(TaskCreationOptions.RunContinuationsAsynchronously);
            page.FindView.SizeChanged += Measured;
            void Measured(object sender, SizeChangedEventArgs args)
            {
                if (args.NewSize is { Width: > 0, Height: > 0 }) firstSize.TrySetResult(args.NewSize);
            }
            Size measured;
            try { measured = await firstSize.Task.WaitAsync(TimeSpan.FromSeconds(10), token); }
            finally { page.FindView.SizeChanged -= Measured; }
            Check(Math.Abs(measured.Width - size.Width) < 1 && Math.Abs(measured.Height - size.Height) < 1,
                $"The first background layout should match the visible page. Expected {size}, found {measured}.");
            for (var n = 0; n < 400 && (page.Loading || page.Core?.Source != tab.Url); n++)
                await Task.Delay(50, token);
            Check(window.Active == shown.Tab && !page.Loading && page.Core?.Source == origin + "/find-pdf" &&
                await page.Execute("document.contentType") == "\"application/pdf\"",
                "The PDF finishes loading before the user selects its tab.");
            window.Select(tab, focus: false);
            await Idle(window, token);
            double share = 0;
            for (var n = 0; n < 60 && share <= .8; n++)
            {
                await Task.Delay(150, token);
                using var stream = new MemoryStream();
                await page.Core!.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream).WaitAsync(token);
                stream.Position = 0;
                var input = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                share = DarkPageWidth(new FormatConvertedBitmap(input, PixelFormats.Bgra32, null, 0));
            }
            Check(share > .8, $"The PDF pages should span over 80% of the viewport when selected. Found {share:P1}.");
        }
        finally { app.Prefs.LazyTabs = lazy; }
    }

    // The test pages have a black fill. Require visible left and right margins so
    // a blank black compositor frame cannot pass the test.
    private static double DarkPageWidth(BitmapSource image)
    {
        var row = new byte[image.PixelWidth * 4];
        var widest = 0;
        for (var y = image.PixelHeight / 4; y < image.PixelHeight; y += 6)
        {
            image.CopyPixels(new Int32Rect(0, y, image.PixelWidth, 1), row, row.Length, 0);
            var first = -1;
            var last = -1;
            for (var x = 0; x < row.Length; x += 4)
                if (row[x] < 16 && row[x + 1] < 16 && row[x + 2] < 16 && row[x + 3] == 255)
                {
                    if (first < 0) first = x;
                    last = x;
                }
            if (first > 0 && last < row.Length - 4) widest = Math.Max(widest, last - first + 4);
        }
        return (double)widest / row.Length;
    }
}
