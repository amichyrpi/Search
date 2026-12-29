using System.Globalization;
using System.Text.RegularExpressions;

namespace Search.Core;

public sealed class DeveloperNetworkFilter
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "cookie-domain", "cookie-name", "cookie-path", "cookie-value", "domain", "has-request-header",
        "has-response-header", "has-overrides", "is", "larger-than", "method", "mime-type", "mixed-content", "priority",
        "resource-type", "scheme", "set-cookie-domain", "set-cookie-name", "set-cookie-value", "status-code", "url"
    };

    private sealed record Clause(string? Field, string Text, Regex? Pattern, bool Negative);
    private readonly Clause[] clauses;
    private readonly bool invert;

    public DeveloperNetworkFilter(string query, bool invert = false)
    {
        clauses = Parse(query).ToArray();
        this.invert = invert;
    }

    private static int LastWord(string query)
    {
        var index = query.Length;
        while (index > 0 && !char.IsWhiteSpace(query[index - 1])) index--;
        return index;
    }

    public static string Complete(string query, string suggestion) => query[..LastWord(query)] + suggestion;

    public static string[] Suggestions(string query, IEnumerable<DeveloperNetworkRequest> requests, int limit = 50)
    {
        var word = query[LastWord(query)..];
        var sign = word.StartsWith('-') ? "-" : "";
        word = word[sign.Length..];
        if (word.Length == 0 || word.StartsWith('/')) return [];
        var colon = word.IndexOf(':');
        if (colon < 0)
            return Fields.Where(field => field.StartsWith(word, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)
                .Select(field => sign + field + ":").ToArray();
        var key = word[..colon];
        var typed = word[(colon + 1)..];
        IEnumerable<string> values = key switch
        {
            "is" => ["from-cache", "running", "service-worker-intercepted"],
            "larger-than" => ["100", "10k", "1M"],
            "mixed-content" => ["all", "displayed"],
            "has-overrides" => ["yes", "no", "content", "headers"],
            "url" => [],
            _ when Fields.Contains(key) => requests.SelectMany(request => Values(request, key))
                .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.CurrentCultureIgnoreCase),
            _ => []
        };
        return values.Where(value => value != typed && value.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            .Take(limit).Select(value => sign + key + ":" + value).ToArray();
    }

    private static IEnumerable<string> Values(DeveloperNetworkRequest request, string key)
    {
        if (key == "domain")
        {
            var host = request.Address?.Host ?? "";
            var labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
            return labels.Length > 2 && !int.TryParse(labels[^1], out _)
                ? [host, "*." + labels[^2] + "." + labels[^1]] : [host];
        }
        return key switch
        {
            "method" => [request.Method],
            "mime-type" => [request.MimeType ?? ""],
            "scheme" => [request.Address?.Scheme ?? ""],
            "status-code" => [request.Status?.ToString(CultureInfo.InvariantCulture) ?? ""],
            "resource-type" => [request.Type.ToLowerInvariant()],
            "priority" => [request.Priority ?? ""],
            "has-request-header" => request.RequestHeaders.Select(header => header.Name.ToLowerInvariant()),
            "has-response-header" => request.ResponseHeaders.Select(header => header.Name.ToLowerInvariant()),
            "cookie-domain" => DeveloperNetworkCookie.ForRequest(request).Select(cookie => cookie.Domain),
            "cookie-name" => DeveloperNetworkCookie.ForRequest(request).Select(cookie => cookie.Name),
            "cookie-path" => DeveloperNetworkCookie.ForRequest(request).Select(cookie => cookie.Path),
            "cookie-value" => DeveloperNetworkCookie.ForRequest(request).Select(cookie => cookie.Value),
            "set-cookie-domain" => DeveloperNetworkCookie.ForResponse(request).Select(cookie => cookie.Domain),
            "set-cookie-name" => DeveloperNetworkCookie.ForResponse(request).Select(cookie => cookie.Name),
            "set-cookie-value" => DeveloperNetworkCookie.ForResponse(request).Select(cookie => cookie.Value),
            _ => []
        };
    }

    public IEnumerable<DeveloperNetworkRequest> Apply(IEnumerable<DeveloperNetworkRequest> requests)
    {
        if (clauses.Length == 0) return requests;
        try { return requests.Where(request => clauses.All(clause => Test(clause, request) != (clause.Negative != invert))).ToArray(); }
        catch (RegexMatchTimeoutException) { return []; }
    }

    private static IEnumerable<Clause> Parse(string query)
    {
        for (var start = 0; start < query.Length;)
        {
            if (char.IsWhiteSpace(query[start]))
            {
                start++;
                continue;
            }
            var negative = query[start] == '-' && start + 1 < query.Length && !char.IsWhiteSpace(query[start + 1]);
            if (negative) start++;
            var end = query[start] == '/' ? RegexEnd(query, start) : -1;
            if (end > start)
            {
                var pattern = Compile(query[(start + 1)..end]);
                yield return new Clause(null, query[start..(end + 1)], pattern, negative);
                start = end + 1;
                continue;
            }
            end = start;
            while (end < query.Length && !char.IsWhiteSpace(query[end])) end++;
            var token = query[start..end];
            var colon = token.IndexOf(':');
            var field = colon > 0 && Fields.Contains(token[..colon]) ? token[..colon] : null;
            var value = field is null ? token : token[(colon + 1)..];
            var domain = field == "domain"
                ? Compile(@"\A" + string.Join(".*", value.Split('*').Select(Regex.Escape)) + @"\z")
                : null;
            yield return new Clause(field, value, domain, negative);
            start = end;
        }
    }

    private static int RegexEnd(string query, int start)
    {
        if (start + 1 >= query.Length || char.IsWhiteSpace(query[start + 1])) return -1;
        for (var index = start + 1; index < query.Length; index++)
        {
            if (query[index] == '\\') index++;
            else if (query[index] == '/') return index == start + 1 ? -1 : index;
        }
        return -1;
    }

    private static Regex? Compile(string pattern)
    {
        try { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromMilliseconds(10)); }
        catch (ArgumentException) { return null; }
    }

    private static bool Test(Clause clause, DeveloperNetworkRequest request)
    {
        var text = clause.Text;
        var separator = request.Url.IndexOf("://", StringComparison.Ordinal);
        var address = separator < 0 ? request.Url : request.Url[(separator + 3)..];
        bool Literal() => address.Contains(clause.Field + ":" + text, StringComparison.OrdinalIgnoreCase);
        return clause.Field switch
        {
            null when clause.Pattern is not null => clause.Pattern.IsMatch(address),
            null => (text.Contains(':') && Uri.TryCreate(text, UriKind.Absolute, out _) ? request.Url : address)
                .Contains(text, StringComparison.OrdinalIgnoreCase),
            "domain" => clause.Pattern?.IsMatch(request.Address?.Host ?? "") == true,
            "has-request-header" => HasHeader(request.RequestHeaders, text),
            "has-response-header" => HasHeader(request.ResponseHeaders, text),
            "has-overrides" => text.ToLowerInvariant() switch
            {
                "yes" => request.OverriddenContent || request.OverriddenHeaders,
                "no" => !request.OverriddenContent && !request.OverriddenHeaders,
                "content" => request.OverriddenContent,
                "headers" => request.OverriddenHeaders,
                _ => Literal()
            },
            "is" => text.ToLowerInvariant() switch
            {
                "running" => request.IsRunning,
                "from-cache" => request.Cached,
                "service-worker-intercepted" => request.FromServiceWorker,
                _ => Literal()
            },
            "larger-than" => ParseSize(text) is { } size ? (request.Bytes ?? 0) >= size : Literal(),
            "method" => request.Method == text,
            "mime-type" => request.MimeType == text,
            "mixed-content" => text.ToLowerInvariant() switch
            {
                "all" => MixedContent(request),
                "displayed" => MixedContent(request) && request.Type.ToLowerInvariant() is "image" or "media",
                _ => Literal()
            },
            "priority" => string.Equals(request.Priority, text, StringComparison.OrdinalIgnoreCase),
            "resource-type" => request.Type.Equals(text, StringComparison.OrdinalIgnoreCase),
            "scheme" => request.Address?.Scheme == text,
            "status-code" => request.Status?.ToString(CultureInfo.InvariantCulture) == text,
            "url" => request.Url.Contains(text, StringComparison.OrdinalIgnoreCase),
            "cookie-domain" => DeveloperNetworkCookie.ForRequest(request).Any(cookie => cookie.Domain == text),
            "cookie-name" => DeveloperNetworkCookie.ForRequest(request).Any(cookie => cookie.Name == text),
            "cookie-path" => DeveloperNetworkCookie.ForRequest(request).Any(cookie => cookie.Path == text),
            "cookie-value" => DeveloperNetworkCookie.ForRequest(request).Any(cookie => cookie.Value == text),
            "set-cookie-domain" => DeveloperNetworkCookie.ForResponse(request).Any(cookie => cookie.Domain == text),
            "set-cookie-name" => DeveloperNetworkCookie.ForResponse(request).Any(cookie => cookie.Name == text),
            "set-cookie-value" => DeveloperNetworkCookie.ForResponse(request).Any(cookie => cookie.Value == text),
            _ => Literal()
        };
    }

    private static bool HasHeader(IReadOnlyList<DeveloperNetworkHeader> headers, string name) =>
        headers.Any(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool MixedContent(DeveloperNetworkRequest request) =>
        request.Address?.Scheme is "http" or "ws" &&
        Uri.TryCreate(request.DocumentUrl, UriKind.Absolute, out var document) && document.Scheme == "https";

    private static double? ParseSize(string text)
    {
        var multiplier = text.LastOrDefault() switch { 'k' or 'K' => 1000, 'm' or 'M' => 1_000_000, _ => 1 };
        if (multiplier != 1) text = text[..^1];
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var size) && double.IsFinite(size)
            ? size * multiplier : null;
    }
}
