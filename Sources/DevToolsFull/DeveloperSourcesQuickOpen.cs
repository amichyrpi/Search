using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Search.Core;

public static class DeveloperSourcesQuickOpen
{
    public sealed record Symbol(string Name, int Offset);

    public static (string Name, int? Line, int? Column) Location(string query)
    {
        static int? Number(ReadOnlySpan<char> digits) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        var last = query.LastIndexOf(':');
        if (last < 1) return (query, null, null);
        var suffix = Number(query.AsSpan(last + 1));
        if (suffix == null && last < query.Length - 1) return (query, null, null);
        var previous = query.LastIndexOf(':', last - 1);
        if (previous > 0 && Number(query.AsSpan(previous + 1, last - previous - 1)) is { } line)
            return (query[..previous], line, suffix);
        return (query[..last], suffix, null);
    }

    public static int? Score(string query, string candidate)
    {
        if (query.Length == 0) return 0;
        var previous = -2;
        var score = 0;
        foreach (var character in query)
        {
            var index = candidate.IndexOf(character.ToString(), Math.Max(0, previous + 1), StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;
            score += index == previous + 1 ? 6 : 1;
            if (index == 0) score += 8;
            else if ("/._-?=&".Contains(candidate[index - 1]) ||
                (char.IsLower(candidate[index - 1]) && char.IsUpper(candidate[index]))) score += 4;
            previous = index;
        }
        return score * 100 - candidate.Length;
    }

    public static int Offset(string text, int line, int column)
    {
        var start = 0;
        for (var n = 1; n < line; n++)
        {
            var next = text.IndexOf('\n', start);
            if (next < 0) break;
            start = next + 1;
        }
        var end = text.IndexOf('\n', start);
        return start + Math.Min((end < 0 ? text.Length : end) - start, Math.Max(1, column) - 1);
    }

    public static List<Symbol> Outline(string text, string language)
    {
        var results = new List<Symbol>();
        if (language == "html")
        {
            foreach (var element in DeveloperSourcesFormatting.HtmlParts(text))
                if (element.Kind is "js" or "css") Read(element.Text, element.Kind, element.Start);
        }
        else if (language is "js" or "css") Read(text, language, 0);
        return results;

        void Read(string body, string kind, int offset)
        {
            var parts = DeveloperSourcesFormatting.Tokens(body, kind).Where(item => item.Kind != "comment").ToArray();
            if (kind == "css")
            {
                var start = 0;
                foreach (var part in parts)
                {
                    if (part.Text is not ("{" or "}" or ";")) continue;
                    if (part.Text == "{")
                    {
                        var selector = Regex.Replace(body[start..part.Start], @"/\*.*?\*/", "", RegexOptions.Singleline | RegexOptions.NonBacktracking);
                        var name = string.Join(' ', selector.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                        while (start < part.Start && char.IsWhiteSpace(body[start])) start++;
                        if (name.Length > 0) results.Add(new Symbol(name, offset + start));
                    }
                    start = part.Start + part.Text.Length;
                }
                return;
            }
            string At(int i) => (uint)i < parts.Length ? parts[i].Text : "";
            bool Word(int i) => (uint)i < parts.Length && parts[i].Kind == "word";
            var ends = new Dictionary<int, int>();
            var opens = new Stack<int>();
            for (var i = 0; i < parts.Length; i++)
            {
                if (At(i) == "(") opens.Push(i);
                if (At(i) == ")" && opens.TryPop(out var open)) ends[open] = i;
            }
            string? Parameters(int i)
            {
                if (!ends.TryGetValue(i, out var end)) return null;
                var list = new StringBuilder();
                for (var j = i + 1; j < end && list.Length <= 60; j++) list.Append(At(j) == "," ? ", " : At(j));
                return "(" + (list.Length > 60 ? list.ToString(0, 57) + "…" : list.ToString()) + ")";
            }
            void Add(string name, int i) => results.Add(new Symbol(name, offset + parts[i].Start));
            for (var i = 0; i < parts.Length; i++)
            {
                if (!Word(i)) continue;
                if (At(i) == "class" && Word(i + 1)) Add("class " + At(i + 1), i + 1);
                else if (At(i) == "function")
                {
                    var name = i + (At(i + 1) == "*" ? 2 : 1);
                    if (Word(name) && Parameters(name + 1) is { } args) Add(At(name) + args, name);
                }
                else if (At(i + 1) is "=" or ":")
                {
                    var k = i + (At(i + 2) == "async" ? 3 : 2);
                    string? args = null;
                    if (At(k) == "function")
                    {
                        k += At(k + 1) == "*" ? 2 : 1;
                        args = Parameters(Word(k) ? k + 1 : k);
                    }
                    else if (ends.TryGetValue(k, out var end) && At(end + 1) == "=>") args = Parameters(k);
                    else if (Word(k) && At(k + 1) == "=>") args = "(" + At(k) + ")";
                    if (args is null) continue;
                    var first = i;
                    while (At(first - 1) == "." && Word(first - 2)) first -= 2;
                    Add(string.Concat(parts[first..(i + 1)].Select(item => item.Text)) + args, first);
                }
                else if (At(i - 1) is "{" or "}" or ";" or "static" or "async" or "get" or "set" or "*" &&
                    !(At(i - 1) == "*" && At(i - 2) == "function") &&
                    At(i) is not ("if" or "switch" or "while" or "for" or "catch" or "with") &&
                    ends.TryGetValue(i + 1, out var close) && At(close + 1) == "{")
                    Add(At(i) + Parameters(i + 1), i);
            }
        }
    }
}
