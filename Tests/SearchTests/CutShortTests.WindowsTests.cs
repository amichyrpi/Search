using System.Net;
using System.Net.Sockets;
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
                    bool Notice() => VisualChildren(page.View).OfType<Trouble>().Any(label =>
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
            core.Navigate(origin + "/before-cut");
            await WaitFor(page, "/before-cut", token);
            // Reserve a loopback port without listening, so nothing can
            // claim the port or respond between the first attempt and retry.
            using var refused = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            refused.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            string site = refused.LocalEndPoint!.ToString()!;
            var target = "http://" + site + "/private?omit-this=1";
            var notice = VisualChildren(page.View).OfType<Trouble>().Single();
            void Invoke(string name)
            {
                var button = VisualChildren(notice).OfType<Button>().Single(b =>
                    VisualChildren(b).OfType<TextBlock>().Any(label => label.Text == name));
                Check(button.IsVisible && button.ActualWidth > 0, name + " is available.");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            }
            window.Width = 1180;
            foreach (var first in new[] { true, false })
            {
                var navigation = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Ended(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
                    navigation.TrySetResult($"{args.WebErrorStatus} HTTP {args.HttpStatusCode}");
                core.NavigationCompleted += Ended;
                try
                {
                    if (first) core.Navigate(target);
                    else Invoke("Try again");
                    var state = await navigation.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                    await Idle(window, token);
                    Check(notice.IsVisible && notice.Text is "The site refused the connection." or "The page didn't load.",
                        $"A refused connection opens the Search recovery page ({state}, {notice.Text}).");
                    var copy = string.Join(" ", VisualChildren(notice).OfType<TextBlock>()
                        .Where(b => b.IsVisible && b.ActualHeight > 0 && b.ActualWidth > 0)
                        .SelectMany(b => b.Inlines.OfType<System.Windows.Documents.Run>()).Select(r => r.Text));
                    Check(copy.Contains(site) && !copy.Contains("omit-this"),
                        $"Expected only host and port {site} in recovery text: {copy}");
                    if (first)
                    {
                        window.Width = 620;
                        await Idle(window, token);
                    }
                }
                finally { core.NavigationCompleted -= Ended; }
            }
            Invoke("Go back");
            await WaitFor(page, "/before-cut", token);
            Check(!notice.IsVisible && notice.Child == null, "Returning to a working page releases recovery UI.");
        }
        finally { window.CloseRequested(); }
    }
}
