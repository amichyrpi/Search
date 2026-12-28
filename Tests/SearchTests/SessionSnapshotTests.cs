using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SessionSnapshotTests
{
    private static Tab Page(string title, TabGroup? group = null, bool isPrivate = false) => new()
    {
        Title = title, Url = "https://example.test/" + title, GroupId = group?.Id,
        Private = isPrivate, LastUsed = DateTimeOffset.UnixEpoch
    };

    [Fact]
    public void OnlySavedPagesKeepTheirGroupsInOriginalOrder()
    {
        var first = new TabGroup { Name = "First", Collapsed = true };
        var removed = new TabGroup { Name = "Secret group" };
        var last = new TabGroup { Name = "Last" };
        var selected = Page("c", first);
        var space = new Workspace
        {
            Groups = [first, removed, last],
            Tabs = [Page("a", last), Page("secret-page", removed, true), selected],
            ActiveId = selected.Id
        };
        var saved = space.Snapshot();
        Assert.Equal(new[] { first, last }, saved.Groups);
        Assert.True(saved.Groups[0].Collapsed);
        Assert.Equal(new[] { "a", "c" }, saved.Tabs.Select(tab => tab.Title));
        Assert.Equal(1, saved.Tabs.IndexOf(saved.Active!));
        var json = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain("secret", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(removed.Id.ToString(), json);
        Assert.Equal(3, space.Groups.Count);
        Assert.Empty(new Workspace().Snapshot().Groups);
    }

    [Fact]
    public void PreserveEmptyGroupsFeedsMixedGroupsAndParentsOfSavedChildren()
    {
        var empty = new TabGroup();
        var folder = new TabGroup { PinFolder = true };
        var child = new TabGroup { PinFolder = true, ParentId = folder.Id };
        var mixed = new TabGroup();
        var feed = new TabGroup { PinFolder = true, FeedUrl = "https://example.test/feed" };
        var privateFolder = new TabGroup { PinFolder = true };
        var privateChild = new TabGroup { PinFolder = true, ParentId = privateFolder.Id };
        var space = new Workspace
        {
            Groups = [empty, folder, child, privateFolder, privateChild, mixed, feed],
            Tabs = [Page("regular", mixed), Page("secret", mixed, true), Page("secret", folder, true),
                Page("secret", privateChild, true), Page("secret", feed, true)]
        };
        var saved = space.Snapshot();
        Assert.Equal(new[] { empty, folder, child, mixed, feed }, saved.Groups);
        Assert.Equal(mixed.Id, Assert.Single(saved.Tabs).GroupId);
    }

    [Fact]
    public void TouchOnlyVisibleSplitPanesWithoutChangingTheLiveOrderOrAnUnseenBackgroundPin()
    {
        var left = Page("left");
        var right = Page("right");
        var other = Page("other");
        var parked = Page("parked");
        parked.SetPin(true);
        var current = new Workspace
        {
            Tabs = [left, right, other], ActiveId = right.Id, Splits = [[left.Id, right.Id]]
        };
        var background = new Workspace { Tabs = [parked], ActiveId = parked.Id };
        var session = new WindowSession { Spaces = [current, background], SpaceId = current.Id };
        var now = DateTimeOffset.UtcNow;
        var saved = session.Snapshot(now, id => current.Panes.Contains(id) || id == parked.Id);
        Assert.Equal(new[] { left.Id, right.Id }, Assert.Single(saved.Spaces[0].Splits));
        Assert.Equal(new[] { now, now, DateTimeOffset.UnixEpoch }, saved.Spaces[0].Tabs.Select(tab => tab.LastUsed));
        Assert.Equal(DateTimeOffset.UnixEpoch, saved.Spaces[1].Active!.LastUsed);
        Assert.False(saved.Spaces[1].Active!.Looked);
        Assert.All(current.Tabs, tab => Assert.Equal(DateTimeOffset.UnixEpoch, tab.LastUsed));
        var solo = session.Snapshot(now, id => id == right.Id);
        Assert.Equal(DateTimeOffset.UnixEpoch, solo.Spaces[0].Tabs[0].LastUsed);
        Assert.Equal(now, solo.Spaces[0].Active!.LastUsed);
        session.Tucked = true;
        Assert.All(session.Snapshot(now, _ => true).Spaces[0].Tabs,
            tab => Assert.Equal(DateTimeOffset.UnixEpoch, tab.LastUsed));
    }
}
