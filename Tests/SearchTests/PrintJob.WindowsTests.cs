using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePrinting(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Only a disposable local page can exercise printing.");
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 650 }, show: false);
        window.ShowInTaskbar = window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var tab = window.OpenTab(origin + "/print-one");
            var page = window.GetPage(tab);
            await WaitFor(page, "/print-one", token);
            var core = page.Core!;

            // WebView2's PDF stream runs the native print layout without a print
            // queue, printer, system dialog, or file. Each job has its own defaults.
            var settings = app.Runtime.CreatePrintSettings();
            var next = app.Runtime.CreatePrintSettings();
            var defaults = (next.PageWidth, next.PageHeight, next.ScaleFactor, next.MarginLeft, next.MarginRight);
            var size = page.FindView.RenderSize;
            using (var stream = await core.PrintToPdfStreamAsync(settings).WaitAsync(token))
            {
                var header = new byte[5];
                await stream.ReadExactlyAsync(header, token);
                Check(header.AsSpan().SequenceEqual("%PDF-"u8), "WebView2 produced a native in-memory print layout.");
            }
            Check(!ReferenceEquals(settings, next) && page.FindView.RenderSize == size &&
                defaults == (settings.PageWidth, settings.PageHeight, settings.ScaleFactor, settings.MarginLeft, settings.MarginRight),
                "The job leaves native defaults and the original page dimensions alone.");
            settings.ScaleFactor = .85;
            Check(next.ScaleFactor == defaults.ScaleFactor && app.Runtime.CreatePrintSettings().ScaleFactor == defaults.ScaleFactor,
                "A job's scale cannot alter another job or the browser defaults.");

            // Refuse to invoke any print implementation that could reach native UI.
            const string ask = """
                (() => {
                  const body = Function.prototype.toString.call(window.print);
                  if (!body.includes('__searchPrint_') || body.includes('printFrame();')) return false;
                  window.print();
                  return true;
                })()
                """;
            async Task Answer(bool approve)
            {
                var pending = page.Execute(ask);
                var prompt = await Poll(Question, token, "A foreground print request prompts in its own pane.");
                Check(AutomationProperties.GetName(prompt) == origin + " asks" && window.PrintQuestionOpen,
                    "The question identifies the trusted frame origin.");
                var button = await Poll(() => VisualChildren(prompt).OfType<Button>().SingleOrDefault(item =>
                        item.IsEnabled && AutomationProperties.GetName(item) == (approve ? "Print…" : "Cancel")),
                    token, "The print question enables its actions after the accidental-click delay.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(await pending.WaitAsync(token) == "true" && Question() == null && !window.PrintQuestionOpen,
                    "The answer releases the page exactly once.");
            }
            Border? Question()
            {
                page.View.UpdateLayout();
                return VisualChildren(page.View).OfType<Border>().SingleOrDefault(item =>
                    AutomationProperties.GetAutomationId(item) == "PrintQuestion");
            }
            async Task Suppressed()
            {
                Check(await page.Execute(ask).WaitAsync(TimeSpan.FromSeconds(5), token) == "true" &&
                    Question() == null && !window.PrintQuestionOpen, "The page resumes without a print question.");
            }

            var other = window.OpenTab(origin + "/different-tab");
            await WaitFor(window.GetPage(other), "/different-tab", token);
            await Suppressed();
            window.Select(tab, focus: false);
            await Idle(window, token);
            await Answer(false);
            await Answer(false);
            await Suppressed();
            window.Navigate(origin + "/print-two");
            await WaitFor(page, "/print-two", token);
            await Suppressed();
            window.Navigate(new UriBuilder(origin) { Host = "localhost", Path = "/print-away" }.Uri.AbsoluteUri);
            await WaitFor(page, "/print-away", token);
            window.Navigate(origin + "/print-back");
            await WaitFor(page, "/print-back", token);
            await Answer(true);
            await Answer(false);
        }
        finally { window.CloseRequested(); }
    }
}
