using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ProfilesTests
{
    [Fact]
    public void RestoringPreProfileSpacesKeepsPersonalHomeInItsChosenPosition()
    {
        const string saved = """
            {"Spaces":[{"Name":"Work"},{"Name":"Main","Id":"00000000-0000-0000-0000-000000000001"}]}
            """;
        var session = JsonSerializer.Deserialize<WindowSession>(saved)!;
        new Browser(session, new Preferences()).Restore();
        Assert.All(session.Spaces, space => Assert.Equal("Default", space.Profile));
        Assert.Equal("Work", session.Spaces[0].Name);
        Assert.Same(session.Spaces[1], session.HomeSpace("Default"));
    }

    [Fact]
    public void LegacyProfileKeyRecoversItsHomeWithoutChangingTheSelectedTab()
    {
        var home = new Workspace();
        home.Profile = $"Profile-{home.Id:N}";
        var work = new Workspace { Profile = home.Profile };
        var session = new WindowSession { Spaces = [work, new Workspace(), home], SpaceId = work.Id };
        var browser = new Browser(session, new Preferences());
        browser.Restore();
        Assert.Same(work, browser.Space);
        Assert.Same(home, session.HomeSpace(home.Profile));
        Assert.True(home.IsProfileHome);
        Assert.True(session.Spaces[1].IsProfileHome);
        Assert.False(work.IsProfileHome);
    }

    [Fact]
    public void MovingAHomeSurvivesSavingAndRestoringTheWindow()
    {
        var home = new Workspace();
        var session = new WindowSession { Spaces = [home] };
        var browser = new Browser(session, new Preferences());
        browser.Restore();
        var later = browser.NewSpace("Another", separateProfile: false);
        session.Spaces.Reverse();
        var copy = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(session.Snapshot()))!;
        new Browser(copy, new Preferences()).Restore();
        Assert.Equal(later.Id, copy.Spaces[0].Id);
        Assert.Equal(home.Id, copy.HomeSpace("Default").Id);
        Assert.Equal(later.Id, copy.SpaceId);
    }

    [Fact]
    public void LayoutDoesNotRecordTabsAndNeverReplaysTheWrongProfile()
    {
        var id = $"Profile-{Guid.NewGuid():N}";
        var home = new Workspace { Profile = id, IsProfileHome = true, Icon = "house" };
        var away = new Workspace { Profile = id, SeparateSignIns = true, Tabs = [new Tab { Url = "https://private.example/" }] };
        var saved = Assert.Single(StoredProfile.Capture([away, new Workspace(), home], away.Id));
        var json = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain("private.example", json);
        var layout = JsonSerializer.Deserialize<StoredProfile>(json)!;
        var restored = layout.Open(true)!;
        Assert.All(restored.Spaces, space => Assert.Equal(id, space.Profile));
        Assert.Equal(away.Id, restored.SpaceId);
        Assert.True(restored.Spaces[0].SeparateSignIns);
        Assert.Equal(home.Id, layout.Open(false)!.SpaceId);
        Assert.Equal(home.Id, (layout with { Selected = Guid.NewGuid() }).Open(true)!.SpaceId);
        Assert.Null((layout with { Profile = "Default" }).Open(true));
        Assert.Null((layout with { Profile = "Profile-../bad" }).Open(true));
        Assert.Null((layout with { Spaces = [] }).Open(true));
        Assert.Equal(2, (layout with { Spaces = [.. layout.Spaces, layout.Spaces[0]] }).Open(true)!.Spaces.Count);
    }

    [Fact]
    public void DuplicateMarkersAndRemovalKeepOneHomePerProfileAndPreservePages()
    {
        var first = new Workspace { IsProfileHome = true };
        var remaining = new Workspace { IsProfileHome = true, Tabs = [new Tab()] };
        var other = new Workspace { Profile = $"Profile-{Guid.NewGuid():N}" };
        var session = new WindowSession { Spaces = [first, other, remaining] };
        session.EnsureProfileHomes();
        Assert.True(first.IsProfileHome);
        Assert.False(remaining.IsProfileHome);
        session.Spaces.Remove(first);
        session.EnsureProfileHomes();
        Assert.Same(remaining, session.HomeSpace("Default"));
        Assert.True(remaining.IsProfileHome);
        Assert.True(other.IsProfileHome);
        Assert.Single(remaining.Tabs);
    }
}
