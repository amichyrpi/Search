using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AppSitesTests
{
    private static readonly AppGrant Meeting = new("zoom.us", "Zoom.App", "Zoom");

    [Fact]
    public void OnlyTheKeptPairIsAllowed()
    {
        var prefs = new Preferences { AppSites = [Meeting] };
        Assert.True(AppSites.Allowed(prefs, null, "zoom.us", "Zoom.App"));
        Assert.False(AppSites.Allowed(prefs, null, "zoom.us", "Meet.App"));
        Assert.False(AppSites.Allowed(prefs, null, "elsewhere.example", "Zoom.App"));
        Assert.False(AppSites.Allowed(prefs, null, null, "Zoom.App"));
        Assert.False(AppSites.Allowed(prefs, null, "zoom.us", null));
        Assert.False(AppSites.Allowed(new Preferences(), null, "zoom.us", "Zoom.App"));
    }

    [Theory]
    [InlineData("https://us02web.zoom.us/j/123", "https://zoom.us", "zoom.us")]
    [InlineData("https://us02web.zoom.us/j/123", "https://us02web.zoom.us", "zoom.us")]
    [InlineData("https://meet.example.co.uk", "https://join.example.co.uk", "example.co.uk")]
    [InlineData("https://zoom.us", "https://ads.example.com", null)]
    [InlineData("https://zoom.us", "about:blank", null)]
    [InlineData("https://zoom.us", null, null)]
    [InlineData(null, "https://zoom.us", null)]
    [InlineData("http://zoom.us", "https://zoom.us", null)]
    [InlineData("https://zoom.us", "http://zoom.us", null)]
    [InlineData("http://127.0.0.1:8080/own", "http://127.0.0.1", "127.0.0.1")]
    [InlineData("http://localhost:8080/own", "http://localhost", "localhost")]
    [InlineData("http://[::1]:8080/own", "http://[::1]", "::1")]
    [InlineData("http://127.0.0.1:8080/own", "http://localhost", null)]
    [InlineData("http://127.0.0.2:8080/own", "http://127.0.0.2", null)]
    [InlineData("file:///example.html", "https://zoom.us", null)]
    public void OnlyThePageOrASecureFrameOfItsOwnSiteHasASite(string? top, string? frame, string? expected)
    {
        Assert.Equal(expected, AppSites.Site(top == null ? null : new(top), frame == null ? null : new(frame)));
    }

    [Fact]
    public void AClickedThirdPartyCanAskOnceButHasNoGrant()
    {
        Uri top = new("https://zoom.us"), frame = new("https://ads.example.com");
        Assert.True(AppSites.MayAsk(top, top, false));
        Assert.False(AppSites.MayAsk(top, frame, false));
        Assert.True(AppSites.MayAsk(top, frame, true));
        Assert.Null(AppSites.Site(top, frame));
        Assert.False(AppSites.MayAsk(top, null, true));
        Assert.False(AppSites.MayAsk(top, new("data:,example"), true));
    }

    [Fact]
    public void TheOfferSaysForHowLong()
    {
        Assert.Equal("Always allow zoom.us to open Zoom", AppSites.Offer("zoom.us", "Zoom", false));
        Assert.Equal("Allow zoom.us to open Zoom in this tab", AppSites.Offer("zoom.us", "Zoom", true));
    }

    [Fact]
    public void AddingAndRemovingKeepNoEmptySiteAndSurviveSettingsReload()
    {
        var prefs = new Preferences();
        var page = new Tab();
        AppSites.Allow(prefs, page, false, Meeting);
        AppSites.Allow(prefs, page, false, Meeting);
        var other = new AppGrant("zoom.us", "Teams.App", "Teams");
        AppSites.Allow(prefs, page, false, other);
        var saved = Reload(prefs);
        Assert.Equal(new[] { Meeting, other }, saved.AppSites);
        Assert.True(saved.AppSites.Remove(Meeting));
        Assert.False(AppSites.Allowed(saved, page, "zoom.us", Meeting.Id));
        Assert.True(AppSites.Allowed(saved, null, "zoom.us", other.Id));
        saved.AppSites.Remove(other);
        Assert.Empty(Reload(saved).AppSites);
        static Preferences Reload(Preferences prefs) => JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
    }

    [Fact]
    public void APrivateGrantIsSpecificToOneTabAndNeverSerialized()
    {
        var prefs = new Preferences();
        var page = new Tab { Private = true };
        var other = new Tab { Private = true, PrivateStoreId = page.Id };
        AppSites.Allow(prefs, page, true, Meeting);
        Assert.True(AppSites.Allowed(prefs, page, Meeting.Site, Meeting.Id));
        Assert.False(AppSites.Allowed(prefs, other, Meeting.Site, Meeting.Id));
        Assert.False(AppSites.Allowed(prefs, new Tab(), Meeting.Site, Meeting.Id));
        Assert.DoesNotContain(Meeting.Id, JsonSerializer.Serialize(page));
        Assert.DoesNotContain(Meeting.Id, JsonSerializer.Serialize(prefs));
        Assert.Empty(prefs.AppSites);
        page.Popups.Close();
        Assert.False(AppSites.Allowed(prefs, page, Meeting.Site, Meeting.Id));
        AppSites.Allow(prefs, null, true, Meeting);
        Assert.Empty(prefs.AppSites);
        AppSites.Allow(prefs, null, false, Meeting);
        Assert.True(AppSites.Allowed(prefs, other, Meeting.Site, Meeting.Id));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"zoom.us\"")]
    [InlineData("{}")]
    [InlineData("[null,1,{},\"junk\",{\"Site\":\"zoom.us\"}]")]
    public void InvalidStoredListsReadAsEmptyWithoutLosingOtherSettings(string value)
    {
        var prefs = JsonSerializer.Deserialize<Preferences>("{\"BlockPopups\":false,\"privacy.appSites\":" + value + "}")!;
        Assert.Empty(prefs.AppSites);
        Assert.False(prefs.BlockPopups);
    }

    [Theory]
    [InlineData("zoommtg://zoom.us/join?confno=123")]
    [InlineData("msteams://teams.microsoft.com/l/meetup-join/1")]
    [InlineData("ms-teams://teams.microsoft.com/l/meetup-join/1")]
    [InlineData("slack://channel?team=42")]
    [InlineData("tel:+1-555-555-0100")]
    public void ValidAppLinksRetainTheirAddress(string address) =>
        Assert.Equal(address, AppSites.Target(address)?.OriginalString);

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("file:///W:/example")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/plain,abc")]
    [InlineData("search://settings/privacy")]
    [InlineData("chrome-extension://example/a")]
    [InlineData("edge://settings")]
    [InlineData("edge-extension://example/a")]
    [InlineData("mailto:person@example.com")]
    [InlineData("ms-settings://privacy")]
    [InlineData("shell://downloads")]
    [InlineData("meeting://user:password@zoom.us")]
    [InlineData("meeting://example/%0d%0a")]
    [InlineData("meeting://example/%22")]
    [InlineData("meeting://example/%zz")]
    [InlineData("meeting://example/a b")]
    [InlineData("meeting://")]
    [InlineData("tel:+123?extra")]
    [InlineData("W:\\file")]
    [InlineData("not an app link")]
    public void InvalidAndInternalAddressesAreNeverForwarded(string address) => Assert.Null(AppSites.Target(address));
}
