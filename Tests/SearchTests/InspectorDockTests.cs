using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class InspectorDockTests
{
    [Theory]
    [InlineData(Look.System)]
    [InlineData(Look.Light)]
    [InlineData(Look.Dark)]
    public void InspectorThemeIsIndependentAndRoundTrips(Look theme)
    {
        var prefs = new Preferences { Look = Look.Dark, InspectorTheme = theme };
        var json = System.Text.Json.JsonSerializer.Serialize(prefs);
        var restored = System.Text.Json.JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.Equal(Look.Dark, restored.Look);
        Assert.Equal(theme, restored.InspectorTheme);
        Assert.Equal(theme == Look.Dark, restored.InspectorDark);
    }

    [Fact]
    public void InspectorThemeKeepsTheLegacyDarkSwitch()
    {
        var prefs = System.Text.Json.JsonSerializer.Deserialize<Preferences>("""{"inspector.dark":true}""")!;
        Assert.Equal(Look.Dark, prefs.InspectorTheme);
        prefs.InspectorDark = false;
        Assert.Equal(Look.System, prefs.InspectorTheme);
        prefs.InspectorTheme = Look.Light;
        prefs.InspectorDark = true;
        Assert.Equal(Look.Dark, prefs.InspectorTheme);
        prefs.InspectorTheme = (Look)42;
        Assert.Equal(Look.System, prefs.InspectorTheme);
    }

    [Theory]
    [InlineData(InspectorDock.Right, 1000, 720, 485)]
    [InlineData(InspectorDock.Left, 700, 900, 485)]
    [InlineData(InspectorDock.Bottom, 1000, 720, 338)]
    [InlineData(InspectorDock.Bottom, 1000, 300, 220)]
    [InlineData(InspectorDock.Right, 330, 700, 250)]
    [InlineData(InspectorDock.Left, 110, 700, 30)]
    public void DockReservesRoomAlongOnlyItsOwnAxis(InspectorDock dock, double width, double height, double expected)
    {
        var space = dock == InspectorDock.Bottom ? height : width;
        Assert.Equal(expected, InspectorLayout.Extent(dock, space, InspectorLayout.DefaultExtent(dock)));
    }

    [Fact]
    public void DockRemembersBothAxesAcrossProfileReloads()
    {
        var prefs = new Preferences();
        Assert.Equal(InspectorDock.Bottom, prefs.DeveloperDock);
        Assert.Equal(485, prefs.DeveloperDockWidth);
        Assert.Equal(338, prefs.DeveloperDockHeight);
        prefs.DeveloperDock = InspectorDock.Left;
        prefs.DeveloperDockWidth = 571;
        prefs.DeveloperDockHeight = 220;
        var json = System.Text.Json.JsonSerializer.Serialize(prefs);
        var restored = System.Text.Json.JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.Equal(InspectorDock.Left, restored.DeveloperDock);
        Assert.Equal(571, restored.DeveloperDockWidth);
        Assert.Equal(220, restored.DeveloperDockHeight);
        Assert.Equal(182, InspectorLayout.StoredExtent(InspectorDock.Bottom, -5));
        Assert.Equal(270, InspectorLayout.StoredExtent(InspectorDock.Right, 30));
        Assert.Equal(485, InspectorLayout.StoredExtent(InspectorDock.Left, double.NaN));
    }

    [Theory]
    [InlineData(InspectorDock.Right, -12)]
    [InlineData(InspectorDock.Left, 12)]
    [InlineData(InspectorDock.Bottom, -20)]
    public void DragGrowsTowardThePage(InspectorDock dock, double expected) =>
        Assert.Equal(expected, InspectorLayout.Drag(dock, 12, 20));
}
