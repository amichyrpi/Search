using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class UpdateQuitTabsTests
{
    // Windows restores all spaces in one session record. A space without a WebView
    // must keep its tabs even when an update restarts the app before first paint.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RestartPreservesEverySpace(bool visitAll, bool importWhileParked)
    {
        var folder = Directory.CreateTempSubdirectory("Search-update-");
        try
        {
            var prefs = new Preferences { RestoreSession = true, StartsFresh = false, UsesSpaces = true };
            var spaces = Enumerable.Range(1, 3).Select(i => new Workspace
            {
                Name = $"Space {i}",
                Tabs = Enumerable.Range(1, i + 1).Select(j => new Tab { Url = $"https://space{i}.example/{j}" }).ToList()
            }).ToList();
            foreach (var space in spaces) space.ActiveId = space.Tabs[0].Id;
            var expected = spaces.ToDictionary(space => space.Id, space => space.Tabs.Select(t => t.Url).ToList());
            var session = new WindowSession { Spaces = spaces, SpaceId = spaces[0].Id };
            var store = new Store(folder.FullName);
            void Quit(WindowSession current) => store.Write("session", new[] { current.Snapshot() });
            Browser Launch()
            {
                var saved = new Store(folder.FullName).Read<List<WindowSession>>("session", () => []);
                var browser = new Browser(Assert.Single(WindowSession.AtLaunch(saved, prefs)), prefs);
                browser.Restore();
                return browser;
            }
            Quit(session);
            var second = Launch();
            if (visitAll)
            {
                foreach (var space in second.Session.Spaces.ToArray()) second.SwitchSpace(space);
                second.SwitchSpace(second.Session.Spaces.First(space => space.Id == session.SpaceId));
            }
            var parked = second.Session.Spaces.First(space => space.Id != session.SpaceId);
            if (importWhileParked)
            {
                const string imported = "https://brought-in.example/";
                parked.Tabs.Add(new Tab { Url = imported });
                expected[parked.Id].Add(imported);
            }
            parked.Tabs.Add(new Tab { Url = "https://private.example/", Private = true });
            Quit(second.Session);
            var third = Launch();
            Assert.Equal(session.SpaceId, third.Space.Id);
            Assert.Equal(expected.Count, third.Session.Spaces.Count);
            foreach (var space in third.Session.Spaces)
                Assert.Equal(expected[space.Id], space.Tabs.Select(tab => tab.Url));
        }
        finally { folder.Delete(recursive: true); }
    }
}
