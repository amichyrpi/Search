namespace Search.Core;

public sealed record ProfileRemoval(string Profile, string Name, ProfileRemoval.Space[] Spaces)
{
    public string[] ObservedStores { get; init; } = [];

    public sealed record Space(Guid Id, string Profile, bool SeparateSignIns)
    {
        internal string Store => new Workspace { Id = Id, SeparateSignIns = SeparateSignIns }.SignInStore(Profile);
    }

    public static bool CanRemove(string? profile) =>
        profile is { Length: 40 } && profile.StartsWith("Profile-", StringComparison.Ordinal) &&
        Guid.TryParseExact(profile[8..], "N", out _);

    public bool Owns(string profile) => CanRemove(Profile) && CanRemove(profile) &&
        string.Equals(Profile, profile, StringComparison.OrdinalIgnoreCase);

    public static ProfileRemoval Capture(string profile, string name, IEnumerable<Workspace> spaces)
    {
        var target = new ProfileRemoval(profile, name, []);
        return target with
        {
            Spaces = spaces.Where(space => target.Owns(space.Profile))
                .Select(space => new Space(space.Id, space.Profile, space.SeparateSignIns)).Distinct().ToArray()
        };
    }

    public IEnumerable<string> Stores() => CanRemove(Profile)
        ? Spaces.Where(space => space.SeparateSignIns && Owns(space.Profile)).Select(space => space.Store)
            .Concat(ObservedStores.Where(store => store is { Length: 46 } && store.StartsWith("Space-", StringComparison.Ordinal) &&
                store.Skip(6).All(Uri.IsHexDigit)))
            .Append(Profile).Distinct(StringComparer.OrdinalIgnoreCase)
        : [];

    public HashSet<Guid> RemovedSpaceIds(IEnumerable<Workspace> retained) =>
        Spaces.Where(space => Owns(space.Profile)).Select(space => space.Id)
            .Except(retained.Where(space => !Owns(space.Profile)).Select(space => space.Id)).ToHashSet();

    public void PrunePreferences(Preferences prefs, IReadOnlySet<Guid> spaces)
    {
        if (!CanRemove(Profile)) return;
        prefs.OneWindowProfileOrder.RemoveAll(Owns);
        if (prefs.ProfileDownloadFolders is { } folders)
            foreach (var key in folders.Keys.Where(Owns).ToArray()) folders.Remove(key);
        foreach (var id in spaces) prefs.SpaceDownloadFolders?.Remove(id);
        prefs.SpaceRoutes.RemoveAll(route => spaces.Contains(route.Space));
        if (prefs.SpaceForOtherLinks is Guid fallback && spaces.Contains(fallback)) prefs.SpaceForOtherLinks = null;
        prefs.LinkChoices = LinkChooser.Cleared(prefs.LinkChoices, spaces);
    }

    public bool PruneSpaces(WindowSession session)
    {
        var removed = session.Spaces.RemoveAll(space => Owns(space.Profile));
        if (session.SharedPinOwners is { } owners)
            foreach (var profile in owners.Keys.Where(Owns).ToArray()) owners.Remove(profile);
        if (removed == 0) return false;
        if (!session.Spaces.Any(space => space.Id == session.SpaceId)) session.SpaceId = session.Spaces.FirstOrDefault()?.Id;
        return true;
    }

    public bool PruneWindows(List<WindowSession> sessions)
    {
        var affectedGroups = new HashSet<Guid>();
        var changed = Prune(sessions);
        foreach (var group in sessions.SelectMany(OneWindow.Members)
                     .Where(session => session.MergeId is Guid id && affectedGroups.Contains(id)).GroupBy(session => session.MergeId))
        {
            var members = group.ToArray();
            if (members.Length == 1) members[0].MergeId = null;
            if (members.All(member => member.Tucked)) members[0].Tucked = false;
        }
        return changed;

        bool Prune(List<WindowSession> windows)
        {
            var any = false;
            for (var index = windows.Count - 1; index >= 0; index--)
            {
                var session = windows[index];
                any |= Prune(session.MergedWindows);
                if (!PruneSpaces(session)) continue;
                any = true;
                if (session.MergeId is Guid merge) affectedGroups.Add(merge);
                if (session.Spaces.Count != 0) continue;
                windows.RemoveAt(index);
                if (session.MergedWindows.Count == 0) continue;
                var replacement = session.MergedWindows[0];
                replacement.Tucked = session.Tucked;
                replacement.MergedWindows.AddRange(session.MergedWindows.Skip(1));
                windows.Insert(index, replacement);
            }
            return any;
        }
    }
}
