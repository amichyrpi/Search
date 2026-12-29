using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionSiteAccessTests
{
    [Theory]
    [InlineData("https://news.example.org/*", true)]
    [InlineData("http://127.0.0.1/*", true)]
    [InlineData("https://*.example.org/*", false)]
    [InlineData("*://example.org/*", false)]
    [InlineData("<all_urls>", false)]
    [InlineData("file:///*", false)]
    [InlineData("https://example.org:443/*", false)]
    [InlineData("https://user@example.org/*", false)]
    [InlineData("https://example.org/private/*", false)]
    [InlineData("https://example.org/*?part=1", false)]
    public void OnlyExactActiveOptionalWebGrantsCanBeRemoved(string pattern, bool permitted)
    {
        var access = new ExtensionSiteAccess { OptionalHosts = ["<all_urls>"] };
        Assert.Equal(permitted, access.CanRemoveHost(pattern, [pattern]));
        Assert.False(access.CanRemoveHost(pattern, []));
        Assert.False(new ExtensionSiteAccess().CanRemoveHost(pattern, [pattern]));
    }

    [Fact]
    public void RemovingOptionalHostNeverChangesRequiredScriptOrBroaderAccess()
    {
        const string pattern = "https://news.example.org/*";
        var access = new ExtensionSiteAccess { OptionalHosts = ["*://*.example.org/*"] };
        Assert.True(access.CanRemoveHost(pattern, [pattern, "https://other.example.org/*"]));
        Assert.False(access.CanRemoveHost(pattern, [pattern, "https://*.example.org/*"]));
        Assert.False(access.CanRemoveHost(pattern, [pattern, "<all_urls>"]));
        Assert.False((access with { RequiredHosts = ["*://*.example.org/*"] }).CanRemoveHost(pattern, [pattern]));
        Assert.False((access with { ContentScripts = [new(["https://news.example.org/articles/*"], [], [], [])] })
            .CanRemoveHost(pattern, [pattern]));
        Assert.False(access.CanRemoveHost("https://notexample.org/*", ["https://notexample.org/*"]));
    }

    [Theory]
    [InlineData("""{"permissions":["storage","tabs"]}""")]
    [InlineData("""{"optional_permissions":["nativeMessaging"]}""")]
    [InlineData("""{"host_permissions":["https://example.test/*"]}""")]
    [InlineData("""{"optional_host_permissions":["https://elsewhere.test/*"]}""")]
    [InlineData("""{"externally_connectable":{"matches":["https://example.test/*"]}}""")]
    [InlineData("""{"content_scripts":[{"matches":["https://example.test/*"]}]}""")]
    public void ReloadReviewsAddedPermissionsIncludingOptionalAccessPromotedToRequired(string candidate)
    {
        var old = Parse("""
            {"permissions":["storage"],"optional_permissions":["tabs"],
             "optional_host_permissions":["https://example.test/*"]}
            """);
        Assert.True(Parse(candidate).RequiresReview(old));
        Assert.False(old.RequiresReview(old));
        Assert.False(Parse("""{"permissions":["storage"]}""").RequiresReview(old));
        Assert.True(old.RequiresReview(null));
    }

    [Fact]
    public void RemovingScriptExclusionsOrExtendingToAdditionalFramesNeedsReview()
    {
        const string pattern = "https://example.test/*";
        var previous = Parse("""
            {"content_scripts":[{"matches":["https://example.test/*"],"exclude_matches":["https://example.test/private/*"],
              "include_globs":["*/news/*"],"exclude_globs":["*/draft/*"]}]}
            """);
        var script = Assert.Single(previous.ContentScripts);
        bool Review(ExtensionSiteScript next) => (previous with { ContentScripts = [next] }).RequiresReview(previous);
        Assert.False(Review(script));
        Assert.True(Review(script with { Matches = [pattern, "https://another.test/*"] }));
        Assert.True(Review(script with { ExcludeMatches = [] }));
        Assert.True(Review(script with { ExcludeGlobs = [] }));
        Assert.True(Review(script with { IncludeGlobs = [] }));
        Assert.False(Review(script with { ExcludeGlobs = ["*/draft/*", "*/archive/*"] }));
        Assert.True(Review(script with { AllFrames = true }));
        Assert.True(Review(script with { MatchAboutBlank = true }));
        Assert.True(Review(script with { MatchOriginAsFallback = true }));
        var frame = Assert.Single(Parse("""
            {"content_scripts":[{"matches":["https://example.test/*"],"all_frames":true,"match_about_blank":true,
             "match_origin_as_fallback":true}]}
            """).ContentScripts);
        Assert.True(frame.AllFrames && frame.MatchAboutBlank && frame.MatchOriginAsFallback);
    }

    [Theory]
    [InlineData("""{"permissions":["nativeMessaging"]}""", "Can communicate", "Required APIs")]
    [InlineData("""{"optional_permissions":["nativeMessaging"]}""", "May request permission", "Optional APIs")]
    [InlineData("""{"permissions":["nativeMessaging"],"optional_permissions":["nativeMessaging"]}""", "Can communicate", "Required APIs")]
    public void NativeMessagingReviewDistinguishesRequiredAndOptional(string manifest, string explanation, string group)
    {
        var summary = Parse(manifest).InstallSummary();
        Assert.StartsWith(explanation, summary);
        Assert.Contains(group + "  nativeMessaging", summary);
        Assert.DoesNotContain("desktop apps", Parse("""{"permissions":["storage"],"optional_permissions":["tabs"]}""").InstallSummary());
        Assert.Equal("No permissions listed", Parse("{}").InstallSummary());
    }

    [Fact]
    public void LargeManifestsKeepEveryPermissionGroupAndDiscloseOmissions()
    {
        var manifest = JsonSerializer.Serialize(new
        {
            permissions = Enumerable.Range(1, 200).Select(index => "permission" + index),
            host_permissions = Enumerable.Range(1, 200).Select(index => $"https://{index}.example.org/*").Append("<all_urls>"),
            optional_permissions = new[] { "nativeMessaging" },
            optional_host_permissions = new[] { "https://optional.example.org/*" },
            content_scripts = new[] { new { matches = new[] { "https://example.org/" + new string('a', 500) } } }
        });
        var summary = Parse(manifest).InstallSummary();
        Assert.Contains("Required APIs  permission1", summary);
        Assert.Contains("Requested sites  <all_urls>", summary);
        Assert.Contains("more)", summary);
        Assert.Contains("Content scripts  https://example.org/", summary);
        Assert.Contains("…", summary);
        Assert.Contains("Optional APIs  nativeMessaging", summary);
        Assert.Contains("Optional sites  https://optional.example.org/*", summary);
        Assert.True(summary.Length < 1200);
    }

    [Fact]
    public void SeparatesHostDeclarationsFromRequestedAndOptionalApis()
    {
        var access = Parse("""
            {
              "permissions": ["activeTab", "nativeMessaging", "tabs", "https://required.test/*", "tabs", false],
              "optional_permissions": ["downloads", "http://optional.test/*", "", 42],
              "host_permissions": ["https://required.test/*", "file:///*", "<all_urls>"],
              "optional_host_permissions": ["http://optional.test/*", "https://*.other.test/*"],
              "web_accessible_resources": [{"matches":["https://listing.test/*"], "resources":["image.png"]}],
              "externally_connectable": {"matches":["https://sender.test/*"]}
            }
            """);

        Assert.Equal(["https://required.test/*", "file:///*", "<all_urls>"], access.RequiredHosts);
        Assert.Equal(["http://optional.test/*", "https://*.other.test/*"], access.OptionalHosts);
        Assert.Equal(["activeTab", "nativeMessaging", "tabs"], access.RequiredApis);
        Assert.Equal(["downloads"], access.OptionalApis);
        Assert.Empty(access.ContentScripts);
    }

    [Fact]
    public void KeepsContentScriptRulesTogether()
    {
        var access = Parse("""
            {"content_scripts":[
              {"matches":["https://first.test/*", "https://first.test/*"],
               "exclude_matches":["https://first.test/internal/*"],
               "include_globs":["*/public/*"], "exclude_globs":["*preview*"], "js":["one.js"]},
              {"matches":["https://second.test/*"], "js":["two.js"]},
              {"matches":[null]}, true]}
            """);

        Assert.Collection(access.ContentScripts,
            script =>
            {
                Assert.Equal(["https://first.test/*"], script.Matches);
                Assert.Equal(["https://first.test/internal/*"], script.ExcludeMatches);
                Assert.Equal(["*/public/*"], script.IncludeGlobs);
                Assert.Equal(["*preview*"], script.ExcludeGlobs);
            },
            script =>
            {
                Assert.Equal(["https://second.test/*"], script.Matches);
                Assert.Empty(script.ExcludeMatches);
            });
    }

    [Fact]
    public void OlderEntriesRemainUnknownAndNewDeclarationsSurvivePersistence()
    {
        const string saved = """{"Name":"Fixture","Popup":null,"Panel":null,"Options":null,"Pinned":true,"Enabled":false}""";
        var older = JsonSerializer.Deserialize<ExtensionEntry>(saved)!;
        Assert.Null(older.SiteAccess);
        Assert.True(older.Pinned);
        Assert.False(older.Enabled);

        var empty = ExtensionEntry.Read("Fixture", "{}");
        Assert.Empty(Assert.IsType<ExtensionSiteAccess>(empty.SiteAccess).RequiredHosts);

        var loaded = ExtensionEntry.Read("Fixture", """
            {"action":{"default_popup":"popup.html"}, "optional_permissions":["nativeMessaging"],
             "host_permissions":["https://example.test/*"], "content_scripts":[{"matches":["http://127.0.0.1/*"]}]}
            """);
        var restored = JsonSerializer.Deserialize<ExtensionEntry>(JsonSerializer.Serialize(loaded))!;
        Assert.Equal("popup.html", restored.Popup);
        var manifest = Assert.IsType<ExtensionSiteAccess>(restored.SiteAccess);
        Assert.Equal(["nativeMessaging"], manifest.OptionalApis);
        Assert.Equal(["https://example.test/*"], manifest.RequiredHosts);
        Assert.Equal(["http://127.0.0.1/*"], Assert.Single(manifest.ContentScripts).Matches);
    }

    internal static ExtensionSiteAccess Parse(string manifest)
    {
        using var json = JsonDocument.Parse(manifest);
        return Assert.IsType<ExtensionSiteAccess>(ExtensionSiteAccess.Read(json.RootElement));
    }
}
