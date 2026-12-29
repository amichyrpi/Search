using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using System.Globalization;

namespace Search.Core;

/// <summary>Warn about add-ons which may already run under a different installation ID.</summary>
public static class ExtensionNames
{
    public static string Review(string name, string id, IEnumerable<(string Id, string Name)> installed, string access)
    {
        var brand = Brand(name);
        foreach (var other in installed)
        {
            if (other.Id == id || !Similar(brand, Brand(other.Name))) continue;
            var title = Address.Clean(other.Name);
            return $"“{title}” is already installed in this profile. If you enable both extensions, both may run on the same pages.\n\n{access}";
        }
        return access;
    }

    private static bool Similar(string[] a, string[] b)
    {
        if (a.Length > b.Length) (a, b) = (b, a);
        return a.Length > 0 && b.Take(a.Length).SequenceEqual(a) &&
            (a.Length == b.Length || a.Sum(word => word.Length) >= 4);
    }

    private static string[] Brand(string name)
    {
        var value = name.Split([":", " - ", " – ", " — ", "|", "(", "®", "™"], 2, StringSplitOptions.None)[0];
        var words = new StringBuilder();
        foreach (var ch in value.Normalize(NormalizationForm.FormKD))
        {
            if (char.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            words.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        var parts = words.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var count = parts.Length;
        while (count > 1 && parts[count - 1] is "for" or "safari" or "chrome" or "extension" or "web" or "browser" or "app" or "on")
            count--;
        return parts[..count];
    }
}

public sealed partial record ExtensionEntry
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtensionSiteAccess? SiteAccess { get; init; }
}

/// <summary>Site and API declarations from the manifest of an installed extension.</summary>
public sealed record ExtensionSiteAccess
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasDevToolsPage { get; init; }
    public string? DevToolsPage { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InvalidDevToolsPage { get; init; }

    internal static bool OwnToolsPage(string raw)
    {
        // Check the package path independently of URL query and fragment.
        var path = raw.Trim().Split(['?', '#'], 2)[0];
        if (path.Length is 0 or > 4096 || path.StartsWith("//", StringComparison.Ordinal)) return false;
        for (var i = 0; i < path.Length; i++)
            if (path[i] == '%' && !Uri.IsHexEncoding(path, i)) return false;
        path = Uri.UnescapeDataString(path);
        if (path.StartsWith('/')) path = path[1..];
        if (path.Split('/').Any(piece => piece is "" or "." or ".." ||
            piece.IndexOfAny(['\\', ':', '?', '#']) >= 0 || piece.Any(char.IsControl))) return false;
        return path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
               path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
    }

    public IEnumerable<string> CompatibilityNotices()
    {
        if (InvalidDevToolsPage)
            yield return "The developer tools page must be an HTML file inside the extension.";
        else if (HasDevToolsPage)
            yield return "Extension panels can run in Developer Tools when you open them for a site the extension can access.";
        if (RequiredApis.Concat(OptionalApis).Contains("webRequestBlocking"))
            yield return "This extension requests webRequestBlocking. Some requests may go unblocked because WebView2 controls blocking permissions.";
        if (OptionalHosts.Contains("<all_urls>") && RequiredHosts.Any(pattern =>
            pattern.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            pattern.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            yield return "When this extension gives up access to all sites, WebView2 may also remove access to sites listed separately.";
    }

    // Permission to open the native chooser is distinct from screen sharing.
    // WebView2 retains its own user-activation and source selection requirements.
    public bool MayOpenCapturePicker(string id, string? source, string? requester, bool foreground) =>
        foreground && RequiredApis.Contains("desktopCapture") &&
        Uri.TryCreate(source, UriKind.Absolute, out var current) && ExtensionEntry.Owns(id, current) &&
        Uri.TryCreate(requester, UriKind.Absolute, out var frame) && ExtensionEntry.Owns(id, frame);

    public static bool IsClaudePanelFrame(string? source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri is { Scheme: "https", IsDefaultPort: true, UserInfo: "", IdnHost: "claude.ai" or "preview.claude.ai" } &&
        (uri.AbsolutePath == "/cic" || uri.AbsolutePath.StartsWith("/cic/", StringComparison.Ordinal));

    public IReadOnlyList<string> RequiredHosts { get; init; } = [];
    public IReadOnlyList<string> OptionalHosts { get; init; } = [];
    public IReadOnlyList<string> ExternalSites { get; init; } = [];
    public IReadOnlyList<ExtensionSiteScript> ContentScripts { get; init; } = [];
    public IReadOnlyList<string> RequiredApis { get; init; } = [];
    public IReadOnlyList<string> OptionalApis { get; init; } = [];
    // The WebView2 extension runtime can run a declared file content
    // script even when programmatic scripting of that same file is denied.
    // Disclose both broad and explicit patterns independently of website
    // matches, including optional and legacy host permissions.
    private IEnumerable<string> HostPatterns => RequiredHosts.Concat(OptionalHosts);
    private IEnumerable<string> ScriptPatterns => ContentScripts.SelectMany(script => script.Matches);
    [JsonIgnore]
    public bool DeclaresFileUrls => HostPatterns.Concat(ScriptPatterns).Any(ExtensionSitePatterns.IsFilePattern);

    [JsonIgnore]
    public string? LocalFileNotice => ScriptPatterns.Any(MayReachFiles)
        ? "WebView2 may run this extension’s scripts on local files you open. Those scripts can read and change the displayed page."
        : HostPatterns.Any(MayReachFiles) ? "WebView2 may let this extension access local files." : null;

    private static bool MayReachFiles(string pattern) => pattern == "<all_urls>" || ExtensionSitePatterns.IsFilePattern(pattern);

    // getAll includes required and script patterns too. Restrict removal to
    // one exact optional host already present in the runtime's active set.
    // Removing a wildcard can also remove narrower grants on other sites.
    internal bool CanRemoveHost(string pattern, IReadOnlyList<string> origins)
    {
        if (pattern.Length > 300 || !pattern.EndsWith("/*", StringComparison.Ordinal) ||
            !Uri.TryCreate(pattern, UriKind.Absolute, out var site) ||
            site is not { Scheme: "http" or "https", UserInfo: "", IsDefaultPort: true } ||
            site.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
            pattern != site.Scheme + "://" + site.IdnHost + "/*" || !origins.Contains(pattern)) return false;
        bool Covers(string candidate) => ExtensionSitePatterns.Matches(candidate, site, usePath: false);
        return OptionalHosts.Any(Covers) && !RequiredHosts.Any(Covers) && !ScriptPatterns.Any(Covers) &&
            !origins.Any(other => other != pattern && Covers(other));
    }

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
        if (LocalFileNotice is { } notice) lines.Add(notice);
        lines.AddRange(CompatibilityNotices());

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
            HasDevToolsPage = manifest.TryGetProperty("devtools_page", out var tools) &&
                tools.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tools.GetString()),
            InvalidDevToolsPage = tools.ValueKind == JsonValueKind.String && !OwnToolsPage(tools.GetString()!),
            DevToolsPage = tools.ValueKind == JsonValueKind.String && OwnToolsPage(tools.GetString()!) ? tools.GetString()!.Trim() : null,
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
