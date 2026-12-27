namespace Search.Core;

internal sealed record DeveloperNetworkCookie(string Name, string Value, string Domain = "", string Path = "")
{
    internal static IEnumerable<DeveloperNetworkCookie> ForRequest(DeveloperNetworkRequest request)
    {
        foreach (var header in request.RequestHeaders.Where(header => IsHeader(header, "cookie")))
        {
            foreach (var piece in header.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (name, value) = SplitPair(piece);
                yield return new(name, value);
            }
        }
        foreach (var cookie in request.AssociatedCookies) yield return cookie;
    }

    internal static IEnumerable<DeveloperNetworkCookie> ForResponse(DeveloperNetworkRequest request)
    {
        foreach (var header in request.ResponseHeaders.Where(header => IsHeader(header, "set-cookie")))
        {
            foreach (var line in SplitSetCookie(header.Value))
            {
                var fields = line.Split(';', StringSplitOptions.TrimEntries);
                var (name, value) = SplitPair(fields[0]);
                if (name.Length == 0 && value.Length == 0) continue;
                var domain = "";
                var path = "";
                foreach (var field in fields.Skip(1))
                {
                    var (attribute, content) = SplitPair(field);
                    if (attribute.Equals("domain", StringComparison.OrdinalIgnoreCase)) domain = content;
                    if (attribute.Equals("path", StringComparison.OrdinalIgnoreCase)) path = content;
                }
                yield return new(name, value, domain, path);
            }
        }
    }

    private static bool IsHeader(DeveloperNetworkHeader header, string name) =>
        header.Name.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static (string Name, string Value) SplitPair(string text)
    {
        var equals = text.IndexOf('=');
        return equals < 0 ? (text.Trim(), "") : (text[..equals].Trim(), text[(equals + 1)..].Trim());
    }

    // CDP normally supplies one cookie per line. A folded server header can also
    // use commas, which only delimit a cookie when the next token is a name.
    private static IEnumerable<string> SplitSetCookie(string value)
    {
        var start = 0;
        for (var comma = value.IndexOf(','); comma >= 0; comma = value.IndexOf(',', comma + 1))
        {
            if (!StartsCookie(value.AsSpan(comma + 1))) continue;
            yield return value[start..comma].Trim();
            start = comma + 1;
        }
        yield return value[start..].Trim();
    }

    private static bool StartsCookie(ReadOnlySpan<char> tail)
    {
        tail = tail.TrimStart();
        var delimiter = tail.IndexOfAny("=;, \t");
        return delimiter > 0 && tail[delimiter] == '=';
    }
}
