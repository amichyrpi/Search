namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseImageBackdrop(App app, string origin, CancellationToken token)
    {
        var window = app.OpenWindow(new WindowSession());
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/image-backdrop.gif"));
            await WaitFor(page, "/image-backdrop.gif", token);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                if (await page.Execute("getComputedStyle(document.body).backgroundColor") == "\"rgb(28, 28, 30)\"") break;
                await Task.Delay(20, token);
            }
            Check(await page.Execute("""
                document.contentType === 'image/gif' &&
                getComputedStyle(document.documentElement).backgroundColor === 'rgb(28, 28, 30)' && getComputedStyle(document.body).backgroundColor === 'rgb(28, 28, 30)' &&
                document.querySelector('img')?.naturalWidth === 1
                """) == "true", "The standalone image is visible against the release's dark background.");

            page.Navigate(new Uri(origin + "/dusk-light"));
            await WaitFor(page, "/dusk-light", token);
            Check(await page.Execute("""
                document.contentType === 'text/html' && Boolean(document.querySelector('img')) &&
                getComputedStyle(document.documentElement).backgroundColor !== 'rgb(28, 28, 30)' &&
                getComputedStyle(document.body).backgroundColor !== 'rgb(28, 28, 30)'
                """) == "true", "A regular page with an embedded image keeps its own background.");
        }
        finally
        {
            window.CloseRequested();
        }
    }
}
