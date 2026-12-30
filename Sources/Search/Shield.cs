using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public static class Shield
{
    private static readonly JsonDocument Rules = LoadRules();
    private static readonly string[] Trackers = Read("unwanted");
    public static IReadOnlyList<string> Cosmetics { get; } = Array.AsReadOnly(Read("slots"));
    public static IReadOnlyList<string> YouTubeCosmetics { get; } = Array.AsReadOnly(Read("youtubeSlots"));

    private static readonly string[] YouTubeAdPaths = Read("youtubePaths");
    internal static IReadOnlyDictionary<string, string[]> SiteCosmetics { get; } =
        Rules.RootElement.GetProperty("siteSlots").Deserialize<Dictionary<string, string[]>>()!;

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
    // WebKit matches the decoded key exactly, including mixed-case keys such
    // as hsCtaTracking. Clean Link has its own case-insensitive rules.
    private static readonly HashSet<string> NavigationClickIds = new(StringComparer.Ordinal)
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
        HashSet<string>? lowEntropy = null;
        var kept = fields.Where(field =>
        {
            var name = QueryName(field);
            if (!NavigationClickIds.Contains(name)) return true;
            return field.Length == name.Length + 4 && field[name.Length] == '=' &&
                field.StartsWith(name, StringComparison.Ordinal) &&
                byte.TryParse(field.AsSpan(name.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
                (lowEntropy ??= new(StringComparer.Ordinal)).Add(name);
        }).ToArray();
        return kept.Length == fields.Length ? address : WithQuery(address, kept);
    }

    private static Uri WithQuery(Uri address, string[] fields) =>
        Address.Rebuild(address, new UriBuilder(address), fields.Length == 0 ? "" : "?" + string.Join('&', fields));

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
        foreach (var site in sites)
            if (host.Equals(site, StringComparison.OrdinalIgnoreCase) ||
                site.Contains('.') && HostMatches(host, site)) return true;
        return false;
    }

    // These sites may ask visitors to disable their blocker. Explain that
    // in the site card without modifying the page or its access decisions.
    public static bool MayShowAdWall(string? host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        host = host.TrimEnd('.');
        return HostMatches(host, "youmath.it") || HostMatches(host, "chimica-online.it");
    }

    public static bool IsYouTubeStatusScript(Uri request) =>
        request is { Scheme: "http" or "https", UserInfo: "", IsDefaultPort: true } &&
        request.IdnHost.TrimEnd('.').Equals("static.doubleclick.net", StringComparison.OrdinalIgnoreCase) &&
        request.AbsolutePath.Equals("/instream/ad_status.js", StringComparison.OrdinalIgnoreCase);

    // A cross-origin script fetched in CORS mode may still carry an Origin
    // when referrer policy suppresses Referer. Accept only a serialized web
    // origin and reject conflicting evidence, opaque origins and URL lists.
    internal static Uri? RequestSource(string? referer, string? origin)
    {
        Uri? frame = null;
        if (referer != null && (!Uri.TryCreate(referer, UriKind.Absolute, out frame) ||
            frame is not { Scheme: "http" or "https", UserInfo: "" })) return null;
        if (origin == null) return frame;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var source) ||
            source is not { Scheme: "http" or "https", UserInfo: "" } ||
            source.GetLeftPart(UriPartial.Authority) != origin ||
            frame != null && frame.GetLeftPart(UriPartial.Authority) != origin) return null;
        return source;
    }

    public static bool Blocks(Uri request, Uri? page) => Blocks(request, page, null);

    public static bool Blocks(Uri request, Uri? page, Uri? frame)
    {
        if (page is null)
            return false;
        var host = request.IdnHost.TrimEnd('.');
        var site = page.IdnHost.TrimEnd('.');
        if (host == "api-v2.soundcloud.com" && request.AbsolutePath.StartsWith("/audio-ads", StringComparison.OrdinalIgnoreCase))
            return true;
        if (HostMatches(site, "soundcloud.com") && (HostMatches(host, "adswizz.com") || HostMatches(host, "htlbid.com")))
            return true;
        if (HostMatches(host, "youtube.com"))
        {
            var path = request.AbsolutePath;
            foreach (var prefix in YouTubeAdPaths)
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            if (path.Equals("/api/stats/qoe", StringComparison.OrdinalIgnoreCase) &&
                request.Query.Contains("adformat=", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (IsYouTubeSite(site) &&
            (HostMatches(host, "google.com") && request.AbsolutePath.StartsWith("/pagead/", StringComparison.OrdinalIgnoreCase) ||
             host == "imasdk.googleapis.com"))
            return true;
        if (frame is { Scheme: "http" or "https", UserInfo: "" } && IsYouTubeStatusScript(request) &&
            IsYouTubeSite(frame.IdnHost.TrimEnd('.')))
            return false;
        foreach (var domain in Trackers)
            if (HostMatches(host, domain) && !HostMatches(site, domain)) return true;
        return false;
    }

    private static bool IsYouTubeSite(string host) => HostMatches(host, "youtube.com") || HostMatches(host, "youtube-nocookie.com");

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

    // Every ordinary resource checks the entire tracker list. Check the label
    // boundary in place instead of building a dotted suffix for each rule.
    private static bool HostMatches(string host, string domain)
    {
        var start = host.Length - domain.Length;
        return (start == 0 || start > 0 && host[start - 1] == '.') &&
            host.EndsWith(domain, StringComparison.OrdinalIgnoreCase);
    }
}
