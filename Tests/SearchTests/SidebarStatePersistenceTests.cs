using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SidebarStatePersistenceTests
{
    [Theory]
    [InlineData(SidebarState.Hidden, false)]
    [InlineData(SidebarState.Icons, true)]
    public void RestartKeepsAnExplicitManualCollapse(SidebarState sidebar, bool turnedByShortcut)
    {
        var preferences = new Preferences
        {
            Layout = TabLayout.Sidebar,
            Sidebar = sidebar,
            FoldToIcons = true,
            IconsTurnedByFold = turnedByShortcut,
            HideSidebarUntilHover = false
        };

        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(preferences))!;

        Assert.Equal(TabLayout.Sidebar, restored.Layout);
        Assert.Equal(sidebar, restored.Sidebar);
        Assert.Equal(turnedByShortcut, restored.IconsTurnedByFold);
        Assert.False(restored.HideSidebarUntilHover);
    }

    [Fact]
    public void RestartKeepsTheAutoHideDockOverrideAndManualButtonFoldInTheirWindowSession()
    {
        var session = new WindowSession
        {
            SidebarDocked = true,
            SidebarFoldedByButton = SidebarState.Hidden
        };

        var restored = JsonSerializer.Deserialize<WindowSession>(JsonSerializer.Serialize(session.Snapshot()))!;

        Assert.True(restored.SidebarDocked);
        Assert.Equal(SidebarState.Hidden, restored.SidebarFoldedByButton);
    }
}
