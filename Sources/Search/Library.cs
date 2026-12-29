using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed record Visit(string Title, string Url, DateTimeOffset At,
    [property: JsonConverter(typeof(Visit.CountConverter))] int Count = 1)
{
    [JsonIgnore] public string Key { get; } = History.Identity(Url);

    // Older histories can contain 64-bit counts. A single oversized counter
    // must not make the entire profile unreadable.
    internal sealed class CountConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            (int)Math.Clamp(reader.GetInt64(), 0, History.MostVisits);

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(Math.Clamp(value, 0, History.MostVisits));
    }
}
public record SitePreferences
{
    public bool? BlockAds { get; set; }
    public bool AllowAutoplay { get; set; }
    public bool NoFloat { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoCheckoutCardOffers { get; set; }
    public bool? Darken { get; set; }
    public double? Zoom { get; set; }
    public string Css { get; set; } = "";
    public List<string> Hidden { get; set; } = [];
}

public class ExtensionCatalog
{
    public Dictionary<string, string> ExtensionFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ExtensionEntry> ExtensionPages { get; set; } = new(StringComparer.Ordinal);
    public string[] ExtensionPinOrder { get; set; } = [];
    // Both ends receive the same generation only after an approved copy.
    // A separate installation of the same ID must never join implicitly.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, Guid>? ExtensionCopyGroups { get; set; }

    public string[] PinnedExtensionIds() => ExtensionPins.Ordered(
        ExtensionPages.Where(pair => pair.Value.Pinned).Select(pair => pair.Key).ToArray(), ExtensionPinOrder);

    public void PinExtension(string id, bool pin)
    {
        if (!ExtensionPages.TryGetValue(id, out var entry)) return;
        ExtensionPinOrder = ExtensionPins.Pinning(id, pin, PinnedExtensionIds());
        entry.Pinned = pin;
    }

    public void ForgetExtension(string id)
    {
        ExtensionCopyGroups?.Remove(id);
        ExtensionPages.Remove(id);
        ExtensionPinOrder = PinnedExtensionIds();
    }
}

public sealed partial class Library : ExtensionCatalog
{
    public string? ProfileLabel { get; set; }
    public List<SpacesExport.Pin> SharedPins { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SplitShape>? SharedSplits { get; set; }
    [JsonIgnore] public List<Visit> History { get; set; } = [];
    [JsonPropertyName("History")]
    public List<Visit> SavedHistory
    {
        get => global::Search.Core.History.ForDisk(History);
        set => History = value ?? [];
    }
    public List<Download> Downloads { get; set; } = [];
    public Dictionary<string, SitePreferences> Sites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SiteSearches { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SearchSite> LearnedSearches { get; set; } = [];

    public void KeepSearch(SearchSite site)
    {
        if (LearnedSearches.Any(item => item.Host == site.Host) ||
            SiteSearch.Adopt(site.Host, site.Template) is not { } verified) return;
        LearnedSearches.Add(verified);
        if (LearnedSearches.Count > SiteSearch.MaximumLearned)
            LearnedSearches.RemoveRange(0, LearnedSearches.Count - SiteSearch.MaximumLearned);
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ExtensionCatalog>? SeparateExtensionStores { get; set; }

    public ExtensionCatalog ExtensionsFor(string profile, string store)
    {
        if (profile.Equals(store, StringComparison.OrdinalIgnoreCase)) return this;
        SeparateExtensionStores ??= new(StringComparer.Ordinal);
        if (!SeparateExtensionStores.TryGetValue(store, out var catalog))
            SeparateExtensionStores[store] = catalog = new();
        return catalog;
    }

    public SitePreferences Site(Uri uri)
    {
        if (!Sites.TryGetValue(uri.IdnHost, out var site))
            Sites[uri.IdnHost] = site = new SitePreferences();
        return site;
    }

    public IEnumerable<(string Label, string Url)> Offers(string typed, bool afterHistory = false) =>
        global::Search.Core.History.Places(this, typed, afterHistory);
}
