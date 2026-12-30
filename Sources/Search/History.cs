using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using PlacesHistory = Search.Core.History;

namespace Search.Core;

public static partial class History
{

    public static Uri? Kept(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var page) && page.Scheme is "http" or "https" &&
        page.Host.Length > 0 ? Address.WithoutCredentials(page) : null;

    private static double Weight(Visit visit, DateTimeOffset now) =>
        Math.Clamp(visit.Count, 0, MostVisits) * Math.Exp(-Math.Max(0, (now - visit.At).TotalDays) / 30);

    internal static List<Visit> ForDisk(List<Visit> visits)
    {
        if (visits.Count <= Cap) return visits;
        var now = DateTimeOffset.UtcNow;
        return visits.OrderByDescending(item => Weight(item, now)).Take(Cap).ToList();
    }

    internal static void Prune(List<Visit> visits)
    {
        if (visits.Count <= Cap + Slack) return;
        var now = DateTimeOffset.UtcNow;
        var important = visits.OrderByDescending(item => item.At).Take(Slack).Select(item => item.Key)
            .Concat(visits.OrderByDescending(item => Weight(item, now)).Select(item => item.Key))
            .Distinct(StringComparer.Ordinal).Take(Cap).ToHashSet(StringComparer.Ordinal);
        visits.RemoveAll(item => !important.Contains(item.Key));
    }

