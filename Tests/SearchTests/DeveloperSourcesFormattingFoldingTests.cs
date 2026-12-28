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

    [Fact]
    public void QuickPreviewKeepsOpeningDelimitersAcrossMismatchedClosers()
    {
        const string source = "{\n[\n}\n]";

        var folded = DeveloperSourcesFormatting.Preview(source, "js", true).ToArray();

        Assert.Equal("{\n[\u2026]", string.Concat(folded.Select(token => token.Text)));
        Assert.Equal(source.IndexOf('['), Assert.Single(folded, token => token.Kind == "fold").Start - 1);
        Assert.Equal(source.IndexOf(']'), Assert.Single(folded, token => token.Text == "]").Start);
    }

    [Fact]
    public void QuickPreviewTokenAndFoldOffsetsStayInOriginalUtf16Coordinates()
    {
        const string source = "const face = \"😀\";\n{\nrun();\n}";

        var folded = DeveloperSourcesFormatting.Preview(source, "js", true).ToArray();

        Assert.Equal("const face = \"😀\";\n{\u2026}", string.Concat(folded.Select(token => token.Text)));
        Assert.Equal(source.IndexOf("}", StringComparison.Ordinal), folded.Last(token => token.Text == "}").Start);
        Assert.Equal(source.IndexOf('{') + 1, folded.Single(token => token.Kind == "fold").Start);
        Assert.All(folded.Where(token => token.Kind != "fold"), token =>
            Assert.Equal(token.Text, source.Substring(token.Start, token.Text.Length)));
    }

    [Fact]
    public void QuickPreviewFallsBackToPlainTextAtInputAndTokenLimits()
    {
        var tooLong = new string('x', 65537);
        var tooManyTokens = string.Concat(Enumerable.Repeat("x;", 2501));

        var longPreview = DeveloperSourcesFormatting.Preview(tooLong, "js", true).ToArray();
        var tokenPreview = DeveloperSourcesFormatting.Preview(tooManyTokens, "js", true).ToArray();

        Assert.Equal(new DeveloperSourcesFormatting.Token(tooLong, 0, "plain"), Assert.Single(longPreview));
        Assert.Equal(new DeveloperSourcesFormatting.Token(tooManyTokens, 0, "plain"), Assert.Single(tokenPreview));
    }
}
