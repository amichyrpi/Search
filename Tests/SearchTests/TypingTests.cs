using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TypingTests
{
    [Fact]
    public void AutocorrectDefaultsToTheSiteAndWindowsBehavior()
    {
        Assert.True(Preferences.FreshInstall().Autocorrect);
        Assert.False(Preferences.FreshInstall().UseWindowsCorrections);
        Assert.False(JsonSerializer.Deserialize<Preferences>("""{"autocorrect":true}""")!.UseWindowsCorrections);
        Assert.True(JsonSerializer.Deserialize<Preferences>("{}")!.Autocorrect);
    }

    [Fact]
    public void FreshAndUpgradedProfilesKeepTheSystemWritingPolicyUntilAChoice()
    {
        Assert.Null(Preferences.FreshInstall().InlinePredictions);
        Assert.Null(JsonSerializer.Deserialize<Preferences>("{}")!.InlinePredictions);
    }

    [Fact]
    public void RestartPreservesEachChoiceWithoutWritingAnImplicitPredictionOverride()
    {
        var directory = Directory.CreateTempSubdirectory("search-typing-");
        try
        {
            var profile = new Store(directory.FullName);
            var prefs = profile.ReadPreferences();
            prefs.Autocorrect = false;
            Assert.Null(prefs.InlinePredictions);
            foreach (bool? choice in new bool?[] { null, false, true })
            {
                prefs.InlinePredictions = choice;
                profile.Write("preferences", prefs);
                prefs = new Store(directory.FullName).ReadPreferences();
                Assert.False(prefs.Autocorrect);
                Assert.Equal(choice, prefs.InlinePredictions);
            }
            prefs.Autocorrect = prefs.UseWindowsCorrections = true;
            profile.Write("preferences", prefs);
            var reopened = new Store(directory.FullName).ReadPreferences();
            Assert.True(reopened.UseWindowsCorrections);
            Assert.True(reopened.Autocorrect);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InlinePredictionChoicesRoundTripIndependentlyOfAutocorrect(bool allow)
    {
        var prefs = new Preferences { InlinePredictions = allow, Autocorrect = !allow };
        var saved = JsonSerializer.SerializeToElement(prefs);
        Assert.Equal(allow, saved.GetProperty("inlinePredictions").GetBoolean());
        var loaded = saved.Deserialize<Preferences>()!;
        Assert.Equal(allow, loaded.InlinePredictions);
        Assert.Equal(!allow, loaded.Autocorrect);
        loaded.InlinePredictions = null;
        Assert.False(JsonSerializer.SerializeToElement(loaded).TryGetProperty("inlinePredictions", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutocorrectPersistsWithoutAnAppOverrideForWindowsSuggestions(bool allow)
    {
        var saved = JsonSerializer.SerializeToElement(new Preferences { Autocorrect = allow });
        Assert.Equal(allow, saved.GetProperty("autocorrect").GetBoolean());
        Assert.Equal(allow, saved.Deserialize<Preferences>()!.Autocorrect);
        Assert.False(saved.TryGetProperty("inlinePredictions", out _));
    }
}
