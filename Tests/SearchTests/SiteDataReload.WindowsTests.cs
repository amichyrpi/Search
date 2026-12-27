namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSiteDataReload(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only synthetic site data.");
        Check(SiteDataReload.Site(new("https://app.example.co.uk:8080/login")) == "example.co.uk" &&
            SiteDataReload.Includes(".accounts.example.co.uk", "example.co.uk") &&
            !SiteDataReload.Includes("notexample.co.uk", "example.co.uk") &&
            SiteDataReload.Site(new("https://one.github.io")) == "one.github.io" &&
            SiteDataReload.Site(new("http://[::1]:8080/")) == "::1" && SiteDataReload.Includes("[::1]", "::1") &&
            SiteDataReload.Site(new("file:///example.html")) == null && SiteDataReload.Site(new("search://settings")) == null,
            "Reset uses registrable domains, private suffixes and exact IP addresses, and excludes native pages.");

        var home = new Tab { Url = origin + "/site-reset" };
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [home], ActiveId = home.Id };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] });
        var archive = new SessionCookieArchive(app.DataPath);
        BrowserWindow? other = null;
        const string read = "[localStorage.kept,sessionStorage.kept,document.cookie].join('|')";
        const string kept = "\"yes|yes|searchTest=kept\"";
        try
        {
            var command = window.Shortcuts.Single(c => c.Id == SiteDataReload.Command);
            Check(command.Title == SiteDataReload.Title && command.Key == Key.None, "Clear Site Data is assignable and starts unbound.");
            var prior = app.Prefs.Shortcuts.GetValueOrDefault(command.Id);
            try
            {
                app.Prefs.Shortcuts[command.Id] = "Ctrl+Alt+Shift+R";
                Check(window.ShortcutOwner(Key.R, ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift, "") == command,
                    "The shortcut editor resolves a custom site-reset chord.");
            }
            finally
            {
                if (prior == null) app.Prefs.Shortcuts.Remove(command.Id);
                else app.Prefs.Shortcuts[command.Id] = prior;
            }
            var target = window.GetPage(home);
            await WaitFor(target, "/site-reset", token);
            var neighbour = window.GetPage(window.OpenTab(origin.Replace("127.0.0.1", "localhost") + "/site-neighbour"));
            await WaitFor(neighbour, "/site-neighbour", token);
            other = app.OpenPrivateWindow(space.Profile, origin + "/isolated-reset", focus: false);
            var isolated = other.GetPage(other.Active!);
            await WaitFor(isolated, "/isolated-reset", token);
            foreach (var page in new[] { target, neighbour, isolated })
            {
                await page.Execute("localStorage.kept='yes'; sessionStorage.kept='yes'; document.cookie='searchTest=kept; Path=/'");
                Check(await page.Execute(read) == kept, "The fixture seeded storage for " + page.Source);
            }
            window.Select(home, focus: false);
            await Idle(window, token);
            var core = target.Core!;
            await archive.Save(core, token);
            await MarkReloadProbe(target);
            int prompts = 0;
            for (int i = 0; i < 2; i++)
                Check(!await window.ClearSiteAndReload(question =>
                {
                    if (question == "Clear data for 127.0.0.1 and reload?") prompts++;
                    return false;
                }), "Cancellation leaves the page alone.");
            Check(prompts == 2 && await target.Execute(read) == kept &&
                await target.Execute("window.navigationReloadProbe") == "729", "No reset or reload on cancel.");
            Check(!await window.ClearSiteAndReload(_ =>
            {
                window.Select(neighbour.Tab, focus: false);
                return true;
            }) && await target.Execute(read) == kept, "Changing the active tab invalidates consent.");
            window.Select(home, focus: false);
            await Idle(window, token);
            Check(await window.ClearSiteAndReload(_ => true), "The current site's data can be reset.");
            await WaitForReloadProbe(target, "/site-reset", token);
            Check(await target.Execute(read) == "\"||\"", "Reload sees no local storage, session storage or cookies.");
            Check(await neighbour.Execute(read) == kept && await isolated.Execute(read) == kept,
                "The neighbouring site and private store are untouched.");

            await neighbour.Execute("document.cookie='searchTest=; Max-Age=0; Path=/'");
            Check(await neighbour.Execute("document.cookie") == "\"\"", "The other site's live marker was removed.");
            await new SessionCookieArchive(app.DataPath).Restore(core, token);
            Check(await target.Execute(read) == "\"||\"" && await neighbour.Execute(read) == kept,
                "The saved archive restores only the unrelated site.");
        }
        finally
        {
            archive.Forget(space.Profile);
            if (other?.IsClosed == false) other.CloseRequested();
            if (!window.IsClosed) window.CloseRequested();
            app.ClearHistory(space.Profile);
        }
    }
}
