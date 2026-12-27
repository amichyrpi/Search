using Search.Core;
using Xunit;

namespace Search.Tests;

// Windows counterparts to Tests/AddressRegression.
public sealed class AddressTests
{
    [Theory]
    [InlineData("localhost:3000", "http://localhost:3000/")]
    [InlineData("localhost:443", "http://localhost:443/")]
    [InlineData("printer.local", "http://printer.local/")]
    [InlineData("Umbrel.local", "http://umbrel.local/")]
    [InlineData("umbrel.lan", "http://umbrel.lan/")]
    [InlineData("nas.home:5000", "http://nas.home:5000/")]
    [InlineData("router.home.arpa", "http://router.home.arpa/")]
    [InlineData("pi.localdomain", "http://pi.localdomain/")]
    [InlineData("wiki.internal/x", "http://wiki.internal/x")]
    [InlineData("127.0.0.1:8080", "http://127.0.0.1:8080/")]
    [InlineData("0.0.0.0:8080", "http://0.0.0.0:8080/")]
    [InlineData("10.0.0.1", "http://10.0.0.1/")]
    [InlineData("10.255.255.254:9000", "http://10.255.255.254:9000/")]
    [InlineData("192.168.1.1", "http://192.168.1.1/")]
    [InlineData("172.16.0.1", "http://172.16.0.1/")]
    [InlineData("172.31.255.254", "http://172.31.255.254/")]
    [InlineData("172.15.0.1", "https://172.15.0.1/")]
    [InlineData("172.32.0.1", "https://172.32.0.1/")]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("lan.example.com", "https://lan.example.com/")]
    [InlineData("homework.com", "https://homework.com/")]
    [InlineData("10.org/about", "https://10.org/about")]
    [InlineData("10.io", "https://10.io/")]
    [InlineData("10.0.0.1.example.com", "https://10.0.0.1.example.com/")]
    [InlineData("192.168.1.1.example.com", "https://192.168.1.1.example.com/")]
    [InlineData("https://printer.local", "https://printer.local/")]
    [InlineData("http://[::1]:8080", "http://[::1]:8080/")]
    public void BareHostsChooseTheExpectedScheme(string input, string expected)
    {
        Assert.True(Address.TryNavigate(input, out var address));
        Assert.Equal(expected, address.AbsoluteUri);
    }

    [Theory]
    [InlineData("hello world")]
    [InlineData("todo")]
    [InlineData("1.2.3")]
    [InlineData("127.1")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,test")]
    [InlineData("user:password@example.com")]
    [InlineData("https://user:password@example.com")]
    [InlineData("xn--e1aybc.xn--/")]
    [InlineData("xn--a.xn--p1ai/")]
    public void UnsafeOrNonAddressInputDoesNotNavigateAsTyped(string input) =>
        Assert.False(Address.TryNavigate(input, out _));

    [Theory]
    [InlineData("https://gοοgle.com", "xn--ggle-0nda.com")]
    [InlineData("http://example.test:8080/hidden", "http://example.test:8080")]
    public void CompactAddressShowsAnUnambiguousHost(string input, string expected) =>
        Assert.Equal(expected, Address.Display(input));

    [Fact]
    public void CompactAddressShowsAValidatedInternationalNameWhenAvailable() =>
        Assert.Equal(InternationalDomain.CanCheckDisplay ? "münchen.de" : "xn--mnchen-3ya.de",
            Address.Display("https://münchen.de"));

    [Theory]
    [InlineData("münchen.de")]
    [InlineData("straße.de")]
    [InlineData("日本語.jp")]
    [InlineData("互联网.中国")]
    [InlineData("한국.한국")]
    [InlineData("مثال.السعودية")]
    [InlineData("דוגמה.ישראל")]
    [InlineData("उदाहरण.भारत")]
    [InlineData("ตัวอย่าง.ไทย")]
    public void InternationalRootsRoundTripThroughTheAddressField(string name)
    {
        var host = new Uri("https://" + name + "/").IdnHost;
        var expected = "https://" + host + "/";
        var shown = InternationalDomain.CanCheckDisplay ? name : host;
        Assert.Equal(expected, Address.Pasted(name + "/")?.AbsoluteUri);
        Assert.Equal(expected, Address.Pasted(host + "/")?.AbsoluteUri);
        var page = new Uri(expected);
        Assert.Equal("https://" + shown + "/", Address.Displayed(page));
        Assert.Equal(shown, Address.Displayed(page, siteOnly: true));
        Assert.Equal(shown, Address.Editable(page));
        Assert.Equal(expected, Address.Copied(shown, 0, shown.Length, page));
    }

    [Theory]
    [InlineData("gοοgle.com")]
    [InlineData("ạpple.com")]
    [InlineData("аррӏе.рф")]
    [InlineData("аррӏе.com")]
    [InlineData("ɢoogle.com")]
    [InlineData("appᅵe.com")]
    [InlineData("goo一gle.com")]
    [InlineData("ʙank.com")]
    [InlineData("ᏟᎾᎾᎵ.com")]
    [InlineData("οκ.gr")]
    [InlineData("раураӏж.com")]
    [InlineData("объясняем.рф")]
    [InlineData("папка.дети")]
    [InlineData("δοκιμή.gr")]
    [InlineData("উদাহরণ.বাংলা")]
    public void LookalikeAndUnsupportedScriptsKeepTheirEncodedDisplay(string name)
    {
        var host = new Uri("https://" + name + "/").IdnHost;
        Assert.Contains("xn--", host);
        Assert.Equal("https://" + host + "/", Address.Displayed(new Uri("https://" + host + "/")));
    }

    [Theory]
    [InlineData("xn--google-.com")]
    [InlineData("xn--a.com")]
    public void InvalidInternationalLabelsNeverBecomeFriendlyNames(string host)
    {
        var encoded = $"https://{host}/";
        Assert.Equal(encoded, Address.Displayed(new Uri(encoded)));
        Assert.False(Address.TryNavigate(encoded, out _));
    }

    [Fact]
    public void InternationalAddressRetainsPortEscapedPathAndQueryWhenRemovingCredentials()
    {
        var page = new Uri("https://user:pass@日本語.jp:8443/новости?q=a%2Fb#part");
        var clean = Address.WithoutCredentials(page);
        var host = InternationalDomain.CanCheckDisplay ? "日本語.jp" : "xn--wgv71a119e.jp";
        Assert.Equal($"https://{host}:8443/%D0%BD%D0%BE%D0%B2%D0%BE%D1%81%D1%82%D0%B8?q=a%2Fb#part",
            Address.Displayed(clean));
    }

    [Fact]
    public void FullAddressOmitsCredentialsAndDirectionalControls() =>
        Assert.Equal("https://example.test:8443/path?q=a%2Fb#part",
            Address.Display("https://user:secret@example.test:8443/path?q=a%2Fb#part", full: true));

    [Fact]
    public void SubmittingAnAddressWithCredentialsStripsThemWithoutSendingASearch()
    {
        Assert.Equal("https://example.test/secret",
            Address.Resolve("https://user:password@example.test/secret", SearchEngine.BuiltIn[0]).AbsoluteUri);
    }

    [Theory]
    [InlineData("user@example.test")]
    [InlineData("C:\\Users\\me\\secret.txt")]
    [InlineData("r6Wfl0hiD8yakSf456vVDqGncFA")]
    [InlineData("424242")]
    [InlineData("https://example.test")]
    public void SuggestionsDoNotSendLocalOrSensitiveLookingInput(string input) =>
        Assert.False(Address.CanSuggest(input));

    [Fact]
    public void TheEngineEscapesSearchQueries()
    {
        Assert.Equal("https://duckduckgo.com/?q=a%20%26%20b%2Fc",
            Address.Resolve("a & b/c", SearchEngine.BuiltIn[1], forceSearch: true).AbsoluteUri);
        Assert.True(Address.CanSuggest("search browser"));
        Assert.Null(SearchEngine.Expand("file:///C:/test?q=%s", "test"));
    }
}
