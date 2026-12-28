using System.Text.RegularExpressions;

namespace Search.Core;

/// Search coordinates are UTF-16 offsets into the normalized source shown in
/// the editor. The result list shows one preview per line, even for a regex
/// that spans lines or has several matches of different lengths on a line.
public sealed class DeveloperSourcesSearch
{
    public readonly record struct Hit(int Offset, int Length);
    public sealed record Line(int Number, int Column, Hit First, string Preview, IReadOnlyList<Hit> Highlights);

    private readonly Regex expression;

    public DeveloperSourcesSearch(string query, bool matchCase, bool regex)
    {
        expression = new Regex(regex ? query : Regex.Escape(query),
            RegexOptions.CultureInvariant | (matchCase ? RegexOptions.None : RegexOptions.IgnoreCase),
            TimeSpan.FromMilliseconds(50));
    }

    public List<Hit> Matches(string source)
    {
        var matches = new List<Hit>();
        foreach (var hit in expression.EnumerateMatches(source))
            if (hit.Length > 0) matches.Add(new Hit(hit.Index, hit.Length));
        return matches;
    }

    public List<Line> MatchingLines(string source, int limit)
    {
        const int window = 250;
        var lines = new List<Line>();
        int start = 0, end = -1, number = 1, low = 0, high = 0, shift = 0;
        List<Hit> highlights = [];
        foreach (var hit in expression.EnumerateMatches(source))
        {
            if (hit.Length == 0) continue;
            if (hit.Index > end)
            {
                if (lines.Count >= limit) break;
                while (start < hit.Index)
                {
                    var newline = source.IndexOf('\n', start, hit.Index - start);
                    if (newline < 0) break;
                    start = newline + 1;
                    number++;
                }
                end = source.IndexOf('\n', hit.Index);
                if (end < 0) end = source.Length;
                var lead = start;
                while (lead < end && source[lead] is ' ' or '\t') lead++;
                low = Math.Max(lead, Math.Min(hit.Index - 60, end - window));
                high = Math.Min(end, low + window);
                if (low > lead && char.IsLowSurrogate(source[low])) low--;
                if (high < end && char.IsLowSurrogate(source[high])) high--;
                var prefix = low > lead ? "…" : "";
                shift = prefix.Length - low;
                highlights = [];
                lines.Add(new Line(number, hit.Index - start + 1, new Hit(hit.Index, hit.Length),
                    prefix + source[low..high], highlights));
            }
            var from = Math.Max(hit.Index, low);
            var to = Math.Min(hit.Index + hit.Length, high);
            if (to > from) highlights.Add(new Hit(from + shift, to - from));
        }
        return lines;
    }
}
