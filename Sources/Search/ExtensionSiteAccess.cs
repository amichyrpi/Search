using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial record ExtensionEntry
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtensionSiteAccess? SiteAccess { get; init; }
}

/// <summary>Site and API declarations from the manifest of an installed extension.</summary>
public sealed record ExtensionSiteAccess
{
    public IReadOnlyList<string> RequiredHosts { get; init; } = [];
    public IReadOnlyList<string> OptionalHosts { get; init; } = [];
    public IReadOnlyList<string> ExternalSites { get; init; } = [];
    public IReadOnlyList<ExtensionSiteScript> ContentScripts { get; init; } = [];
    public IReadOnlyList<string> RequiredApis { get; init; } = [];
    public IReadOnlyList<string> OptionalApis { get; init; } = [];

    // A changed script may cover more pages even when its match list is
    // unchanged, for example when it drops an exclusion. Only skip review
    // when an earlier declaration covers the entire new declaration.
    public bool RequiresReview(ExtensionSiteAccess? previous)
    {
        if (previous == null) return true;
        return RequiredApis.Except(previous.RequiredApis).Any() ||
            RequiredHosts.Except(previous.RequiredHosts).Any() ||
            OptionalApis.Except(previous.OptionalApis.Concat(previous.RequiredApis)).Any() ||
            OptionalHosts.Except(previous.OptionalHosts.Concat(previous.RequiredHosts)).Any() ||
            ExternalSites.Except(previous.ExternalSites).Any() ||
            ContentScripts.Any(script => !previous.ContentScripts.Any(prior => prior.Covers(script)));
    }

    public string InstallSummary()
    {
        var lines = new List<string>();
        if (RequiredApis.Contains("nativeMessaging", StringComparer.Ordinal))
            lines.Add("Can communicate with compatible desktop apps.");
        else if (OptionalApis.Contains("nativeMessaging", StringComparer.Ordinal))
            lines.Add("May request permission to communicate with compatible desktop apps.");

        Add("Required APIs", RequiredApis);
        Add("Requested sites", RequiredHosts);
        Add("Content scripts", ContentScripts.SelectMany(script => script.Matches));
        Add("Sites that can message this extension", ExternalSites);
        Add("Optional APIs", OptionalApis);
        Add("Optional sites", OptionalHosts);
        return lines.Count == 0 ? "No permissions listed" : string.Join("\n", lines);

        // Keep the native confirmation readable even for large filter extensions.
        // Report omitted entries in each group and surface broad access first.
        void Add(string heading, IEnumerable<string> values)
        {
            var items = values.Select(Address.Clean).Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(value => value is "<all_urls>" or "*://*/*" or "http://*/*" or "https://*/*" or "nativeMessaging")
                .ToArray();
            if (items.Length == 0) return;
            var shown = new List<string>();
            var remaining = 180;
            foreach (var item in items)
            {
                if (shown.Count > 0 && item.Length > remaining) break;
                shown.Add(item.Length > remaining ? item[..remaining] + "…" : item);
                remaining -= item.Length + 2;
            }
            var more = items.Length - shown.Count;
            lines.Add(heading + "  " + string.Join(", ", shown) + (more == 0 ? "" : $" (and {more} more)"));
        }
    }

