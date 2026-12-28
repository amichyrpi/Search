namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePageSave(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Page archive tests require a local profile and server.");
        var window = app.OpenWindow();
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/archive-source"));
            await WaitFor(page, "/archive-source", token);
            await page.Execute("""
                document.body.innerHTML = '<h1 style="color:rgb(8,38,77)">Requested page</h1>';
                """);
            var save = page.ArchiveWriter();
            var other = window.GetPage(window.OpenTab(origin + "/archive-other"));
            await WaitFor(other, "/archive-other", token);
            await other.Execute("document.body.innerText = 'Different active page'");
            var path = Path.Combine(app.DataPath, "A kept page.mhtml");
            Check(!await save(path + ".exe"), "A web archive cannot be saved as an executable.");
            Check(await save(path).WaitAsync(token), "The requested background page saves successfully.");
            var text = await File.ReadAllTextAsync(path, token);
            Check(text.Contains("Requested page") && !text.Contains("Different active page") &&
                text.Contains("multipart/related"), "MHTML contains the originally requested page.");
            var savedUrl = new Uri(path).AbsoluteUri;
            var kept = window.GetPage(window.OpenTab(savedUrl));
            await WaitFor(kept, ".mhtml", token);
            Check(await kept.Execute("""
                document.querySelector("h1")?.textContent === "Requested page" &&
                getComputedStyle(document.querySelector("h1")).color === "rgb(8, 38, 77)"
                """) == "true", "The saved archive opens again with its styles.");
            window.Select(page.Tab);
            await page.Execute("location.href = '/archive-replaced'");
            await WaitFor(page, "/archive-replaced", token);
            Check(!await save(path) && await File.ReadAllTextAsync(path, token) == text,
                "A stale picker cannot overwrite an existing archive with another document.");
        }
        finally { window.CloseRequested(); }
    }
}
