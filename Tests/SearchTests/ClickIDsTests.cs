using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ClickIDsTests
{
    [Fact]
    public void NavigationCleanupDeletesTheExactObservedClickIDNames()
    {
        string[] names =
        [
            "__hsfp", "__hssc", "__hstc", "__s", "_hsenc", "_openstat", "dclid", "fbclid", "gbraid", "gclid",
            "hsCtaTracking", "mc_eid", "mkt_tok", "ml_subscriber", "ml_subscriber_hash", "msclkid", "oly_anon_id",
            "oly_enc_id", "rb_clickid", "s_cid", "ttclid", "twclid", "vero_conv", "vero_id", "wbraid", "wickedid", "yclid"
        ];
        var query = string.Join('&', names.Select(name => name + "=opaque-click"));
        var address = new Uri("https://example.test/path?keep=1&" + query + "&tail=2#section");

        Assert.Equal("https://example.test/path?keep=1&tail=2#section",
            Address.ForCopy(Shield.RemoveClickIdentifiers(address)));
    }

    [Theory]
    [InlineData("?GCLID=123&hsctatracking=123&mc_Eid=123&igshid=123", "?GCLID=123&hsctatracking=123&mc_Eid=123&igshid=123")]
    [InlineData("?%67clid=123&gclid=12&gclid=1234&gclid=+123&gclid=256", "")]
    [InlineData("?gclid=255&gclid=000&fbclid=000&fbclid=001", "?gclid=255&fbclid=000")]
    public void NavigationCleanupKeepsCaseNearMissesAndOneLiteralBytePerKey(string query, string expected) =>
        Assert.Equal("https://example.test/path" + expected + "#section",
            Address.ForCopy(Shield.RemoveClickIdentifiers(new Uri("https://example.test/path" + query + "#section"))));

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
