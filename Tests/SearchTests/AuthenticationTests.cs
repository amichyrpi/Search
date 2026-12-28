using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AuthenticationTests
{
    [Fact]
    public void ProtectionSpacesMatchExactlyAndNeverOverlapFormLogins()
    {
        static HttpAuthSpace Parse(string address, string challenge = "Basic realm=\"Team\"") =>
            HttpAuthSpace.Parse(new Uri(address), challenge)!;
        const string url = "https://auth.example";
        var space = Parse(url);
        Assert.Equal(space, Parse("https://AUTH.EXAMPLE:443/other?query"));
        Assert.Equal("http://[::1]:8080", Parse("http://[::1]:8080/").Origin);
        Assert.Equal(Parse(url, "Basic"), Parse(url, "basic realm=\"\""));
        Assert.Equal("a,b\"c", Parse(url, "Digest nonce=\"123\", realm=\"a,b\\\"c\", qop=\"auth,auth-int\"").Realm);
        Assert.Null(HttpAuthSpace.Parse(new Uri(url), "Basic", proxy: true));
        Assert.Null(HttpAuthSpace.Parse(new Uri("ftp://auth.example/"), "Basic"));
        var form = SavedLoginSite.For("A", new Uri(url), true)!;
        var http = SavedLoginSite.ForHttp("A", space, new Uri(url), true)!;
        Assert.NotEqual(form, http);
        Assert.NotEqual(form.StorageScope, http.StorageScope);
        foreach (var other in new[] { Parse("https://sub.auth.example"), Parse("https://auth.example:8443"),
            Parse("http://auth.example"), Parse(url, "Digest realm=Team"), Parse(url, "NTLM"),
            Parse(url, "Basic realm=team"), Parse(url, "Basic") })
        {
            Assert.NotEqual(space, other);
            Assert.NotEqual(http.StorageScope, SavedLoginSite.ForHttp("A", other, new Uri(url), true)?.StorageScope);
        }
    }

    [Theory]
    [InlineData("Basic realm=one, realm=two")]
    [InlineData("Basic realm=\"unterminated")]
    [InlineData("Basic realm=x\r\ninvalid")]
    [InlineData("Bearer realm=x")]
    [InlineData("  ")]
    public void InvalidChallengesAreNeverSaved(string challenge) =>
        Assert.Null(HttpAuthSpace.Parse(new Uri("https://auth.example"), challenge));

    [Theory]
    [InlineData("http://auth.example", true, false)]
    [InlineData("https://auth.example", false, false)]
    [InlineData("https://other.example", true, false)]
    [InlineData("https://auth.example:444", true, false)]
    [InlineData("https://auth.example/account", true, true)]
    public void PersistenceRequiresAnExactRegularHttpsOrigin(string page, bool regular, bool allowed)
    {
        var space = HttpAuthSpace.Parse(new Uri("https://auth.example/"), "Basic realm=Team")!;
        Assert.Equal(allowed, SavedLoginSite.ForHttp("A", space, new Uri(page), regular) != null);
    }

    [Fact]
    public void CertificateChoicesStayWithinTheAcceptedIdentitiesProfileAndOrigin()
    {
        var now = DateTime.UtcNow;
        var first = new ClientIdentity("one", "Name", "Issuer", now.AddDays(-1), now.AddDays(1));
        var other = first with { Fingerprint = "two" };
        var identities = ClientIdentity.Eligible([first, first, other,
            first with { Fingerprint = "expired", ValidTo = now },
            first with { Fingerprint = "future", ValidFrom = now.AddDays(1) }], now);
        Assert.Equal(new[] { first, other }, identities);
        var choices = new ClientCertificateChoices();
        choices.Remember("A", "Identity.example", 443, other);
        Assert.Equal(other, choices.Recall("A", "identity.example", 443, identities));
        Assert.Null(choices.Recall("A", "identity.example", 8443, identities));
        Assert.Null(choices.Recall("A", "other.example", 443, identities));
        Assert.Null(choices.Recall("B", "identity.example", 443, identities));
        Assert.Null(choices.Recall("A", "identity.example", 443, [first]));
        Assert.Null(new ClientCertificateChoices().Recall("A", "identity.example", 443, identities));
    }
}
