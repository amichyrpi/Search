using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Automation;
using System.Windows.Media.Imaging;
using Windows.Storage.Streams;
using ComData = System.Runtime.InteropServices.ComTypes.IDataObject;
using SystemClipboard = Windows.ApplicationModel.DataTransfer.Clipboard;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageCapture(App app, string origin, CancellationToken token, bool checkSystemClipboard = false)
    {
        Check(app.IsTest, "Page capture exercises only isolated test output.");
        var prefs = app.Prefs;
        var before = (prefs.CapturesPages, prefs.CopiesCapturesOnly, prefs.DefaultZoom, prefs.Look, prefs.AltClickSplits);
        prefs.CapturesPages = true;
        prefs.CopiesCapturesOnly = false;
        prefs.DefaultZoom = 1;
        // This fixture supplies pointer positions directly. Keep live mouse
        // motion on the desktop from replacing them during a WebView hit test.
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 }, show: false);
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.ShowInTaskbar = window.ShowActivated = false;
        window.Show();
        var folder = Path.Combine(app.DataPath, "captures");
        int Count() => Directory.Exists(folder) ? Directory.GetFiles(folder, "*.png").Length : 0;
        var originalCount = Count();
        static Color Pixel(CapturedPage image, int x, int y)
        {
            using var stream = new MemoryStream(image.Png);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var bytes = new byte[4];
            converted.CopyPixels(new Int32Rect(x, y, 1, 1), bytes, 4, 0);
            return Color.FromRgb(bytes[2], bytes[1], bytes[0]);
        }

        async Task<CaptureSelection> Begin()
        {
            window.ExecuteCommand("view.capture");
            await Idle(window, token);
            return window.PageSelection is { IsVisible: true } layer ? layer :
                throw new InvalidOperationException("Capture puts a native surface above the web view.");
        }

        async Task<CaptureResult> ButtonCapture(string title)
        {
            var layer = await Begin();
            var button = VisualChildren(window).OfType<Button>().Single(button =>
                button.IsVisible && AutomationProperties.GetName(button) == title);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return await layer.Completion.WaitAsync(token) ?? throw new InvalidOperationException("Could not take " + title);
        }

        try
        {
            var tab = window.OpenTab(origin + "/capture-test");
            var page = window.GetPage(tab);
            await WaitFor(page, "/capture-test", token);
            await page.Execute("""
                document.documentElement.style.cssText = "background:#00f; scroll-behavior:auto";
                document.body.style.cssText = "margin:0; width:100%; height:5200px; background:#00f";
                document.body.innerHTML = '<a title="Capture target" href="/unexpected" ' +
                  'style="position:absolute;left:40px;top:80px;width:300px;height:150px;background:#00cc00"></a>' +
                  '<div title="Clipped target" style="position:absolute;left:-35px;top:400px;width:100px;height:50px;background:#ff0"></div>' +
                  '<div style="position:absolute;left:0;top:5000px;width:100%;height:200px;background:#f00"></div>';
                window.clicks = 0;
                document.addEventListener("click", () => clicks++, true);
                window.scrollTo(0,0);
                """);
            await Idle(window, token);
            var backing = page.CaptureBacking;
            var privateOptions = BrowserWindow.CaptureOptions(true);
            var regularOptions = BrowserWindow.CaptureOptions(false);
            Check(!privateOptions.IsAllowedInHistory && !privateOptions.IsRoamable &&
                regularOptions.IsAllowedInHistory && !regularOptions.IsRoamable,
                "Private captures exclude clipboard history and all captures stay local.");

            var cancelled = await Begin();
            Check(window.RunShortcut(Key.Escape, ModifierKeys.None) && await cancelled.Completion == null &&
                window.PageSelection == null && Count() == originalCount, "Escape cancels without producing a file.");
            var repeated = await Begin();
            window.ExecuteCommand("view.capture");
            Check(await repeated.Completion == null && window.PageSelection == null, "A second Capture command cancels.");

            var hide = await Begin();
            window.ExecuteCommand("hide");
            Check(window.PageSelection == null && await hide.Completion == null && page.CancelPicker(),
                "Hide Elements replaces Capture without producing an image.");
            await page.PickElement();
            var narrow = await Begin();
            Check(!page.CancelPicker(), "Capture turns off Hide Elements.");
            narrow.Press(new Point(120, 115));
            await narrow.Move(new Point(122, 240));
            await narrow.Release(new Point(122, 240));
            Check(narrow.IsVisible && !narrow.Completion.IsCompleted && Count() == originalCount,
                "A drag narrower than four points leaves Capture ready for another selection.");
            narrow.Cancel();

            var element = await Begin();
            var point = new Point(100, 120);
            var firstMove = element.Move(new Point(18, 30));
            await element.Move(point);
            Check(firstMove.IsCompletedSuccessfully &&
                element.OutlineText?.Contains("Capture target", StringComparison.Ordinal) == true,
                $"Rapid hover picks the last link by title. Saw {element.OutlineText ?? "no outline"}, first query {firstMove.Status}.");
            element.Press(point);
            await element.Release(point);
            var box = await element.Completion.WaitAsync(token) ?? throw new InvalidOperationException("Element capture failed.");
            Check(box.Copied && box.Path != null && File.ReadAllBytes(box.Path).SequenceEqual(box.Page.Png) &&
                Path.GetDirectoryName(box.Path) == folder && Path.GetFileName(box.Path).StartsWith("Capture ", StringComparison.Ordinal),
                "A copied bitmap and an identical, timestamped PNG are produced inside the test directory.");
            if (checkSystemClipboard) await CheckCaptureClipboard(box.Page);
            Check(Math.Abs(box.Page.Width - 300 * backing) <= 1 && Math.Abs(box.Page.Height - 150 * backing) <= 1 &&
                Pixel(box.Page, 4, 4) is { G: > 150, R: < 50, B: < 50 }, "The capture contains the target with no outline.");
            Check(await page.Execute("window.clicks") == "0" && tab.Url == origin + "/capture-test",
                "The capture click never follows the link or reaches the page.");

            prefs.CopiesCapturesOnly = true;
            var clipped = await Begin();
            var edge = new Point(14, 425);
            await clipped.Move(edge);
            Check(clipped.OutlineText?.Contains("Clipped target", StringComparison.Ordinal) == true,
                "Capture can pick the visible part of an element extending past the document edge.");
            clipped.Press(edge);
            await clipped.Release(edge);
            var cropped = await clipped.Completion.WaitAsync(token);
            Check(cropped is { Copied: true, Path: null } && Math.Abs(cropped.Page.Width - 65 * backing) <= 1 &&
                Math.Abs(cropped.Page.Height - 50 * backing) <= 1 &&
                Pixel(cropped.Page, 2, 2) is { R: > 200, G: > 200, B: < 50 } &&
                Pixel(cropped.Page, cropped.Page.Width - 3, cropped.Page.Height - 3) is { R: > 200, G: > 200, B: < 50 },
                "The element PNG contains the 65 points inside the document, from edge to edge.");

            var area = await Begin();
            area.Press(new Point(230, 330));
            await area.Move(new Point(30, 230));
            await area.Release(new Point(30, 230));
            var selected = await area.Completion.WaitAsync(token);
            Check(selected is { Copied: true, Path: null } && Math.Abs(selected.Page.Width - 200 * backing) <= 1 &&
                Math.Abs(selected.Page.Height - 100 * backing) <= 1 && Count() == originalCount + 1,
                "A reverse drag takes the selected area and copy-only saves no file.");
            var visible = await ButtonCapture("Visible Area");
            Check(visible.Copied && visible.Page.Height < 1400 * backing && visible.Page.Width > 200 * backing,
                "Visible Area keeps only the viewport.");
            await CheckPrivateCaptureTransfer(visible.Page);
            await page.Execute("window.scrollTo(0,1500)");
            var whole = await ButtonCapture("Whole Page");
            Check(Math.Abs(whole.Page.Height - 5200 * backing) <= 1 && !whole.Page.Cropped &&
                Pixel(whole.Page, (int)(100 * backing), (int)(120 * backing)) is { G: > 150, R: < 50, B: < 50 } &&
                Pixel(whole.Page, 100, whole.Page.Height - 8) is { R: > 200, G: < 50, B: < 50 } &&
                Pixel(whole.Page, 100, whole.Page.Height / 2) is { B: > 200, R: < 50 } &&
                await page.Execute("window.scrollY") == "1500", "Whole Page includes the offscreen foot without changing scroll.");
            await page.Execute("window.scrollTo(0,0)");
            page.SetZoom(1.5);
            await Idle(window, token);
            var zoomed = await page.CapturePage(CaptureKind.Element, new(60, 120, 450, 225), token);
            Check(zoomed != null && Math.Abs(zoomed.Width - 450 * backing) <= 1 &&
                Pixel(zoomed, 25, 30) is { G: > 150, R: < 50 }, "The element uses the web view's page zoom.");
            page.SetZoom(1);
            prefs.Look = Look.Dark;
            await page.Execute("document.body.style.background='#111';document.querySelector('a').style.background='#1c1c1c'");
            var dark = await Begin();
            await dark.Move(point);
            await Idle(window, token);
            var surface = page.CaptureHost.Children.OfType<Grid>().Single(item => Panel.GetZIndex(item) == 100);
            var preview = new RenderTargetBitmap(350, 240, 96, 96, PixelFormats.Pbgra32);
            preview.Render(surface);
            int Opacity(int x, int y)
            {
                var pixel = new byte[4];
                preview.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
                return pixel[3];
            }
            Check(Opacity(41, 150) > 200 && Opacity(190, 150) is >= 56 and <= 72,
                "The dark outline has an opaque edge and the release's stronger accent fill.");
            dark.Cancel();

            var navigating = await Begin();
            window.Navigate(origin + "/after-capture");
            await WaitFor(page, "/after-capture", token);
            Check(await navigating.Completion.WaitAsync(token) == null, "Changing documents dismisses the selection layer.");
            prefs.AltClickSplits = true;
            window.FollowAltLink(tab, new Uri(origin + "/beside-capture"));
            var beside = window.Active!;
            var secondPage = window.GetPage(beside);
            await WaitFor(secondPage, "/beside-capture", token);
            var switched = await Begin();
            window.PageFocused(page);
            Check(window.Active == tab && window.PageSelection == null && await switched.Completion == null,
                "Focusing another pane cancels capture even when both pages remain visible.");
            var selectedTab = await Begin();
            window.Select(beside, focus: false);
            Check(window.PageSelection == null && await selectedTab.Completion == null,
                "Selecting another tab dismisses the capture overlay.");
            prefs.CapturesPages = false;
            window.ExecuteCommand("view.capture");
            Check(window.PageSelection == null && !window.Shortcuts.Any(command => command.Id == "view.capture"),
                "Turning off capture removes the command and its binding.");

            window.OpenSettings();
            await Idle(window, token);
            VisualChildren(window).OfType<WpfSettings>().Single().SwitchTo("Browsing");
            await Idle(window, token);
            CheckBox Toggle(string name) => VisualChildren(window).OfType<CheckBox>().Single(box =>
                AutomationProperties.GetName(box) == name);
            var advanced = VisualChildren(window).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Advanced Browsing settings");
            Check(!VisualChildren(window).OfType<StackPanel>().Any(panel => AutomationProperties.GetAutomationId(panel) == "pages.extras"),
                "New Browsing settings keep the page controls inside Advanced.");
            advanced.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            var extras = VisualChildren(window).OfType<StackPanel>().Single(panel =>
                AutomationProperties.GetAutomationId(panel) == "pages.extras");
            Check(VisualChildren(extras).OfType<CheckBox>().Select(AutomationProperties.GetAutomationId)
                .SequenceEqual(["pages.capture.copyOnly", "hiding.shapes", "sites.scripts", "find.center"]),
                "Capture, Hide Elements, page scripts and Find share one card in the release order.");
            var only = Toggle("Copy captures only");
            Check(!only.IsEnabled && only.IsChecked == true,
                "Copy-only retains its value while an earlier choice disables capture.");
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var find = VisualChildren(settings).OfType<TextBox>().Single(box =>
                AutomationProperties.GetName(box) == "Find a setting");
            find.Text = "pages.capture";
            await WaitForSettingsSearch(window, settings, find.Text, token);
            var enabled = Toggle("Capture pages");
            Check(AutomationProperties.GetAutomationId(enabled) == "earlier.pages.capture",
                "Capture can be restored under earlier choices.");
            enabled.IsChecked = true;
            enabled.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            settings.SwitchTo("Browsing");
            await Idle(window, token);
            only = Toggle("Copy captures only");
            Check(only.IsEnabled && prefs.CapturesPages, "Enabling page capture makes the copy-only setting available.");
            only.IsChecked = false;
            only.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(!prefs.CopiesCapturesOnly, "Browsing settings switch copying and saving back on.");

            foreach (var id in new[] { "pages.capture.copyOnly", "hiding.shapes", "sites.scripts", "find.center" })
            {
                find.Text = id;
                await WaitForSettingsSearch(window, settings, id, token);
                Check(VisualChildren(settings).OfType<CheckBox>().Count(box => AutomationProperties.GetAutomationId(box) == id) == 1,
                    "Settings search exposes exactly one actionable control for " + id);
            }
            var openGroup = VisualChildren(settings).OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == "Open Browsing at Capture, Hide Elements, page scripts and Find");
            openGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(find.Text == "" && VisualChildren(settings).OfType<StackPanel>().Any(panel =>
                panel.IsVisible && AutomationProperties.GetAutomationId(panel) == "pages.extras"),
                "The Find result links to the shared Advanced page controls.");

            var sameTime = DateTimeOffset.FromUnixTimeSeconds(1_795_000_000);
            var duplicate = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                CaptureGeometry.Save(box.Page.Png, folder, sameTime, copyOnly: false)));
            Check(duplicate.Distinct().Count() == 2 && duplicate.All(File.Exists), "Same-second captures keep both files.");
        }
        finally
        {
            window.PageSelection?.Cancel();
            window.Close();
            (prefs.CapturesPages, prefs.CopiesCapturesOnly, prefs.DefaultZoom, prefs.Look, prefs.AltClickSplits) = before;
        }
    }

    private static async Task CheckPrivateCaptureTransfer(CapturedPage page)
    {
        // Read both representations from the production package. Keep the receiving OLE
        // object private to this process, independent of the desktop clipboard.
        using var input = new InMemoryRandomAccessStream();
        var view = (await BrowserWindow.CapturePackage(page.Png, input)).GetView();
        Check(view.AvailableFormats.Contains("Bitmap", StringComparer.Ordinal) &&
            view.AvailableFormats.Contains("PNG", StringComparer.Ordinal),
            "The capture package advertises both Windows bitmap paste and the original PNG format.");
        var bytes = (IRandomAccessStreamReference)await view.GetDataAsync("PNG");
        using var encoded = await bytes.OpenReadAsync();
        using var png = new MemoryStream();
        await encoded.AsStreamForRead().CopyToAsync(png);
        png.Position = 0;
        using var bitmap = await (await view.GetBitmapAsync()).OpenReadAsync();
        using var readable = bitmap.AsStreamForRead();
        var frame = BitmapFrame.Create(readable, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        using var original = new MemoryStream(page.Png);
        Check(png.ToArray().SequenceEqual(page.Png) && Matches(frame,
            BitmapFrame.Create(original, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)),
            "The package's registered PNG bytes and projected bitmap preserve the same captured pixels.");
        var transfer = new DataObject();
        transfer.SetImage(frame);
        transfer.SetData("PNG", png, autoConvert: false);
        ComData source = transfer;
        Check(ReadFormat(source, "PNG", -1, page.Png.Length).SequenceEqual(page.Png),
            "The registered PNG format transfers the original encoded capture through an OLE memory handle.");
        var request = new FORMATETC
        {
            cfFormat = (short)DataFormats.GetDataFormat(DataFormats.Bitmap).Id,
            dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_GDI
        };
        Check(source.QueryGetData(ref request) == 0, "A native bitmap consumer can request the screenshot.");
        source.GetData(ref request, out var medium);
        try
        {
            Check(medium.tymed == TYMED.TYMED_GDI && medium.unionmember != 0, "OLE returned a GDI bitmap handle.");
            var received = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(medium.unionmember,
                IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            original.Position = 0;
            Check(Matches(received, BitmapFrame.Create(original, BitmapCreateOptions.None, BitmapCacheOption.OnLoad)),
                "The native OLE bitmap preserves every viewport pixel and both dimensions.");
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    [DllImport("user32.dll")] private static extern uint CountClipboardFormats();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();

    private static async Task CheckCaptureClipboard(CapturedPage page)
    {
        var before = GetClipboardSequenceNumber();
        Check(CountClipboardFormats() == 0 && GetClipboardSequenceNumber() == before,
            "The opt-in clipboard test requires an empty clipboard.");
        var copied = await BrowserWindow.CopyCapture(page.Png, isPrivate: true, useSystemClipboard: true);
        var written = GetClipboardSequenceNumber();
        try
        {
            Check(copied && written != before, "The controlled private capture was flushed to the Windows clipboard.");
            var bitmap = await SystemClipboard.GetContent().GetBitmapAsync();
            using var input = await bitmap.OpenReadAsync();
            using var clipboardStream = input.AsStreamForRead();
            using var png = new MemoryStream(page.Png);
            var original = Decode(png);
            Check(Matches(Decode(clipboardStream), original) && Matches(Clipboard.GetImage(), original),
                "WinRT and WPF can both read the original capture pixels from the Windows clipboard.");
        }
        finally
        {
            if (copied && GetClipboardSequenceNumber() == written) SystemClipboard.Clear();
        }
        static BitmapFrame Decode(Stream stream) => BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    private static bool Matches(BitmapSource? copy, BitmapSource original)
    {
        if (copy == null || copy.PixelWidth != original.PixelWidth || copy.PixelHeight != original.PixelHeight) return false;
        static byte[] Pixels(BitmapSource frame)
        {
            var stride = frame.PixelWidth * 4;
            var bytes = new byte[stride * frame.PixelHeight];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(bytes, stride, 0);
            return bytes;
        }
        return Pixels(copy).SequenceEqual(Pixels(original));
    }
}
