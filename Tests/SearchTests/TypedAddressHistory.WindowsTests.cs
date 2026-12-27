using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTypedAddressHistory(BrowserWindow window, string origin, CancellationToken token)
    {
        var page = window.GetPage(window.OpenTab(origin + "/typed-start"));
        await WaitFor(page, "/typed-start", token);
        var final = origin.Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/typed-final";
        var failed = origin + "/typed-failure";
        var redirect = origin + "/typed-redirect";
        var history = window.VisitLibrary;

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var core = page.Core!;
        void Result(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
            completion.TrySetResult(args.IsSuccess);
        core.NavigationCompleted += Result;
        try
        {
            window.SubmitAddress(failed, forceSearch: false);
            Check(!await completion.Task.WaitAsync(TimeSpan.FromSeconds(15), token), "The typed fixture fails at the network layer.");
        }
        finally { core.NavigationCompleted -= Result; }

        window.Navigate(redirect);
        await WaitFor(page, "/typed-final", token);
        await Until(() => Recorded(final), "The programmatic redirect's destination reaches History.");
        Check(page.Source?.AbsoluteUri == final && !Recorded(failed) && !Recorded(redirect),
            "The failed typed address and a programmatic redirect source earn no history.");

        window.SubmitAddress(redirect, forceSearch: false);
        await Until(() => Recorded(redirect), "The typed redirect's source reaches History.");
        Check(page.Source?.AbsoluteUri == final, "The successful typed redirect credits its source and keeps the final page open.");

        Check(!origin.EndsWith('/'), "The typed root fixture omits the slash.");
        var before = SourceVisits();
        var navigation = new List<string>();
        void Started(object? sender, CoreWebView2NavigationStartingEventArgs args) =>
            navigation.Add($"start {args.Uri} ({args.NavigationKind}, user: {args.IsUserInitiated}, redirected: {args.IsRedirected})");
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args) =>
            navigation.Add($"complete {args.IsSuccess} ({args.WebErrorStatus})");
        core.NavigationStarting += Started;
        core.NavigationCompleted += Completed;
        try
        {
            window.SubmitAddress(origin, forceSearch: false);
            await Until(() => SourceVisits() > before, "The typed host's visit count advances.");
            Check(SourceVisits() == before + 1 && page.Source?.AbsoluteUri == final,
                "A typed bare host earns one visit when WebView2 canonicalizes the slash before redirecting.");
        }
        catch (InvalidOperationException failure)
        {
            throw new InvalidOperationException($"{failure.Message} {string.Join(", ", navigation)}. Source: {page.Source}.", failure);
        }
        finally
        {
            core.NavigationStarting -= Started;
            core.NavigationCompleted -= Completed;
        }

        bool Recorded(string url) => History.Everything(history.History).Any(visit => visit.Key == History.Identity(url));
        int SourceVisits() => History.Visits(history.History, ["127.0.0.1"])["127.0.0.1"];
        async Task Until(Func<bool> ready, string behavior)
        {
            for (var attempt = 0; attempt < 400 && !ready(); attempt++) await Task.Delay(25, token);
            Check(ready(), behavior);
        }
    }
}
