using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SafariAppTwinTests
{
    [Theory]
    [InlineData("Grammarly for Safari", "Grammarly: AI Writing Assistant")]
    [InlineData("1Password for Safari", "1Password – Password Manager")]
    [InlineData("Dark Reader - Safari Extension", "Dark Reader")]
    [InlineData("Todoist for Chrome", "Todoist for Safari")]
    [InlineData("Bitwarden", "Bitwarden Password Manager")]
    [InlineData("Raindrop.io", "Raindrop.io")]
    [InlineData("Café (beta)", "CAFE")]
    [InlineData("Safari", "Safari")]
    [InlineData("Proton Pass: Free Password Manager", "Proton Pass")]
    public void AdvisesInEitherDirectionAndPreservesConsentDetails(string a, string b)
    {
        foreach (var (candidate, existing) in new[] { (a,b), (b,a) })
        {
            var review = ExtensionNames.Review(candidate, "new", [("other", "Not the same"), ("old", existing)], "Permissions");
            Assert.Contains(existing, review);
            Assert.EndsWith("Permissions", review);
            Assert.Equal("Permissions", ExtensionNames.Review(candidate, "old", [("old", existing)], "Permissions"));
        }
    }

    [Theory]
    [InlineData("Dark Reader", "Dark Mode")]
    [InlineData("Google Translate", "Google Docs Offline")]
    [InlineData("Web", "Web Developer")]
    [InlineData("AdGuard", "AdBlock")]
    [InlineData("Grammarly", "")]
    public void DifferentExtensionsDoNotWarn(string a, string b) =>
        Assert.Equal("Access", ExtensionNames.Review(a, "new", [("old", b)], "Access"));
}
