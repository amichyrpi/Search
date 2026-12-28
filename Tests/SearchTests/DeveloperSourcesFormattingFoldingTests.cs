using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DeveloperSourcesFormattingFoldingTests
{
    [Fact]
    public void QuickPreviewFoldsMultilineHtmlElementsAndKeepsClosingTagsAndSourceOffsets()
    {
        const string source = "<section>\n  <p>first\n  second</p>\n</section>\n<aside>\n  note\n</aside>";

        var plain = DeveloperSourcesFormatting.Preview(source, "html", false).ToArray();
        var folded = DeveloperSourcesFormatting.Preview(source, "html", true).ToArray();

        Assert.Equal(source, string.Concat(plain.Select(token => token.Text)));
        Assert.Equal("<section>\u2026</section>\n<aside>\u2026</aside>", string.Concat(folded.Select(token => token.Text)));
        Assert.Equal(2, folded.Count(token => token.Kind == "fold"));
        Assert.Equal(new[] { "</section>", "</aside>" }, folded.Where(token => token.Kind == "close").Select(token => token.Text));
        Assert.Equal(source.IndexOf("</section>", StringComparison.Ordinal), folded.First(token => token.Kind == "close").Start);
    }

    [Fact]
    public void QuickPreviewDoesNotTreatLongerRawTextTagAsTheClosingElement()
    {
        const string source = "<script>\nconst text = \"</scripture>\";\nrun();\n</script>";

        var folded = DeveloperSourcesFormatting.Preview(source, "html", true).ToArray();

        Assert.Equal("<script>\u2026</script>", string.Concat(folded.Select(token => token.Text)));
        Assert.Equal(source.IndexOf("</script>", StringComparison.Ordinal), folded.Last(token => token.Kind == "close").Start);
    }
}
