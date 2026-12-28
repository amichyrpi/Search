using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class GroundedMenuTests
{
    [Fact]
    public void SiteChoiceUsesTheHostAndDoesNotAffectOtherHostsOrProfiles()
    {
        var library = new Library();
        var page = new Uri("https://example.com/watch");
        var site = library.Site(page);
        Assert.Equal("Disable Picture in Picture on This Site", FloatPolicy.GroundTitle(site.NoFloat));
        site.NoFloat = true;
        Assert.Equal("Enable Picture in Picture on This Site",
            FloatPolicy.GroundTitle(library.Site(new Uri("https://EXAMPLE.COM/other")).NoFloat));
        Assert.False(library.Site(new Uri("https://video.example.com/watch")).NoFloat);
        Assert.False(library.Site(new Uri("https://example.org/")).NoFloat);
        Assert.False(new Library().Site(page).NoFloat);
        library.Site(new Uri("https://example.com/other")).NoFloat = false;
        Assert.False(site.NoFloat);
    }

    [Fact]
    public void OnlyPagesWithAutomaticPictureInPictureHaveTheMenu()
    {
        var prefs = new Preferences { FloatsOnLeave = false, FloatsAway = false, MeetPiP = true };
        var page = new Uri("https://example.com");
        Assert.False(FloatPolicy.OffersChoice(prefs, page, false));
        Assert.True(FloatPolicy.OffersChoice(prefs, new Uri("https://meet.google.com/"), false));
        prefs.FloatsAway = true;
        Assert.True(FloatPolicy.OffersChoice(prefs, page, false));
        Assert.False(FloatPolicy.OffersChoice(prefs, page, true));
        Assert.False(FloatPolicy.OffersChoice(prefs, new Uri("file:///example.html"), false));
    }

    [Theory]
    [InlineData(FloatReason.Command, false, true)]
    [InlineData(FloatReason.Command, true, false)]
    [InlineData(FloatReason.LeaveTab, true, true)]
    [InlineData(FloatReason.LeaveWindow, false, true)]
    public void OnlyManualCallsRemainWhenTheSiteIsDisabled(FloatReason reason, bool meeting, bool land) =>
        Assert.Equal(land, FloatPolicy.LandOnGround(meeting, reason));
}
