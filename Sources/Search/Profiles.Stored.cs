using System.Text.Json.Serialization;

namespace Search.Core;

// Keep profile navigation independent of session restore and browsing history.
// A closed profile must remain available without retaining its open documents.
public sealed record StoredProfile(string Profile, Guid Selected, StoredProfile.Space[] Spaces)
{
    public sealed record Space(Guid Id, string Name, bool Home, bool SeparateSignIns, string Color, string? Icon,
        [property: JsonConverter(typeof(StoredGradientConverter))] SpaceGradient? Gradient,
        [property: JsonConverter(typeof(SpaceStrengthConverter))] SpaceStrength Strength);

    public static IEnumerable<StoredProfile> Capture(IEnumerable<Workspace> spaces, Guid? selected)
    {
        foreach (var group in spaces.Where(space => ProfileRemoval.CanRemove(space.Profile))
                     .GroupBy(space => space.Profile, StringComparer.OrdinalIgnoreCase))
        {
            var rows = group.DistinctBy(space => space.Id).Select(space =>
                new Space(space.Id, space.Name, space.IsProfileHome, space.SeparateSignIns,
                    space.Color, space.Icon, space.Gradient, space.Strength)).ToArray();
            var current = rows.FirstOrDefault(row => row.Id == selected) ??
                rows.FirstOrDefault(row => row.Home) ?? rows[0];
            yield return new StoredProfile(group.Key, current.Id, rows);
        }
    }

    public WindowSession? Open(bool usesSpaces)
    {
        if (!ProfileRemoval.CanRemove(Profile) || Spaces is null) return null;
        var session = new WindowSession();
        foreach (var space in Spaces.Where(row => row is not null && row.Id != Guid.Empty).DistinctBy(row => row.Id))
        {
            session.Spaces.Add(new Workspace
            {
                Profile = Profile, Id = space.Id, Name = string.IsNullOrWhiteSpace(space.Name) ? "Home" : space.Name,
                IsProfileHome = space.Home, SeparateSignIns = space.SeparateSignIns, Color = space.Color ?? "",
                Icon = space.Icon, Gradient = space.Gradient, Strength = space.Strength
            });
        }
        if (session.Spaces.Count == 0) return null;
        session.EnsureProfileHomes();
        session.SpaceId = usesSpaces && session.Spaces.Any(row => row.Id == Selected)
            ? Selected : session.HomeSpace(Profile).Id;
        return session;
    }
}
