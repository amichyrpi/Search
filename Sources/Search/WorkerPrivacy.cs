using System.Text;

namespace Search.Core;

internal static class WorkerPrivacy
{
    internal static bool IsJavaScript(string? contentType) =>
        contentType?.Split(';', 2)[0].Trim().ToLowerInvariant() is
            "application/javascript" or "application/ecmascript" or "application/x-javascript" or "application/x-ecmascript"
            or "text/javascript" or "text/ecmascript" or "text/x-javascript" or "text/x-ecmascript"
            or "text/javascript1.0" or "text/javascript1.1" or "text/javascript1.2" or "text/javascript1.3"
            or "text/javascript1.4" or "text/javascript1.5" or "text/jscript" or "text/livescript";

    // Do not refer to Object or WorkerNavigator as bare names. They can be
    // shadowed by top-level declarations in the script we are about to run.
    internal static string Install(bool enabled) =>
        "void ((g)=>g.Object.defineProperty(g.WorkerNavigator.prototype,'globalPrivacyControl'," +
        "{get:()=>" + (enabled ? "true" : "false") + ",configurable:true}))" +
        "(this||(()=>{try{return globalThis}catch{return self}})())";

    internal static byte[] WithSignal(ReadOnlySpan<byte> script, bool enabled)
    {
        // Keep the worker's own source bytes, including any BOM and hashbang.
        // Adding a statement before 'use strict' silently disables strict mode.
        var text = Encoding.UTF8.GetString(script);
        var position = InsertionOffset(text);
        var prologue = text.AsSpan(0, position);
        var offset = Encoding.UTF8.GetByteCount(prologue);
        if (prologue.Contains('\uFFFD'))
        {
            // Invalid UTF-8 bytes decode to replacement characters. Recover the
            // actual byte boundary instead of re-encoding those characters.
            offset = 0;
            while (position > 0 && offset < script.Length)
            {
                Rune.DecodeFromUtf8(script[offset..], out var rune, out var length);
                offset += length;
                position -= rune.Utf16SequenceLength;
            }
        }
        // A locked native descriptor must never stop the site's own code.
        var setup = Encoding.ASCII.GetBytes(";try{" + Install(enabled) + "}catch{};");
        var result = new byte[script.Length + setup.Length];
        script[..offset].CopyTo(result);
        setup.CopyTo(result.AsSpan(offset));
        script[offset..].CopyTo(result.AsSpan(offset + setup.Length));
        return result;
    }

    private static int InsertionOffset(string source)
    {
        var i = source.StartsWith('\uFEFF') ? 1 : 0;
        if (source.AsSpan(i).StartsWith("#!"))
        {
            SkipLine();
            if (i < source.Length) i++;
        }
        var insert = i;
        while (i < source.Length)
        {
            SkipTrivia();
            if (i == source.Length || source[i] is not ('\'' or '"')) break;
            var quote = source[i++];
            while (i < source.Length && source[i] != quote)
            {
                if (source[i++] == '\\' && i < source.Length) i++;
            }
            if (i == source.Length) break;
            var end = ++i;
            var newline = SkipTrivia();
            if (i < source.Length && source[i] == ';') insert = ++i;
            else if (i == source.Length || newline && !ContinuesExpression()) insert = end;
            else break;
        }
        return insert;

        void SkipLine()
        {
            while (i < source.Length && !LineEnd(source[i])) i++;
        }

        static bool LineEnd(char c) => c is '\r' or '\n' or '\u2028' or '\u2029';

        bool SkipTrivia()
        {
            var newline = false;
            while (i < source.Length)
            {
                if (char.IsWhiteSpace(source[i]) || source[i] == '\uFEFF')
                    newline |= LineEnd(source[i++]);
                else if (source.AsSpan(i).StartsWith("//")) SkipLine();
                else if (source.AsSpan(i).StartsWith("/*"))
                {
                    i += 2;
                    while (i < source.Length && !source.AsSpan(i).StartsWith("*/"))
                        newline |= LineEnd(source[i++]);
                    i = Math.Min(source.Length, i + 2);
                }
                else break;
            }
            return newline;
        }

        // A string followed by an operator on the next line is an expression,
        // not a directive with an implicit semicolon.
        bool ContinuesExpression()
        {
            var next = source.AsSpan(i);
            if (next.StartsWith("++") || next.StartsWith("--")) return false;
            return "([.+-*/%&|^<>=?,`".Contains(source[i]) || next.StartsWith("!=") ||
                Operator("in") || Operator("instanceof");
        }

        bool Operator(string word) => source.AsSpan(i).StartsWith(word) &&
            (i + word.Length == source.Length ||
             !(char.IsLetterOrDigit(source[i + word.Length]) || source[i + word.Length] is '_' or '$'));
    }
}
