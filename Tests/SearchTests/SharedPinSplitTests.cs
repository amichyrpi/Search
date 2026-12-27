using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SharedPinSplitTests
{
    private static Browser Open(Library library, Workspace[] spaces, bool sameTab = false)
    {
        var browser = new Browser(new WindowSession { SpaceId = spaces[0].Id, Spaces = spaces.ToList() },
            new Preferences { UsesSpaces = true, PinsSameTab = sameTab }, _ => library);
        browser.Restore(resetPins: false);
        return browser;
    }

    private static Tab[] Split(Browser browser, int count = 2)
    {
        var tabs = Enumerable.Range(1, count).Select(i => browser.Open($"https://example.test/page-{i}")).ToArray();
        foreach (var pane in tabs.Skip(1))
            Assert.True(browser.Split(tabs[0], pane));
        Assert.True(browser.SetPins([tabs[0]], pinned: true));
        return tabs;
    }

    private static SplitShape Shape(Workspace space) => space.ShapeFor(Assert.Single(space.Splits));
    private static Guid?[] Order(Workspace space) => Assert.Single(space.Splits)
        .Select(id => space.Tabs.Single(tab => tab.Id == id).SharedPinId).ToArray();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void SharingEitherPageKeepsTheWholeSplitInEverySpaceOfTheProfile(int page)
    {
        var definitions = new Library();
        var first = new Workspace();
        var parked = new Workspace { SeparateSignIns = true };
        var otherProfile = new Workspace { Profile = "Work" };
        var unrelated = new Library();
        var browser = new Browser(new WindowSession { SpaceId = first.Id, Spaces = [first, parked, otherProfile] },
            new Preferences { UsesSpaces = true }, profile => profile == "Work" ? unrelated : definitions);
        browser.Restore();
        var tabs = Split(browser);
        tabs[1].PinLetter = "R";
        Assert.True(browser.ResizeSplit([.75, .25]));
        var existingLocal = new Tab { Pinned = true, Url = "https://example.test/local" };
        parked.Tabs.Add(existingLocal);

        Assert.True(browser.SharePinnedSplit(tabs[page]));
        Assert.Equal(definitions.SharedPins.Select(pin => pin.Id), Order(first));
        Assert.Equal(Order(first), Order(parked));
        Assert.Equal([.75, .25], Shape(parked).Along);
        Assert.Equal(existingLocal, parked.Tabs[2]);
        Assert.Equal("R", parked.Tabs[1].PinLetter);
        Assert.All(parked.Tabs.Take(2), tab => Assert.True(tab.Waiting));
        Assert.DoesNotContain(parked.Tabs, tabs.Contains);
        Assert.Empty(otherProfile.Splits);
        Assert.Empty(unrelated.SharedPins);
        Assert.Same(tabs[1], first.Active);
        Assert.NotEqual(first.ActiveId, parked.ActiveId);
    }

    [Fact]
    public void StackedSplitReachesASecondWindowAndKeepsItsOwnPageFocused()
    {
        var definitions = new Library();
        var first = Open(definitions, [new Workspace()]);
        var second = Open(definitions, [new Workspace()]);
        first.SharedPinsChanged += (_, space, returning) => second.ReconcileSharedPins(space, returning);
        var left = first.Open("https://example.test/left");
        var top = first.Open("https://example.test/top");
        var bottom = first.Open("https://example.test/bottom");
        Assert.True(first.PairTabs(left, top));
        Assert.True(first.DropOnPane(bottom, top, SplitEdge.Bottom));
        Assert.True(first.SetPins([bottom], pinned: true));
        var before = Shape(first.Space) with { Along = [.625, .375], Across = [1, .75, .25] };
        Assert.True(first.ResizeSplit(before));
        Assert.True(first.SharePinnedSplit(bottom));
        var remoteFirst = second.SharedPage(definitions.SharedPins[0])!;
        var remoteSecond = second.SharedPage(definitions.SharedPins[1])!;
        second.Select(remoteSecond);
        second.Open("https://example.test/other");
        Assert.Same(remoteSecond, second.SplitEntry(remoteFirst));
        Assert.Equal(before.Lanes, Shape(second.Space).Lanes);
        Assert.Equal(before.Across, Shape(second.Space).Across);
        Assert.True(first.ResizeSplit(before with { Along = [.4, .6], Across = [1, .3, .7] }));
        Assert.Equal([.4, .6], Shape(second.Space).Along);
        Assert.Equal([1, .3, .7], Shape(second.Space).Across);
        Assert.Same(remoteSecond, second.SplitEntry(remoteFirst));
        Assert.True(first.UndoSplitSize());
        Assert.Equal(before.Along, Shape(second.Space).Along);
        Assert.Equal(before.Across, Shape(second.Space).Across);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnpinAndKeepHereBothLeaveTheWholeSplitHere(bool keepHere)
    {
        var definitions = new Library();
        var remote = new Workspace();
        var browser = Open(definitions, [new Workspace(), remote]);
        var ownPin = browser.Open("https://example.test/local");
        Assert.True(browser.SetPins([ownPin], pinned: true));
        var tabs = Split(browser);
        Assert.True(browser.SharePinnedSplit(tabs[1]));
        browser.SwitchSpace(remote);
        var remotePane = browser.SharedPage(definitions.SharedPins[0])!;
        browser.Select(remotePane);
        browser.SwitchSpace(browser.Session.Spaces[0]);
        Assert.True(browser.ResizeSplit([.35, .65]));
        Assert.True(browser.TakeSharedPinOut(definitions.SharedPins[1], keepHere));

        Assert.Empty(definitions.SharedPins);
        Assert.Null(definitions.SharedSplits);
        Assert.All(tabs, tab => Assert.Equal(keepHere, tab.Pinned));
        Assert.All(tabs, tab => Assert.Null(tab.SharedPinId));
        Assert.Equal(tabs.Select(tab => tab.Id), Shape(browser.Space).Tabs);
        Assert.Equal([.35, .65], Shape(browser.Space).Along);
        Assert.Equal(keepHere, browser.Space.Tabs.IndexOf(tabs[0]) < browser.Space.Tabs.IndexOf(ownPin));
        Assert.DoesNotContain(remotePane, remote.Tabs);
        Assert.Empty(remote.Splits);
        Assert.Equal(Address.Blank, remote.Active?.Url);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RemovingAPaneAndSeparatingUpdateParkedAndRestoredRows(int index)
    {
        var definitions = new Library();
        var remote = new Workspace();
        var browser = Open(definitions, [new Workspace(), remote]);
        var tabs = Split(browser, 3);
        Assert.True(browser.ResizeSplit([.46, .33, .21]));
        Assert.True(browser.SharePinnedSplit(tabs[index]));
        var surviving = definitions.SharedPins.Where(pin => pin.Id != tabs[index].SharedPinId).ToArray();
        Assert.True(browser.LeaveSplit(tabs[index]));
        Assert.Equal(surviving.Select(pin => pin.Id), Order(remote));
        Assert.Equal(surviving.Select(pin => pin.Id), Order(browser.Space));
        Assert.Equal(3, definitions.SharedPins.Count);
        if (index == 1) Assert.Equal([surviving[0].Id, surviving[1].Id, tabs[index].SharedPinId],
            definitions.SharedPins.Select(pin => pin.Id));
        var restored = Open(JsonSerializer.Deserialize<Library>(JsonSerializer.Serialize(definitions))!, [new Workspace()]);
        Assert.Equal(surviving.Select(pin => pin.Id), Order(restored.Space));

        Assert.True(browser.SeparateSplit(tabs[2]));
        Assert.Empty(remote.Splits);
        Assert.Equal(3, remote.Tabs.Count(tab => tab.IsPin));
        Assert.Empty(Open(definitions, [new Workspace()]).Space.Splits);
        Assert.NotNull(browser.UndoSplitEdit());
        Assert.Equal(surviving.Select(pin => pin.Id), Order(remote));
    }

    [Fact]
    public void RelaunchAndSpaceChangesKeepExactFourPaneGeometryWithDuplicateAddresses()
    {
        var definitions = new Library();
        var remote = new Workspace();
        var browser = Open(definitions, [new Workspace(), remote]);
        var tabs = Split(browser, 4);
        tabs[1].PinHome = tabs[0].PinHome;
        Assert.True(browser.ResizeSplit([.427, .284, .166, .123]));
        Assert.True(browser.SharePinnedSplit(tabs[3]));
        var written = JsonSerializer.Serialize(definitions);
        var loaded = JsonSerializer.Deserialize<Library>(written)!;
        var session = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(browser.Session.Snapshot()))!;
        var restored = new Browser(session, new Preferences { UsesSpaces = true }, _ => loaded);
        restored.Restore();

        var ids = loaded.SharedPins.Select(pin => pin.Id).ToArray();
        Assert.Equal(4, ids.Distinct().Count());
        Assert.Equal(loaded.SharedPins[0].Url, loaded.SharedPins[1].Url);
        Assert.Equal(ids, Order(restored.Space));
        Assert.Equal(Shape(browser.Space).Along, Shape(restored.Space).Along);
        restored.SwitchSpace(session.Spaces[1]);
        Assert.Equal(ids, Order(restored.Space));
        Assert.Equal(Shape(browser.Space).Along, Shape(restored.Space).Along);
        Assert.Equal(written, JsonSerializer.Serialize(loaded));
    }

    [Fact]
    public void SameTabCanCarryTheLiveSplitWhileASeparateStoreKeepsItsOwnPages()
    {
        var definitions = new Library();
        var first = new Workspace();
        var sameStore = new Workspace();
        var separate = new Workspace { SeparateSignIns = true };
        var browser = Open(definitions, [first, sameStore, separate], sameTab: true);
        var tabs = Split(browser);
        foreach (var tab in tabs) tab.Waiting = false;
        Assert.True(browser.ResizeSplit([.63, .37]));
        Assert.True(browser.SharePinnedSplit(tabs[0]));
        browser.SwitchSpace(sameStore);
        Assert.Equal(tabs.Select(tab => tab.Id), Shape(sameStore).Tabs);
        Assert.Equal([.63, .37], Shape(sameStore).Along);
        Assert.DoesNotContain(first.Tabs, tabs.Contains);
        browser.SwitchSpace(separate);
        Assert.DoesNotContain(separate.Tabs, tabs.Contains);
        Assert.Equal([.63, .37], Shape(separate).Along);
    }

    [Fact]
    public void ABlockedPaneNeverLeavesHalfTheSplitShared()
    {
        var definitions = new Library();
        var browser = Open(definitions, [new Workspace()]);
        var tabs = Split(browser);
        tabs[1].PinHome = "ftp://example.test/unsupported";
        Assert.False(browser.SharePinnedSplit(tabs[0]));
        Assert.Empty(definitions.SharedPins);
        Assert.All(tabs, tab => Assert.True(tab.Pinned));
        Assert.Equal(tabs.Select(tab => tab.Id), Shape(browser.Space).Tabs);
    }

    [Fact]
    public void ASettingsPaneCanBeSharedAndKeepsItsPlaceOnDisk()
    {
        var definitions = new Library();
        var browser = Open(definitions, [new Workspace()]);
        var tabs = Split(browser);
        tabs[1].Url = tabs[1].PinHome = Address.Settings;
        Assert.True(browser.SharePinnedSplit(tabs[0]));
        var saved = browser.Session.Snapshot();
        Assert.Equal(Address.Settings, saved.Spaces[0].Active?.Url);
        var newWindow = Open(definitions, [new Workspace()]);
        Assert.Equal(Address.Settings, newWindow.SharedPage(definitions.SharedPins[1])?.Url);
        Assert.Equal([tabs[0].SharedPinId, tabs[1].SharedPinId], Order(newWindow.Space));
    }

    [Fact]
    public void FolderSyncKeepsTheLocalSplitAndSendsOnlyItsPinDefinitions()
    {
        var definitions = new Library();
        var browser = Open(definitions, [new Workspace()]);
        var tabs = Split(browser);
        tabs[1].PinHome = tabs[0].PinHome;
        Assert.True(browser.SharePinnedSplit(tabs[0]));
        var shape = Assert.Single(definitions.SharedSplits!);
        var wire = SyncItems.ProfileItems([browser.Space], "Default", definitions, new Dictionary<string, string>());
        var baseline = wire.ToDictionary(item => item.Key, item => new SyncEntry(item.Value, 1, "peer"));
        var remote = new Library();
        Assert.True(SyncItems.ApplySharedPins(remote, wire, baseline));
        Assert.Equal(2, remote.SharedPins.Count);
        Assert.Null(remote.SharedSplits);

        var pinKey = "pin:shared:" + shape.Tabs[0].ToString("D").ToUpperInvariant();
        wire[pinKey] = wire[pinKey].Replace("page-1", "renamed", StringComparison.Ordinal);
        baseline[pinKey] = new SyncEntry(wire[pinKey], 2, "peer");
        Assert.True(SyncItems.ApplySharedPins(definitions, wire, baseline));
        Assert.Same(shape, Assert.Single(definitions.SharedSplits!));
        Assert.Equal(shape.Tabs, definitions.SharedPins.Select(pin => pin.Id!.Value));
        Assert.True(browser.ReconcileSharedPins());
        Assert.Equal("https://example.test/renamed", tabs[0].SharedPinUrl);
        Assert.Equal("https://example.test/page-1", tabs[0].Url);
    }
}
