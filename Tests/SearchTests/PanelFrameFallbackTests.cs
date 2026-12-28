using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PanelFrameFallbackTests
{
    [Theory]
    [InlineData("https://claude.ai/cic/new?surface=cic_sidepanel", true)]
    [InlineData("https://claude.ai/cic", true)]
    [InlineData("https://CLAUDE.ai/cic/new", true)]
    [InlineData("https://preview.claude.ai/cic/new?surface=cic_sidepanel", true)]
    [InlineData("https://claude.ai/new", false)]
    [InlineData("https://claude.ai/login?returnTo=%2Fcic%2Fnew", false)]
    [InlineData("https://claude.ai/cicada", false)]
    [InlineData("http://claude.ai/cic/new", false)]
    [InlineData("https://claude.ai:9999/cic/new", false)]
    [InlineData("https://example.test/cic/new", false)]
    [InlineData("https://claude.ai.example.test/cic/new", false)]
    [InlineData("https://a.claude.ai/cic/new", false)]
    [InlineData("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/cic/new", false)]
    [InlineData(null, false)]
    public void OnlyTheNamedPanelFramesReceiveFailureGuidance(string? uri, bool expected) =>
        Assert.Equal(expected, ExtensionSiteAccess.IsClaudePanelFrame(uri));
}
