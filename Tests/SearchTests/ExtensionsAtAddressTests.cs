using Search.Core;
using System.Text.Json;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionsAtAddressTests
{
    [Fact]
    public void MovingThePuzzleToTheTopIsOptInAndSurvivesRestartIndependentlyOfPins()
    {
        Assert.False(Preferences.FreshInstall().ExtensionsAtTop);
        var prefs = JsonSerializer.Deserialize<Preferences>("{}")!;
        Assert.False(prefs.ExtensionsAtTop);
        foreach (var on in new[] { true, false })
        {
            prefs.ExtensionsAtTop = on;
            prefs.ExtensionsAtAddress = !on;
            prefs = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
            Assert.Equal(on, prefs.ExtensionsAtTop);
            Assert.Equal(!on, prefs.ExtensionsAtAddress);
        }
    }

    [Theory]
    [InlineData(156, 0)]
    [InlineData(220, 2)]
    [InlineData(300, 5)]
    public void PinsFitBesideTheAddress(double width, int expected) => Assert.Equal(expected, ExtensionsAtAddress.Beside(width));

    [Theory]
    [InlineData(156, 3)]
    [InlineData(260, 5)]
    [InlineData(600, 5)]
    public void RowsHaveAtMostFiveCellsAtLeastFortyPointsWide(double width, int columns)
    {
        var cells = ExtensionsAtAddress.Cells(10, width);
        Assert.Equal(columns, cells.Count(cell => cell.Y == 0));
        Assert.All(cells, cell => Assert.True(cell.Width >= ExtensionsAtAddress.Narrowest));
    }

    [Fact]
    public void BalancedRowsFillTheColumn()
    {
        const int width = 156;
        var rows = ExtensionsAtAddress.Cells(7, width).GroupBy(cell => cell.Y).ToArray();
        Assert.Equal([3, 2, 2], rows.Select(row => row.Count()));
        Assert.All(rows, row =>
        {
            Assert.Equal(0, row.First().X);
            Assert.Equal(width, row.Last().Right, 2);
        });
        Assert.Equal((width - ExtensionsAtAddress.Gap) / 2, rows[1].First().Width, 2);
        Assert.Equal(ExtensionsAtAddress.Height + ExtensionsAtAddress.Gap, rows[1].Key);
        Assert.Empty(ExtensionsAtAddress.Cells(0, 240));
    }

    [Fact]
    public void IconsStackVerticallyAndDragDownToTheNextCell()
    {
        var cells = ExtensionSlot.Cells(3, perRow: 1);
        Assert.Equal([0, 0, 0], cells.Select(cell => cell.X));
        Assert.Equal([0, ExtensionSlot.Step, 2 * ExtensionSlot.Step], cells.Select(cell => cell.Y));
        Assert.Equal(1, Drag(cells, 0, 0, ExtensionSlot.Step));
        Assert.All(ExtensionSlot.Cells(3), cell => Assert.Equal(0, cell.Y));
    }

    [Fact]
    public void FooterPinsWrapAndDragAcrossRows()
    {
        var cells = ExtensionSlot.Cells(4, perRow: 2);
        Assert.Equal([0, ExtensionSlot.Step, 0, ExtensionSlot.Step], cells.Select(cell => cell.X));
        Assert.Equal([0, 0, ExtensionSlot.Step, ExtensionSlot.Step], cells.Select(cell => cell.Y));
        Assert.Equal(1, Drag(cells, 0, ExtensionSlot.Step, 0));
        Assert.Equal(2, Drag(cells, 0, 0, ExtensionSlot.Step));
        Assert.All(ExtensionSlot.Cells(4, perRow: 0), cell => Assert.Equal(0, cell.X));
        Assert.Equal(4, Drag(ExtensionsAtAddress.Cells(7, 156), 2, 0, 36));
    }

    [Fact]
    public void AddressSettingAppliesToAVisibleAddressInATitledSidebar()
    {
        var prefs = new Preferences { Layout = TabLayout.Sidebar, Sidebar = SidebarState.Full, AlwaysShowAddress = true, ExtensionsAtAddress = true };
        Assert.True(Shown());
        prefs.Sidebar = SidebarState.Icons;
        Assert.False(Offered());
        prefs.Sidebar = SidebarState.Full;
        prefs.NarrowsToIcons = prefs.Narrowed = true;
        Assert.False(Offered());
        prefs.Narrowed = false;
        prefs.AddressAbovePage = true;
        Assert.False(Offered());
        prefs.AddressAbovePage = false;
        prefs.AlwaysShowAddress = false;
        Assert.False(Offered());
        prefs.AlwaysShowAddress = true;
        prefs.Layout = TabLayout.AcrossTop;
        Assert.False(Offered());
        prefs.Layout = TabLayout.Sidebar;
        prefs.ExtensionsAtAddress = false;
        Assert.True(Offered());
        Assert.False(Shown());

        bool Offered() => ExtensionsAtAddress.Offered(prefs, prefs.IconColumn);
        bool Shown() => ExtensionsAtAddress.Shown(prefs, prefs.IconColumn);
    }

    private static int Drag(ExtensionCell[] cells, int from, double dx, double dy)
    {
        var start = cells[from];
        return ExtensionPins.Target(start.X + start.Width / 2 + dx, start.Y + start.Height / 2 + dy, cells);
    }
}
