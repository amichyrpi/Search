using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseCutShort(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only local interrupted documents.");
        using var answers = JsonDocument.Parse("""[true,false,null,"true",1]""");
        Check(answers.RootElement.EnumerateArray().Select(TabPage.KeepsPartialPage).SequenceEqual(new[] { true, false, false, false, false }),
            "The content probe requires a boolean true.");
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680 });
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/before-cut"));
            await WaitFor(page, "/before-cut", token);
            var core = page.Core!;
            foreach (var route in new[] { "/cut-text", "/cut-blank", "/cut-media" })
            {
                var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Ended(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
                    completed.TrySetResult($"{args.IsSuccess} {args.WebErrorStatus} HTTP {args.HttpStatusCode}");
                core.NavigationCompleted += Ended;
                try
                {
                    core.Navigate(origin + route);
                    var state = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    Check(page.PartialContentCheck != null, $"The truncated document failed after committing ({state}).");
                    var kept = await page.PartialContentCheck!.WaitAsync(token);
                    await Idle(window, token);
                    bool Notice() => VisualChildren(page.View).OfType<TextBlock>().Any(label =>
                        label.Text == TabPage.InterruptedNotice && label.Visibility == Visibility.Visible);
                    if (route == "/cut-blank")
                    {
                        Check(!kept && Notice(), $"A blank incomplete document offers reload ({state}).");
                    }
                    else
                    {
                        var probe = route == "/cut-text" ? "document.body.innerText.includes('Here already')" : "!!document.querySelector('canvas')";
                        Check(kept && await page.Execute(probe) == "true" && !Notice(), $"A partial document with content stays visible ({state}).");
                    }
                }
                finally { core.NavigationCompleted -= Ended; }
            }
        }
        finally { window.CloseRequested(); }
    }
}
