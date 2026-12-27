namespace Search.Windows;

internal static class ImageBackdrop
{
    internal static bool NeedsCheck(string? mime) => mime == null || mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    internal const string DocumentStart = """
        (() => {
          if (window !== window.top) return;
          function paint() {
            if (!/^image\//i.test(document.contentType || '')) return false;
            const mark = Symbol.for('search.imageBackdrop');
            if (document[mark] && document.adoptedStyleSheets.includes(document[mark])) return true;
            const sheet = new CSSStyleSheet();
            sheet.replaceSync("html, body { background: #1c1c1e !important; }");
            document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];
            document[mark] = sheet;
            return true;
          }
          // Chromium can still report text/html when the document-created script runs.
          if (!paint() && document.readyState === 'loading')
            document.addEventListener('DOMContentLoaded', paint, { once: true });
        })();
        """;
}
