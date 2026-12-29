using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SideBookmarksTests
{
    [Fact]
    public void LayoutPreferencesSurviveRelaunchAndMovingTabsToTheTop()
    {
        var prefs = new Preferences();
        Assert.False(prefs.BookmarksInSidebar);
        Assert.False(prefs.SideBookmarks);
        prefs.BookmarksInSidebar = true;
        Assert.False(prefs.SideBookmarks);
        prefs.ShowBookmarksBar = true;
        Assert.True(prefs.SideBookmarks);
        Assert.False(prefs.BookmarksBarForTab(false, false));
        var json = System.Text.Json.JsonSerializer.Serialize(prefs);
        var stored = System.Text.Json.JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.True(stored.SideBookmarks);
        stored.Layout = TabLayout.AcrossTop;
        Assert.False(stored.SideBookmarks);
        Assert.True(stored.BookmarksBarForTab(false, false));
        stored.Layout = TabLayout.Sidebar;
        Assert.True(stored.SideBookmarks);
        stored.BookmarksInSidebar = false;
        Assert.True(stored.ShowBookmarksBar);
    }

    [Fact]
    public void ExistingSidebarSettingsSurviveRelaunch()
    {
        var prefs = JsonSerializer.Deserialize<Preferences>(
            """{"LiveColumnReflow":true,"SidebarBookmarksReuseTab":true}""")!;
        var json = JsonSerializer.Serialize(prefs);
        var loaded = JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.True(loaded.LiveColumnReflow);
        Assert.True(loaded.SidebarBookmarksReuseTab);
    }

    [Fact]
    public void FoldersOpenInlineIndependentlyAndRetainTheInnerChoice()
    {
        var library = new Library();
        library.AddBookmarkFolder("Work");
        library.AddBookmarkFolder("Inner", "Work");
        Assert.True(library.ToggleBookmarkFolder("Work / Inner", sidebar: true));
        Assert.True(library.ToggleBookmarkFolder("Work", sidebar: true));
        Assert.True(library.ToggleBookmarkFolder("Work"));
        var loaded = JsonSerializer.Deserialize<Library>(JsonSerializer.Serialize(library))!;
        Assert.Equal(["Work"], loaded.ExpandedBookmarkFolders);
        Assert.False(loaded.ToggleBookmarkFolder("Work", sidebar: true));
        Assert.Equal(["Work / Inner"], loaded.SideExpandedBookmarkFolders);
        Assert.Equal(["Work"], loaded.ExpandedBookmarkFolders);
        Assert.True(loaded.RemoveBookmarkFolder("Work"));
        Assert.Empty(loaded.ExpandedBookmarkFolders);
        Assert.Empty(loaded.SideExpandedBookmarkFolders);
    }

    [Fact]
    public void OlderProfilesKeepTheirExistingSidebarExpansion()
    {
        var library = JsonSerializer.Deserialize<Library>("""
            {"BookmarkFolders":[{"Path":"Work","Before":0}], "ExpandedBookmarkFolders":["Work"]}
            """)!;
        Assert.Contains("Work", library.SideExpandedBookmarkFolders);
        Assert.False(library.ToggleBookmarkFolder("Work"));
        Assert.Contains("Work", library.SideExpandedBookmarkFolders);
        Assert.True(library.RenameBookmarkFolder("Work", "Reading"));
        Assert.Equal("Reading", Assert.Single(library.SideExpandedBookmarkFolders));
    }
}
