using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Search.Core;

public static partial class Address
{
    public const string Blank = "about:blank";
    public const string Settings = "search://settings/";
    public const string Downloads = "search://downloads/";
    public const string History = "search://history/";
    public const string Bookmarks = "search://bookmarks/";
    public const string Passwords = "search://passwords/";
    public const string ArchivedTabs = "search://archive/";
    public const string Import = "search://import/";
    public const string ReleaseNotes = "search://release-notes/";

    public static Uri Resolve(string text, SearchEngine engine, bool forceSearch = false)
    {
        text = text.Trim();
        if (!forceSearch) return Destination(text, engine, []);
        return text.Length == 0 ? new Uri(Blank) : engine.Search(text);
    }

    // Only a committed destination may touch the file system. The same text in the
    // suggestion list, pasted as a link or dropped into a page is never probed.
    public static Uri? LocalFile(string input, string? home = null)
    {
        var path = input.Trim();
        if (path.Length < 3 || path.Any(char.IsControl)) return null;
        try
        {
            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
            {
                var rest = path[2..];
                if (Path.IsPathRooted(rest)) return null;
                path = Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), rest);
            }
            if (!Path.IsPathFullyQualified(path)) return null;
            if (OperatingSystem.IsWindows())
            {
                // No network paths, device namespaces, special files or alternate streams.
                if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('/' or '\\') ||
                    path.AsSpan(2).Contains(':')) return null;
            }
            else if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) ||
                path.StartsWith("/dev/", StringComparison.Ordinal)) return null;
            path = Path.GetFullPath(path);
            if (!RegularFile(File.GetAttributes(path)) || !File.Exists(path)) return null;
            var url = new Uri(path, UriKind.Absolute);
            return url.IsFile && url.Query.Length == 0 && url.Fragment.Length == 0 && url.LocalPath == path ? url : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or UriFormatException) { return null; }
    }

    public static bool RegularFile(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) == 0;

    public static Uri? OtherApp(string input, Func<Uri, bool> available)
    {
        var text = input.Trim();
        var colon = text.IndexOf("://", StringComparison.Ordinal);
        if (colon < 2 || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') ||
            !Uri.CheckSchemeName(text[..colon]) || !Uri.TryCreate(text, UriKind.Absolute, out var link) ||
            link.Scheme is "http" or "https" or "file" or "about" or "data" or "search" or "blob" or "javascript" or "chrome" ||
            !available(link)) return null;
        return link;
    }

    public static Uri Destination(string value, SearchEngine engine, IEnumerable<KeyValuePair<string, string>> keywords)
    {
        var text = value.Trim();
        if (LocalFile(text) is { } file) return file;
        if (TryNavigate(text, out var link)) return link;
        if (Keyword.Match(text, keywords) is { } keyword &&
            SearchEngine.Expand(keyword.Template, keyword.Words) is { } site) return site;
        if (Uri.TryCreate(text, UriKind.Absolute, out var credentials) &&
            credentials.Scheme is "http" or "https" && credentials.UserInfo.Length > 0 &&
            Canonical(WithoutCredentials(credentials), out var safe))
            return safe;
        return text.Length == 0 ? new Uri(Blank) : engine.Search(text);
    }

    public static Uri WithoutCredentials(Uri url) =>
        url.UserInfo.Length == 0 ? url : Rebuild(url, new UriBuilder(url) { UserName = "", Password = "" });

    public static Uri? DroppedText(string? value, SearchEngine engine)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 8192) return null;
        var words = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var colon = words.IndexOf(':');
        if (Guid.TryParseExact(words[(colon + 1)..], "D", out _) &&
            (colon < 0 || words[..colon].All(c => char.IsLetter(c) || c == '-'))) return null;
        // Don't probe a path from another app or send its name to a search provider.
        if (Path.IsPathFullyQualified(words) || words.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            words.StartsWith("~/", StringComparison.Ordinal)) return null;
        return Pasted(words) ?? engine.Search(words);
    }

    public static Uri? Pasted(string? value)
    {
        var text = value?.Trim();
        return text != null && !DirectionAndControl().IsMatch(text) && TryNavigate(text, out var address) &&
            address.Scheme is "http" or "https" ? address : null;
    }

    public static Uri Reachable(Uri url)
    {
        if (url.Scheme is not ("http" or "https")) return url;
        if (url.Host == "0.0.0.0") return Rebuild(url, new UriBuilder(url) { Host = "localhost" });
        if (url.Host == "youtube.com" && url.IsDefaultPort &&
            !url.OriginalString.Split(new[] { "://" }, 2, StringSplitOptions.None)[^1].Split('/', '?', '#')[0].Contains(':'))
            return Rebuild(url, new UriBuilder(url) { Scheme = "https", Host = "www.youtube.com", Port = -1 });
        return url;
    }

    public static bool IsInternal(string? address) => InternalRoot(address) != null;

    public static string? InternalRoot(string? address)
    {
        if (address is Settings or Downloads or History or Bookmarks or Passwords or ArchivedTabs or Import or ReleaseNotes)
            return address;
        if (address?.StartsWith("search://", StringComparison.OrdinalIgnoreCase) != true ||
            !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.UserInfo.Length != 0 ||
            !url.IsDefaultPort || url.Query.Length != 0 || url.Fragment.Length != 0) return null;
        if (url.AbsoluteUri is Downloads or History or Bookmarks or Passwords or ArchivedTabs or ReleaseNotes)
            return url.AbsoluteUri;
        var detail = Uri.UnescapeDataString(url.AbsolutePath.Trim('/'));
        if (detail.Length > 80 || detail.Any(c => !char.IsLetterOrDigit(c) && !" &-'".Contains(c))) return null;
        return url.Host switch { "settings" => Settings, "import" => Import, _ => null };
    }

    public static bool IsPage(Uri? uri) => IsWebContent(uri) || IsInternal(uri?.AbsoluteUri);

    public static bool IsWebContent(Uri? uri) => uri is not null &&
        (uri.Scheme is "http" or "https" or "file" || uri.AbsoluteUri == Blank);

    public static bool IsBookmark(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    public static bool TryNavigate(string text, out Uri url)
    {
        url = null!;
        text = text.Trim();
        if (text.Length == 0 || ContainsControl(text))
            return false;
        if (text.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(text, UriKind.Absolute, out var chrome) &&
            chrome is { Scheme: "chrome", Host: "extensions", IsDefaultPort: true, AbsolutePath: "/", UserInfo.Length: 0 } &&
            !ContainsWhitespace(text))
        {
            url = new Uri(Settings + "extensions");
            return true;
        }
        if (Uri.TryCreate(text, UriKind.Absolute, out var exact) && IsPage(exact))
        {
            if (exact.IsFile && !text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return false;
            if (!exact.IsFile && (ContainsWhitespace(text) || exact.UserInfo.Length > 0))
                return false;
            return Canonical(exact, out url);
        }

        var hostAndPath = text.StartsWith("//", StringComparison.Ordinal) ? text[2..] : text;
        var authority = hostAndPath.AsSpan();
        var path = authority.IndexOfAny('/', '?', '#');
        if (path >= 0) authority = authority[..path];
        if (text.Contains("://") || ContainsWhitespace(text) || authority.Contains('@') ||
            !Uri.TryCreate("https://" + hostAndPath, UriKind.Absolute, out var guessed) || guessed.UserInfo.Length > 0)
            return false;

        string host;
        try { host = guessed.IdnHost.TrimEnd('.'); }
        catch (UriFormatException) { return false; }
        // System.Uri expands shorthand IPv4, including numeric words such as "1.2.3".
        if (guessed.HostNameType == UriHostNameType.IPv4)
        {
            var port = authority.IndexOf(':');
            if (!(port < 0 ? authority : authority[..port]).SequenceEqual(guessed.Host)) return false;
        }
        if (IsLocal(host))
            return Uri.TryCreate("http://" + hostAndPath, UriKind.Absolute, out var local) && Canonical(local, out url);
        if (IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            url = guessed;
            return true;
        }
        if (guessed.HostNameType != UriHostNameType.Dns || !ValidDnsName(host)) return false;
        return Canonical(guessed, out url);
    }

    private static bool ValidDnsName(string host)
    {
        if (!host.Contains('.') || !ValidLabels(host)) return false;
        try { _ = new IdnMapping().GetUnicode(host); }
        catch (ArgumentException) { return false; }
        return true;
    }

    private static bool ContainsControl(string text)
    {
        foreach (var c in text) if (char.IsControl(c)) return true;
        return false;
    }

    private static bool ContainsWhitespace(string text)
    {
        foreach (var c in text) if (char.IsWhiteSpace(c)) return true;
        return false;
    }

    // Validate the same DNS label and suffix rules without splitting every
    // history address into arrays when testing whether its scheme can be hidden.
    private static bool ValidLabels(ReadOnlySpan<char> host)
    {
        while (true)
        {
            var dot = host.IndexOf('.');
            var label = dot < 0 ? host : host[..dot];
            if (label.IsEmpty || label[0] == '-' || label[^1] == '-') return false;
            foreach (var c in label) if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
            if (dot < 0) break;
            host = host[(dot + 1)..];
        }
        if (host.Length < 2) return false;
        if (!host.StartsWith("xn--", StringComparison.OrdinalIgnoreCase))
            foreach (var c in host) if (!char.IsAsciiLetter(c)) return false;
        return true;
    }

    private static bool Canonical(Uri input, out Uri url)
    {
        url = input;
        if (input.Scheme is not ("http" or "https") || !InternationalDomain.IsInternational(input.Host)) return true;
        var host = InternationalDomain.ToAscii(input.Host);
        if (host == null)
        {
            if (InternationalDomain.CanConvert) return false;
            try { host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(input.Host); }
            catch (ArgumentException) { return false; }
        }
        url = Rebuild(input, new UriBuilder(input) { Host = host });
        return true;
    }

    public static string Displayed(Uri link, bool siteOnly = false) => Displayed(link, siteOnly, out _);

    private static string Displayed(Uri link, bool siteOnly, out string full)
    {
        full = "";
        if (link.Scheme is not ("http" or "https")) return Clean(ForCopy(link));
        var ascii = link.IdnHost;
        var host = InternationalDomain.Displayed(ascii) ?? ascii;
        if (siteOnly) return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
        full = ForCopy(link);
        if (host == ascii) return Clean(full);
        var start = link.Scheme.Length + 3;
        if (!full.AsSpan(start).StartsWith(ascii, StringComparison.OrdinalIgnoreCase)) return Clean(full);
        var shown = full[..start] + host + full[(start + ascii.Length)..];
        return Clean(TryNavigate(shown, out var back) && ForCopy(back) == full ? shown : full);
    }

    // History already has the parsed URL. For canonical HTTPS addresses with
    // a plain path, typing the short form reconstructs that exact same URL.
    // Use the same DNS and local-host rules as TryNavigate. Keep the full
    // display and round-trip checks for anything requiring escaping or IDN.
    internal static string HistoryLabel(Uri page)
    {
        const int schemeLength = 8; // "https://"
        if (page.Scheme == "https" && page.IsDefaultPort && page.HostNameType == UriHostNameType.Dns &&
            page.Query.Length == 0 && page.Fragment.Length == 0 && page.OriginalString == page.AbsoluteUri &&
            !page.OriginalString.AsSpan(schemeLength).ContainsAny(':', '@', '%') && !page.Host.EndsWith('.') &&
            !InternationalDomain.IsInternational(page.Host) && !IsLocal(page.Host) && ValidDnsName(page.Host))
            return page.AbsolutePath == "/" ? page.Host : page.OriginalString[schemeLength..];
        return Editable(page);
    }

    public static string Editable(Uri page)
    {
        var shown = Displayed(page, false, out var full);
        if (page.Scheme is not ("http" or "https")) return shown;
        var shorter = shown[(page.Scheme.Length + 3)..];
        if (page.PathAndQuery == "/" && page.Fragment.Length == 0) shorter = shorter.TrimEnd('/');
        if (!TryNavigate(shorter, out var destination)) return shown;
        return ForCopy(destination) == full ? shorter : shown;
    }

    public static string Pretty(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https")) return Clean(url);
        var host = Displayed(link, siteOnly: true);
        return link.AbsolutePath == "/" ? host : host + Clean(link.AbsolutePath);
    }

    public static string? Copied(string text, int start, int length, Uri? page, bool fullField = false)
    {
        if (page is not { Scheme: "https" or "http" } || start != 0 || length != text.Length ||
            text != (fullField ? Displayed(page) : Editable(page))) return null;
        var original = ForCopy(page);
        return original == text ? null : original;
    }

    public static string ForCopy(Uri address)
    {
        var safe = WithoutCredentials(address);
        if (safe.Scheme is not ("http" or "https")) return safe.AbsoluteUri;
        // The usual ASCII DNS authority is already canonical. Keep rebuilding
        // non-DNS, international and user-info forms exactly as before.
        var link = safe.HostNameType == UriHostNameType.Dns && safe.Host == safe.IdnHost &&
            !safe.OriginalString.Contains('@') ? safe : new UriBuilder(safe) { Host = safe.IdnHost }.Uri;
        var (path, fragment) = EscapedParts(address);
        return link.GetLeftPart(UriPartial.Authority) + path + EscapedQuery(address) + fragment;
    }

    internal static Uri Rebuild(Uri original, UriBuilder edited, string? query = null)
    {
        if (original.Scheme is "http" or "https")
        {
            (edited.Path, edited.Fragment) = EscapedParts(original);
            edited.Query = query ?? EscapedQuery(original);
        }
        return edited.Uri;
    }

    // System.Uri decodes escapes for unreserved characters. Preserve their spelling
    // when changing only a host or query, without restoring normalized dot segments.
    private static (string Path, string Fragment) EscapedParts(Uri address)
    {
        var path = address.AbsolutePath;
        var fragment = address.Fragment;
        var raw = address.OriginalString.AsSpan();
        if (!raw.Contains('%') || !address.IsWellFormedOriginalString()) return (path, fragment);
        var hash = raw.IndexOf('#');
        if (hash >= 0)
        {
            if (raw[hash..].Contains('%')) fragment = EscapeUnicode(raw[hash..]);
            raw = raw[..hash];
        }
        var question = raw.IndexOf('?');
        if (question >= 0) raw = raw[..question];
        var authority = raw[(address.Scheme.Length + 3)..];
        var slash = authority.IndexOf('/');
        if (slash >= 0 && authority[slash..].Contains('%'))
        {
            var original = EscapeUnicode(authority[slash..]);
            if (Uri.UnescapeDataString(original) == Uri.UnescapeDataString(path)) path = original;
        }
        return (path, fragment);
    }

    internal static string EscapedQuery(Uri address)
    {
        if (address.Query.Length == 0 || !address.IsWellFormedOriginalString()) return address.Query;
        // Preserve valid escapes such as %41 in already encoded query text.
        var original = address.OriginalString.AsSpan();
        var begin = original.IndexOfAny('?', '#');
        if (begin < 0 || original[begin] != '?') return address.Query;
        var query = original[begin..];
        var end = query.IndexOf('#');
        if (end >= 0) query = query[..end];
        return EscapeUnicode(query);
    }

    private static string EscapeUnicode(ReadOnlySpan<char> query)
    {
        if (!query.ContainsAnyExceptInRange('!', '~')) return query.ToString();
        var escaped = new StringBuilder(query.Length);
        foreach (var rune in query.EnumerateRunes())
        {
            if (rune.IsAscii) escaped.Append((char)rune.Value);
            else escaped.Append(Uri.EscapeDataString(rune.ToString()));
        }
        return escaped.ToString();
    }

    private static bool IsLocal(string host)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal)
                return true;
            var bytes = ip.GetAddressBytes();
            return bytes.Length == 4 && (bytes[0] == 10 || bytes[0] == 192 && bytes[1] == 168 ||
                bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 169 && bytes[1] == 254);
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var suffix in LocalSuffixes)
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] LocalSuffixes = [".localhost", ".local", ".lan", ".home", ".home.arpa", ".localdomain", ".internal"];

    public static string Display(string? url, bool full = false)
    {
        if (url is null || url == Blank)
            return "";
        if (url == Settings)
            return "Settings";
        if (url == Downloads)
            return "Downloads";
        if (InternalRoot(url) is { } own)
            return own switch
            {
                Settings => "Settings", History => "History", Bookmarks => "Bookmarks", Passwords => "Passwords",
                ArchivedTabs => "Archived Tabs", Import => "Bring Things Over", ReleaseNotes => "What's New", _ => "Downloads"
            };
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "";
        if (uri.IsFile)
            return Clean(uri.LocalPath);
        if (full && uri.Scheme is "http" or "https") return Displayed(uri);
        var ascii = uri.IdnHost;
        var host = InternationalDomain.Displayed(ascii) ?? ascii;
        var site = uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        return Clean(full ? uri.Scheme + "://" + site + uri.PathAndQuery + uri.Fragment :
            uri.Scheme == "http" ? "http://" + site : site);
    }

    public static bool CanSuggest(string text) => EngineSuggest.Sendable(text);

    public static string Clean(string value) => DirectionAndControl().Replace(value, "");

    [GeneratedRegex(@"[\p{Cc}\u061c\u200e\u200f\u202a-\u202e\u2066-\u2069]")]
    private static partial Regex DirectionAndControl();
}
