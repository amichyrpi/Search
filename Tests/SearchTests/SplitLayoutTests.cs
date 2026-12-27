using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SplitLayoutTests
{
    private static Browser Open(int count, out Tab[] tabs, Preferences? prefs = null)
    {
        tabs = Enumerable.Range(0, count).Select(i => new Tab { Url = $"https://example.test/{i}" }).ToArray();
        var space = new Workspace { Tabs = tabs.ToList(), ActiveId = tabs[0].Id };
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, prefs ?? new Preferences());
        browser.Restore();
        return browser;
    }

    [Fact]
    public void SettingsCanBeDroppedIntoASplitAndPinnedWithItsNeighbour()
    {
        var browser = Open(1, out var tabs);
        var web = tabs[0];
        var settings = browser.Open(Address.Settings);
        Assert.True(browser.DropOnPane(settings, web, SplitEdge.Left));
        Assert.Equal([settings.Id, web.Id], browser.Space.Panes);
        Assert.True(browser.SetPins([web], pinned: true));
        Assert.True(web.IsPin && settings.IsPin);
        Assert.Equal(Address.Settings, settings.PinHome);
        Assert.Equal([settings.Id, web.Id], browser.Space.Panes);
    }

    [Theory]
    [InlineData(Address.Settings)]
    [InlineData(Address.History)]
    [InlineData(Address.Downloads)]
    public void PinningASplitKeepsItsSearchPageInTheSavedLayout(string url)
    {
        var prefs = new Preferences { ListPins = true, PinsGoHome = true };
        var browser = Open(1, out var tabs, prefs);
        var page = tabs[0];
        var settings = browser.Open(url);
        var unpinnedInternal = browser.Open(url == Address.History ? Address.Downloads : Address.History, select: false);

        Assert.False(browser.CanChangePins([settings], pinned: true));
        browser.ExtendSelection(page, range: false);
        Assert.True(browser.SplitSelection(settings));
        Assert.True(browser.ResizeSplit([.65, .35]));
        Assert.True(browser.CanPinSplit(settings));
        Assert.True(browser.SetPins([settings], pinned: true));
        Assert.Equal([page, settings], browser.PinUnit(settings));
        Assert.Equal(url, settings.PinHome);

        settings.Url = "https://example.test/away";
        var saved = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(browser.Session.Snapshot()))!;
        var restored = new Browser(saved, prefs);
        restored.Restore();
        Assert.Equal([page.Id, settings.Id], restored.Space.Panes);
        Assert.Equal(url, restored.Active!.Url);
        Assert.Equal(.35, restored.Space.PaneShare(settings.Id), 8);
        Assert.DoesNotContain(restored.Space.Tabs, tab => tab.Id == unpinnedInternal.Id);

        restored.StartFreshAgain();
        Assert.Equal([page.Id, settings.Id], Assert.Single(restored.Space.Splits));
        var pinned = restored.Space.Tabs.Single(tab => tab.Id == settings.Id);
        Assert.True(restored.SetPins([pinned], pinned: false));
        Assert.All(restored.Space.Tabs, tab => Assert.False(tab.IsPin));
        Assert.Empty(restored.Space.Snapshot().Splits);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void PinningOnePageFromAnIneligibleSplitRemovesOnlyItsSplitState(int count)
    {
        var browser = Open(count, out var tabs, new Preferences { ListPins = true });
        var page = tabs[0];
        Assert.True(browser.PairTabs(page, tabs[1]));
        Assert.True(browser.ResizeSplit([.65, .35]));
        if (count == 3) Assert.True(browser.DropOnPane(tabs[2], tabs[1], SplitEdge.Bottom, whole: true));
        tabs[1].Url = Address.Blank;
        browser.Select(page);
        var partners = tabs.Skip(1).Select(tab => tab.Id).ToArray();
        var before = browser.Space.ShapeFor(browser.Space.Panes);

        Assert.False(browser.CanPinSplit(page));
        Assert.True(browser.SetPins([page], pinned: true, listed: true));
        Assert.True(page.PinnedAsRow);
        Assert.Single(browser.PinUnit(page));
        Assert.Equal([page.Id], browser.Space.Panes);
        Assert.DoesNotContain(page.Id, browser.Space.SplitWidths.Keys);
        Assert.DoesNotContain(page.Id, browser.Space.SplitFocus);
        Assert.DoesNotContain(browser.Space.SplitShapes, shape => shape.Tabs.Contains(page.Id));
        Assert.All(tabs.Skip(1), tab => Assert.False(tab.IsPin));
        if (partners.Length == 1)
        {
            Assert.Empty(browser.Space.Splits);
            Assert.Empty(browser.Space.SplitWidths);
            Assert.Empty(browser.Space.SplitFocus);
        }
        else
        {
            Assert.Equal(partners, Assert.Single(browser.Space.Splits));
            var after = browser.Space.ShapeFor(partners);
            Assert.Equal(before.Axis, after.Axis);
            Assert.Equal(before.Along, after.Along);
            Assert.Equal([1, 1], after.Lanes);
            Assert.Equal([1d, 1d], after.Across);
        }
    }

    [Fact]
    public void TheColumnTakesDropsByDefaultButAllOtherOptionsAreOptIn()
    {
        var prefs = new Preferences();
        Assert.True(prefs.SplitsOnDrop);
        Assert.False(prefs.SplitsSideBySide);
        Assert.False(prefs.SplitControls);
        Assert.False(prefs.PaneToolbars);
        prefs.SplitsSideBySide = prefs.SplitControls = prefs.PaneToolbars = true;
        Assert.True(prefs.SplitsInOneLine);
        Assert.False(prefs.PaneToolbarsFor(2));
        prefs.AlwaysShowAddress = prefs.AddressAbovePage = true;
        Assert.False(prefs.PaneToolbarsFor(1));
        Assert.True(prefs.PaneToolbarsFor(2));
        prefs.SplitsOnDrop = false;
        Assert.False(prefs.SplitsInOneLine);
        var saved = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
        Assert.False(saved.SplitsOnDrop);
        Assert.True(saved.SplitsSideBySide && saved.SplitControls && saved.PaneToolbarsFor(3));
        saved.SplitsOnDrop = true;
        saved.Layout = TabLayout.AcrossTop;
        Assert.False(saved.SplitsInOneLine);
        Assert.False(saved.PaneToolbarsFor(2));
    }

    [Theory]
    [InlineData("{\"SplitsOnDrop\":false}", false)]
    [InlineData("{\"tabs.dropOnto\":true,\"SplitsOnDrop\":false}", true)]
    [InlineData("{\"SplitsOnDrop\":true,\"tabs.dropOnto\":false}", false)]
    public void TabDropPreferenceReadsBothKeysAndWritesTheReleaseKey(string json, bool enabled)
    {
        var prefs = JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.Equal(enabled, prefs.SplitsOnDrop);
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(prefs));
        Assert.Equal(enabled, saved.RootElement.GetProperty("tabs.dropOnto").GetBoolean());
        Assert.False(saved.RootElement.TryGetProperty("SplitsOnDrop", out _));
    }

    [Fact]
    public void ChangingPlacesKeepsTheWidthsAndMovesOnlyTheNeighbours()
    {
        var browser = Open(4, out var tabs);
        var a = tabs[0]; var b = tabs[1]; var c = tabs[2];
        Assert.True(browser.Split(a, b));
        Assert.True(browser.Space.SetSplitWidths(browser.Space.Panes, [300, 700]));
        Assert.True(browser.MoveInSplit(a, 1));
        Assert.Equal([b.Id, a.Id], browser.Space.Panes);
        Assert.Equal(.7, browser.Space.PaneShare(b.Id), 6);
        Assert.Equal(.3, browser.Space.PaneShare(a.Id), 6);
        Assert.Equal([b, a, c, tabs[3]], browser.Space.Tabs);
        Assert.False(browser.MoveInSplit(b, -1));
        Assert.False(browser.MoveInSplit(a, 0));
        Assert.Equal(b, browser.Active);
        Assert.True(browser.MoveInSplit(a, -1));
        Assert.True(browser.Split(b, c));
        Assert.True(browser.MoveInSplit(a, 1));
        Assert.Equal([b.Id, a.Id, c.Id], browser.Space.Panes);
        Assert.Equal(1d / 3, browser.Space.PaneShare(b.Id), 6);
        Assert.False(browser.MoveInSplit(c, 1));
        Assert.True(browser.SwapSplit(c));
        Assert.Equal([c.Id, a.Id, b.Id], browser.Space.Panes);
        Assert.Equal([c, a, b, tabs[3]], browser.Space.Tabs);
    }

    [Fact]
    public void TakingOneOutKeepsTheOtherPagesAndClosingOnePreservesThePair()
    {
        var browser = Open(4, out var t);
        foreach (var tab in t.Skip(1)) Assert.True(browser.Split(t[0], tab));
        Assert.True(browser.LeaveSplit(t[1]));
        Assert.Equal([t[0].Id, t[2].Id, t[3].Id], browser.Space.Panes);
        Assert.Contains(t[1], browser.Space.Tabs);
        browser.CloseOne(t[3]);
        Assert.Equal([t[0].Id, t[2].Id], browser.Space.Panes);
        Assert.True(browser.LeaveSplit(t[0]));
        Assert.Empty(browser.Space.Splits);
        Assert.False(browser.LeaveSplit(t[0]));
        Assert.Equal(3, browser.Space.Tabs.Count);
    }

    [Fact]
    public void DividerSharesSurviveAWindowSnapshotAndOmitPrivatePages()
    {
        var browser = Open(4, out var t);
        t[2].Private = t[3].Private = true;
        Assert.True(browser.Split(t[0], t[1]));
        Assert.True(browser.Space.SetSplitWidths(browser.Space.Panes, [7, 3]));
        Assert.True(browser.Split(t[2], t[3]));
        Assert.True(browser.Space.SetSplitWidths(browser.Space.Panes, [8, 2]));
        var saved = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(browser.Space.Snapshot()))!;
        saved.Validate();
        Assert.Single(saved.Splits);
        Assert.Equal(.7, saved.PaneShare(t[0].Id), 6);
        Assert.Equal(.3, saved.PaneShare(t[1].Id), 6);
        Assert.Equal(2, saved.SplitWidths.Count);
        Assert.DoesNotContain(t[2].Id, saved.SplitWidths.Keys);
    }

    [Fact]
    public void OlderSessionsAndInvalidDividerSizesAreSafe()
    {
        var browser = Open(3, out var t);
        var space = browser.Space;
        space.Splits.Add([t[0].Id, t[1].Id]);
        Assert.Equal(.5, space.PaneShare(t[0].Id));
        Assert.False(space.SetSplitWidths(space.Panes, [0, 0]));
        Assert.False(space.SetSplitWidths(space.Panes, [double.NaN, 1]));
        Assert.False(space.SetSplitWidths(space.Panes, [2, 1, 3]));
        Assert.True(space.SetSplitWidths(space.Panes, [1, 99]));
        Assert.Equal(.2, space.PaneShare(t[0].Id), 6);
        Assert.Equal(.8, space.PaneShare(t[1].Id), 6);
        var shares = SplitLayout.Clamp([.01, .01, .28, .70]);
        Assert.Equal(.1, shares[0]);
        Assert.Equal(.1, shares[1]);
        Assert.True(shares[2] > .1 && shares[2] < .28);
        Assert.Equal(1, shares.Sum(), 7);
    }

    [Theory]
    [InlineData(0, 10, SplitSide.Left)]
    [InlineData(99, 30, SplitSide.Left)]
    [InlineData(100, 19, SplitSide.Right)]
    [InlineData(199, 26, SplitSide.Right)]
    [InlineData(200, 19, null)]
    [InlineData(50, 9.99, null)]
    [InlineData(50, 30.01, null)]
    public void OnlyTheMiddleHalfOfTheRowCanMakeASplit(double x, double y, SplitSide? expected) =>
        Assert.Equal(expected, SplitLayout.DropSide(x, y, 200, 40));

    [Fact]
    public void ACarriedTabJoinsBesideTheTargetLeavingItsOldSplitIntact()
    {
        var browser = Open(6, out var t);
        Assert.True(browser.Split(t[0], t[1]));
        Assert.True(browser.Split(t[0], t[2]));
        Assert.True(browser.DropOnTab(t[0], t[4], SplitSide.Left));
        Assert.Equal([t[0].Id, t[4].Id], browser.Space.Panes);
        Assert.Contains(browser.Space.Splits, group => group.SequenceEqual([t[1].Id, t[2].Id]));
        Assert.Equal(t[0], browser.Active);
        Assert.True(browser.DropOnTab(t[5], t[0], SplitSide.Right));
        Assert.Equal([t[0].Id, t[5].Id, t[4].Id], browser.Space.Panes);
        Assert.False(browser.DropOnTab(t[0], t[4], SplitSide.Left));
        Assert.True(browser.DropOnTab(t[3], t[4], SplitSide.Right));
        Assert.False(browser.DropOnTab(t[1], t[3], SplitSide.Right));
        Assert.Equal(2, browser.Space.Splits.Count);
    }

    [Fact]
    public void PrivatePinnedForeignAndDisabledDropsAreRejected()
    {
        var prefs = new Preferences();
        var browser = Open(3, out var t, prefs);
        t[1].Private = true;
        Assert.False(browser.DropOnTab(t[1], t[0], SplitSide.Left));
        t[1].Private = false;
        t[1].Pinned = true;
        Assert.False(browser.DropOnTab(t[1], t[0], SplitSide.Left));
        Assert.False(browser.DropOnTab(t[0], t[1], SplitSide.Left));
        Assert.False(browser.DropOnTab(t[0], new Tab(), SplitSide.Left));
        prefs.SplitsOnDrop = false;
        Assert.False(browser.DropOnTab(t[2], t[0], SplitSide.Right));
        Assert.Empty(browser.Space.Splits);
        Assert.True(browser.Split(t[2], t[0]));
    }

    [Fact]
    public void WholeEdgeDropKeepsTheOldRowAsOneResizedLane()
    {
        var browser = Open(4, out var t);
        Assert.True(browser.PairTabs(t[0], t[1]));
        Assert.True(browser.ResizeSplit([.65, .35]));
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom, whole: true));

        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(SplitAxis.Vertical, shape.Axis);
        Assert.Equal([2, 1], shape.Lanes);
        Assert.Equal([t[0].Id, t[1].Id, t[2].Id], shape.Tabs);
        Assert.Equal([.65, .35, 1], shape.Across);
        Assert.Null(browser.PreviewPaneDrop(t[3], t[2], SplitEdge.Right, whole: true));
        Assert.False(shape.Fits(506, 800));
        Assert.False(shape.Fits(1200, 326));
        Assert.True(shape.Fits(507, 327));

        var geometry = shape.Geometry(1007, 607);
        Assert.Equal(new SplitFrame(0, 0, 650, 300), geometry.Pages[0]);
        Assert.Equal(new SplitFrame(657, 0, 350, 300), geometry.Pages[1]);
        Assert.Equal(new SplitFrame(0, 307, 1007, 300), geometry.Pages[2]);
        Assert.Collection(geometry.Seams,
            seam => Assert.Equal(new SplitSeam(0, 0, true, new(650, 0, 7, 300)), seam),
            seam => Assert.Equal(new SplitSeam(null, 0, false, new(0, 300, 1007, 7)), seam));

        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.True(browser.Space.ShapeFor(browser.Space.Panes).IsRow);
        Assert.Equal(.65, browser.Space.PaneShare(t[0].Id), 8);
    }

    [Fact]
    public void CarryingTwoStackedGroupsMakesAFourPaneGridAndUndoRestoresBothGroups()
    {
        var browser = Open(5, out var t);
        var destination = new TabGroup();
        var original = new TabGroup();
        browser.Space.Groups.AddRange([destination, original]);
        t[0].GroupId = t[1].GroupId = destination.Id;
        t[2].GroupId = t[3].GroupId = original.Id;
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.ResizeSplit([.6, .4]));
        Assert.True(browser.DropOnPane(t[3], t[2], SplitEdge.Bottom));
        Assert.True(browser.ResizeSplit([.35, .65]));
        Assert.True(browser.DropOnPane(t[3], t[0], SplitEdge.Right, carrySplit: true));

        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(SplitAxis.Horizontal, shape.Axis);
        Assert.Equal([2, 2], shape.Lanes);
        Assert.Equal([.6, .4, .35, .65], shape.Across);
        Assert.Equal(t.Take(4).Select(tab => tab.Id), shape.Tabs);
        Assert.All(t.Take(4), tab => Assert.Equal(destination.Id, tab.GroupId));
        Assert.Same(t[3], browser.Active);
        Assert.False(browser.CanAddSplitPane(t[3]));
        Assert.False(browser.DropOnPane(t[4], t[3], SplitEdge.Right, whole: true));

        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Equal(2, browser.Space.Splits.Count);
        Assert.Contains(original, browser.Space.Groups);
        Assert.Equal(original.Id, t[2].GroupId);
        Assert.Equal(.6, browser.Space.ShapeFor(browser.Space.Splits[0]).Along[0], 8);
        Assert.Equal(.35, browser.Space.ShapeFor(browser.Space.Splits[1]).Along[0], 8);

        Assert.True(browser.DropOnPane(t[3], t[0], SplitEdge.Right, carrySplit: true));
        Assert.True(browser.DropOnPane(t[0], t[2], SplitEdge.Bottom));
        Assert.Equal(4, browser.Space.Panes.Count);
        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Equal(shape.Tabs, browser.Space.Panes);

        Assert.True(browser.LeaveSplit(t[0]));
        Assert.Equal([1, 2], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Equal(shape.Across, browser.Space.ShapeFor(browser.Space.Panes).Across);
    }

    [Fact]
    public void EachDividerResizesItsOwnAxisAndTheShapeSurvivesAWorkspaceSnapshot()
    {
        var browser = Open(4, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.DropOnPane(t[2], t[0], SplitEdge.Right, whole: true));
        Assert.True(browser.DropOnPane(t[3], t[2], SplitEdge.Bottom));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        var geometry = shape.Geometry(1007, 707);
        var leftSeam = Assert.Single(geometry.Seams, seam => seam.Lane == 0);
        Assert.False(leftSeam.Upright);
        Assert.True(browser.ResizeSplit(shape.Resize(leftSeam, [400, 300])));
        var resized = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(shape.Along, resized.Along);
        Assert.Equal(shape.Across[2..], resized.Across[2..]);
        Assert.True(browser.UndoSplitSize());
        Assert.Equal(shape.Across, browser.Space.ShapeFor(browser.Space.Panes).Across);

        Assert.True(browser.ResizeSplit(shape.Resize(leftSeam, [400, 300])));
        var clone = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(browser.Space.Snapshot()))!;
        clone.Validate();
        Assert.Equal(resized.Tabs, clone.Panes);
        Assert.Equal(resized.Geometry(1007, 707).Pages, clone.ShapeFor(clone.Panes).Geometry(1007, 707).Pages);

        browser.Select(t[3]);
        browser.CloseOne(t[3], remember: false);
        Assert.Same(t[2], browser.Active);
        Assert.Equal([2, 1], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.True(browser.LeaveSplit(t[2]));
        var vertical = browser.Space.ShapeFor(browser.Space.Splits.Single());
        Assert.Equal(SplitAxis.Vertical, vertical.Axis);
        Assert.Equal(4d / 7, vertical.Along[0], 8);
    }

    [Fact]
    public void PeeksAndLinksCanJoinTheOriginatingLaneEvenWhenAnotherPaneHasFocus()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.Same(t[1], browser.Active);
        Assert.True(browser.PairTabs(t[0], t[2], beside: true));
        Assert.Equal([t[0].Id, t[2].Id, t[1].Id], browser.Space.Panes);
        Assert.Equal([2, 1], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.Same(t[2], browser.Active);
        Assert.True(browser.PairTabs(t[1], t[3], beside: true));
        Assert.Equal([2, 2], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.False(browser.PairTabs(t[0], t[4], beside: true));
        Assert.Contains(t[4], browser.Space.Tabs);
    }

    [Fact]
    public void AnOpenTabFillsABlankPaneWithoutChangingItsGeometry()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.ResizeSplit([.6, .4]));
        Assert.True(browser.DropOnPane(t[2], t[0], SplitEdge.Right, whole: true));
        Assert.True(browser.SplitWithNewTab(t[2]));
        var blank = browser.Active!;
        var before = browser.Space.ShapeFor(browser.Space.Panes);
        t[3].Private = true;
        Assert.False(browser.FillSplitPane(blank, t[3]));
        Assert.False(browser.FillSplitPane(blank, t[0]));
        Assert.True(browser.FillSplitPane(blank, t[4]));
        var after = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(before.Tabs.Select(id => id == blank.Id ? t[4].Id : id), after.Tabs);
        Assert.Equal(before.Geometry(1007, 907).Pages, after.Geometry(1007, 907).Pages);
        Assert.DoesNotContain(blank, browser.Space.Tabs);
        Assert.Same(t[4], browser.Active);
    }

    [Fact]
    public void ReopeningARemovedPaneRestoresTheMixedSplitAndItsDividerShares()
    {
        var browser = Open(4, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.ResizeSplit([.4, .6]));
        Assert.True(browser.DropOnPane(t[2], t[0], SplitEdge.Right, whole: true));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([2, 1], shape.Lanes);

        browser.CloseOne(t[0]);
        Assert.True(browser.Space.ShapeFor(browser.Space.Panes).IsRow);
        Assert.Same(t[0], browser.Reopen());
        var reopened = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(shape.Tabs, reopened.Tabs);
        Assert.Equal(shape.Geometry(1200, 900).Pages, reopened.Geometry(1200, 900).Pages);
    }

    [Fact]
    public void ReorderingASplitRowMovesEveryPageAndKeepsItsShape()
    {
        var browser = Open(4, out var t);
        var group = new TabGroup();
        browser.Space.Groups.Add(group);
        t[3].GroupId = group.Id;
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.ResizeSplit([.4, .6]));
        var initial = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.True(browser.MoveSplitRow(t[1], t[3], after: true));
        Assert.Equal([t[2], t[3], t[0], t[1]], browser.Space.Tabs);
        Assert.Equal(group.Id, t[0].GroupId);
        Assert.Equal(group.Id, t[1].GroupId);
        Assert.Same(initial, browser.Space.ShapeFor(browser.Space.Panes));
        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Null(t[0].GroupId);
        Assert.Null(t[1].GroupId);
    }

    [Fact]
    public void InactiveSplitsRestoreTheirFocusedPaneAndForgetRemovedPrivatePanes()
    {
        var browser = Open(6, out var t);
        Assert.True(browser.PairTabs(t[0], t[1]));
        Assert.True(browser.PairTabs(t[2], t[3]));
        Assert.True(browser.DropOnPane(t[4], t[2], SplitEdge.Bottom));
        browser.Select(t[3]);
        browser.Select(t[5]);
        t[0].LastUsed = t[2].LastUsed = DateTimeOffset.UtcNow.AddDays(1);
        t[3].Private = true;

        var json = JsonSerializer.Serialize(browser.Session.Snapshot());
        var restored = new Browser(JsonSerializer.Deserialize<WindowSession>(json)!, new Preferences());
        restored.Restore();
        Tab Page(int index) => restored.Space.Tabs.Single(tab => tab.Id == t[index].Id);
        Assert.Same(Page(5), restored.Active);
        Assert.Same(Page(1), restored.SplitEntry(Page(0)));
        Assert.Same(Page(2), restored.SplitEntry(Page(2)));
        Assert.DoesNotContain(t[3].Id, restored.Space.SplitFocus);
    }

    [Fact]
    public void MovingASettledPanePartsOnlyThatPaneAndUndoRestoresTheInactiveSplit()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.DropOnPane(t[2], t[0], SplitEdge.Right, whole: true));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        browser.Select(t[1]);
        browser.Select(t[4]);
        var group = new TabGroup();
        browser.Space.Groups.Add(group);
        t[3].GroupId = group.Id;

        Assert.False(browser.MoveSplitRow(t[1], t[0], after: false, separate: true));
        Assert.True(browser.MoveSplitRow(t[1], t[3], after: true, separate: true));
        var remaining = browser.Space.Splits.Single();
        Assert.Equal([t[0].Id, t[2].Id], remaining);
        Assert.Equal([t[0], t[2], t[3], t[1], t[4]], browser.Space.Tabs);
        Assert.Equal(group.Id, t[1].GroupId);
        Assert.Same(t[4], browser.Active);

        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Null(t[1].GroupId);
        Assert.Same(shape, browser.Space.ShapeFor(browser.Space.Splits.Single()));
        Assert.Same(t[1], browser.SplitEntry(t[0]));
    }

    [Fact]
    public void InsertingBelowAndAbovePagesStacksThemWithinTheirColumns()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var pair = SplitShape.Row([a, b]);
        var three = Assert.IsType<SplitShape>(pair.Insert(c, b, SplitEdge.Bottom));
        Assert.False(three.IsRow);
        Assert.Equal(SplitAxis.Horizontal, three.Axis);
        Assert.Equal([1, 2], three.Lanes);
        Assert.Equal([a, b, c], three.Tabs);
        Assert.Equal([.5, .5], three.Along);
        Assert.Equal([1, .5, .5], three.Across);

        var four = Assert.IsType<SplitShape>(three.Insert(d, a, SplitEdge.Top));
        Assert.Equal([2, 2], four.Lanes);
        Assert.Equal([d, a, b, c], four.Tabs);
        Assert.Null(four.Insert(Guid.NewGuid(), a, SplitEdge.Right));
    }

    [Fact]
    public void InsertingBesideAStackedPageMakesANewColumn()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var three = Assert.IsType<SplitShape>(SplitShape.Row([a, b]).Insert(c, b, SplitEdge.Bottom));
        var four = Assert.IsType<SplitShape>(three.Insert(d, c, SplitEdge.Right));
        Assert.Equal([1, 2, 1], four.Lanes);
        Assert.Equal([a, b, c, d], four.Tabs);
        Assert.All(four.Along, share => Assert.Equal(1d / 3, share, 8));
    }

    [Fact]
    public void DroppingBelowASinglePageMakesRowsThatCanGrowInEitherDirection()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom));
        var pair = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(SplitAxis.Vertical, pair.Axis);
        Assert.False(pair.IsRow);
        Assert.Equal([1, 1], pair.Lanes);
        Assert.Equal([t[1].Id, t[2].Id], pair.Tabs);

        var wide = Assert.IsType<SplitShape>(browser.PreviewPaneDrop(t[3], t[2], SplitEdge.Right));
        Assert.Equal(SplitAxis.Vertical, wide.Axis);
        Assert.Equal([1, 2], wide.Lanes);
        Assert.Equal([t[1].Id, t[2].Id, t[3].Id], wide.Tabs);

        Assert.True(browser.DropOnPane(t[3], t[1], SplitEdge.Top));
        var three = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal(SplitAxis.Vertical, three.Axis);
        Assert.Equal([1, 1, 1], three.Lanes);
        Assert.Equal([t[3].Id, t[1].Id, t[2].Id], three.Tabs);
    }

    [Fact]
    public void RemovingFromAStackRedistributesOnlyThatStacksShares()
    {
        var browser = Open(4, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Right));
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom));
        Assert.True(browser.DropOnPane(t[3], t[2], SplitEdge.Bottom));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([1, 3], shape.Lanes);
        Assert.True(browser.ResizeSplit(shape with { Along = [.6, .4], Across = [1, .5, .3, .2] }));
        Assert.True(browser.LeaveSplit(t[2]));

        var rest = browser.Space.ShapeFor(Assert.Single(browser.Space.Splits));
        Assert.Equal([t[0].Id, t[1].Id, t[3].Id], rest.Tabs);
        Assert.Equal([1, 2], rest.Lanes);
        Assert.Equal([.6, .4], rest.Along);
        Assert.Equal(.5 / .7, rest.Across[1], 8);
        Assert.Equal(.2 / .7, rest.Across[2], 8);
    }

    [Fact]
    public void RemovingFromOneStackPreservesTheExactSharesOfUntouchedDividers()
    {
        var browser = Open(4, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Bottom));
        Assert.True(browser.DropOnPane(t[2], t[0], SplitEdge.Right, whole: true));
        Assert.True(browser.DropOnPane(t[3], t[2], SplitEdge.Bottom));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.True(browser.ResizeSplit(shape with { Along = [.85, .15], Across = [.1, .9, .4, .6] }));

        browser.CloseOne(t[3]);
        var rest = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([2, 1], rest.Lanes);
        Assert.Equal([.85, .15], rest.Along);
        Assert.Equal([.1, .9, 1], rest.Across);

        Assert.NotNull(browser.Reopen());
        var reopened = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([.85, .15], reopened.Along);
        Assert.Equal([.1, .9, .4, .6], reopened.Across);
    }

    [Fact]
    public void EvenOutAndSwapKeepTheLanesAndTheirPagesInOrder()
    {
        var browser = Open(3, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Right));
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.True(browser.ResizeSplit(shape with { Along = [.7, .3], Across = [1, .75, .25] }));

        Assert.True(browser.ResizeSplit(browser.Space.ShapeFor(browser.Space.Panes).EvenOut()));
        var even = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([.5, .5], even.Along);
        Assert.Equal([1, .5, .5], even.Across);

        Assert.True(browser.SwapSplit(t[0]));
        var reversed = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.Equal([2, 1], reversed.Lanes);
        Assert.Equal(t.Reverse().Select(tab => tab.Id), reversed.Tabs);
        Assert.Equal([.5, .5, 1], reversed.Across);
        Assert.Equal(t.Reverse(), browser.Space.Tabs);
    }

    [Fact]
    public void LeavingTheOnlyOtherColumnKeepsTheStackAsAColumnOfRows()
    {
        var browser = Open(3, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Right));
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom));
        var shape = browser.Space.ShapeFor(browser.Space.Panes);
        Assert.True(browser.ResizeSplit(shape with { Along = [.7, .3], Across = [1, .75, .25] }));

        Assert.True(browser.LeaveSplit(t[0]));
        var stack = browser.Space.ShapeFor(Assert.Single(browser.Space.Splits));
        Assert.Equal(SplitAxis.Vertical, stack.Axis);
        Assert.Equal([1, 1], stack.Lanes);
        Assert.Equal([t[1].Id, t[2].Id], stack.Tabs);
        Assert.Equal([.75, .25], stack.Along);
        Assert.Equal([1, 1], stack.Across);
    }

    [Fact]
    public void SavedLaneCountsThatDoNotAddUpFallBackToARow()
    {
        var browser = Open(3, out var t);
        var ids = t.Select(tab => tab.Id).ToArray();
        browser.Space.Splits.Add([.. ids]);
        browser.Space.SplitShapes.Add(new(ids, SplitAxis.Horizontal, [2, 2], [.5, .5], [1, .5, .5]));

        var space = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(browser.Space))!;
        space.Validate();
        var shape = space.ShapeFor(Assert.Single(space.Splits));
        Assert.Empty(space.SplitShapes);
        Assert.True(shape.IsRow);
        Assert.Equal(ids, shape.Tabs);
        Assert.Equal([1, 1, 1], shape.Lanes);
    }

    [Fact]
    public void ARowClampsPagesToTheMinimumWidthAndUsesUprightSeams()
    {
        var shape = SplitShape.Row([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()], [.5, .25, .25]);
        var layout = shape.Geometry(1000, 600, gutter: 7, leastWidth: 250, leastHeight: 160);
        Assert.Equal([new(0, 0, 486, 600), new(493, 0, 250, 600), new(750, 0, 250, 600)], layout.Pages);
        Assert.Equal(2, layout.Seams.Length);
        Assert.All(layout.Seams, seam => Assert.True(seam.Upright));
    }

    [Fact]
    public void OneBesideTwoStackedUsesOneFullHeightSeamAndOneWithinTheStack()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var shape = Assert.IsType<SplitShape>(SplitShape.Row([a, b]).Insert(c, b, SplitEdge.Bottom));
        var layout = shape.Geometry(1000, 600, gutter: 10);
        Assert.Equal([new(0, 0, 495, 600), new(505, 0, 495, 295), new(505, 305, 495, 295)], layout.Pages);
        Assert.Equal(new SplitSeam(null, 0, true, new(495, 0, 10, 600)), Assert.Single(layout.Seams, seam => seam.Upright));
        Assert.Equal(new SplitSeam(1, 0, false, new(505, 295, 495, 10)), Assert.Single(layout.Seams, seam => !seam.Upright));
    }

    [Fact]
    public void FourPanesInTwoRowsFillTheStageInReadingOrder()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var shape = Assert.IsType<SplitShape>(SplitShape.Combine(SplitShape.Row(ids[..2]), SplitShape.Row(ids[2..]), SplitEdge.Bottom));
        Assert.Equal([2, 2], shape.Lanes);
        var layout = shape.Geometry(1000, 600, gutter: 0);
        Assert.Equal([new(0, 0, 500, 300), new(500, 0, 500, 300), new(0, 300, 500, 300), new(500, 300, 500, 300)], layout.Pages);
        Assert.Equal(3, layout.Seams.Length);
    }

    [Fact]
    public void StackedPagesUseTheirMinimumHeightWhileThereIsRoom()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var shape = Assert.IsType<SplitShape>(SplitShape.Row([a, b]).Insert(c, b, SplitEdge.Bottom)) with
        {
            Across = [1, .9, .1]
        };
        var layout = shape.Geometry(1000, 600, gutter: 0);
        Assert.Equal(440, layout.Pages[1].Height, 8);
        Assert.Equal(160, layout.Pages[2].Height, 8);
        Assert.True(shape.Fits(1000, 600));
        Assert.False(shape.Fits(1000, 300));
    }

    [Fact]
    public void DroppingAboveAndBelowExistingPanesKeepsFourPagesTogetherInReadingOrder()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Right));
        Assert.True(browser.DropOnPane(t[3], t[2], SplitEdge.Bottom));
        Assert.Equal([1, 2], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.Equal(t[1..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Same(t[3], browser.Active);

        Assert.True(browser.DropOnPane(t[4], t[1], SplitEdge.Top));
        Assert.Equal([2, 2], browser.Space.ShapeFor(browser.Space.Panes).Lanes);
        Assert.Equal([t[4].Id, t[1].Id, t[2].Id, t[3].Id], Assert.Single(browser.Space.Splits));
        Assert.Equal([t[0], t[4], t[1], t[2], t[3]], browser.Space.Tabs);
    }

    [Fact]
    public void StackedGeometryIsSavedAndRowsUseTheLegacyWidthMap()
    {
        var browser = Open(3, out var t);
        Assert.True(browser.DropOnPane(t[1], t[0], SplitEdge.Right));
        var row = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(browser.Space.Snapshot()))!;
        Assert.Equal(2, row.SplitWidths.Count);
        Assert.Empty(row.SplitShapes);

        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Bottom));
        var saved = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(browser.Space.Snapshot()))!;
        Assert.Empty(saved.SplitWidths);
        Assert.Equal([1, 2], Assert.Single(saved.SplitShapes).Lanes);
        Assert.Equal([1, .5, .5], saved.SplitShapes[0].Across);
        saved.Validate();
        Assert.Equal([1, 2], saved.ShapeFor(Assert.Single(saved.Splits)).Lanes);
    }

    [Fact]
    public void WholeEdgeInsertionTakesALaneAndCanTurnAFlatSplitAcrossTheStage()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var pair = SplitShape.Row([a, b], [.6, .4]);
        var row = Assert.IsType<SplitShape>(pair.Insert(c, b, SplitEdge.Left, whole: true));
        Assert.Equal([c, a, b], row.Tabs);
        Assert.True(row.IsRow);
        Assert.All(row.Along, share => Assert.Equal(1d / 3, share, 8));

        var column = Assert.IsType<SplitShape>(SplitShape.Row([a]).Insert(b, a, SplitEdge.Bottom));
        var wider = Assert.IsType<SplitShape>(column.Insert(c, b, SplitEdge.Left, whole: true));
        Assert.Equal([c, a, b], wider.Tabs);
        Assert.Equal(SplitAxis.Horizontal, wider.Axis);
        Assert.Equal([1, 2], wider.Lanes);
        Assert.True(wider.TakesWhole(SplitEdge.Left));
        Assert.True(wider.TakesWhole(SplitEdge.Right));
        Assert.False(wider.TakesWhole(SplitEdge.Top));
        Assert.False(wider.TakesWhole(SplitEdge.Bottom));
        var full = Assert.IsType<SplitShape>(wider.Insert(Guid.NewGuid(), b, SplitEdge.Right, whole: true));
        Assert.All(Enum.GetValues<SplitEdge>(), edge => Assert.False(full.TakesWhole(edge)));
    }

    [Fact]
    public void CarryingAWholeSplitKeepsItsPagesTogetherAndRejectsImpossibleCombinations()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var row = Assert.IsType<SplitShape>(SplitShape.Combine(SplitShape.Row([a, b]), SplitShape.Row([c, d]), SplitEdge.Right));
        Assert.True(row.IsRow);
        Assert.Equal([a, b, c, d], row.Tabs);

        var three = Assert.IsType<SplitShape>(SplitShape.Combine(SplitShape.Row([a]), SplitShape.Row([b, c]), SplitEdge.Bottom));
        Assert.Equal(SplitAxis.Vertical, three.Axis);
        Assert.Equal([1, 2], three.Lanes);
        Assert.Equal([a, b, c], three.Tabs);
        Assert.Null(SplitShape.Combine(SplitShape.Row([a, b]), SplitShape.Row([b, d]), SplitEdge.Left));
        Assert.Null(SplitShape.Combine(SplitShape.Row([a, b, c]), SplitShape.Row([d, Guid.NewGuid()]), SplitEdge.Left));
        Assert.Null(SplitShape.Combine(three, SplitShape.Row([d]), SplitEdge.Left));
    }

    [Fact]
    public void ACarriedPairCanGoOnEverySideOfASinglePageAndMovesBothMembers()
    {
        var browser = Open(5, out var t);
        Assert.True(browser.DropOnPane(t[2], t[1], SplitEdge.Right));
        foreach (var edge in Enum.GetValues<SplitEdge>())
            Assert.NotNull(browser.PreviewPaneDrop(t[2], t[3], edge, carrySplit: true));
        Assert.True(browser.DropOnPane(t[2], t[3], SplitEdge.Left, carrySplit: true));

        Assert.Equal(t[1..4].Select(tab => tab.Id), Assert.Single(browser.Space.Splits));
        Assert.Equal(t[1..4].Select(tab => tab.Id), browser.Space.Panes);
        Assert.True(browser.Space.ShapeFor(browser.Space.Panes).IsRow);
        Assert.Equal(t, browser.Space.Tabs);
    }

    [Fact]
    public void PairingPickedTabsUndoesTheirMoveInOneStep()
    {
        var browser = Open(5, out var t);
        browser.ExtendSelection(t[3], range: false);
        Assert.True(browser.SplitSelection());
        Assert.Single(browser.Space.Splits);
        Assert.True(browser.CanUndoSplitEdit);

        Assert.Empty(browser.UndoSplitEdit()!);
        Assert.Empty(browser.Space.Splits);
        Assert.Equal(t, browser.Space.Tabs);
        Assert.Same(t[0], browser.Active);
        Assert.False(browser.CanUndoSplitEdit);
    }

    [Fact]
    public void UndoEvenOutRestoresThePriorDividerShares()
    {
        var browser = Open(2, out var t);
        Assert.True(browser.PairTabs(t[0], t[1]));
        Assert.True(browser.ResizeSplit([.7, .3]));
        Assert.True(browser.ResizeSplit(browser.Space.ShapeFor(browser.Space.Panes).EvenOut()));
        Assert.Equal([.5, .5], browser.Space.ShapeFor(browser.Space.Panes).Along);
        Assert.True(browser.CanUndoSplitSize);

        Assert.True(browser.UndoSplitSize());
        Assert.Single(browser.Space.Splits);
        Assert.Equal(.7, browser.Space.PaneShare(t[0].Id), 8);
        Assert.Equal(.3, browser.Space.PaneShare(t[1].Id), 8);
    }

    [Theory]
    [InlineData(20, 300, SplitEdge.Left)]
    [InlineData(990, 300, SplitEdge.Right)]
    [InlineData(500, 35, SplitEdge.Top)]
    [InlineData(500, 585, SplitEdge.Bottom)]
    [InlineData(500, 300, null)]
    public void TheStageChoosesTheNearestAllowedEdgeAndLeavesItsCenterFree(double x, double y, SplitEdge? edge) =>
        Assert.Equal(edge, SplitLayout.DropEdge(new(0, 0, 1000, 600), x, y));

    [Fact]
    public void AShownEdgeHasSlackAndForbiddenEdgesStayOutOfTheDropZone()
    {
        var frame = new SplitFrame(0, 0, 1000, 600);
        Assert.Null(SplitLayout.DropEdge(frame, 410, 300));
        Assert.Equal(SplitEdge.Left, SplitLayout.DropEdge(frame, 410, 300, SplitEdge.Left));
        Assert.Null(SplitLayout.DropEdge(frame, 500, 4, allowed: SplitShape.IsAcross));
    }

    [Fact]
    public void TheStageChoosesTheClosestNormalisedEdgeAtACorner()
    {
        var frame = new SplitFrame(0, 0, 1000, 800);
        Assert.Equal(SplitEdge.Left, SplitLayout.DropEdge(frame, 10, 10));
        Assert.Equal(SplitEdge.Top, SplitLayout.DropEdge(frame, 300, 5));
        Assert.Null(SplitLayout.DropEdge(frame, 500, 154));
        Assert.Equal(SplitEdge.Top, SplitLayout.DropEdge(frame, 500, 154, shown: SplitEdge.Top));
    }
}
