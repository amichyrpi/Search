using System.Text;
using Search.Core;

namespace Search.Windows;

/// A read-only Sources projection. Offsets in the editor are translated
/// through this object before they are used against the unmodified source.
internal sealed class DeveloperSourcesFoldProjection
{
    internal sealed record Fold(int StartLine, int EndLine, int Start, int End, int LineEnd);

    private readonly int[] sourceAtDisplay;
    private readonly int[] displayAtSource;
    private readonly bool identity;
    internal string Text { get; }
    internal IReadOnlyList<Fold> Folds { get; }

    private DeveloperSourcesFoldProjection(string text, int[] sourceAtDisplay, int[] displayAtSource, IReadOnlyList<Fold> folds,
        bool identity = false)
    {
        Text = text;
        this.sourceAtDisplay = sourceAtDisplay;
        this.displayAtSource = displayAtSource;
        Folds = folds;
        this.identity = identity;
    }

    internal int ToSource(int displayOffset) => identity ? Math.Clamp(displayOffset, 0, Text.Length) :
        sourceAtDisplay[Math.Clamp(displayOffset, 0, sourceAtDisplay.Length - 1)];
    internal int ToDisplay(int sourceOffset) => identity ? Math.Clamp(sourceOffset, 0, Text.Length) :
        displayAtSource[Math.Clamp(sourceOffset, 0, displayAtSource.Length - 1)];

    internal static DeveloperSourcesFoldProjection Create(string source, string language, IReadOnlySet<int> foldedLines)
    {
        var candidates = FindFolds(source, language);
        var folds = candidates.Where(fold => foldedLines.Contains(fold.StartLine)).ToArray();
        if (folds.Length == 0)
            return new DeveloperSourcesFoldProjection(source, [], [], candidates, identity: true);
        var hidden = folds.OrderBy(fold => fold.Start).ToArray();
        var display = new StringBuilder(source.Length);
        var sourceMap = new List<int>(source.Length + 1);
        var displayMap = new int[source.Length + 1];
        var cursor = 0;
        foreach (var fold in hidden)
        {
            if (fold.Start < cursor) continue;
            Append(cursor, fold.Start);
            displayMap[fold.Start] = display.Length;
            // Folded text starts after the opening delimiter and ends at the
            // closing line, so the closing delimiter remains visible.
            display.Append('\u2026');
            sourceMap.Add(fold.Start);
            for (var i = fold.Start; i < fold.End; i++) displayMap[i] = display.Length - 1;
            Append(fold.End, fold.LineEnd);
            cursor = fold.LineEnd;
        }
        Append(cursor, source.Length);
        sourceMap.Add(source.Length);
        return new DeveloperSourcesFoldProjection(display.ToString(), sourceMap.ToArray(), displayMap, candidates);

        void Append(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                displayMap[i] = display.Length;
                display.Append(source[i]);
                sourceMap.Add(i);
            }
            displayMap[end] = display.Length;
        }
    }

    private static Fold[] FindFolds(string text, string language)
    {
        if (language is not ("js" or "json" or "css" or "html") || text.Length > 512 * 1024) return [];
        var tokens = (language == "html" ? DeveloperSourcesFormatting.HtmlParts(text) : DeveloperSourcesFormatting.Tokens(text, language)).Take(100_001).ToArray();
        if (tokens.Length > 100_000) return [];
        var pairs = new List<(int Start, int End)>();
        if (language == "html")
        {
            var open = new List<(string Name, int Start)>();
            foreach (var token in tokens)
            {
                if (token.Kind is "js" or "css")
                    pairs.AddRange(FindFolds(token.Text, token.Kind).Select(fold =>
                        (fold.Start + token.Start, fold.End + token.Start)));
                if (token.Kind == "open") open.Add((Name(token.Text), token.Start));
                else if (token.Kind == "close")
                {
                    var name = Name(token.Text);
                    var index = open.FindLastIndex(item => item.Name == name);
                    if (index >= 0)
                    {
                        pairs.Add((open[index].Start + 1, token.Start));
                        open.RemoveRange(index, open.Count - index);
                    }
                }
            }
        }
        else
        {
            var stack = new Stack<(char Open, int Start)>();
            foreach (var token in tokens)
            {
                if (token.Kind is "comment" or "string" or "regex") continue;
                foreach (var c in token.Text)
                {
                    if (c == '{' || language != "css" && c is '[' or '(') stack.Push((c, token.Start));
                    else if (c == '}' || language != "css" && c is ']' or ')')
                    {
                        var expected = c switch { '}' => '{', ']' => '[', _ => '(' };
                        if (!stack.TryPeek(out var top) || top.Open != expected) continue;
                        stack.Pop();
                        pairs.Add((top.Start + 1, token.Start));
                    }
                }
            }
        }
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        int Line(int offset)
        {
            var index = starts.BinarySearch(offset);
            return index >= 0 ? index : ~index - 1;
        }
        var perLine = new Dictionary<int, Fold>();
        foreach (var pair in pairs)
        {
            var startLine = Line(Math.Max(0, pair.Start - 1));
            var endLine = Line(pair.End);
            if (endLine <= startLine) continue;
            var lineEnd = endLine + 1 < starts.Count ? starts[endLine + 1] : text.Length;
            while (lineEnd > pair.End && text[lineEnd - 1] is '\r' or '\n') lineEnd--;
            if (!perLine.TryGetValue(startLine, out var current) || pair.Start < current.Start)
                perLine[startLine] = new Fold(startLine, endLine, pair.Start, pair.End, lineEnd);
        }
        return perLine.Values.OrderBy(fold => fold.StartLine).ToArray();

        static string Name(string tag)
        {
            var start = tag.StartsWith("</", StringComparison.Ordinal) ? 2 : 1;
            var end = tag.IndexOfAny([' ', '/', '>'], start);
            return tag[start..(end < 0 ? tag.Length : end)].ToLowerInvariant();
        }
    }
}
