using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionFileAccessTests
{
    [Theory]
    [InlineData("file:///*", true)]
    [InlineData("file://*/*", true)]
    [InlineData("File:///example.html", true)]
    [InlineData("https://*/*", false)]
    [InlineData("<all_urls>", false)]
    [InlineData("*://*/*", false)]
    public void FilePatternsAreReportedSeparatelyFromWebsiteAccess(string pattern, bool explicitFile)
    {
        Assert.Equal(explicitFile, ExtensionSitePatterns.IsFilePattern(pattern));
        var page = new Uri("file:///synthetic/example.html");
        Assert.False(ExtensionSitePatterns.Matches(pattern, page, usePath: true));
        Assert.False(ExtensionSitePatterns.Matches(pattern, page, usePath: false));
        foreach (var manifest in new[]
        {
            new ExtensionSiteAccess { RequiredHosts = [pattern] },
            new ExtensionSiteAccess { OptionalHosts = [pattern] },
            new ExtensionSiteAccess { ContentScripts = [new([pattern], [], [], [])] }
        })
        {
            Assert.Equal(explicitFile, manifest.DeclaresFileUrls);
            Assert.Equal(explicitFile || pattern == "<all_urls>", manifest.InstallSummary().Contains("local files"));
            Assert.Equal(ExtensionSiteRequests.None, manifest.RequestsFor(page));
        }
    }

    [Fact]
    public void FileDeclarationsDoNotAffectRequestedWebsiteMatches()
    {
        var access = ExtensionEntry.Read("Synthetic", """
            {"manifest_version":3,"host_permissions":["file:///*","https://example.test/*"],
             "content_scripts":[{"matches":["file://*/*","<all_urls>"],"js":["marker.js"]}]}
            """).SiteAccess!;
        Assert.True(access.DeclaresFileUrls);
        Assert.Equal(ExtensionSiteRequests.None, access.RequestsFor(new Uri("file:///synthetic.html")));
        Assert.Equal(ExtensionSiteRequests.RequiredHost | ExtensionSiteRequests.ContentScript,
            access.RequestsFor(new Uri("https://example.test/page")));
        Assert.Equal(ExtensionSiteRequests.ContentScript, access.RequestsFor(new Uri("https://unrelated.test/")));
    }
}
