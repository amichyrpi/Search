using System.Globalization;

namespace Search.Core;

public sealed record DeveloperNetworkCookie(string Name, string Value, string Domain = "", string Path = "")
{
    public bool Received { get; init; }
    public string Direction => Received ? "Response" : "Request";
    public int Size { get; init; } = Name.Length + Value.Length + 1;
    public string? Expires { get; init; }
    public long? MaxAge { get; init; }
    public string SameSite { get; init; } = "";
    public string Priority { get; init; } = "Medium";
    public bool Secure { get; init; }
    public bool HttpOnly { get; init; }
    public bool Partitioned { get; init; }
    public string ExpiresText
    {
        get
        {
            if (MaxAge is long age && age != 0) return Duration(age * 1000.0);
            if (Expires == null) return Received ? "Session" : "N/A";
            return DateTimeOffset.TryParse(Expires, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
                ? date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) : Expires;
        }
    }

    public static string Duration(double ms) => !double.IsFinite(ms) ? "-" : ms switch
    {
        0 => "0",
        < 1000 => FormattableString.Invariant($"{ms:0} ms"),
        < 60_000 => FormattableString.Invariant($"{ms / 1000:0.00} s"),
        < 3_600_000 => FormattableString.Invariant($"{ms / 60_000:0.0} min"),
        < 86_400_000 => FormattableString.Invariant($"{ms / 3_600_000:0.0} hrs"),
        _ => FormattableString.Invariant($"{ms / 86_400_000:0.0} days")
    };

    public static IReadOnlyList<DeveloperNetworkCookie> ForDisplay(DeveloperNetworkRequest request)
    {
        var wire = Sent(request).ToList();
        if (wire.Count == 0) wire.AddRange(request.AssociatedCookies);
        wire.AddRange(ForResponse(request));
        return wire;
    }

    internal static IEnumerable<DeveloperNetworkCookie> ForRequest(DeveloperNetworkRequest request)
        => Sent(request).Concat(request.AssociatedCookies);

    private static IEnumerable<DeveloperNetworkCookie> Sent(DeveloperNetworkRequest request)
    {
        foreach (var header in request.RequestHeaders.Where(header => IsHeader(header, "cookie")))
        {
            foreach (var piece in header.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var (name, value) = SplitPair(piece);
                yield return new(name, value) { Size = piece.Length };
            }
        }
    }

    internal static IEnumerable<DeveloperNetworkCookie> ForResponse(DeveloperNetworkRequest request)
    {
        foreach (var header in request.ResponseHeaders.Where(header => IsHeader(header, "set-cookie")))
        {
            foreach (var raw in header.Value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            foreach (var line in SplitSetCookie(raw))
            {
                var fields = line.Split(';', StringSplitOptions.TrimEntries);
                var (name, value) = SplitPair(fields[0]);
                if (name.Length == 0 && value.Length == 0) continue;
                var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (attribute, content) in fields.Skip(1).Select(SplitPair)) attributes[attribute] = content;
                var site = attributes.GetValueOrDefault("SameSite", "");
                var priority = attributes.GetValueOrDefault("Priority", "Medium");
                yield return new(name, value, attributes.GetValueOrDefault("Domain", ""), attributes.GetValueOrDefault("Path", ""))
                {
                    Received = true, Size = line.Length,
                    HttpOnly = attributes.ContainsKey("HttpOnly"), Secure = attributes.ContainsKey("Secure"),
                    Partitioned = attributes.ContainsKey("Partitioned"), Expires = attributes.GetValueOrDefault("Expires"),
                    MaxAge = long.TryParse(attributes.GetValueOrDefault("Max-Age"), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var age) ? age : null,
                    Priority = priority.Length == 0 ? "" : char.ToUpperInvariant(priority[0]) + priority[1..].ToLowerInvariant(),
                    SameSite = site.ToLowerInvariant() switch { "strict" => "Strict", "lax" => "Lax", "none" => "None", _ => site }
                };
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
