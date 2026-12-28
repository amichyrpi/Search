using System.Globalization;
using System.Text;

namespace Search.Core;

internal static class ExtensionSitePatterns
{
    // File declarations are distinct from WebView2's file-access setting.
    // Website matching must never treat an all-sites grant as file access.
    internal static bool IsFilePattern(string pattern) =>
        pattern.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesExternal(string pattern, Uri page) => Matches(pattern, page, usePath: true, external: true);

    internal static bool Matches(string pattern, Uri page, bool usePath, bool external = false)
    {
        if (page is not { IsAbsoluteUri: true, Scheme: "http" or "https" }) return false;
        if (pattern == "<all_urls>") return !external;

        var schemeEnd = pattern.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) return false;
        var scheme = pattern[..schemeEnd];
        if (scheme != "*" && scheme != page.Scheme) return false;

        var hostStart = schemeEnd + 3;
        var pathStart = pattern.IndexOf('/', hostStart);
        if (pathStart <= hostStart) return false;
        var authority = pattern[hostStart..pathStart];
        if (!MatchesAuthority(authority, page, external)) return false;
        if (!usePath) return true;

        var path = pattern[pathStart..];
        // Externally connectable pages are matched against location.pathname +
        // location.search, including escapes and excluding an empty query.
        if (external)
            return Glob(path, page.AbsolutePath + (page.Query == "?" ? "" : page.Query), questionWildcard: false);
        var request = page.GetComponents(UriComponents.PathAndQuery, UriFormat.SafeUnescaped);
        return MatchesPath(path, request) || (request != page.PathAndQuery && MatchesPath(path, page.PathAndQuery));
    }

    private static bool MatchesPath(string pattern, string path) =>
        (pattern.EndsWith("/*", StringComparison.Ordinal) && pattern.AsSpan(0, pattern.Length - 2).SequenceEqual(path)) ||
        Glob(pattern, path, questionWildcard: false);

    private static bool MatchesAuthority(string authority, Uri page, bool external)
    {
        var portStart = authority.IndexOf(':', authority.StartsWith('[') ? authority.IndexOf(']') + 1 : 0);
        var host = portStart < 0 ? authority : authority[..portStart];
        if (portStart >= 0)
        {
            var port = authority[(portStart + 1)..];
            if (port != "*" && (external && page.IsDefaultPort ||
                !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number != page.Port))
                return false;
        }

        if (host == "*") return !external;
        var subdomains = host.StartsWith("*.", StringComparison.Ordinal);
        if (subdomains) host = host[2..];
        if (external && subdomains && !host.TrimEnd('.').Contains('.')) return false;
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || !Uri.TryCreate("http://" + host, UriKind.Absolute, out var origin))
            return false;

        var asked = origin.IdnHost.TrimEnd('.');
        var actual = page.IdnHost.TrimEnd('.');
        return asked.Length > 0 && (string.Equals(actual, asked, StringComparison.OrdinalIgnoreCase) ||
            subdomains && page.HostNameType == UriHostNameType.Dns && actual.EndsWith("." + asked, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool Glob(string pattern, string value, bool questionWildcard)
    {
        var remaining = value.AsSpan();
        var literal = new StringBuilder();
        var index = 0;
        while (index < pattern.Length)
        {
            var maxGap = 0;
            while (index < pattern.Length && IsWildcard(pattern[index]))
                maxGap = pattern[index++] == '*' || maxGap == int.MaxValue ? int.MaxValue : maxGap + 1;

            literal.Clear();
            while (index < pattern.Length && !IsWildcard(pattern[index]))
            {
                if (questionWildcard && pattern[index] == '\\' && index + 1 < pattern.Length) index++;
                literal.Append(pattern[index++]);
            }

            var text = literal.ToString().AsSpan();
            if (index == pattern.Length)
                return remaining.Length - text.Length <= maxGap && remaining.EndsWith(text, StringComparison.Ordinal);

            var found = remaining.IndexOf(text, StringComparison.Ordinal);
            if (found < 0 || found > maxGap) return false;
            remaining = remaining[(found + text.Length)..];
        }

        return remaining.IsEmpty;

        bool IsWildcard(char value) => value == '*' || questionWildcard && value == '?';
    }
}
