using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionExternalTests
{
    [Theory]
    [InlineData("https://example.com/*", "https://EXAMPLE.COM", true)]
    [InlineData("https://example.com/*", "https://www.example.com/", false)]
    [InlineData("https://example.com/*", "https://example.com.other.org/", false)]
    [InlineData("https://*.example.com/*", "https://example.com/", true)]
    [InlineData("https://*.example.com/*", "https://one.two.example.com/", true)]
    [InlineData("https://*.example.com/*", "https://notexample.com/", false)]
    [InlineData("https://*.com/*", "https://example.com/", false)]
    [InlineData("*://*/*", "http://example.com/", false)]
    [InlineData("*://example.com/*", "http://example.com/", true)]
    [InlineData("*://example.com/*", "https://example.com/", true)]
    [InlineData("http://example.com/*", "http://example.com/", true)]
    [InlineData("*://example.com/*", "ftp://example.com/", false)]
    [InlineData("http://example.com/*", "https://example.com/", false)]
    [InlineData("https://example.com/*", "http://example.com/", false)]
    [InlineData("http://example.com:8080/*", "http://example.com:8080/", true)]
    [InlineData("http://example.com:8080/*", "http://example.com:9000/", false)]
    [InlineData("http://example.com:8080/*", "http://example.com/", false)]
    [InlineData("http://example.com/*", "http://example.com:9000/", true)]
    [InlineData("http://example.com:*/*", "http://example.com/", true)]
    [InlineData("http://example.com:*/*", "http://example.com:9000/", true)]
    [InlineData("https://example.com:443/*", "https://example.com:443/", false)]
    [InlineData("http://[::1]/*", "http://[::1]:8080/", true)]
    [InlineData("http://[::1]:8080/*", "http://[::1]:8080/", true)]
    [InlineData("https://example.com/watch/*/chat?room=*.tv", "https://example.com/watch/a/b/chat?room=news.tv#latest", true)]
    [InlineData("https://example.com/watch/*/chat?room=*.tv", "https://example.com/watch/a/chat", false)]
    [InlineData("https://example.com/watch/*/chat?room=*.tv", "https://example.com/watch/a/chat?room=newsXtv", false)]
    [InlineData("https://example.com/watch/*/chat?room=*.tv", "https://example.com/watch/a/chat?room=news.tv&volume=1", false)]
    [InlineData("https://example.com/a%2Fb?q=a%20b", "https://example.com/a%2Fb?q=a%20b", true)]
    [InlineData("https://example.com/a/b*", "https://example.com/a%2Fb", false)]
    [InlineData("https://example.com/", "https://example.com?#top", true)]
    [InlineData("https://example.com", "https://example.com/", false)]
    [InlineData("https://example.com/a**b*c", "https://example.com/abc", true)]
    [InlineData("https://example.com/ab*bc", "https://example.com/abc", false)]
    [InlineData("https://example.com/a*b*c", "https://example.com/acb", false)]
    public void ExternalMessagingMatchesEscapedPageAddresses(string pattern, string address, bool expected)
    {
        var access = new ExtensionSiteAccess { ExternalSites = [pattern] };
        Assert.Equal(expected ? ExtensionSiteRequests.ExternalMessaging : ExtensionSiteRequests.None,
            access.RequestsFor(new Uri(address)));
    }

    [Fact]
    public void ExternalMessagingDoesNotGrantHostAccessOrScriptInjection()
    {
        var entry = ExtensionEntry.Read("Listener", """
            {"externally_connectable":{"ids":["*"],"matches":["https://example.com/watch/*","https://example.com/watch/*"]}}
            """);
        var restored = JsonSerializer.Deserialize<ExtensionEntry>(JsonSerializer.Serialize(entry))!;
        var access = Assert.IsType<ExtensionSiteAccess>(restored.SiteAccess);
        Assert.Equal("https://example.com/watch/*", Assert.Single(access.ExternalSites));
        Assert.Contains("Sites that can message this extension", access.InstallSummary());
        Assert.Empty(access.RequiredHosts);
        Assert.Empty(access.ContentScripts);
        Assert.Equal(ExtensionSiteRequests.ExternalMessaging, access.RequestsFor(new Uri("https://example.com/watch/live")));
        Assert.Equal(ExtensionSiteRequests.None, access.RequestsFor(new Uri("https://example.com/about")));
        Assert.Equal(ExtensionSiteRequests.None, access.RequestsFor(new Uri("https://unlisted.org/")));
    }
}
