using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed record AppGrant(string Site, string Id, string Name);

public sealed partial class Preferences
{
    [JsonPropertyName("privacy.appSites"), JsonConverter(typeof(AppGrantConverter))]
    public List<AppGrant> AppSites { get; set; } = [];
}

public sealed class AppGrantConverter : JsonConverter<List<AppGrant>>
{
    public override bool HandleNull => true;
    public override List<AppGrant> Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
        List<AppGrant> result = [];
        foreach (var entry in document.RootElement.EnumerateArray())
        {
            try
            {
                if (entry.Deserialize<AppGrant>(options) is { Site.Length: > 0, Id.Length: > 0, Name.Length: > 0 } pair &&
                    !AppSites.Allows(result, pair.Site, pair.Id)) result.Add(pair);
            }
            catch (JsonException) { }
        }
        return result;
    }

    public override void Write(Utf8JsonWriter writer, List<AppGrant> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}

public static class AppSites
{
    private static bool Secure(Uri? url) => url is { IsAbsoluteUri: true, Scheme: "https" } ||
        url is { IsAbsoluteUri: true, Scheme: "http", IdnHost: "127.0.0.1" or "localhost" or "::1" };

    public static string? Site(Uri? top, Uri? frame) =>
        Secure(top) && Secure(frame) && BlockedPopups.Site(top) is { Length: > 0 } site &&
        site == BlockedPopups.Site(frame) ? site : null;

    public static bool MayAsk(Uri? top, Uri? frame, bool clicked) =>
        BlockedPopups.Site(top) is { Length: > 0 } site && BlockedPopups.Site(frame) is { Length: > 0 } asker &&
        (site == asker || clicked);

    public static string Offer(string site, string app, bool isPrivate) => isPrivate
        ? $"Allow {site} to open {app} in this tab" : $"Always allow {site} to open {app}";

    public static bool Allows(IEnumerable<AppGrant> grants, string? site, string? id) =>
        !string.IsNullOrEmpty(site) && !string.IsNullOrEmpty(id) && grants.Any(pair => pair.Site == site && pair.Id == id);

    public static bool Allowed(Preferences prefs, Tab? tab, string? site, string? id) =>
        Allows(prefs.AppSites, site, id) || tab is { Private: true } && Allows(tab.Popups.AppSites, site, id);

    public static void Allow(Preferences prefs, Tab? tab, bool isPrivate, AppGrant pair)
    {
        var grants = isPrivate || tab?.Private == true ? tab?.Popups.AppSites : prefs.AppSites;
        if (grants != null && !string.IsNullOrWhiteSpace(pair.Site) && !string.IsNullOrWhiteSpace(pair.Id) &&
            !Allows(grants, pair.Site, pair.Id)) grants.Add(pair);
    }

    // Only application links reach the Windows protocol launcher. In particular,
    // shell namespaces, file paths and internal browser URLs are not app links.
    public static Uri? Target(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 8192 || text.Any(c =>
                char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '"' or '<' or '>') ||
            !Uri.TryCreate(text, UriKind.Absolute, out var link) || link.Scheme.Length < 2 ||
            link.UserInfo.Length != 0 || !link.IsWellFormedOriginalString()) return null;
        var scheme = link.Scheme;
        if (scheme is "http" or "https" or "file" or "ftp" or "ws" or "wss" or "mailto" or "javascript" or
            "data" or "blob" or "about" or "search" or "search-ms" or "shell" or "vbscript" or "filesystem" or
            "view-source" or "devtools" or "resource" or "res" or "edge" or "chrome" ||
            scheme.StartsWith("chrome-", StringComparison.Ordinal) || scheme.StartsWith("edge-", StringComparison.Ordinal) ||
            scheme.StartsWith("ms-", StringComparison.Ordinal) && scheme != "ms-teams" ||
            scheme.StartsWith("microsoft-", StringComparison.Ordinal))
            return null;
        if (Uri.UnescapeDataString(text).Any(c => char.IsControl(c) || c is '\\' or '"')) return null;
        if (scheme == "tel") return text.Length > 4 && text[4..].All(c =>
            char.IsAsciiDigit(c) || c is '+' or '-' or '(' or ')' or '.') && text.Any(char.IsAsciiDigit) ? link : null;
        return link.Host.Length != 0 && text.AsSpan(scheme.Length).StartsWith("://") ? link : null;
    }
}
