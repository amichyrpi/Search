using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ClickIDsTests
{
    [Fact]
    public void TheImportWarningNamesTheActualSwitchAndOnlyWhenProtectionWouldBeLost()
    {
        var off = SettingsTransfer.Read("""{"format":"search-settings","version":1,"removesClickIDs":false}"""u8);
        var prefs = Preferences.FreshInstall();
        Assert.Equal(["Remove click trackers from links"], off.ProtectionsTurnedOff(prefs));
        Assert.True(prefs.StripTracking);
        off.Apply(prefs);
        Assert.False(prefs.StripTracking);
        Assert.Empty(off.ProtectionsTurnedOff(prefs));
        Assert.False(JsonSerializer.SerializeToElement(prefs).GetProperty("privacy.clickIDs").GetBoolean());
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"privacy.clickIDs":false}""", false)]
    [InlineData("""{"StripTracking":false}""", false)]
    [InlineData("""{"StripTracking":false,"privacy.clickIDs":true}""", true)]
    [InlineData("""{"privacy.clickIDs":false,"StripTracking":true}""", false)]
    public void TheReleaseKeyWinsAndOldWindowsChoicesMigrate(string input, bool enabled)
    {
        var prefs = JsonSerializer.Deserialize<Preferences>(input)!;
        Assert.Equal(enabled, prefs.StripTracking);
        var saved = JsonSerializer.SerializeToElement(prefs);
        Assert.Equal(enabled, saved.GetProperty("privacy.clickIDs").GetBoolean());
        Assert.False(saved.TryGetProperty("StripTracking", out _));
        Assert.False(saved.TryGetProperty("LegacyStripTracking", out _));
        prefs.StripTracking = !enabled;
        Assert.Equal(!enabled, JsonSerializer.SerializeToElement(prefs).Deserialize<Preferences>()!.StripTracking);
    }
}
