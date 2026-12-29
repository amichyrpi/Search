using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionLimitsTests
{
    [Theory]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    [InlineData(3, false, false)]
    [InlineData(3, false, true)]
    [InlineData(3, true, false)]
    [InlineData(3, true, true)]
    public void BlockingIsDisclosedIndependentlyOfTheWebAssemblyPolicy(int version, bool blocking, bool wasm)
    {
        var policy = wasm ? "script-src 'self' 'wasm-unsafe-eval'; object-src 'self'" : "script-src 'self'; object-src 'self'";
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            manifest_version = version,
            permissions = blocking ? new[] { "webRequest", "webRequestBlocking" } : new[] { "webRequest" },
            content_security_policy = version == 2 ? (object)policy : new { extension_pages = policy }
        });
        var access = ExtensionEntry.Read("Test", manifest).SiteAccess!;
        if (blocking)
        {
            var notice = Assert.Single(access.CompatibilityNotices());
            Assert.Contains("may go unblocked", notice);
            Assert.Contains(notice, access.InstallSummary());
        }
        else Assert.Empty(access.CompatibilityNotices());
        Assert.DoesNotContain("WebAssembly", access.InstallSummary());
    }

    [Fact]
    public void WarnsAboutGivingUpBroadAccessAlongsideRequiredSites()
    {
        var access = new ExtensionSiteAccess { RequiredHosts = ["https://example.test/*"], OptionalHosts = ["<all_urls>"] };
        Assert.Contains("sites listed separately", access.InstallSummary());
        Assert.Empty((access with { OptionalHosts = [] }).CompatibilityNotices());
        Assert.Empty((access with { RequiredHosts = [] }).CompatibilityNotices());
    }

    [Theory]
    [InlineData("/tools/index.html?mode=1#main", true)]
    [InlineData("inspector.HTM", true)]
    [InlineData("https://example.test/inspect.html", false)]
    [InlineData("//example.test/tools.html", false)]
    [InlineData("%2e%2e/panel.html", false)]
    [InlineData("panel.html%00.js", false)]
    [InlineData("panel.js#panel.html", false)]
    public void InspectorPagesBelongToTheExtension(string path, bool valid)
    {
        var manifest = System.Text.Json.JsonSerializer.Serialize(new { manifest_version = 3, devtools_page = path });
        var review = ExtensionEntry.Read("Test", manifest).SiteAccess!;
        Assert.Equal(!valid, review.InvalidDevToolsPage);
        Assert.Equal(valid ? path.Trim() : null, review.DevToolsPage);
        Assert.Contains(valid ? "Extension panels" : "inside the extension", review.CompatibilityNotices().Single());
    }

    [Fact]
    public void TheReviewDisclosesOnlyApplicablePlatformLimits()
    {
        var access = ExtensionEntry.Read("Test", """
            {"manifest_version":3,"permissions":["webRequestBlocking"],"devtools_page":"debug.html"}
            """).SiteAccess!;
        Assert.Equal(2, access.CompatibilityNotices().Count());
        foreach (var notice in access.CompatibilityNotices()) Assert.Contains(notice, access.InstallSummary());
        Assert.Empty(ExtensionEntry.Read("Test", """
            {"manifest_version":3,"content_security_policy":{"extension_pages":"script-src 'self' 'wasm-unsafe-eval'"}}
            """).SiteAccess!.CompatibilityNotices());
    }

    [Fact]
    public void OnlyForegroundDeclaredCaptureFromTheSameExtensionCanReachTheNativePicker()
    {
        const string id = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var own = $"chrome-extension://{id}/popup.html";
        var other = "chrome-extension://bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/popup.html";
        var capture = new ExtensionSiteAccess { RequiredApis = ["desktopCapture"] };
        Assert.True(capture.MayOpenCapturePicker(id, own, own, true));
        Assert.False(capture.MayOpenCapturePicker(id, own, own, false));
        Assert.False(capture.MayOpenCapturePicker(id, other, own, true));
        Assert.False(capture.MayOpenCapturePicker(id, own, other, true));
        Assert.False(capture.MayOpenCapturePicker(id, own, "https://example.test/", true));
        Assert.False(capture.MayOpenCapturePicker(id, own, null, true));
        var optional = new ExtensionSiteAccess { OptionalApis = ["desktopCapture"] };
        Assert.False(optional.MayOpenCapturePicker(id, own, own, true));
    }
}
