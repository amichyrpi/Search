using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DefaultsOnTests
{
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
        nameof(Preferences.GoToSelection), nameof(Preferences.SitesStyles)
    ];

    private static readonly string[] Off =
    [
        nameof(Preferences.WheelGlides), nameof(Preferences.ShowLoadingLine),
        nameof(Preferences.LazyTabs), nameof(Preferences.SearchSuggestions),
        nameof(Preferences.ProvePasswordFill), nameof(Preferences.FloatsAway),
        nameof(Preferences.ShowsReading), nameof(Preferences.ReadsTwins)
    ];

    [Fact]
    public void FreshDefaultsAndEarlierChoicesSurviveRelaunch()
    {
        var fresh = JsonSerializer.Deserialize<Preferences>("{}")!;
        var saved = new Preferences();
        foreach (var key in On.Concat(Off))
        {
            var property = typeof(Preferences).GetProperty(key)!;
            var expected = On.Contains(key);
            Assert.True((bool)property.GetValue(fresh)! == expected, key);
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
}