    public static IEnumerable<Visit> Everything(IEnumerable<Visit> visits, string filter = "")
    {
        var needle = filter.Trim();
        return visits.Where(item => Kept(item.Url) is { } link &&
            (item.Title.Length > 0 || link.AbsolutePath != "/") &&
            (needle.Length == 0 || item.Title.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                Stripped(Address.Editable(link)).Contains(needle, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.At).DistinctBy(item => item.Key);
    }

    public static Dictionary<string, int> Visits(IEnumerable<Visit> visits, IEnumerable<string> sites)
    {
        var counts = sites.Distinct(StringComparer.Ordinal).ToDictionary(key => key, _ => 0, StringComparer.Ordinal);
        var wanted = counts.Keys.Select(key =>
        {
            var bare = Stripped(key);
            var slash = bare.IndexOf('/');
            return (Key: key, Host: slash < 0 ? bare : bare[..slash], Path: slash < 0 ? "" : bare[slash..]);
        }).ToArray();
        foreach (var item in visits)
        {
            if (Kept(item.Url) is not { } link) continue;
            var host = Stripped(link.IdnHost);
            foreach (var site in wanted)
            {
                if (site.Path.Length == 0)
                {
                    if (host != site.Host && !host.EndsWith("." + site.Host, StringComparison.Ordinal)) continue;
                }
                else if (host != site.Host || !link.AbsolutePath.Equals(site.Path, StringComparison.OrdinalIgnoreCase) &&
                    !link.AbsolutePath.StartsWith(site.Path + "/", StringComparison.OrdinalIgnoreCase)) continue;
                counts[site.Key] = Math.Min(MostVisits, counts[site.Key] + Math.Clamp(item.Count, 0, MostVisits));
            }
        }
        return counts;
    }

    internal static string Stripped(string text)
    {
        text = text.Trim().ToLowerInvariant();
        if (text.StartsWith("https://", StringComparison.Ordinal)) text = text[8..];
        else if (text.StartsWith("http://", StringComparison.Ordinal)) text = text[7..];
        return text.StartsWith("www.", StringComparison.Ordinal) ? text[4..] : text;
    }

    public sealed record Ending(string Suffix, string Url);

    public static Ending? Completion(string typed, IEnumerable<(string Url, bool Bookmark)> places)
    {
        if (typed.Length == 0 || typed.Trim() != typed) return null;
        var single = typed.Length == 1;
        var candidates = single ? places.Take(1) : places.OrderBy(item => item.Bookmark).Take(3);
        foreach (var place in candidates)
        {
            if (single && place.Bookmark) return null;
            if (!Uri.TryCreate(place.Url, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http")) continue;
            var link = new UriBuilder(Address.WithoutCredentials(url)) { Fragment = "" };
            var key = Address.Editable(link.Uri);
            if (single && key.IndexOfAny(['/', '?', '#']) >= 0) continue;
            if (key.StartsWith("www.", StringComparison.OrdinalIgnoreCase) &&
                !key.StartsWith(typed, StringComparison.OrdinalIgnoreCase) &&
                link.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                link.Host = link.Host[4..];
                key = key[4..];
            }
            if (!key.StartsWith(typed, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = key[typed.Length..];
            if (!Address.TryNavigate(typed + rest, out var actual) ||
                Identity(actual.AbsoluteUri) != Identity(link.Uri.AbsoluteUri)) continue;
            return rest.Length == 0 ? null : new Ending(rest, Address.WithoutCredentials(url).AbsoluteUri);
        }
        return null;
    }

    // Fragments and trailing slashes identify positions on the same saved page.
    public static string Identity(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")) return url;
        return IdentityOf(Address.WithoutCredentials(link));
    }

    internal static string IdentityOf(Uri page) => page.GetLeftPart(UriPartial.Path).TrimEnd('/') + page.Query;

    public static IEnumerable<Visit> Recent(IEnumerable<Visit> history, IEnumerable<Tab> tabs, bool isPrivate)
    {
        if (isPrivate) return [];
        var open = tabs.Select(tab => Identity(tab.Url)).ToHashSet(StringComparer.Ordinal);
        return LatestEight(history).Where(visit => !open.Contains(visit.Key)).Take(3);
    }

    // Most libraries are newest first, but imports and clock changes can
    // reorder them. Keep the same stable top eight as Everything, validating
    // only URLs that can still qualify. Exclude open tabs after this cutoff.
    private static List<Visit> LatestEight(IEnumerable<Visit> history)
    {
        const int limit = 8;
        var recent = new List<Visit>(limit);
        foreach (var visit in history)
        {
            if (recent.Count == limit && visit.At <= recent[^1].At) continue;
            if (Kept(visit.Url) is not { } link || visit.Title.Length == 0 && link.AbsolutePath == "/") continue;
            var index = 0;
            while (index < recent.Count && recent[index].At >= visit.At) index++;
            var same = 0;
            while (same < recent.Count && recent[same].Key != visit.Key) same++;
            if (same < index) continue; // An earlier entry won, including on a tie.
            if (same < recent.Count) recent.RemoveAt(same);
            else if (recent.Count == limit) recent.RemoveAt(limit - 1);
            recent.Insert(index, visit);
        }
        return recent;
    }

    public static IEnumerable<Tab> TabOffers(string typed, IEnumerable<Tab> tabs, Tab? active)
    {
        var whole = typed.Trim();
        if (whole.Length == 0) return [];
        var words = whole.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Only five rows can be offered. Keep ties in the original tab order
        // without sorting every match for each typed prefix.
        var loose = new List<(Tab Tab, int Score)>(3);
        var pins = new List<(Tab Tab, int Score)>(2);
        foreach (var tab in tabs)
        {
            if (tab == active || tab.Url == Address.Blank || tab.Private != (active?.Private == true) ||
                Address.IsInternal(tab.Url)) continue;
            var score = TidyTitles.Relevance(tab, whole, words);
            if (score <= 0) continue;
            var best = tab.IsPin ? pins : loose;
            var limit = tab.IsPin ? 2 : 3;
            var index = 0;
            while (index < best.Count && (best[index].Score > score ||
                best[index].Score == score && best[index].Tab.LastUsed >= tab.LastUsed)) index++;
            if (index >= limit) continue;
            if (best.Count == limit) best.RemoveAt(limit - 1);
            best.Insert(index, (tab, score));
        }
        return loose.Concat(pins).Select(item => item.Tab);
    }

    public static IEnumerable<(string Label, string Url)> Places(Library library, string typed, bool afterHistory,
        Library? visitLibrary = null)
    {
        var query = typed.Trim();
        if (query.Length == 0) return [];
        var terms = Fuzzy.Words(query);
        var bookmarks = library.Bookmarks.Select(item => (Label: item.Title, item.Url));
        var kept = Direct(bookmarks);
        var visited = (visitLibrary ?? library).HistorySuggestions(query);
        var places = new List<(string Label, string Url)>(3);
        var shown = new HashSet<string>(StringComparer.Ordinal);

        if (afterHistory)
        {
            var marked = kept.ToDictionary(item => Identity(item.Url));
            foreach (var item in visited.Take(2)) Add(marked.GetValueOrDefault(Identity(item.Url), item));
            foreach (var item in kept) Add(item);
            foreach (var item in visited.Skip(2)) Add(marked.GetValueOrDefault(Identity(item.Url), item));
        }
        else
        {
            var first = visited.Count == 0 ? null : Identity(visited[0].Url);
            foreach (var item in kept)
            {
                if (places.Count == 2 && first != null && !shown.Contains(first) && Identity(item.Url) != first) break;
                Add(item);
            }
            foreach (var item in visited) Add(item);
        }

        if (places.Count < 3 && query.Length <= 80)
        {
            foreach (var item in bookmarks)
            {
                if (Fuzzy.Rank(terms, item.Label + " " + item.Url) >= 0) Add(item);
                if (places.Count == 3) break;
            }
        }
        return places;

        List<(string Label, string Url)> Direct(IEnumerable<(string Label, string Url)> source) =>
            source.Where(item => item.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                item.Url.Contains(query, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(item => Identity(item.Url))
                .OrderByDescending(item => Address.Display(item.Url).StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .Take(3).ToList();

        void Add((string Label, string Url) item)
        {
            if (places.Count < 3 && shown.Add(Identity(item.Url))) places.Add(item);
        }
    }

    internal static bool MatchesSnapshot(Visit[] snapshot, List<Visit> visits)
    {
        if (visits.Count != snapshot.Length) return false;
        for (var i = 0; i < snapshot.Length; i++)
            if (!ReferenceEquals(snapshot[i], visits[i])) return false;
        return true;
    }

    // Recording or retitling a page changes the weights and order, but it doesn't
    // change how any other URL is displayed. Key the expensive text by immutable
    // visit identity, so deleted visits aren't kept alive by the index cache.
    internal sealed record VisitText(string Label, string Url, string Domain, string Searchable, string Host,
        string Findable, string Own, int Length)
    {
        internal uint Letters { get; } = LetterMask(Findable);

        // The text is lowercase. A missing letter rules out an exact match
        // before scanning either field. Never prefilter Unicode case folds.
        internal static uint LetterMask(string text)
        {
            uint mask = 0;
            foreach (var c in text)
            {
                if (c > 127) return uint.MaxValue;
                if (c is >= 'a' and <= 'z') mask |= 1u << (c - 'a');
            }
            return mask;
        }

        internal static VisitText? Create(Visit visit)
        {
            if (Kept(visit.Url) is not { } link) return null;
            var address = Address.HistoryLabel(link.Fragment.Length == 0 ? link : new UriBuilder(link) { Fragment = "" }.Uri);
            var searchable = Stripped(address);
            var own = searchable.EndsWith('/') ? searchable[..^1] : searchable;
            var end = searchable.IndexOfAny(['/', '?', '#']);
            return new(visit.Title.Length == 0 ? address : visit.Title, visit.Url, Stripped(link.IdnHost),
                searchable, end < 0 ? searchable : searchable[..end], visit.Title.ToLowerInvariant() + " " + searchable,
                own, Encoding.UTF8.GetByteCount(address));
        }
    }

    internal sealed class SearchIndex
    {
        private readonly Visit[] snapshot;
        private readonly List<(VisitText Text, double? Popularity)> pages;
        private readonly DateTimeOffset epoch;

        internal SearchIndex(IEnumerable<Visit> visits, DateTimeOffset at, ConditionalWeakTable<Visit, VisitText>? cache = null)
        {
            snapshot = visits.ToArray();
            epoch = at;
            pages = new(snapshot.Length + Known.Length);
            var weights = new Dictionary<string, double>(snapshot.Length, StringComparer.Ordinal);
            var hosts = new HashSet<string>(StringComparer.Ordinal);
            var indexed = new List<(Visit Visit, VisitText Text)>(snapshot.Length);
            foreach (var visit in snapshot)
            {
                if (cache == null || !cache.TryGetValue(visit, out var text))
                {
                    if (VisitText.Create(visit) is not { } created) continue;
                    text = created;
                    cache?.AddOrUpdate(visit, text);
                }
                hosts.Add(text.Domain);
                indexed.Add((visit, text));
                weights.TryAdd(text.Own, 0);
            }

            // Credit only prefixes that are pages in their own right. Paths with
            // thousands of separators must not allocate a string for each one.
            var lengths = weights.Keys.Select(key => key.Length).ToHashSet();
            foreach (var (visit, text) in indexed)
            {
                var own = text.Own;
                var weight = Weight(visit, epoch);
                weights[own] += weight;
                for (var n = 0; n < own.Length; n++)
                {
                    if (own[n] is not ('/' or '?' or '#')) continue;
                    if (lengths.Contains(n) && weights.TryGetValue(own[..n], out var value)) weights[own[..n]] = value + weight;
                    if (own[n] != '/') break;
                }
            }

            foreach (var (_, text) in indexed) pages.Add((text, weights[text.Own]));
            foreach (var (host, title) in Known)
                if (!hosts.Contains(host))
                    pages.Add((new(title, "https://" + host + "/", host, host, host, title.ToLowerInvariant() + " " + host,
                        host, Encoding.UTF8.GetByteCount(host)), null));
        }

        internal bool Current(List<Visit> visits) => MatchesSnapshot(snapshot, visits);

        internal List<(string Label, string Url)> Find(string typed, int limit, DateTimeOffset now)
        {
            var query = Stripped(typed);
            if (query.Length == 0 || limit <= 0) return [];
            var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var canSearchText = Encoding.UTF8.GetByteCount(query) >= 3;
            var letters = VisitText.LetterMask(query);
            var ascii = letters != uint.MaxValue;
            var fade = Math.Exp(-Math.Max(0, (now - epoch).TotalDays) / 30);
            var best = new List<(VisitText Page, double Score)>();
            foreach (var (page, popularity) in pages)
            {
                if (ascii && (page.Letters & letters) != letters) continue;
                var comparison = ascii && page.Letters != uint.MaxValue ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if (page.Searchable.StartsWith(query, StringComparison.Ordinal)) Offer(page, popularity, 4);
                else if (Fuzzy.StartsWord(query, page.Host, comparison)) Offer(page, popularity, 3);
                else if (canSearchText)
                {
                    var fit = 2;
                    foreach (var word in words)
                    {
                        if (!page.Findable.Contains(word, StringComparison.Ordinal)) { fit = 0; break; }
                        if (fit == 2 && !Fuzzy.StartsWord(word, page.Findable, comparison)) fit = 1;
                    }
                    if (fit != 0) Offer(page, popularity, fit);
                }
            }
            if (best.Count < limit && query.Length is >= 4 and <= 80)
            {
                // A spelling correction can lose a letter, but NearlyLowercase
                // still requires every word's initial, even when transposed.
                uint initials = 0;
                foreach (var word in words)
                    if (word[0] is >= 'a' and <= 'z') initials |= 1u << (word[0] - 'a');
                foreach (var (page, popularity) in pages)
                {
                    if (ascii && (page.Letters & initials) != initials) continue;
                    if (Fuzzy.MatchLowercase(words, page.Findable, ascii) == 0) Offer(page, popularity, 1);
                }
            }
            return best.Select(item => (item.Page.Label, item.Page.Url)).ToList();

            void Offer(VisitText page, double? popularity, int fit)
            {
                var score = fit * (popularity is { } weight ? Math.Log(2 + weight * fade) : Math.Log(1.5));
                if (best.Count == limit)
                {
                    var last = best[^1];
                    if (score < last.Score || score == last.Score && page.Length >= last.Page.Length) return;
                }
                // Avoid a capturing predicate for every matching history item.
                var index = 0;
                while (index < best.Count)
                {
                    var other = best[index];
                    if (score > other.Score || score == other.Score && page.Length < other.Page.Length) break;
                    index++;
                }
                if (index >= limit) return;
                best.Insert(index, (page, score));
                if (best.Count > limit) best.RemoveAt(limit);
            }
        }
    }

    public static List<(string Label, string Url)> Suggestions(IEnumerable<Visit> visits, string typed,
        int limit = 5, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        return new SearchIndex(visits, now).Find(typed, limit, now);
    }
}

public sealed partial class Library
{
    public event Action? HistoryChanged;
    private PlacesHistory.SearchIndex? searchIndex;
    private ConditionalWeakTable<Visit, PlacesHistory.VisitText>? visitText;
    private readonly Dictionary<Guid, Library> spaceHistories = [];
    private bool spaceHistoriesSeeded;

    // Keep each space's visit index and notifications in memory, and only its visits on disk.
    // The presence of this property, including an empty map, marks the legacy history migration.
    [JsonPropertyName("SpaceHistory")]
    public Dictionary<Guid, List<Visit>> SavedSpaceHistory
    {
        get => spaceHistories.Where(item => item.Value.History.Count != 0)
            .ToDictionary(item => item.Key, item => item.Value.SavedHistory);
        set
        {
            spaceHistoriesSeeded = true;
            spaceHistories.Clear();
            if (value == null) return;
            foreach (var (space, visits) in value)
            {
                var history = HistoryFor(space);
                history.SavedHistory = visits;
                history.LoadHistory();
            }
        }
    }

    public Library HistoryFor(Guid? space)
    {
        if (space is not { } id) return this;
        if (!spaceHistories.TryGetValue(id, out var history)) spaceHistories[id] = history = new();
        return history;
    }

    public IEnumerable<Visit> HistoryAcrossSpaces() =>
        History.Concat(spaceHistories.Values.SelectMany(history => history.History));

    public void SeedSpaceHistories(IEnumerable<Guid> spaces)
    {
        if (spaceHistoriesSeeded) return;
        spaceHistoriesSeeded = true;
        foreach (var space in spaces) HistoryFor(space).ImportHistory(History);
    }

    public void ForgetSpaceHistory(Guid space)
    {
        if (spaceHistories.TryGetValue(space, out var history)) history.ForgetVisitsSince(null);
    }

    internal List<(string Label, string Url)> HistorySuggestions(string query)
    {
        var now = DateTimeOffset.UtcNow;
        if (searchIndex == null || !searchIndex.Current(History)) searchIndex = new(History, now, visitText ??= new());
        return searchIndex.Find(query, 3, now);
    }

    // Keep at most one site's fifty suggestions per visit library. A new
    // keyword or a history change must never reuse another site's terms.
    private (string Template, Visit[] Visits, string[] Terms)? siteSuggestions;

    internal IReadOnlyList<string> PastSearches(SearchSite site)
    {
        if (siteSuggestions is { } cached && site.Template == cached.Template &&
            PlacesHistory.MatchesSnapshot(cached.Visits, History)) return cached.Terms;
        var terms = SiteSearch.Past(site, History).ToArray();
        siteSuggestions = (site.Template, History.ToArray(), terms);
        return terms;
    }

    private void PublishHistory()
    {
        siteSuggestions = null;
        searchIndex = null;
        HistoryChanged?.Invoke();
    }

    public void Record(Tab tab, DateTimeOffset? at = null, Uri? typedAddress = null)
    {
        if (tab.Private || PlacesHistory.Kept(tab.Url) is not { } page) return;
        var now = at ?? DateTimeOffset.UtcNow;
        var title = tab.Title ?? "";
        if (title == tab.Url) title = page.AbsoluteUri;
        AddPage(page, title);
        if (typedAddress != null && PlacesHistory.Kept(typedAddress.AbsoluteUri) is { } source &&
            PlacesHistory.Stripped(source.IdnHost) != PlacesHistory.Stripped(page.IdnHost))
            AddPage(source, title);
        PlacesHistory.Prune(History);
        PublishHistory();

        void AddPage(Uri address, string name)
        {
            if (address.AbsolutePath != "/") Add(address.GetLeftPart(UriPartial.Authority) + "/", "", true);
            Add(address.AbsoluteUri, name, false);
        }

        void Add(string url, string name, bool credit)
        {
            var key = PlacesHistory.Identity(url);
            var existing = History.FindIndex(item => item.Key == key);
            var count = 1;
            if (existing >= 0)
            {
                var previous = History[existing];
                History.RemoveAt(existing);
                count = Math.Clamp(previous.Count, 0, PlacesHistory.MostVisits - 1) + 1;
                if (name.Length == 0) name = previous.Title;
                if (credit) url = previous.Url;
            }
            History.Insert(0, new(name, url, now, count));
        }
    }

    // A first title needs its own save. Later title-only changes are saved with the next visit or exit.
    public bool Retitle(string url, string title)
    {
        if (string.IsNullOrEmpty(title)) return false;
        if (title == url && PlacesHistory.Kept(url) is { } page) title = page.AbsoluteUri;
        var key = PlacesHistory.Identity(url);
        var index = History.FindIndex(item => item.Key == key);
        if (index < 0 || History[index].Title == title) return false;
        var firstTitle = string.IsNullOrEmpty(History[index].Title);
        History[index] = History[index] with { Title = title };
        PublishHistory();
        return firstTitle;
    }

    public void LoadHistory() => MergeHistory(History, loading: true);

    public int ImportHistory(IEnumerable<Visit> visits) => MergeHistory(visits, loading: false);

    private int MergeHistory(IEnumerable<Visit> visits, bool loading)
    {
        var pages = loading ? new Dictionary<string, Visit>(History.Count, StringComparer.Ordinal) :
            History.DistinctBy(item => item.Key).ToDictionary(item => item.Key, StringComparer.Ordinal);
        var changes = loading ? null : new HashSet<string>(StringComparer.Ordinal);
        var hasCredits = false;
        var hasAlternateOrigin = false;
        foreach (var raw in visits)
        {
            if (raw == null || PlacesHistory.Kept(raw.Url) is not { } page) continue;
            var title = raw.Title == raw.Url ? page.AbsoluteUri : raw.Title ?? "";
            var bounded = Math.Clamp(raw.Count, 0, PlacesHistory.MostVisits);
            // A saved, canonical visit already has its identity. Still check
            // the key because a record copied with a new Url can carry the old key.
            var next = raw.Url == page.AbsoluteUri && raw.Title == title && raw.Count == bounded &&
                raw.Key == PlacesHistory.IdentityOf(page) ? raw : new Visit(title, page.AbsoluteUri, raw.At, bounded);
            if (loading)
            {
                hasCredits |= title.Length == 0 && page.AbsolutePath == "/";
                // A plain HTTPS-only history already credits its exact origins.
                // Leave legacy, international and non-DNS forms to the migration.
                if (!hasAlternateOrigin && (page.Scheme != "https" || !page.IsDefaultPort ||
                    page.HostNameType != UriHostNameType.Dns || page.Host != page.IdnHost ||
                    page.Host.StartsWith("www.", StringComparison.Ordinal) || page.OriginalString.Contains('@')))
                    hasAlternateOrigin = true;
            }
            if (pages.TryGetValue(next.Key, out var previous))
            {
                var newest = next.At > previous.At;
                // Old local logs contain individual visits. Re-importing an export must be idempotent.
                var count = loading ? Math.Min(PlacesHistory.MostVisits, previous.Count + next.Count) :
                    Math.Max(previous.Count, next.Count);
                var useNewTitle = previous.Title.Length == 0 || loading && newest && next.Title.Length != 0;
                next = new Visit(useNewTitle ? next.Title : previous.Title, loading && newest ? next.Url : previous.Url,
                    newest ? next.At : previous.At, count);
                if (next == previous) continue;
            }
            pages[next.Key] = next;
            changes?.Add(next.Key);
        }
        if (changes is { Count: 0 }) return 0;
        if (hasCredits && hasAlternateOrigin) RehomeCredits(pages);
        History = pages.Values.OrderByDescending(item => item.At).ToList();
        PlacesHistory.Prune(History);
        PublishHistory();
        return changes?.Count ?? pages.Count;
    }

    // Older stores credited HTTPS on the bare host for every deep page,
    // even when the visits were actually HTTP, www or a nonstandard port.
    private static void RehomeCredits(Dictionary<string, Visit> pages)
    {
        var homes = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        foreach (var visit in pages.Values)
        {
            if (PlacesHistory.Kept(visit.Url) is not { } link || link.AbsolutePath == "/") continue;
            var host = link.IdnHost;
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            if (!homes.TryGetValue(host, out var origins)) homes[host] = origins = new(StringComparer.Ordinal);
            var key = link.GetLeftPart(UriPartial.Authority);
            origins[key] = origins.GetValueOrDefault(key) + visit.Count;
        }
        foreach (var entry in pages.Values.Where(item => item.Title.Length == 0).ToArray())
        {
            if (PlacesHistory.Kept(entry.Url) is not { Scheme: "https", IsDefaultPort: true, Query.Length: 0,
                    AbsolutePath: "/" } page || page.IdnHost.StartsWith("www.", StringComparison.Ordinal) ||
                !homes.TryGetValue(page.IdnHost, out var origins) || origins.ContainsKey(entry.Key)) continue;
            var destination = origins.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).First().Key;
            pages.Remove(entry.Key);
            if (pages.TryGetValue(destination, out var current))
                pages[destination] = current with
                {
                    At = current.At > entry.At ? current.At : entry.At,
                    Count = Math.Min(PlacesHistory.MostVisits, current.Count + entry.Count)
                };
            else pages[destination] = new Visit("", destination + "/", entry.At, entry.Count);
        }
    }

    public int ForgetHistory(IEnumerable<string> selected)
    {
        var keys = selected.ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return 0;
        var orphaned = new HashSet<string>(StringComparer.Ordinal);
        var stillUsed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in History)
            if (PlacesHistory.Kept(item.Url) is { } page && page.AbsolutePath != "/")
                (keys.Contains(item.Key) ? orphaned : stillUsed).Add(page.GetLeftPart(UriPartial.Authority));
        orphaned.ExceptWith(stillUsed);
        return RemoveHistory(item => keys.Contains(item.Key) || item.Title.Length == 0 && orphaned.Contains(item.Key));
    }

    public int ForgetHistorySince(DateTimeOffset? cutoff)
    {
        ClearArchive(cutoff);
        var removed = ForgetVisitsSince(cutoff);
        foreach (var history in spaceHistories.Values.ToArray()) removed += history.ForgetVisitsSince(cutoff);
        return removed;
    }

    public int ForgetVisitsSince(DateTimeOffset? cutoff) =>
        RemoveHistory(item => cutoff == null || item.At >= cutoff.Value);

    private int RemoveHistory(Predicate<Visit> remove)
    {
        var count = History.RemoveAll(remove);
        if (count != 0) PublishHistory();
        return count;
    }
}
