using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class FollowFileTests
{
    [Fact]
    public void OnReturnApplyOnlyValidAppearanceChangesWithoutRewritingThePreferenceFile()
    {
        var directory = Directory.CreateTempSubdirectory("follow-");
        var file = Path.Combine(directory.FullName, "preferences.json");
        try
        {
            var store = new Store(directory.FullName);
            var prefs = new Preferences { Shield = true, UserScripts = false };
            store.Write("preferences", prefs);
            Assert.False(store.FollowAppearance(prefs));
            File.WriteAllText(file, """
                {"Look":"Dark","Layout":"AcrossTop","SidebarOnRight":true,"RoomyTabs":true,"PageCard":false,
                 "Shield":false,"sites.scripts":true,"tabs.shortcuts":true}
                """);
            Assert.True(store.FollowAppearance(prefs));
            Assert.Equal(Look.Dark, prefs.Look);
            Assert.Equal(TabLayout.AcrossTop, prefs.Layout);
            Assert.True(prefs.SidebarOnRight && prefs.RoomyTabs && prefs.ShowsTabShortcuts);
            Assert.False(prefs.PageCard);
            Assert.True(prefs.Shield);
            Assert.False(prefs.UserScripts);
            Assert.False(store.FollowAppearance(prefs));
            File.WriteAllText(file, """{"Look":"future","SidebarOnRight":"middle","Layout":42,"RoomyTabs":false}""");
            Assert.True(store.FollowAppearance(prefs));
            Assert.Equal(Look.Dark, prefs.Look);
            Assert.Equal(TabLayout.AcrossTop, prefs.Layout);
            Assert.True(prefs.SidebarOnRight);
            Assert.False(prefs.RoomyTabs);
            Assert.True(prefs.PageCard);
            Assert.Contains("middle", File.ReadAllText(file));
            File.WriteAllText(file, "{");
            Assert.False(store.FollowAppearance(prefs));
            Assert.Equal(Look.Dark, prefs.Look);
            File.WriteAllText(file, "{}");
            Assert.True(store.FollowAppearance(prefs));
            Assert.Equal(Look.System, prefs.Look);
            Assert.Equal("{}", File.ReadAllText(file));
        }
        finally { File.Delete(file); directory.Delete(); }
    }
}