    public static ExtensionSiteAccess? Read(JsonElement manifest)
    {
        if (manifest.ValueKind != JsonValueKind.Object) return null;

        var permissions = Values(manifest, "permissions");
        var optional = Values(manifest, "optional_permissions");
        var scripts = new List<ExtensionSiteScript>();
        if (manifest.TryGetProperty("content_scripts", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var script in entries.EnumerateArray())
            {
                if (script.ValueKind != JsonValueKind.Object) continue;
                var matches = Values(script, "matches");
                if (matches.Length > 0)
                    scripts.Add(new ExtensionSiteScript(matches, Values(script, "exclude_matches"),
                        Values(script, "include_globs"), Values(script, "exclude_globs"))
                    {
                        AllFrames = Flag("all_frames"), MatchAboutBlank = Flag("match_about_blank"),
                        MatchOriginAsFallback = Flag("match_origin_as_fallback")
                    });
                bool Flag(string key) => script.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
            }
        }

        return new ExtensionSiteAccess
        {
            RequiredHosts = Values(manifest, "host_permissions").Concat(permissions.Where(IsPattern)).Distinct(StringComparer.Ordinal).ToArray(),
            OptionalHosts = Values(manifest, "optional_host_permissions").Concat(optional.Where(IsPattern)).Distinct(StringComparer.Ordinal).ToArray(),
            ExternalSites = manifest.TryGetProperty("externally_connectable", out var external) &&
                external.ValueKind == JsonValueKind.Object ? Values(external, "matches") : [],
            ContentScripts = scripts,
            RequiredApis = permissions.Where(value => !IsPattern(value)).ToArray(),
            OptionalApis = optional.Where(value => !IsPattern(value)).ToArray()
        };
    }

    /// <summary>Compares a web page to manifest declarations for display.</summary>
    public ExtensionSiteRequests RequestsFor(Uri? page)
    {
        if (page is not { IsAbsoluteUri: true, Scheme: "http" or "https" }) return ExtensionSiteRequests.None;

        var result = ExtensionSiteRequests.None;
        if (RequiredHosts.Any(pattern => ExtensionSitePatterns.Matches(pattern, page, usePath: false)))
            result |= ExtensionSiteRequests.RequiredHost;
        if (OptionalHosts.Any(pattern => ExtensionSitePatterns.Matches(pattern, page, usePath: false)))
            result |= ExtensionSiteRequests.OptionalHost;
        if (ContentScripts.Any(script => script.MatchesPage(page)))
            result |= ExtensionSiteRequests.ContentScript;
        if (ExternalSites.Any(pattern => ExtensionSitePatterns.MatchesExternal(pattern, page)))
            result |= ExtensionSiteRequests.ExternalMessaging;
        return result;
    }

    private static bool IsPattern(string value) => value == "<all_urls>" || value.Contains("://", StringComparison.Ordinal);

    private static string[] Values(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal).ToArray()
            : [];
}

public sealed record ExtensionSiteScript(IReadOnlyList<string> Matches, IReadOnlyList<string> ExcludeMatches,
    IReadOnlyList<string> IncludeGlobs, IReadOnlyList<string> ExcludeGlobs)
{
    public bool AllFrames { get; init; }
    public bool MatchAboutBlank { get; init; }
    public bool MatchOriginAsFallback { get; init; }

    internal bool Covers(ExtensionSiteScript next) =>
        (!next.AllFrames || AllFrames) && (!next.MatchAboutBlank || MatchAboutBlank) &&
        (!next.MatchOriginAsFallback || MatchOriginAsFallback) &&
        !next.Matches.Except(Matches).Any() && !ExcludeMatches.Except(next.ExcludeMatches).Any() &&
        !ExcludeGlobs.Except(next.ExcludeGlobs).Any() &&
        (IncludeGlobs.Count == 0 || next.IncludeGlobs.Count > 0 && !next.IncludeGlobs.Except(IncludeGlobs).Any());

    internal bool MatchesPage(Uri page)
    {
        if (!Matches.Any(pattern => ExtensionSitePatterns.Matches(pattern, page, usePath: true)) ||
            ExcludeMatches.Any(pattern => ExtensionSitePatterns.Matches(pattern, page, usePath: true))) return false;

        var url = page.AbsoluteUri;
        return (IncludeGlobs.Count == 0 || IncludeGlobs.Any(pattern => ExtensionSitePatterns.Glob(pattern, url, questionWildcard: true))) &&
            !ExcludeGlobs.Any(pattern => ExtensionSitePatterns.Glob(pattern, url, questionWildcard: true));
    }
}

[Flags]
public enum ExtensionSiteRequests
{
    None = 0,
    RequiredHost = 1,
    OptionalHost = 2,
    ContentScript = 4,
    ExternalMessaging = 8
}
