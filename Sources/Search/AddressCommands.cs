namespace Search.Core;

public static partial class AddressCommands
{
    public const string BackHistory = "tabs.backHistory";
    public const string ForwardHistory = "tabs.forwardHistory";

    public sealed record Alias(string Id, string Title, params string[] Words);

    private static IEnumerable<Alias> Available(bool usesSpaces) =>
        Aliases.Where(item => usesSpaces || item.Id != "newSpace");

    public static Alias? Exact(string input, bool usesSpaces = true)
    {
        var query = input.Trim();
        return Available(usesSpaces).FirstOrDefault(command => command.Words.Contains(query, StringComparer.OrdinalIgnoreCase));
    }

    public static Alias? Near(string input, bool usesSpaces = true)
    {
        var query = input.Trim();
        if (query.Length < 3 || Exact(query, usesSpaces) != null || Address.TryNavigate(query, out _)) return null;
        var available = Available(usesSpaces);
        return available.FirstOrDefault(command => command.Words.Any(alias =>
                alias.StartsWith(query, StringComparison.OrdinalIgnoreCase) || Fuzzy.Words(alias).Any(word =>
                    word.StartsWith(query, StringComparison.OrdinalIgnoreCase)))) ??
            available.FirstOrDefault(command => command.Words.Any(alias =>
                Fuzzy.Words(alias).Any(word => Fuzzy.Abbreviates(query, word)))) ??
            available.FirstOrDefault(command => command.Words.Any(alias => Fuzzy.Nearly(query, alias)));
    }

    // Adapt the Windows shortcut identifiers to the keys used by the release tables.
    private static string ReleaseId(string id) => id switch
    {
        "reader" => "view.reader", "pip" => "view.float", "developer" or "view.webInspector" => "view.inspector",
        "hide" => "view.hide", "bookmark" => "bookmarks.add", "print" => "file.print",
        "copy" => "tabs.copyAddress", "duplicate" => "tabs.duplicate", _ => id
    };

    public static bool RequiresPage(string id) => NeedsPage.Contains(ReleaseId(id));

    public static bool RepresentsAlias(string id, string? alias) =>
        id == alias || id == "spaces.new" && alias == "newSpace";

    public static bool MatchesMenuTitle(string input, string title) =>
        Listed(input, new[] { title }, value => value, _ => "").Any();

    public static IEnumerable<T> Listed<T>(string input, IEnumerable<T> candidates,
        Func<T, string> title, Func<T, string> id, int limit = 4, Func<T, string>? keywords = null) =>
        Matches(input, candidates, title, item => MenuKeywords(id(item), keywords?.Invoke(item) ?? ""), 3, limit);

    public static int MenuRank(IReadOnlyList<string> terms, string title, string id, string keywords)
    {
        var rank = Fuzzy.Rank(terms, title);
        if (rank >= 0) return rank;
        return Fuzzy.Rank(terms, title + " " + MenuKeywords(id, keywords)) >= 0 ? 0 : -1;
    }

    private static string MenuKeywords(string id, string keywords) =>
        keywords + " " + AlsoCalled.GetValueOrDefault(ReleaseId(id), "");

    public static IEnumerable<KeyValuePair<string, ExtensionEntry>> Extensions(string input,
        IEnumerable<KeyValuePair<string, ExtensionEntry>> entries, int limit = 3, bool includeDisabled = false,
        Func<ExtensionEntry, ExtensionAction>? actionFor = null)
    {
        ExtensionAction Current(ExtensionEntry entry) => actionFor?.Invoke(entry) ?? entry.DefaultAction;
        bool Available(KeyValuePair<string, ExtensionEntry> item)
        {
            if (!includeDisabled && !item.Value.Enabled) return false;
            var state = Current(item.Value);
            return state.Enabled && (ExtensionEntry.Page(item.Key, state.Popup) != null ||
                ((!item.Value.HasAction || state.OpenPanelOnClick != false) && ExtensionEntry.Page(item.Key, state.Panel) != null));
        }
        return Matches(input, entries.Where(Available), item => item.Value.Name, item => Current(item.Value).Title, 2, limit);
    }

    // A worker can set the action's popup after installation. These matches
    // are only candidates for a read, never commands until a route exists.
    public static IEnumerable<string> WorkerCandidates(string input, IEnumerable<KeyValuePair<string, ExtensionEntry>> entries) =>
        Matches(input, entries.Where(item => item.Value is { Enabled: true, HasAction: true, Popup: null } &&
            ExtensionEntry.Page(item.Key, item.Value.BackgroundWorker) != null),
            item => item.Value.Name, item => item.Value.ActionTitle ?? "", 2, 3).Select(item => item.Key);

    private static IEnumerable<T> Matches<T>(string input, IEnumerable<T> candidates,
        Func<T, string> title, Func<T, string> extra, int minimum, int limit)
    {
        var query = CanonicalText(input.Trim());
        if (limit <= 0 || System.Globalization.StringInfo.ParseCombiningCharacters(query).Length < minimum ||
            Address.TryNavigate(query, out _)) yield break;
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var later = new List<T>();
        foreach (var item in candidates)
        {
            var name = CanonicalText(title(item)).Replace("…", "", StringComparison.Ordinal);
            var words = (name + " " + CanonicalText(extra(item))).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!terms.All(term => words.Any(word => word.StartsWith(term, StringComparison.OrdinalIgnoreCase)))) continue;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                yield return item;
                if (--limit == 0) yield break;
            }
            else if (later.Count < limit) later.Add(item);
        }
        foreach (var item in later.Take(limit)) yield return item;
    }

    // Swift compares canonically equivalent spellings equally. Names can come from
    // an extension manifest, while the query can arrive from an IME or clipboard.
    private static string CanonicalText(string text)
    {
        try { return text.Normalize(); }
        catch (ArgumentException) { return text; }
    }
}
