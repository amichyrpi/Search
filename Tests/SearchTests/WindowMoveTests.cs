using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class WindowMoveTests
{
    [Fact]
    public void ASelectionMustBeEligibleAsAWhole()
    {
        var plain = new Tab();
        var hidden = new Tab { Private = true };
        var pin = new Tab { Pinned = true };
        var source = Window(new Workspace { Tabs = [plain, hidden, pin] });
        var destination = Window(new Workspace { SeparateSignIns = true });
        var privateWindow = Window(new Workspace(), privateWindow: true);
        Assert.True(source.CanMoveToWindow([plain, hidden], destination));
        Assert.True(source.CanMoveToWindow([hidden], privateWindow));
        Assert.False(source.CanMoveToWindow([plain, hidden], privateWindow));
        Assert.False(source.CanMoveToWindow([plain, pin], destination));
        Assert.False(source.CanMoveToWindow([plain, plain], destination));
        Assert.False(source.CanMoveToWindow([plain], source));
        Assert.False(source.CanMoveToWindow([plain], Window(new Workspace { Profile = "Work" })));
        Assert.False(source.CanMoveToWindow([new Tab()], destination));
        source.Session.PrivateWindow = true;
        Assert.False(source.CanMoveToWindow([hidden], destination));
    }

    [Fact]
    public void PlaceIncomingTabsAfterPinsAndNeverBetweenSplitPanes()
    {
        var first = new Tab();
        var last = new Tab();
        var destination = Window(new Workspace
        {
            Tabs = [new Tab { Pinned = true }, first, last, new Tab()], ActiveId = first.Id,
            Splits = [[first.Id, last.Id]]
        });
        Assert.Equal(3, destination.WindowArrivalSlot());
        Assert.Equal(1, Window(destination.Space, placement: NewTabPlacement.Top).WindowArrivalSlot());
        Assert.Equal(4, Window(destination.Space, placement: NewTabPlacement.End).WindowArrivalSlot());
    }

    private static Browser Window(Workspace space, bool privateWindow = false,
        NewTabPlacement placement = NewTabPlacement.BesideCurrent) =>
        new(new WindowSession { Spaces = [space], SpaceId = space.Id, PrivateWindow = privateWindow },
            new Preferences { NewTabPosition = placement });
}
