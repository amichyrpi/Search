using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SpacesSpreadTests
{
    [Fact]
    public void SpreadPreferencesAreOptInAndRoundTripIndependently()
    {
        var defaults = JsonSerializer.Deserialize<Preferences>("{}")!;
        Assert.False(defaults.SpacesSpread);
        Assert.False(defaults.SpacesSpreadPages);
        var prefs = new Preferences { SpacesSpread = true, SpacesSpreadPages = true };
        Assert.False(prefs.ShowsSpacesSpread);
        prefs.UsesSpaces = true;
        using var stored = JsonDocument.Parse(JsonSerializer.Serialize(prefs));
        Assert.True(stored.RootElement.GetProperty("spaces.spread").GetBoolean());
        Assert.True(stored.RootElement.GetProperty("spaces.spreadPages").GetBoolean());
        Assert.False(stored.RootElement.TryGetProperty(nameof(Preferences.ShowsSpacesSpread), out _));
        var restored = JsonSerializer.Deserialize<Preferences>(stored.RootElement)!;
        Assert.True(restored.ShowsSpacesSpread);
        Assert.True(restored.SpacesSpreadPages);
    }

    [Theory]
    [InlineData(2, 220, 1180, SpreadPlace.Spaces, 504)]
    [InlineData(6, 220, 1180, SpreadPlace.Spaces, 394)]
    [InlineData(6, 220, 1680, SpreadPlace.Spaces, 814)]
    [InlineData(6, 220, 1180, SpreadPlace.Bookmarks, 590)]
    [InlineData(1, 220, 1440, SpreadPlace.Downloads, 514)]
    [InlineData(1, 220, 1440, SpreadPlace.Settings, 694)]
    [InlineData(5, 270, 520, SpreadPlace.Spaces, 270)]
    public void SpreadWidthKeepsRoomForThePage(int count, double least, double across, SpreadPlace place, double expected)
    {
        Assert.Equal(expected, SpreadLayout.Width(count, least, across, place));
    }

    [Fact]
    public void SharedPinPreviewPredictsTheLivePinWithoutMutatingEitherSpace()
    {
        const string url = "https://example.com/pin";
        var live = new Tab { SharedPinUrl = url, Url = url + "/live", Waiting = false };
        var parked = new Tab { SharedPinUrl = url, Url = url };
        var current = new Workspace { Tabs = [live], ActiveId = live.Id };
        var next = new Workspace { Tabs = [parked], ActiveId = parked.Id };
        var separate = new Workspace { Profile = "Work" };
        var browser = MakeBrowser(current, [next, separate], new Preferences { UsesSpaces = true, PinsSameTab = true });

        Assert.Same(live, browser.SharedTabInSpread(next, url));
        Assert.Null(browser.SharedTabInSpread(separate, url));
        Assert.Same(parked, next.Active);
        Assert.Same(live, current.Active);
        browser.SwitchSpace(next);
        Assert.Same(live, next.Active);
        Assert.Same(parked, current.Active);
    }

    [Fact]
    public void ParkedCloseKeepsTheCurrentSpaceAndCanBeReopened()
    {
        var going = Page("going");
        var other = Page("other");
        var sibling = Page("sibling");
        var current = new Workspace { Tabs = [Page("current")] };
        var parked = new Workspace { Tabs = [going, other, sibling], ActiveId = going.Id, Splits = [[going.Id, sibling.Id]] };
        var browser = MakeBrowser(current, [parked]);

        Assert.True(browser.CloseInSpread(parked, going));
        Assert.Same(current, browser.Space);
        Assert.Same(sibling, parked.Active);
        Assert.Empty(parked.Splits);
        Assert.Single(browser.RecentlyClosed);
        Assert.Same(going, browser.Reopen());
        Assert.Same(parked, browser.Space);
        Assert.Equal(new[] { going.Id, sibling.Id }, Assert.Single(parked.Splits));
    }

    [Fact]
    public void DropIntoAGroupUnfoldsItAndRetainsTheSplitDuringLocalReorder()
    {
        var first = Page("first");
        var second = Page("second");
        var existing = Page("existing");
        var target = new TabGroup { Name = "Target", Collapsed = true };
        var leaving = new TabGroup { Name = "Leaving" };
        first.GroupId = second.GroupId = leaving.Id;
        existing.GroupId = target.Id;
        var workspace = new Workspace { Tabs = [first, second, existing], Groups = [leaving, target], Splits = [[first.Id, second.Id]] };
        var browser = MakeBrowser(workspace, []);

        Assert.True(browser.MoveTabInSpread(workspace, first, workspace, target, existing));
        Assert.False(target.Collapsed);
        Assert.Same(target, Assert.Single(workspace.Groups));
        Assert.Equal(new[] { first, second, existing }, workspace.Tabs);
        Assert.All(workspace.Tabs, tab => Assert.Equal(target.Id, tab.GroupId));
        Assert.Equal(new[] { first.Id, second.Id }, Assert.Single(workspace.Splits));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrossingSpacesKeepsTheWholeSplitAndItsRememberedPaneAfterRestore(bool stacked)
    {
        var left = Page("left");
        var upper = Page("upper");
        var lower = Page("lower");
        var staying = Page("staying");
        var existing = Page("existing");
        var other = Page("other");
        var carried = new[] { left.Id, upper.Id, lower.Id };
        var group = new TabGroup { Name = "Research" };
        left.GroupId = upper.GroupId = lower.GroupId = group.Id;
        upper.OpenedFrom = left.Id;
        lower.OpenedFrom = staying.Id;
        staying.OpenedFrom = left.Id;
        var source = new Workspace
        {
            Tabs = [left, upper, lower, staying], Groups = [group], ActiveId = lower.Id, Splits = [carried.ToList()]
        };
        if (stacked)
            source.SplitShapes = [new(carried, SplitAxis.Horizontal, [1, 2], [.4, .6], [1, .7, .3])];
        else
            source.SetSplitWidths(carried, [.2, .5, .3]);
        var target = new Workspace { Tabs = [existing, other], ActiveId = other.Id, Splits = [[existing.Id, other.Id]] };
        target.SetSplitWidths([existing.Id, other.Id], [.3, .7]);
        var browser = MakeBrowser(source, [target]);
        var expected = source.ShapeFor(carried);

        Assert.True(browser.MoveTabInSpread(source, upper, target, onto: other));

        Assert.Same(source, browser.Space);
        Assert.Same(staying, source.Active);
        Assert.Empty(source.Splits);
        Assert.Empty(source.SplitShapes);
        Assert.Empty(source.SplitWidths);
        Assert.Empty(source.SplitFocus);
        Assert.Empty(source.Groups);
        Assert.Same(other, target.Active);
        Assert.Equal(new[] { left, upper, lower, existing, other }, target.Tabs);
        Assert.All(target.Tabs, tab => Assert.Null(tab.GroupId));
        Assert.Equal(left.Id, upper.OpenedFrom);
        Assert.Null(lower.OpenedFrom);
        Assert.Null(staying.OpenedFrom);
        Assert.Equal([lower.Id], target.SplitFocus.Where(carried.Contains));
        Assert.Equal(.3, target.PaneShare(existing.Id), 8);

        var restored = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(target.Snapshot()))!;
        restored.Validate();
        var shape = restored.ShapeFor(restored.Splits.Single(split => split.Contains(left.Id)));
        Assert.Equal(expected.Tabs, shape.Tabs);
        Assert.Equal(expected.Axis, shape.Axis);
        Assert.Equal(expected.Lanes, shape.Lanes);
        Assert.All(expected.Along.Zip(shape.Along), pair => Assert.Equal(pair.First, pair.Second, 8));
        Assert.All(expected.Across.Zip(shape.Across), pair => Assert.Equal(pair.First, pair.Second, 8));
        Assert.Contains(lower.Id, restored.SplitFocus);
        Assert.Equal(other.Id, restored.ActiveId);
    }

    [Fact]
    public void ABlockedPanePreventsMovingAnyPartOfTheSplit()
    {
        var first = Page("first");
        var second = Page("second");
        var source = new Workspace { Tabs = [first, second], ActiveId = second.Id, Splits = [[first.Id, second.Id]] };
        var target = new Workspace { Tabs = [new Tab { Id = second.Id, Url = first.Url }] };
        var browser = MakeBrowser(source, [target]);

        Assert.False(browser.CanMoveTabInSpread(source, first, target));
        Assert.False(browser.MoveTabInSpread(source, first, target));
        Assert.Equal(new[] { first, second }, source.Tabs);
        Assert.Same(second, source.Active);
        Assert.Single(source.Splits);
        Assert.Single(target.Tabs);
        Assert.Empty(target.Splits);
    }

    [Fact]
    public void MovingOnePaneLeavesTheOtherPanesTogetherAndSelectsItsPartner()
    {
        var left = Page("left");
        var upper = Page("upper");
        var lower = Page("lower");
        var source = new Workspace { Tabs = [left, upper, lower], ActiveId = left.Id, Splits = [[left.Id, upper.Id, lower.Id]] };
        source.SplitShapes = [new([left.Id, upper.Id, lower.Id], SplitAxis.Horizontal, [1, 2], [.4, .6], [1, .7, .3])];
        var target = new Workspace();
        var browser = MakeBrowser(source, [target]);

        Assert.True(browser.MoveTabInSpread(source, left, target, wholeSplit: false));

        Assert.Same(source, browser.Space);
        Assert.Same(upper, source.Active);
        Assert.Same(left, Assert.Single(target.Tabs));
        Assert.Empty(target.Splits);
        var shape = source.ShapeFor(Assert.Single(source.Splits));
        Assert.Equal(new[] { upper.Id, lower.Id }, shape.Tabs);
        Assert.Equal(SplitAxis.Vertical, shape.Axis);
        Assert.Equal(.7, shape.Along[0], 8);
        Assert.Equal(.3, shape.Along[1], 8);
    }

    [Fact]
    public void SpreadMovesWholeGroupsAndRejectsMovesThatWouldMixPrivateOrPinnedTabs()
    {
        var first = Page("first");
        var second = Page("second");
        var secret = Page("secret");
        secret.Private = true;
        var pinned = Page("pinned");
        pinned.SetPin(true);
        var group = new TabGroup { Name = "Research", FolderColour = 2, Collapsed = true };
        first.GroupId = second.GroupId = group.Id;
        var source = new Workspace
        {
            Tabs = [pinned, first, second, secret], Groups = [group], ActiveId = second.Id, Splits = [[first.Id, second.Id]]
        };
        source.SetSplitWidths([first.Id, second.Id], [.6, .4]);
        var target = new Workspace { Profile = "Work" };
        var sameProfile = new Workspace();
        var browser = MakeBrowser(source, [target, sameProfile]);

        Assert.False(browser.MoveTabInSpread(source, pinned, target));
        Assert.False(browser.MoveTabInSpread(source, secret, target));
        Assert.False(browser.MoveSpaceInSpread(source, target));
        Assert.True(browser.MoveSpaceInSpread(source, sameProfile));
        Assert.Equal(new[] { target, sameProfile, source }, browser.Session.Spaces);
        Assert.True(browser.MoveGroupInSpread(source, group, target, null));
        Assert.Empty(source.Groups);
        Assert.Equal(new[] { pinned, secret }, source.Tabs);
        Assert.Equal(new[] { first, second }, target.Tabs);
        Assert.Same(group, Assert.Single(target.Groups));
        Assert.True(group.Collapsed);
        Assert.Same(second, target.Active);
        Assert.Equal(new[] { first.Id, second.Id }, Assert.Single(target.Splits));
        Assert.Equal(.6, target.PaneShare(first.Id), 8);
        Assert.Same(source, browser.Space);
    }

    private static Tab Page(string title) => new() { Title = title, Url = "https://example.com/" + title };

    private static Browser MakeBrowser(Workspace current, Workspace[] others, Preferences? prefs = null)
    {
        var browser = new Browser(new WindowSession { SpaceId = current.Id, Spaces = [current, .. others] }, prefs ?? new Preferences());
        browser.Restore(resetPins: false);
        return browser;
    }
}
