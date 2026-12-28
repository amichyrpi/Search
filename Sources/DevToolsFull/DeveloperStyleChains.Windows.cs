using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Search.Windows;

internal static class DeveloperStyleChains
{
    // Step the angle under the caret, including inside rotate() and gradients.
    // One keystroke is a degree even when the author's unit is a turn or radian.
    internal static (string Text, int Start, int Length)? StepAngle(string text, int caret, bool up, bool shift)
    {
        if (text.Length > 4096) return null;
        foreach (Match match in Regex.Matches(text, @"(?<![\w.#-])(-?(?:\d+(?:\.\d+)?|\.\d+))(deg|grad|rad|turn)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            if (caret < match.Index || caret > match.Index + match.Length) continue;
            if (!double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                return null;
            var unit = match.Groups[2].Value.ToLowerInvariant();
            var scale = unit switch { "grad" => .9, "rad" => 180 / Math.PI, "turn" => 360, _ => 1 };
            value += (up ? 1 : -1) * (shift ? 10 : 1) / scale;
            if (!double.IsFinite(value)) return null;
            if (unit != "deg") value = Math.Round(value, unit == "grad" ? 2 : 4, MidpointRounding.AwayFromZero);
            var replacement = value.ToString("0.##########", CultureInfo.InvariantCulture) + unit;
            return (text[..match.Index] + replacement + text[(match.Index + match.Length)..], match.Index, replacement.Length);
        }
        return null;
    }

    private readonly record struct Call(int Start, int End, string Name, string Arguments);

    // Skip comments, strings and escapes. Parentheses and commas inside them
    // must not change the boundaries of a function or its fallback.
    private static int Skip(string text, int at)
    {
        var c = text[at];
        if (c == '\\') return at + 1;
        if (c == '/' && at + 1 < text.Length && text[at + 1] == '*')
        {
            var end = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
            return end < 0 ? text.Length : end + 1;
        }
        if (c is not ('\'' or '"')) return at;
        for (var i = at + 1; i < text.Length; i++)
        {
            if (text[i] == c) return i;
            if (text[i] == '\\') i++;
        }
        return text.Length;
    }

    private static IEnumerable<Call> Calls(string value)
    {
        var depth = 0;
        var open = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var after = Skip(value, i);
            if (after != i) { i = after; continue; }
            if (value[i] == '(' && depth++ == 0) open = i;
            if (value[i] != ')' || depth == 0 || --depth != 0) continue;
            var start = open;
            while (start > 0 && (char.IsLetterOrDigit(value[start - 1]) || value[start - 1] is '-' or '_')) start--;
            yield return new(start, i + 1, value[start..open].ToLowerInvariant(), value[(open + 1)..i]);
        }
    }

    private static List<string> Split(string arguments, bool terms)
    {
        var pieces = new List<string>();
        var start = 0;
        var depth = 0;
        for (var i = 0; i < arguments.Length; i++)
        {
            var after = Skip(arguments, i);
            if (after != i) { i = after; continue; }
            var c = arguments[i];
            if (c == '(') depth++;
            if (c == ')') depth--;
            if (depth != 0) continue;
            var split = terms ? c is '+' or '-' && i > 0 && i + 1 < arguments.Length &&
                char.IsWhiteSpace(arguments[i - 1]) && char.IsWhiteSpace(arguments[i + 1]) : c == ',';
            if (!split) continue;
            pieces.Add(arguments[start..i].Trim());
            start = i + 1;
        }
        pieces.Add(arguments[start..].Trim());
        return pieces;
    }

    internal static string[] MathSteps(string value)
    {
        if (value.Length > 4096) return [];
        var steps = new List<string>();
        var hasMath = false;
        void Add(string expression)
        {
            if (steps.Count >= 40 || expression.Length == 0 || steps.Contains(expression) ||
                Regex.IsMatch(expression, @"^[+-]?(\d+\.?\d*|\.\d+)(px)?$")) return;
            steps.Add(expression);
        }
        void Walk(string expression, int depth)
        {
            if (depth >= 32 || steps.Count >= 40) return;
            foreach (var call in Calls(expression))
            {
                if (call.Name is not ("calc" or "min" or "max" or "clamp" or ""))
                {
                    if (call.Name != "url") Walk(call.Arguments, depth + 1);
                    continue;
                }
                hasMath |= call.Name.Length > 0;
                var parts = Split(call.Arguments, call.Name is "calc" or "");
                foreach (var part in parts)
                {
                    Walk(part, depth + 1);
                    if (parts.Count > 1) Add(part);
                }
                Add(expression[call.Start..call.End]);
            }
        }
        Walk(value, 0);
        return hasMath ? steps.ToArray() : [];
    }

    internal static IEnumerable<string> VariableLines(string value, Dictionary<string, string> declared,
        Dictionary<string, string> computed)
    {
        var lines = new List<string>();
        var visiting = new HashSet<string>();
        var remaining = 16384;
        bool Preview(int depth, string text)
        {
            remaining -= text.Length;
            if (depth >= 32 || lines.Count >= 160 || remaining < 0) return false;
            lines.Add(new string(' ', depth * 2) + text);
            return true;
        }
        string? Substitute(string input, int depth)
        {
            if (depth >= 32 || input.Length > 16384 || remaining < 0) return null;
            var output = new StringBuilder();
            var start = 0;
            foreach (var call in Calls(input))
            {
                output.Append(input, start, call.Start - start);
                start = call.End;
                if (call.Name != "var")
                {
                    var inner = Substitute(call.Arguments, depth + 1);
                    if (inner == null) return null;
                    output.Append(call.Name).Append('(').Append(inner).Append(')');
                    continue;
                }
                var parts = Split(call.Arguments, false);
                var name = parts[0];
                string? result = null;
                if (visiting.Contains(name)) Preview(depth, name + " is in a cycle");
                else if (declared.TryGetValue(name, out var expression))
                {
                    if (!Preview(depth, name + ": " + expression)) return null;
                    visiting.Add(name);
                    result = Substitute(expression, depth + 1);
                    visiting.Remove(name);
                }
                else if (computed.TryGetValue(name, out var resolved))
                {
                    if (!Preview(depth, name + ": " + resolved + " (computed)")) return null;
                    result = resolved;
                }
                else Preview(depth, name + " is not defined");
                if (result == null && parts.Count > 1)
                {
                    var fallback = string.Join(", ", parts.Skip(1));
                    if (!Preview(depth, "Fallback: " + fallback)) return null;
                    result = Substitute(fallback, depth + 1);
                }
                if (result == null || output.Length + result.Length > 16384) return null;
                output.Append(result);
            }
            return output.Append(input, start, input.Length - start).ToString();
        }
        void Walk(string input, int depth)
        {
            if (depth >= 32 || input.Length > 16384 || lines.Count >= 160) return;
            foreach (var call in Calls(input))
            {
                if (lines.Count >= 160 || remaining < 0) break;
                if (call.Name == "var")
                {
                    var result = Substitute(input[call.Start..call.End], 0);
                    Preview(0, result == null ? "Invalid at computed-value time" : "Value: " + result.Trim());
                }
                else if (call.Name != "url") Walk(call.Arguments, depth + 1);
            }
        }
        Walk(value, 0);
        if (remaining < 0 || lines.Count >= 160) lines.Add("The variable chain exceeds the preview limit.");
        return lines;
    }
}
