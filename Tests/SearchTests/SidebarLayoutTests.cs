using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SidebarLayoutTests
{
    [Theory]
    [InlineData(SidebarState.Full, SidebarState.Icons)]
    [InlineData(SidebarState.Icons, SidebarState.Full)]
    public void TheFoldSwitchRestoresTheChosenLayoutAfterRestart(SidebarState chosen, SidebarState folded)
    {
        using var fixture = new TestProfile();
        var saved = new Preferences { Sidebar = chosen, FoldToIcons = true };
        saved.TurnSidebarIcons();
        fixture.Store.Write("preferences", saved);

        var prefs = fixture.Store.ReadPreferences();
        Assert.True(prefs.IconsTurnedByFold);
        Assert.Equal(folded, prefs.Sidebar);
        prefs.FoldToIcons = false;
        Assert.Equal(chosen, prefs.Sidebar);
        Assert.False(prefs.IconsTurnedByFold);
    }

    [Fact]
    public void TwoFoldsCancelAndTheLastExplicitPlacementWins()
    {
        var prefs = new Preferences { FoldToIcons = true };
        prefs.TurnSidebarIcons();
        prefs.TurnSidebarIcons();
        Assert.Equal(SidebarState.Full, prefs.Sidebar);
        Assert.False(prefs.IconsTurnedByFold);

        prefs.TurnSidebarIcons();
        prefs.ChooseTabPlacement(TabLayout.Sidebar, SidebarState.Full, right: true);
        prefs.FoldToIcons = false;
        Assert.Equal(SidebarState.Full, prefs.Sidebar);
        Assert.True(prefs.SidebarOnRight);
        Assert.False(prefs.IconsTurnedByFold);
    }

    [Fact]
    public void SpaceHeadingIsOptInAndItsSavedChoiceSurvivesDisablingSpaces()
    {
        using var fixture = new TestProfile();
        var prefs = fixture.Store.ReadPreferences();
        Assert.False(prefs.SpaceHeading);
        prefs.SpaceHeading = true;
        prefs.UsesSpaces = false;
        fixture.Store.Write("preferences", prefs);
        prefs = fixture.Store.ReadPreferences();
        Assert.True(prefs.SpaceHeading);
        Assert.False(prefs.ShowsSpaceHeading);
        prefs.UsesSpaces = true;
        Assert.True(prefs.ShowsSpaceHeading);
    }

    [Fact]
    public void ANewProfileKeepsItsColumnWhenTheFirstSessionIsSaved()
    {
        using var fixture = new TestProfile();
        var prefs = fixture.Store.ReadPreferences();
        Assert.Equal(TabLayout.Sidebar, prefs.Layout);
        Assert.Equal(SidebarState.Full, prefs.Sidebar);
        fixture.Store.Write("preferences", prefs);
        fixture.Store.Write("session", new[] { new WindowSession() });
        var reopened = new Store(fixture.Store.DirectoryPath).ReadPreferences();
        Assert.Equal(TabLayout.Sidebar, reopened.Layout);
        Assert.Equal(SidebarState.Full, reopened.Sidebar);
    }

    [Theory]
    [InlineData(SidebarState.Icons)]
    [InlineData(SidebarState.Hidden)]
    public void SavedIconAndHiddenChoicesSurviveRestart(SidebarState chosen)
    {
        using var fixture = new TestProfile();
        fixture.Store.Write("preferences", new Preferences
        {
            Welcomed = true,
            Layout = TabLayout.Sidebar,
            Sidebar = chosen
        });

        var reopened = new Store(fixture.Store.DirectoryPath).ReadPreferences();
        Assert.Equal(TabLayout.Sidebar, reopened.Layout);
        Assert.Equal(chosen, reopened.Sidebar);
    }

    [Fact]
    public void ExistingProfilesWithoutAChoiceKeepTabsAcrossTheTop()
    {
        using var fixture = new TestProfile();
        fixture.Store.Write("session", new[] { new WindowSession() });
        Assert.Equal(TabLayout.AcrossTop, fixture.Store.ReadPreferences().Layout);
        fixture.Store.Write("preferences", new { Welcomed = true });
        Assert.Equal(TabLayout.AcrossTop, fixture.Store.ReadPreferences().Layout);
        fixture.Store.Write("preferences", new Preferences { Layout = TabLayout.Sidebar, SidebarOnRight = true });
        var chosen = fixture.Store.ReadPreferences();
        Assert.Equal(TabLayout.Sidebar, chosen.Layout);
        Assert.True(chosen.SidebarOnRight);
    }

    [Fact]
    public void ThemeOnlyPreferencesKeepTheExistingProfileDefault()
    {
        using var fixture = new TestProfile();
        fixture.Store.Write("preferences", new { Look = Look.Dark });

        var reopened = new Store(fixture.Store.DirectoryPath).ReadPreferences();
        Assert.Equal(Look.Dark, reopened.Look);
        Assert.Equal(TabLayout.AcrossTop, reopened.Layout);
    }

    [Fact]
    public void ArcIsOptInAndWideCellsMatchThePinnedRelease()
    {
        using var fixture = new TestProfile();
        var prefs = fixture.Store.ReadPreferences();
        Assert.False(prefs.ArcSidebar);
        prefs.ArcSidebar = true;
        fixture.Store.Write("preferences", prefs);
        prefs = fixture.Store.ReadPreferences();
        Assert.True(prefs.ArcSidebar);
        var cells = PinDrop.Cells(4, 230, prefs);
        Assert.Equal(4, cells.Length);
        Assert.True(cells[0].Width > 46);
        Assert.Equal(46, cells[0].Height);
        Assert.True(cells[3].Y > cells[0].Height);
        Assert.Equal(cells[0].Width, cells[3].Width);
        Assert.Equal(4, PinDrop.Cells(4, 280, prefs).Count(cell => cell.Y == 0));
    }

    [Fact]
    public void TheArcAddressPillRequiresSiteOnlyAndKeepsTheHostEnding()
    {
        Assert.Equal(AddressLine.Style.Pill, AddressLine.Look(siteOnly: true, arc: true, inColumn: true));
        Assert.Equal(AddressLine.Style.Centred, AddressLine.Look(siteOnly: true, arc: true, inColumn: false));
        Assert.Equal(AddressLine.Style.Centred, AddressLine.Look(siteOnly: true, arc: false, inColumn: true));
        Assert.Equal(AddressLine.Style.Full, AddressLine.Look(siteOnly: false, arc: true, inColumn: true));
        Assert.Equal(AddressLine.Style.Full, AddressLine.Look(siteOnly: false, arc: false, inColumn: true));
        const string host = "paypal.com.secure-account-login.evil.example";
        Assert.Equal(host, Address.Displayed(new Uri($"https://{host}/signin"), siteOnly: true));
        Assert.Equal("\u2026evil.example", AddressLine.Truncate(host, preserveEnd: true, 13, text => text.Length));

        var prefs = new Preferences { ShowFullAddress = true };
        prefs.ArcSidebar = true;
        Assert.True(prefs.ShowFullAddress);
        prefs.ArcSidebar = false;
        Assert.True(prefs.ShowFullAddress);
    }

    private sealed class TestProfile : IDisposable
    {
        internal Store Store { get; } = new(Path.Combine(Path.GetTempPath(), "search-sidebar-" + Guid.NewGuid().ToString("N")));

        public void Dispose()
        {
            if (!Directory.Exists(Store.DirectoryPath)) return;
            foreach (var file in Directory.EnumerateFiles(Store.DirectoryPath)) File.Delete(file);
            Directory.Delete(Store.DirectoryPath);
        }
    }
}
