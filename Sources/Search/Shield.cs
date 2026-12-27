using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public static class Shield
{
    private static readonly JsonDocument Rules = LoadRules();
    private static readonly string[] Trackers = Read("unwanted");
    public static IReadOnlyList<string> Cosmetics { get; } = Array.AsReadOnly(Read("slots"));

    private static readonly HashSet<string> ClickIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "gbraid", "wbraid", "msclkid", "mc_eid", "igshid", "igsh",
        "ttclid", "twclid", "yclid", "_hsenc", "_hsmi", "mkt_tok"
    };
    private static readonly HashSet<string> Signatures = new(StringComparer.OrdinalIgnoreCase)
    {
        "x-amz-signature", "x-goog-signature", "signature", "sig"
    };

    // WebPrivacy supplies the Mac rules at runtime. On Windows, use the Safari 27.2
    // private browsing measurements at https://privacytests.org/private and the
    // existing ad-click rules. Campaign and sharing tags stay on navigation.
    private static readonly HashSet<string> NavigationClickIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "__hsfp", "__hssc", "__hstc", "__s", "_hsenc", "_openstat", "dclid", "fbclid", "gbraid", "gclid",
        "hsCtaTracking", "mc_eid", "mkt_tok", "ml_subscriber", "ml_subscriber_hash", "msclkid", "oly_anon_id",
        "oly_enc_id", "rb_clickid", "s_cid", "ttclid", "twclid", "vero_conv", "vero_id", "wbraid", "wickedid", "yclid"
    };

    public static Uri RemoveClickIdentifiers(Uri address)
    {
        if (address.Scheme is not ("http" or "https") || address.Query.Length < 2) return address;
        var fields = Address.EscapedQuery(address)[1..].Split('&');
        // WebKit's default filtering allows one literal three-digit byte value per key.
        var lowEntropy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = fields.Where(field =>
        {
            var name = QueryName(field);
            if (!NavigationClickIds.Contains(name)) return true;
            return field.Length == name.Length + 4 && field[name.Length] == '=' &&
                field.StartsWith(name, StringComparison.Ordinal) &&
                byte.TryParse(field.AsSpan(name.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                lowEntropy.Add(name);
        }).ToArray();
        return kept.Length == fields.Length ? address : WithQuery(address, kept);
    }

    private static Uri WithQuery(Uri address, string[] fields) =>
        new UriBuilder(address) { Query = fields.Length == 0 ? "" : "?" + string.Join('&', fields) }.Uri;

    private static string QueryName(string field) =>
        Uri.UnescapeDataString(field.Split('=', 2)[0].Replace('+', ' '));

    private static JsonDocument LoadRules()
    {
        using var resource = typeof(Shield).Assembly.GetManifestResourceStream("Search.Core.Shield.json")
            ?? throw new InvalidOperationException("The Search blocker rules are missing.");
        return JsonDocument.Parse(resource);
    }

    private static string[] Read(string name) =>
        Rules.RootElement.GetProperty(name).EnumerateArray().Select(value => value.GetString()!).ToArray();

    public static string? NormalizedHost(string input)
    {
        var text = input.Trim().ToLowerInvariant();
        if (!text.Contains("://")) text = "http://" + text;
        var begin = text.IndexOf("://", StringComparison.Ordinal) + 3;
        if (text.AsSpan(begin).StartsWith("*.")) text = text.Remove(begin, 2);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url)) return null;
        var host = url.Host.TrimEnd('.');
        if (host.StartsWith("www.", StringComparison.Ordinal) && host[4..].Contains('.')) host = host[4..];
        return host.Length > 0 && !host.StartsWith('.') && !host.Contains("..") &&
            host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? host : null;
    }

    public static bool Paused(IEnumerable<string> sites, string host)
    {
        host = host.Trim('.');
        return sites.Any(site => host.Equals(site, StringComparison.OrdinalIgnoreCase) ||
            site.Contains('.') && HostMatches(host, site));
    }

    public static bool Blocks(Uri request, Uri? page)
    {
        if (page is null)
            return false;
        if (HostMatches(page.IdnHost, "soundcloud.com") &&
            (HostMatches(request.IdnHost, "adswizz.com") || HostMatches(request.IdnHost, "htlbid.com") ||
             request.IdnHost == "api-v2.soundcloud.com" && request.AbsolutePath.StartsWith("/audio-ads", StringComparison.Ordinal)))
            return true;
        return Trackers.Any(domain => HostMatches(request.IdnHost, domain) && !HostMatches(page.IdnHost, domain));
    }

    public static Uri CleanLink(Uri address)
    {
        if (address.Scheme is not ("http" or "https") || address.Query.Length < 2)
            return address;
        var clean = CleanCopyQuery(Address.EscapedQuery(address)[1..], address.IdnHost);
        return clean == null ? address : WithQuery(address, clean);
    }

    public static string CleanLinkForCopy(Uri address)
    {
        var copied = Address.ForCopy(address);
        if (address.Scheme is not ("http" or "https") || address.Query.Length < 2) return copied;

        var begin = copied.IndexOf('?');
        var end = copied.IndexOf('#', begin);
        if (end < 0) end = copied.Length;
        var query = copied[(begin + 1)..end];
        var clean = CleanCopyQuery(query, address.IdnHost);
        if (clean == null) return copied;
        var queryPart = clean.Length == 0 ? "" : "?" + string.Join('&', clean);
        return copied[..begin] + queryPart + copied[end..];
    }

    private static string[]? CleanCopyQuery(string query, string host)
    {
        var fields = query.Split('&');
        var names = fields.Select(QueryName).ToArray();
        if (names.Any(Signatures.Contains)) return null;
        host = host.TrimEnd('.');
        var share = HostMatches(host, "youtube.com") || HostMatches(host, "youtu.be") || HostMatches(host, "spotify.com");
        var clean = fields.Where((_, index) =>
        {
            var key = names[index];
            return !key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) && !ClickIds.Contains(key) &&
                !(share && key.Equals("si", StringComparison.OrdinalIgnoreCase));
        }).ToArray();
        return clean.Length == fields.Length ? null : clean;
    }

    private static bool HostMatches(string host, string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
}
