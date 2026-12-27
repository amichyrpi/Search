using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AtRestTests
{
    [Theory]
    [InlineData("https://www.news.bbc.co.uk:443/a", "news.", "bbc.co.uk", "")]
    [InlineData("https://www.build.user.github.io:8443/a", "build.", "user.github.io", ":8443")]
    [InlineData("https://www.com/", "", "www.com", "")]
    [InlineData("https://WWW.Apple.COM./mac", "", "apple.com", "")]
    [InlineData("https://apple.com@evil.example/", "", "evil.example", "")]
    [InlineData("https://accounts.google.com.evil.example/login", "accounts.google.com.", "evil.example", "")]
    [InlineData("https://news.corp.internal/", "news.", "corp.internal", "")]
    [InlineData("https://8.8.8.8/", "", "8.8.8.8", "")]
    [InlineData("https://user:pass@news.example.com./page", "news.", "example.com", "")]
    [InlineData("https://[2001:db8::1]:8080/", "", "[2001:db8::1]", ":8080")]
    public void SeparatesTheRegistrableDomainFromTheSubdomainAndPort(string url, string lead, string name, string tail)
    {
        var result = AtRest.Said(new Uri(url), always: true);
        Assert.Equal(new AtRest(AtRest.Kind.Secure, lead, name, tail), result);
        Assert.Null(AtRest.Said(new Uri(url), always: false));
    }

    [Theory]
    [InlineData("http://localhost:3000", "localhost:3000", false)]
    [InlineData("http://dev.localhost:80", "dev.localhost", false)]
    [InlineData("http://127.7.0.1", "127.7.0.1", false)]
    [InlineData("http://[::1]:1234/", "[::1]:1234", false)]
    [InlineData("http://127.0.0.1.example.com/", "Not secure — 127.0.0.1.example.com", true)]
    [InlineData("http://192.168.1.1/", "Not secure — 192.168.1.1", true)]
    [InlineData("http://example.com:8080/a", "Not secure — example.com:8080", true)]
    public void WarnsForPlainHttpAwayFromLoopback(string url, string spoken, bool warns)
    {
        var address = new Uri(url);
        Assert.Equal(spoken, AtRest.Of(address)?.Text);
        Assert.Equal(warns, AtRest.Said(address, always: false) != null);
    }

    [Fact]
    public void KeepsLookAlikesInPunycodeEvenWhenOnlyTheSubdomainLooksLikeSomethingElse()
    {
        var lookalike = new Uri("https://аррӏе.example.com/");
        var unsafeRest = Assert.IsType<AtRest>(AtRest.Said(lookalike, always: false));
        Assert.Equal("xn--80ak6aa92e.", unsafeRest.Lead);
        Assert.Equal("example.com", unsafeRest.Name);
        var safe = new Uri("https://www.xn--r8jz45g.jp/");
        if (InternationalDomain.CanCheckDisplay)
        {
            Assert.Equal("例え.jp", AtRest.Of(safe)?.Name);
            Assert.Null(AtRest.Said(safe, always: false));
        }
        else Assert.Equal("xn--r8jz45g.jp", AtRest.Said(safe, always: false)?.Name);
    }

    [Theory]
    [InlineData("аррӏе.com")]
    [InlineData("аpple.com")]
    [InlineData("gοοgle.com")]
    [InlineData("ạpple.com")]
    [InlineData("аррӏе.github.io")]
    [InlineData("gıthub.com")]
    [InlineData("þaypal.com")]
    [InlineData("ĸoogle.com")]
    [InlineData("app丨e.com")]
    [InlineData("goo一gle.com")]
    [InlineData("faceノbook.com")]
    [InlineData("appᅵe.com")]
    public void EncodedLookalikesWarnEvenWithTheRestingLabelOff(string host)
    {
        var url = new Uri($"https://{host}/");
        var warning = Assert.IsType<AtRest>(AtRest.Said(url, always: false));
        Assert.Equal(url.IdnHost, warning.Text);
        Assert.Same(warning, AtRest.Of(url));
    }

    [Theory]
    [InlineData("münchen.de", "xn--mnchen-3ya.de")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    [InlineData("例え.jp", "xn--r8jz45g.jp")]
    [InlineData("한국.kr", "xn--3e0b707e.kr")]
    [InlineData("一番.jp", "xn--4gqu47g.jp")]
    public void SafeNamesRoundTripWithoutAWarningWhenChecksAreAvailable(string display, string encoded)
    {
        var url = new Uri($"https://{display}/");
        Assert.Equal(encoded, url.IdnHost);
        var rest = Assert.IsType<AtRest>(AtRest.Of(new Uri($"https://{encoded}/")));
        Assert.Equal(InternationalDomain.CanCheckDisplay ? display : encoded, rest.Text);
        Assert.Equal(!InternationalDomain.CanCheckDisplay, rest.Warns);
    }

    [Theory]
    [InlineData("file:///W:/Projects/My%20report.pdf", "My report.pdf", AtRest.Kind.File)]
    [InlineData("file:///W:/", "File", AtRest.Kind.File)]
    [InlineData("chrome-extension://extension/page.html", "Extension page", AtRest.Kind.Other)]
    [InlineData("data:text/plain,https://example.com", "Not a website", AtRest.Kind.Other)]
    public void NamesFilesAndOtherPagesWithoutTreatingThemAsSites(string url, string name, AtRest.Kind kind)
    {
        var address = new Uri(url);
        Assert.Equal(new AtRest(kind, "", name, ""), AtRest.Said(address, always: true));
        Assert.Null(AtRest.Said(address, always: false));
        Assert.Null(AtRest.Said(new Uri(Address.Blank), always: true));
    }
}
