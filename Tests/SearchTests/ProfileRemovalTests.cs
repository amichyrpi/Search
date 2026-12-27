using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ProfileRemovalTests
{
    private const string Target = "Profile-1ab00000000000000000000000000000";
    private const string Other = "Profile-2ab00000000000000000000000000000";

    [Theory]
    [InlineData("Default")]
    [InlineData("profile-1ab00000000000000000000000000000")]
    [InlineData("Profile-1ab00000000000000000000000000000 ")]
    [InlineData("Profile-../Default")]
    public void RefusesPersonalAndInvalidProfileKeys(string profile)
    {
        var space = Space(profile, separate: true);
        var removal = ProfileRemoval.Capture(profile, "Same name", [space]);
        List<WindowSession> sessions = [Window(space)];

        Assert.False(ProfileRemoval.CanRemove(profile));
        Assert.Empty(removal.Stores());
        Assert.False(removal.PruneWindows(sessions));
        Assert.Same(space, Assert.Single(Assert.Single(sessions).Spaces));
    }

    [Fact]
    public void PlansOnlyTheSelectedLogicalProfileAndItsSeparateStores()
    {
        var work = Space(Target);
        var separate = Space(Target, separate: true);
        var other = Space(Other, separate: true);
        var personal = Space("Default", separate: true);
        // Even a duplicate space ID in another profile derives a different sign-in store.
        other.Id = separate.Id;
        var old = Space("Profile-1AB00000000000000000000000000000", separate: true);
        var malformed = Space("profile-1ab00000000000000000000000000000", separate: true);
        var popupStore = "Space-" + new string('A', 40);
        var removal = ProfileRemoval.Capture(Target, "Same name", [personal, work, separate, other, old, separate, malformed])
            with { ObservedStores = [popupStore, "Default", Other, "Space-../Default"] };
        var pending = JsonSerializer.Deserialize<ProfileRemoval>(JsonSerializer.Serialize(removal))!;

        Assert.Equal(new[] { separate.SignInStore(Target), old.SignInStore(old.Profile), popupStore, Target }, pending.Stores());
        Assert.True(pending.RemovedSpaceIds([other, personal, malformed]).SetEquals([work.Id, old.Id]));
    }

    [Fact]
    public void RemovesOnlySelectedSpacesFromAnOlderMixedWindow()
    {
        var first = Space(Target);
        var personal = Space("Default");
        var other = Space(Other);
        var mixed = Window(first, personal, other);
        var unrelated = Window(Space("Default"));
        mixed.SharedPinOwners = new() { [Target] = first.Id, [Other] = other.Id };
        var removal = ProfileRemoval.Capture(Target, "Work", [first, personal, other]);
        List<WindowSession> sessions = [mixed, unrelated];

        Assert.True(removal.PruneWindows(sessions));
        Assert.Equal(new[] { mixed, unrelated }, sessions);
        Assert.Equal(new[] { personal, other }, mixed.Spaces);
        Assert.Equal(personal.Id, mixed.SpaceId);
        Assert.Equal(other.Id, Assert.Single(mixed.SharedPinOwners).Value);
        Assert.False(removal.PruneWindows(sessions));
    }

    [Fact]
    public void KeepsSurvivingProfilesInRecentlyClosedWindowGroups()
    {
        var work = Window(Space(Target));
        var personal = Window(Space("Default"));
        var other = Window(Space(Other));
        work.MergeId = personal.MergeId = Guid.NewGuid();
        personal.Tucked = true;
        work.MergedWindows = [personal];
        var closed = new ClosedWindows();
        closed.Remember(other, Other);
        closed.Remember(work, Target);
        var group = closed.Entries[0];
        var unrelated = closed.Entries[1];

        closed.RemoveProfile(ProfileRemoval.Capture(Target, "Work", work.Spaces));

        var kept = closed.Entries[0];
        Assert.Equal(group.Id, kept.Id);
        Assert.Equal("Default", kept.Profile);
        Assert.Equal(1, kept.TabCount);
        Assert.Equal(personal.SpaceId, kept.Session.SpaceId);
        Assert.False(kept.Session.Tucked);
        Assert.Null(kept.Session.MergeId);
        Assert.Same(unrelated, closed.Entries[1]);
        Assert.True(closed.PurgeBackup);
    }

    [Fact]
    public void RemovesOnlyRulesAndSettingsOwnedByTheSelectedProfile()
    {
        var work = Space(Target);
        var other = Space(Other);
        var prefs = new Preferences
        {
            OneWindowProfileOrder = [Other, Target, "Default"],
            ProfileDownloadFolders = new() { [Target] = "work", [Other] = "other" },
            SpaceDownloadFolders = new() { [work.Id] = "work", [other.Id] = "other" },
            SpaceForOtherLinks = work.Id,
            SpaceRoutes = [new("work.example", work.Id), new("other.example", other.Id)],
            LinkChoices = [new("work.example", work.Id), new("other.example", other.Id)],
            Shortcuts = new() { ["profiles.2"] = "Ctrl+2" }
        };
        var removal = ProfileRemoval.Capture(Target, "Work", [work, other]);

        removal.PrunePreferences(prefs, removal.RemovedSpaceIds([other]));

        Assert.Equal(new[] { Other, "Default" }, prefs.OneWindowProfileOrder);
        Assert.Equal(Other, Assert.Single(prefs.ProfileDownloadFolders).Key);
        Assert.Equal(other.Id, Assert.Single(prefs.SpaceDownloadFolders).Key);
        Assert.Equal(other.Id, Assert.Single(prefs.SpaceRoutes).Space);
        Assert.Equal(other.Id, Assert.Single(prefs.LinkChoices).Space);
        Assert.Null(prefs.SpaceForOtherLinks);
        Assert.Equal("Ctrl+2", prefs.Shortcuts["profiles.2"]);
    }

    private static Workspace Space(string profile, bool separate = false) => new()
    {
        Profile = profile, SeparateSignIns = separate, Name = "Same name", Tabs = [new Tab { Url = "https://page.example/" }]
    };

    private static WindowSession Window(params Workspace[] spaces) => new() { Spaces = [.. spaces], SpaceId = spaces[0].Id };
}
