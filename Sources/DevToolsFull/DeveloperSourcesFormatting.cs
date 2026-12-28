using System.Text;

namespace Search.Core;

/// A read-only formatted view. Keep offsets in the original UTF-16 text so
/// navigation and debugger commands always refer to the unmodified script.
public sealed class DeveloperSourcesFormatting
{
    internal readonly record struct Token(string Text, int Start, string Kind);
    private readonly List<int> originalOffsets = [];
    private readonly StringBuilder output = new();
    private int indent;
    private bool space;
    private bool newline;
    public string Original { get; }
    public string Text { get; }

    public DeveloperSourcesFormatting(string original, string language)
    {
        Original = original;
        if (language == "html")
        {
            foreach (var part in HtmlParts(original))
            {
                if (part.Kind is "js" or "css") WriteCode(part.Text, part.Kind, part.Start);
                else
                {
                    if (part.Kind == "close") indent = Math.Max(0, indent - 1);
                    Write(part.Text, part.Start);
                    if (part.Kind == "open") indent++;
                }
                newline = true;
            }
        }
        else WriteCode(original, language, 0);
        Text = output.ToString();
    }

    public int ToOriginal(int position) => position >= originalOffsets.Count ? Original.Length : originalOffsets[Math.Max(0, position)];

    public int ToFormatted(int position)
    {
        var index = originalOffsets.BinarySearch(position);
        if (index < 0) return ~index;
        while (index + 1 < originalOffsets.Count && originalOffsets[index + 1] == position) index++;
        return index;
    }

    private void Write(string text, int start)
    {
        if (output.Length > 2 * 1024 * 1024) throw new InvalidOperationException("Formatted source exceeds the preview limit.");
        if (newline && output.Length != 0) output.Append('\n').Append(' ', 4 * Math.Min(indent, 32));
        else if (space && output.Length != 0) output.Append(' ');
        while (originalOffsets.Count < output.Length) originalOffsets.Add(start);
        output.Append(text);
        for (var i = 0; i < text.Length; i++) originalOffsets.Add(start + i);
        newline = space = false;
    }

    private void WriteCode(string text, string language, int start)
    {
        var before = "";
        var end = 0;
        var depth = indent;
        var parens = 0;
        var css = language == "css";
        var json = language == "json";
        foreach (var token in Tokens(text, language))
        {
            var word = token.Text;
            var gap = text.AsSpan(end, token.Start - end);
            var open = word == "{" || (json && word == "[");
            var close = word == "}" || (json && word == "]");
            if (close)
            {
                indent = Math.Max(depth, indent - 1);
                newline = before is not ("{" or "[");
            }
            else if (before == "}" && word is not (";" or "," or ")" or "]" or "." or "else" or "catch" or "finally" or "while"))
                newline = true;
            else if (before == "{" || (json && before == "[") || (before == ";" && parens == 0) ||
                (json && before == ",") || gap.Contains('\n')) newline = true;
            else if (gap.Length != 0 || before is "," or ";" || (!css && before == ":") ||
                (css && before == ":" && indent > depth) || (open && word == "{") ||
                (!css && (Operator(word) || Operator(before))) || (word == "(" && before is "if" or "while" or "for" or "switch"))
                space = true;
            if (word == "(") parens++;
            if (word == ")") parens = Math.Max(0, parens - 1);
            Write(word, start + token.Start);
            if (open) indent++;
            before = word;
            end = token.Start + word.Length;
        }
        indent = depth;

        static bool Operator(string token) => token is "=" or "=>" or "==" or "===" or "!=" or "!==" or "+=" or "-=" or
            "&&" or "||" or "??" or "<=" or ">=" or ">" or "<" or "*" or "/" or "%" or "?";
    }

