using System.Globalization;
using System.Text.Json;

namespace Search.Core;

public delegate Task<SearchResponse?> SearchFetch(Uri target, string? accept, int limit, CancellationToken token);

public sealed record SearchResponse(int Status, Uri? Location, byte[] Body);

public static partial class EngineSuggest
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(120);

    public static bool Sendable(string typed)
    {
        var text = typed.Trim();
        if (text.Length == 0 || text.Length > 512 || new StringInfo(text).LengthInTextElements > Longest ||
            text.Any(IsNewline) || text.Contains('\\') || Address.TryNavigate(text, out _)) return false;
        var tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var first = tokens[0];
        var colon = first.IndexOf(':');
        if (colon > 0 && colon < first.Length - 1 && char.IsLetter(first[0]) &&
            first[..colon].All(c => char.IsLetterOrDigit(c) || "+.-".Contains(c))) return false;
        if (first.StartsWith('/') || first.StartsWith('~') || first.StartsWith("./", StringComparison.Ordinal) ||
            first.StartsWith("../", StringComparison.Ordinal) || first.Length >= 2 && first[1] == ':' && char.IsAsciiLetter(first[0]))
            return false;
        foreach (var token in tokens)
        {
            if (tokens.Length == 1 && (token.Contains('.') || token.Contains('/')) ||
                token.Contains('@') || SecretLike(token)) return false;
        }
        return true;
    }

    private static bool IsNewline(char c) => c is '\r' or '\n' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029';

    private static bool SecretLike(string token)
    {
        if (token.Length < 6) return false;
        var digits = token.Any(char.IsNumber);
        // Keep the Windows exclusion for six-digit one-time codes.
        return token.Length >= 12 && digits && token.Any(char.IsLetter) ||
            digits && token.All(c => char.IsNumber(c) || c == '-') && (token.Length >= 9 || token.All(char.IsNumber)) ||
            token.Length >= 24 && token.All(c => char.IsAsciiLetterOrDigit(c) || "+/=_-".Contains(c));
    }

    public static Uri? Question(string typed, Preferences prefs, bool isPrivate,
        IEnumerable<KeyValuePair<string, string>> keywords, SearchSite? chip = null, bool testing = false)
    {
        if (!prefs.SearchSuggestions || isPrivate || !Sendable(typed)) return null;
        if (chip != null ? SiteSearch.BareHost(prefs.Engine.Template) != chip.Host : Keyword.Match(typed.Trim(), keywords) != null)
            return null;
        return Url(typed, prefs.Engine.Suggestions, testing);
    }

    public static Uri? Url(string words, string? endpoint, bool testing = false) =>
        !string.IsNullOrWhiteSpace(words) && endpoint is { Length: > 0 } &&
        SearchEngine.Expand(SearchEngine.Written(endpoint), words.Trim()) is { } target && CanAsk(target, testing)
            ? target : null;

    private static bool CanAsk(Uri target, bool testing) => target.IsAbsoluteUri && target.UserInfo.Length == 0 &&
        (target.Scheme == "https" || testing && target.Scheme == "http" && target.Host is "127.0.0.1" or "localhost");

    public static IEnumerable<string> Continuing(IEnumerable<string> phrases, string typed) => phrases.Where(phrase =>
        phrase.StartsWith(typed, StringComparison.OrdinalIgnoreCase) && !phrase.Equals(typed, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<string> Parse(ReadOnlyMemory<byte> data, string asked)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            var result = json.RootElement;
            if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() < 2 ||
                result[1].ValueKind != JsonValueKind.Array) return [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { asked.Trim() };
            var output = new List<string>();
            foreach (var item in result[1].EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var clean = item.GetString()!.Trim();
                if (clean.Length == 0 || clean.Any(IsNewline) || new StringInfo(clean).LengthInTextElements > 200 ||
                    !seen.Add(clean)) continue;
                output.Add(clean);
                if (output.Count == Most) break;
            }
            return output;
        }
        catch (JsonException) { return []; }
    }

    public static async Task<IReadOnlyList<string>?> Ask(Uri target, string words, SearchFetch fetch,
        CancellationToken token, bool testing = false)
    {
        if (!CanAsk(target, testing)) return null;
        await Task.Delay(Pause, token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(Patience));
        const int limit = 512 * 1024;
        var response = await fetch(target, "application/json, text/javascript;q=0.9", limit, deadline.Token);
        return !deadline.IsCancellationRequested && response is { Status: 200 } && response.Body.Length <= limit
            ? Parse(response.Body, words) : null;
    }
}
