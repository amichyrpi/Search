using System.Globalization;

namespace Search.Core;

internal static class YouTubeAmbient
{
    internal static bool Applies(Uri page) => page is { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true,
        UserInfo: "", IdnHost: "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" };

    internal static bool VisibleTo(Uri page, string domain, string path)
    {
        var host = page.IdnHost;
        if (!host.Equals(domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase) &&
            !(domain.StartsWith('.') && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase))) return false;
        var request = page.AbsolutePath;
        return path.StartsWith('/') && request.StartsWith(path, StringComparison.Ordinal) &&
            (request.Length == path.Length || path.EndsWith('/') || request[path.Length] == '/');
    }

    // The Shorts menu shows the watch-page choice but playback reads separate flags.
    // Seed those bits only when the user has chosen a watch setting and no Shorts setting.
    internal static string? WithShortsChoice(string preference)
    {
        var fields = preference.Split('&');
        var index = Array.FindIndex(fields, field => field.StartsWith("f7=", StringComparison.Ordinal));
        if (index < 0 || !fields[index].Skip(3).All(char.IsAsciiHexDigit) ||
            !uint.TryParse(fields[index].AsSpan(3), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var flags)) return null;
        const uint watchOn = 0x10, watchChosen = 0x40, shortsOn = 0x8000, shortsChosen = 0x10000;
        if ((flags & watchChosen) == 0 || (flags & shortsChosen) != 0) return null;
        var updated = (flags & ~shortsOn) | shortsChosen | ((flags & watchOn) != 0 ? shortsOn : 0);
        fields[index] = "f7=" + updated.ToString("x", CultureInfo.InvariantCulture);
        return string.Join('&', fields);
    }
}

public static partial class Player
{
    public static bool HasRoom(Preferences prefs) =>
        prefs.ShowsPlayer && prefs.Layout == TabLayout.Sidebar && !prefs.IconColumn;

    public static bool LeftLongEnough(DateTimeOffset touched, DateTimeOffset? heard, DateTimeOffset now,
        TimeSpan wait, bool memoryPressure = false) =>
        now - touched >= wait && (memoryPressure || heard == null ||
            now - heard >= (wait > TimeSpan.FromHours(2) ? wait : TimeSpan.FromHours(2)));
}

public sealed class PlayerHolds
{
    private readonly Dictionary<Guid, int> counts = [];

    public void Begin(Guid id) => counts[id] = counts.GetValueOrDefault(id) + 1;
    public void End(Guid id)
    {
        if (counts.GetValueOrDefault(id) <= 1) counts.Remove(id);
        else counts[id]--;
    }

    public bool Held(Guid id) => counts.ContainsKey(id);
}

/// Playback and pauses are local to the live window. A saved session contains neither.
public sealed class PlayerStack
{
    private readonly List<Guid> sounding = [];
    private readonly HashSet<Guid> paused = [];
    private readonly HashSet<Guid> pictured = [];
    public PlayerHolds Holds { get; } = new();

    public bool IsPaused(Guid id) => paused.Contains(id);
    public bool IsPictured(Guid id) => pictured.Contains(id);

    public void Heard(Guid id, bool playing)
    {
        if (playing)
        {
            paused.Remove(id);
            if (sounding.Count > 0 && sounding[^1] == id) return;
            sounding.Remove(id);
            sounding.Add(id);
        }
        else if (!IsPaused(id)) sounding.Remove(id);
    }

    public void Pause(Guid id)
    {
        if (sounding.Contains(id)) paused.Add(id);
    }

    public void PutAway(Guid id)
    {
        if (paused.Remove(id)) sounding.Remove(id);
    }

    public void Picture(Guid id, bool showing)
    {
        if (showing) pictured.Add(id);
        else pictured.Remove(id);
    }

    public void Forget(Guid id)
    {
        paused.Remove(id);
        pictured.Remove(id);
        sounding.Remove(id);
    }

    public IReadOnlyList<Tab> Rows(Preferences prefs, IEnumerable<Workspace> spaces, Workspace active, bool isPrivate,
        bool includeActive = false)
    {
        if (sounding.Count == 0 || !Player.HasRoom(prefs)) return [];
        var shown = active.Panes;
        var available = spaces.Where(space => space.Profile == active.Profile)
            .SelectMany(space => space.Tabs)
            .Where(tab => tab.Private == isPrivate && (includeActive || !shown.Contains(tab.Id)))
            .DistinctBy(tab => tab.Id).ToDictionary(tab => tab.Id);
        var rows = new List<Tab>();
        for (var index = sounding.Count - 1; index >= 0; index--)
        {
            var id = sounding[index];
            if (!Holds.Held(id) && !pictured.Contains(id) && available.TryGetValue(id, out var tab))
                rows.Add(tab);
        }
        return rows;
    }
}
