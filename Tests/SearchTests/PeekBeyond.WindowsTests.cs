using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePeekBeyond(App app, string origin, Func<Workspace, BrowserWindow> present, CancellationToken token)
    {
        var prefs = app.Prefs;
        var saved = (prefs.ProfilesInOneWindow, prefs.UsesSpaces, prefs.OneWindowProfileOrder);
        var first = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var home = new Tab();
        var dormant = new Tab { Name = "Private to the next profile", Url = origin + "/beyond" };
        var next = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"),
            Tabs = [home, dormant], ActiveId = home.Id };
        prefs.ProfilesInOneWindow = false;
        prefs.UsesSpaces = true;
        var window = present(first);
        var other = present(next);
        try
        {
            prefs.OneWindowProfileOrder = [first.Profile, next.Profile];
            prefs.ProfilesInOneWindow = true;
            await Idle(window, token);
            var spaces = app.OneWindowSpaces(window).ToList();
            Check(spaces.IndexOf(first) >= 0 && spaces.IndexOf(next) == spaces.IndexOf(first) + 1,
                "The next profile lies just past the last local space.");
            var rows = VisualChildren(window).OfType<ScrollViewer>()
                .Single(item => AutomationProperties.GetName(item) == "Tab list");
            var pages = (window.PreparedPageCount, other.PreparedPageCount);
            var count = app.TwinWindows.Count();
            // drawsBeyond is off in the release. A partial wheel stroke
            // consults only the space order, never another profile's pages.
            foreach (var delta in new[] { 70, -20 })
            {
                Check(window.ScrollTabs(rows, delta, 0, false), "The sidebar accepts a partial horizontal swipe.");
                await Idle(window, token);
                Check(window.ActiveProfileSpace == first && other.ActiveProfileSpace == next && other.Active == home &&
                    !window.HasLivePage(dormant) && !other.HasLivePage(dormant) && app.TwinWindows.Count() == count &&
                    (window.PreparedPageCount, other.PreparedPageCount) == pages &&
                    !VisualChildren(window).OfType<Button>().Any(row => AutomationProperties.GetName(row) == dormant.Label),
                    "A partial or reversed swipe exposes no adjacent profile row and prepares no page.");
            }
        }
        finally
        {
            (prefs.ProfilesInOneWindow, prefs.UsesSpaces, prefs.OneWindowProfileOrder) = saved;
            if (!other.IsClosed) other.CloseRequested();
            if (!window.IsClosed) window.CloseRequested();
        }
    }
}
