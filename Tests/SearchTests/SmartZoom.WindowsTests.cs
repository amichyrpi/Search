namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSmartZoom(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use a disposable local smart zoom fixture.");
        const ModifierKeys chord = ModifierKeys.Control | ModifierKeys.Alt;
        Check(TabPage.SmartClick(MouseButton.Left, 2, chord) &&
            !TabPage.SmartClick(MouseButton.Left, 1, chord) && !TabPage.SmartClick(MouseButton.Right, 2, chord) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.Control) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.Alt) &&
            !TabPage.SmartClick(MouseButton.Left, 2, chord | ModifierKeys.Shift) &&
            !TabPage.SmartClick(MouseButton.Left, 2, ModifierKeys.None), "Require the exact smart zoom gesture.");
        var window = app.OpenWindow(new WindowSession { Width = 1100, Height = 760 }, show: false);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/smart-zoom"));
            await WaitFor(page, "/smart-zoom", token);
            await Idle(window, token);
            await page.Execute("""
                (() => {
                    document.documentElement.style.cssText = "scrollbar-width:none";
                    document.body.style.cssText = "margin:0";
                    document.body.innerHTML = '<main style="width:calc(50vw - 24px);margin-left:calc(15vw + 12px);height:4000px;background:teal"></main>';
                    scrollTo(0,1000);
                })()
                """);
            await Task.Delay(150, token);
            var point = new Point(page.FindView.ActualWidth * .30, 160);
            async Task Verify(double scale, double left, double top)
            {
                var moved = await page.SmartZoom(point);
                await Task.Delay(250, token);
                var surface = page.FindView.RenderTransform.Value;
                var state = await page.Execute("[visualViewport.scale,scrollY]");
                Check(moved && Math.Abs(surface.M11 - scale) < .05 && Math.Abs(-surface.OffsetX / scale - left * page.FindView.ActualWidth) < 5 &&
                    Math.Abs(-surface.OffsetY / scale + 1000 - top) < 5 && state == "[1,1000]",
                    $"Expected smart zoom to {scale} at {left}, {top}. Moved={moved}, got {surface} {state}");
            }
            await Verify(2, .15, 1080);
            await Verify(1, 0, 1000);
            Check(page.PageScale == 1, "Smart zoom leaves site zoom unchanged.");
        }
        finally { window.CloseRequested(); }
    }
}
