using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class GroupWindowTests
{
    [Fact]
    public void SmallGroupsAndTallWindowsKeepAllRows()
    {
        Assert.True(GroupWindow.Needed(3000, 500));
        Assert.False(GroupWindow.Needed(3000, 900));
        var rows = new GroupWindow([30, 58, 30], 100, 2, []);
        Assert.Equal(new GroupWindow.Slot[] { new(0, 0), new(1, 0), new(2, 0) }, rows.Slots);
    }

    [Fact]
    public void PartiallyVisibleSplitsAndSeparateActiveBandReserveTheirPlaces()
    {
        var rows = new GroupWindow([30, 58, 30, 30, 58, 30], 100, 2, [new(180, 191), new(270, 300)]);
        Assert.Equal(new GroupWindow.Slot[] { new(1, 30), new(2, 0), new(4, 30) }, rows.Slots);
        Assert.Equal(30, rows.Bottom(2, false));
    }

    [Fact]
    public void AnOffscreenGroupReservesSpaceOnceEvenWhenShowingAnInsertion()
    {
        var rows = new GroupWindow([30, 58, 30], 100, 2, [new(0, 90)]);
        Assert.Empty(rows.Slots);
        Assert.Equal(116, rows.Bottom(2, false));
        Assert.Equal(118, rows.Trailing);
        Assert.Equal(0, rows.Bottom(2, true));
    }

    [Fact]
    public void OverlapDoesNotDuplicateRowsAndDragKeepsItsIndex()
    {
        var rows = new GroupWindow(Enumerable.Repeat(30d, 100).ToArray(), 0, 2,
            [new(125, 172), new(152, 205)], held: 90);
        Assert.Equal(new GroupWindow.Slot[] { new(4, 120), new(5, 0), new(6, 0), new(90, 2490) }, rows.Slots);
        Assert.Equal(270, rows.Bottom(2, false));
    }

    [Fact]
    public void ColumnReversalsKeepTheSameRowsAndJumpsReleaseDistantRows()
    {
        var window = GroupWindow.DrawingWindow(8, null);
        for (int top = 9; top <= 14; top++) window = GroupWindow.DrawingWindow(top, window);
        Assert.Equal(new GroupWindow.Range(7, 22), window);
        for (int top = 14; top >= 8; top--) Assert.Equal(window, GroupWindow.DrawingWindow(top, window));
        Assert.Equal(new GroupWindow.Range(8, 23), GroupWindow.DrawingWindow(15, window));
        Assert.Equal(new GroupWindow.Range(6, 21), GroupWindow.DrawingWindow(7, window));
        Assert.Equal(new GroupWindow.Range(89, 98), GroupWindow.DrawingWindow(90, window));
        foreach (var top in Enumerable.Range(-2, 123).Concat(Enumerable.Range(0, 121).Reverse()).Concat([30, 31, 30, 70, 3, 2]))
        {
            window = GroupWindow.DrawingWindow(top, window);
            Assert.True(window.Start <= top - 1 && window.End > top + 7);
            Assert.InRange(window.End - window.Start, 9, 15);
        }
    }
}
