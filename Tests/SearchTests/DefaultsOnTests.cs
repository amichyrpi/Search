using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DefaultsOnTests
{
    [Theory]
    [InlineData(true, "false", "true")]
    [InlineData(false, "true", "false")]
    public void RetiredPinChoiceIsSentToEarlierClientsButNeverImported(bool local, string remote, string expected)
    {
        var preferences = new Preferences { PinsGoHome = local };
        var library = new Library();
        var live = new Dictionary<string, string> { ["set:pins.home"] = remote };
        Assert.False(SyncSettings.Apply(live, preferences, library));
        Assert.Equal(local, preferences.PinsGoHome);
        Assert.Equal(expected, SyncSettings.Items(preferences, library, live)["set:pins.home"]);

        live["set:pins.list"] = preferences.ListPins ? "false" : "true";
        Assert.True(SyncSettings.Apply(live, preferences, library));
        Assert.Equal(live["set:pins.list"] == "true", preferences.ListPins);
        Assert.Equal(local, preferences.PinsGoHome);
    }

    private static readonly string[] On =
    [
        nameof(Preferences.ShowsPlayer), nameof(Preferences.ShowPinCounts),
        nameof(Preferences.SavePower), nameof(Preferences.FrontLinksBeside),
        nameof(Preferences.NewTabAfterLast), nameof(Preferences.SwipeBackCloses),
        nameof(Preferences.HomeBookmarks), nameof(Preferences.UndoReopensTab),
        nameof(Preferences.PopupWindows), nameof(Preferences.ReaderFollowsLook),
        nameof(Preferences.FloatMinimizes), nameof(Preferences.MeetPiP),
        nameof(Preferences.VideoKeys), nameof(Preferences.CapturesPages),
        nameof(Preferences.PinsGoHome), nameof(Preferences.PinPreviews),
        nameof(Preferences.PinFolders), nameof(Preferences.RecentInNewTab),
        nameof(Preferences.AddressBarCommands), nameof(Preferences.HoldsSwipeHistory),
        nameof(Preferences.ShowsUpdateReady), nameof(Preferences.SwitcherKeys),
        nameof(Preferences.PinsPeek), nameof(Preferences.TriesHTTPSFirst),
        nameof(Preferences.GoToSelection), nameof(Preferences.SitesStyles),
        nameof(Preferences.PreviewMarkdown), nameof(Preferences.SwipeTaps),
        nameof(Preferences.ShowAddressOnActiveTab), nameof(Preferences.RoomySquares)
    ];

    private static readonly string[] Off =
    [
        nameof(Preferences.WheelGlides), nameof(Preferences.ShowLoadingLine),
        nameof(Preferences.LazyTabs), nameof(Preferences.SearchSuggestions),
        nameof(Preferences.ProvePasswordFill), nameof(Preferences.FloatsAway),
        nameof(Preferences.ShowsReading), nameof(Preferences.ReadsTwins),
        nameof(Preferences.RoomyTabs), nameof(Preferences.PinColours),
        nameof(Preferences.CloseGroupedTabs), nameof(Preferences.ShowGroupColourBelowTabs),
        nameof(Preferences.ShowDownloadSpeed), nameof(Preferences.DownloadIcons),
        nameof(Preferences.ShowsPullRequestStatus), nameof(Preferences.ShowsTabMemory),
        nameof(Preferences.RingsKeptAwakeTabs), nameof(Preferences.CopySelectedAddresses),
        nameof(Preferences.PinsSameTab), nameof(Preferences.FindCenters),
        nameof(Preferences.OffersMessageCodes), nameof(Preferences.FloatYouTubeSkipAd),
        nameof(Preferences.PeekOverview), nameof(Preferences.AlwaysShowAddress),
        nameof(Preferences.LinksFindTabs)
    ];

    [Fact]
    public void FreshDefaultsAndEarlierChoicesSurviveRelaunch()
    {
        var fresh = JsonSerializer.Deserialize<Preferences>("{}")!;
        var saved = Preferences.FreshInstall();
        foreach (var key in On.Concat(Off))
        {
            var property = typeof(Preferences).GetProperty(key)!;
            var expected = On.Contains(key);
            Assert.True((bool)property.GetValue(fresh)! == expected, key);
            Assert.True((bool)property.GetValue(saved)! == expected, key);
            property.SetValue(saved, !expected);
        }

        var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(saved))!;
        foreach (var key in On.Concat(Off))
        {
            var property = typeof(Preferences).GetProperty(key)!;
            Assert.True((bool)property.GetValue(restored)! == Off.Contains(key), key);
            Assert.True((bool)property.GetValue(fresh)! == On.Contains(key), key);
        }
    }

    [Fact]
    public void FreshAndUpgradedProfilesKeepTheReleaseChoicesForPinsPlayerPeekAndRefresh()
    {
        foreach (var prefs in new[] { Preferences.FreshInstall(), JsonSerializer.Deserialize<Preferences>("{}")! })
        {
            Assert.Equal(PinCorner.Rounded, prefs.PinCorner);
            Assert.Equal(PinSize.Compact, prefs.PinSize);
            Assert.Equal(SpotifyRowStyle.Thin, prefs.SpotifyRowStyle);
            Assert.Equal(LinkPeekKey.Shift, prefs.PeekModifier);
            Assert.Equal(FastPages.Never, prefs.FastPages);
            Assert.Equal((int)SleepPace.Normal, prefs.SleepAfterMinutes);

            prefs.PinCorner = PinCorner.Boxy;
            prefs.PinSize = PinSize.Large;
            prefs.SpotifyRowStyle = SpotifyRowStyle.AlbumArt;
            prefs.FastPages = FastPages.Always;
            prefs.PeekModifier = LinkPeekKey.Control;
            prefs.SleepAfterMinutes = (int)SleepPace.Sooner;
            var restored = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
            Assert.Equal(PinCorner.Boxy, restored.PinCorner);
            Assert.Equal(PinSize.Large, restored.PinSize);
            Assert.Equal(SpotifyRowStyle.AlbumArt, restored.SpotifyRowStyle);
            Assert.Equal(FastPages.Always, restored.FastPages);
            Assert.Equal(LinkPeekKey.Control, restored.PeekModifier);
            Assert.Equal((int)SleepPace.Sooner, restored.SleepAfterMinutes);
        }
    }
}