    internal static IEnumerable<Token> Tokens(string source, string language)
    {
        var js = language == "js";
        var regexAllowed = true;
        var i = 0;
        while (i < source.Length)
        {
            var start = i;
            var c = source[i++];
            if (char.IsWhiteSpace(c)) continue;
            var kind = "punctuation";
            if (c == '/' && i < source.Length && source[i] == '*')
            {
                var end = source.IndexOf("*/", i + 1, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + 2;
                kind = "comment";
            }
            else if (js && c == '/' && i < source.Length && source[i] == '/')
            {
                var end = source.IndexOf('\n', i);
                i = end < 0 ? source.Length : end;
                kind = "comment";
            }
            else if (c is '"' or '\'' or (char)96)
            {
                i = QuotedEnd(source, i, c);
                kind = "string";
            }
            else if (js && c == '/' && regexAllowed)
            {
                var bracket = false;
                for (var j = i; j < source.Length && source[j] != '\n'; j++)
                {
                    if (source[j] == '\\') { j++; continue; }
                    if (source[j] == '[') bracket = true;
                    if (source[j] == ']') bracket = false;
                    if (source[j] != '/' || bracket) continue;
                    i = j + 1;
                    while (i < source.Length && char.IsAsciiLetter(source[i])) i++;
                    kind = "regex";
                    break;
                }
            }
            else if (Identifier(c))
            {
                while (i < source.Length && Identifier(source[i])) i++;
                kind = "word";
            }
            else if (js && i < source.Length)
            {
                if (source.AsSpan(start).StartsWith("===") || source.AsSpan(start).StartsWith("!==")) i += 2;
                else if (source.Substring(start, 2) is "=>" or "==" or "!=" or "++" or "--" or "+=" or "-=" or "*=" or "/=" or
                    "&&" or "||" or "??" or "?." or "<=" or ">=" or "**" or "<<" or ">>") i++;
            }
            var value = source[start..i];
            if (kind != "comment") regexAllowed = value is "(" or "[" or "{" or "=" or "=>" or "!" or "?" or ";" or
                ":" or "," or "return" or "throw" or "case" or "||" or "&&";
            yield return new Token(value, start, kind);
        }
        static bool Identifier(char c) => char.IsLetterOrDigit(c) || c is '$' or '_';
    }

    private static int QuotedEnd(string source, int i, char quote)
    {
        while (i < source.Length)
        {
            var c = source[i++];
            if (c == quote) break;
            if (c == '\\' && i < source.Length) i++;
        }
        return i;
    }

    internal static IEnumerable<Token> HtmlParts(string source)
    {
        var i = 0;
        while (i < source.Length)
        {
            if (char.IsWhiteSpace(source[i])) { i++; continue; }
            var start = i;
            if (source[i] != '<')
            {
                var end = source.IndexOf('<', i);
                i = end < 0 ? source.Length : end;
                yield return new Token(source[start..i].TrimEnd(), start, "text");
                continue;
            }
            if (source.AsSpan(i).StartsWith("<!--"))
            {
                var end = source.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + 3;
                yield return new Token(source[start..i], start, "comment");
                continue;
            }
            i++;
            var closing = i < source.Length && source[i] == '/';
            if (closing) i++;
            var nameStart = i;
            while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '-')) i++;
            var name = source[nameStart..i].ToLowerInvariant();
            while (i < source.Length)
            {
                var c = source[i++];
                if (c is '"' or '\'') i = QuotedEnd(source, i, c);
                if (c == '>') break;
            }
            var tag = source[start..i];
            var single = tag.EndsWith("/>", StringComparison.Ordinal) || name is "" or "area" or "base" or "br" or "col" or
                "embed" or "hr" or "img" or "input" or "link" or "meta" or "param" or "source" or "track" or "wbr";
            yield return new Token(tag, start, closing ? "close" : single ? "tag" : "open");
            if (closing || single || name is not ("script" or "style" or "textarea" or "pre")) continue;
            var stop = source.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
            if (stop < 0) stop = source.Length;
            if (stop > i) yield return new Token(source[i..stop], i, name switch { "script" => "js", "style" => "css", _ => "text" });
            i = stop;
        }
    }
}
