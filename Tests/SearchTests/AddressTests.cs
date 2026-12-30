using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AddressFieldTests
{
    [Theory]
    [InlineData("https://site.example/")]
    [InlineData("https://site.example/articles/part-2/")]
    [InlineData("https://site.example/a://b")]
    [InlineData("https://site.example/%41rticle?x=%7e#link")]
    [InlineData("https://user:pass@site.example/")]
    [InlineData("https://site.example:8080/")]
    [InlineData("http://site.example/")]
    [InlineData("https://site.local/")]
    [InlineData("https://site.example./")]
    [InlineData("https://site.1/")]
    [InlineData("https://xn--mnchen-3ya.de/path")]
    [InlineData("https://[::1]/")]
    public void HistoryUsesTheSameTextAsTheAddressEditor(string value)
    {
        var uri = new Uri(value);
        Assert.Equal(Address.Editable(uri), Address.HistoryLabel(uri));
    }

    [Theory]
    [InlineData("chrome://extensions")]
    [InlineData("chrome://extensions/")]
    [InlineData("CHROME://Extensions/?id=bhfeceecialgilpedkoflminjgcjljll")]
    public void ChromeExtensionAddressOpensSearchSettingsOnlyOnExplicitEntry(string address)
    {
        Assert.True(Address.TryNavigate(address, out var url));
        Assert.Equal("search://settings/extensions", url.AbsoluteUri);
        Assert.False(Address.IsPage(new Uri(address)));
        Assert.Null(Address.OtherApp(address, _ => true));
        Assert.False(Address.TryNavigate("chrome://extensions.example/", out _));
        Assert.False(Address.TryNavigate("chrome://settings/", out _));
    }

    [Fact]
    public void LiteralPathsAreResolvedOnlyAtSubmissionAndOnlyForExistingRegularFiles()
    {
        var folder = Directory.CreateTempSubdirectory("search-address-");
        try
        {
            foreach (var name in new[] { "report.pdf", "résumé #1 100%.html" })
            {
                var path = Path.Combine(folder.FullName, name);
                File.WriteAllText(path, "fixture");
                var file = Address.LocalFile(" " + path + "\n");
                Assert.NotNull(file);
                Assert.True(file.IsFile);
                Assert.Equal(path, file.LocalPath);
                Assert.Empty(file.Fragment);
                Assert.Empty(file.Query);
                Assert.False(Address.TryNavigate(path, out _));
                Assert.True(Address.TryNavigate(file.AbsoluteUri, out var again));
                Assert.Equal(file.AbsoluteUri, again.AbsoluteUri);
                Assert.Equal(file, Address.LocalFile("~/" + name, folder.FullName));
                Assert.Equal(file, Address.Destination(path, SearchEngine.BuiltIn[0], []));
                Assert.Equal(file, Address.Destination(file.AbsoluteUri, SearchEngine.BuiltIn[0], []));
                Assert.Null(Address.LocalFile(path + ":stream"));
                File.Delete(path);
                Assert.Null(Address.LocalFile(path));
                Assert.Equal(SearchEngine.BuiltIn[0].Search(path), Address.Destination(path, SearchEngine.BuiltIn[0], []));
            }
            Assert.Null(Address.LocalFile(folder.FullName));
            Assert.Null(Address.LocalFile(@"\\.\pipe\unavailable"));
            Assert.Null(Address.LocalFile(@"\\server\share\report.pdf"));
            Assert.Null(Address.LocalFile(@"\\?\GLOBALROOT\Device\Null"));
            var filePath = Path.Combine(folder.FullName, "file.txt");
            File.WriteAllText(filePath, "local");
            var linkPath = Path.Combine(folder.FullName, "link.txt");
            try { File.CreateSymbolicLink(linkPath, filePath); }
            catch (Exception error) when (OperatingSystem.IsWindows() &&
                (error is UnauthorizedAccessException || error is IOException && (error.HResult & 0xffff) == 1314))
            {
                // Developer Mode or the create-symbolic-link privilege is needed for a real link.
                Assert.False(Address.RegularFile(File.GetAttributes(filePath) | FileAttributes.ReparsePoint));
                return;
            }
            Assert.Null(Address.LocalFile(linkPath));
            File.Delete(filePath);
            Assert.Null(Address.LocalFile(linkPath));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("LOCALHOST:3000/Status?item=ABC#Top", "http://localhost:3000/Status?item=ABC#Top")]
    [InlineData("Dev.LocalHost:3000/Dashboard", "http://dev.localhost:3000/Dashboard")]
    [InlineData("Printer.LOCAL:8080/Status", "http://printer.local:8080/Status")]
    [InlineData("https://LOCALHOST:3000", "https://localhost:3000/")]
    [InlineData("Example.COM/Status", "https://example.com/Status")]
    public void LocalNamesIgnoreCaseWithoutChangingThePath(string typed, string expected)
    {
        Assert.True(Address.TryNavigate(typed, out var url));
        Assert.Equal(expected, url.AbsoluteUri);
    }

    [Fact]
    public void ACommittedCustomSchemeRequiresAnInstalledHandlerAndNeverLoadsInWebView()
    {
        Assert.Equal("vnc://192.168.1.20/", Address.OtherApp("vnc://192.168.1.20", _ => true)?.AbsoluteUri);
        Assert.Equal("ssh://me@box.local/", Address.OtherApp(" ssh://me@box.local ", _ => true)?.AbsoluteUri);
        Assert.Null(Address.OtherApp("vnc://host", _ => false));
        foreach (var text in new[] { "https://example.com", "http://a.b", "file:///tmp", "search://settings",
            "javascript://x%0Aalert(1)", "about://blank", "vnc host", "what is vnc://", "1abc://x", "blob://page" })
            Assert.Null(Address.OtherApp(text, _ => true));
        Assert.False(Address.TryNavigate("vnc://192.168.1.20", out _));
        foreach (var text in new[] { "", "two words", "./report.pdf", "person@example.com", "javascript:alert(1)" })
        {
            Assert.False(Address.TryNavigate(text, out _));
            Assert.Null(Address.LocalFile(text));
        }
    }

    [Theory]
    [InlineData("https://example.com/article?q=one#part", "example.com/article?q=one#part")]
    [InlineData("https://example.com/", "example.com")]
    [InlineData("https://www.example.com/", "www.example.com")]
    public void WholeUneditedAddressExpandsOnCopy(string full, string shown)
    {
        var page = new Uri(full);
        Assert.Equal(shown, Address.Editable(page));
        Assert.Equal(full, Address.Copied(shown, 0, shown.Length, page));
        Assert.Null(Address.Copied(shown, 0, 5, page));
        Assert.Null(Address.Copied("search words", 0, 12, page));
    }

    [Fact]
    public void InternationalAddressRoundTripsWithoutChangingEscapesOrQuery()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(InternationalDomain.CanCheckDisplay);
        var host = InternationalDomain.ToAscii("例え.jp");
        Assert.Equal("xn--r8jz45g.jp", host);
        var suffix = "/%D1%82%D0%B5%D1%81%D1%82?q=" + host + "#part";
        var full = "https://" + host + ":8443" + suffix;
        var page = new Uri(full);
        var shown = "例え.jp:8443" + suffix;
        Assert.Equal("https://" + shown, Address.Displayed(page));
        Assert.Equal("例え.jp", Address.Displayed(page, siteOnly: true));
        Assert.Equal("https://" + shown, Address.Display(full, full: true));
        Assert.Equal("例え.jp:8443", Address.Display(full));
        Assert.Equal(shown, Address.Editable(page));
        foreach (var address in new[] { shown, host + ":8443" + suffix })
        {
            Assert.True(Address.TryNavigate(address, out var actual));
            Assert.Equal(full, actual.AbsoluteUri);
        }
        Assert.Equal(full, Address.Copied(shown, 0, shown.Length, page));
        Assert.Equal(full, Address.Copied("https://" + shown, 0, shown.Length + 8, page, fullField: true));
        Assert.Equal(full, Address.Pasted("  " + shown + "\r\n")?.AbsoluteUri);
        Assert.Null(Address.Pasted("例え.jp:8443/path?one=1\r\nhttps://else.invalid/"));
        Assert.Null(Address.Pasted("https://例\u202eえ.jp/"));
        Assert.Equal("http://例え.jp/", Address.Editable(new Uri("http://" + host + "/")));
        Assert.Equal("https://münchen.de/", Address.Displayed(new Uri("https://münchen.de/")));
    }

    [Fact]
    public void SimpleDnsCopiesKeepOriginalEscapesAndNormalizeTheAuthority()
    {
        foreach (var authority in new[] { "EXAMPLE.test:443", "EXAMPLE.test:8080", "alice:password@EXAMPLE.test:8080" })
        {
            const string tail = "/%41rticle?q=%7E#%61";
            var page = new Uri("https://" + authority + tail);
            var expected = "https://example.test" + (page.IsDefaultPort ? "" : ":8080") + tail;
            Assert.Equal(expected, Address.ForCopy(page));
            var shown = Address.Editable(page);
            Assert.Equal(expected, Address.Copied(shown, 0, shown.Length, page) ?? shown);
        }
    }

    [Fact]
    public void LocalInternationalPastesAndCredentialStrippedCopiesUseAsciiHosts()
    {
        const string suffix = ":8765/%D1%82?q=a%2FB#section";
        const string expected = "http://xn--mnchen-3ya.local" + suffix;
        Assert.Equal(expected, Address.Pasted("münchen.local" + suffix)?.AbsoluteUri);
        var credentials = new Uri("http://name:secret@münchen.local" + suffix);
        Assert.Equal(expected, Address.ForCopy(credentials));
        Assert.Equal(expected, Address.Resolve(credentials.OriginalString, SearchEngine.BuiltIn[0]).AbsoluteUri);
        Assert.Null(Address.Pasted(credentials.OriginalString));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("words to look up")]
    [InlineData("todo")]
    [InlineData("1.2.3")]
    [InlineData("name@example.test")]
    [InlineData("search://settings")]
    [InlineData("file:///W:/temp/file")]
    [InlineData("javascript:alert(1)")]
    [InlineData("about:blank")]
    [InlineData("https:///path")]
    [InlineData("https://example.test\nhttps://other.test")]
    [InlineData("https://example.test and words")]
    public void PasteAndGoRequiresOneWebAddress(string? text) => Assert.Null(Address.Pasted(text));

    [Theory]
    [InlineData(" \r\nexample.test/path?q=go#here\n", "https://example.test/path?q=go#here")]
    [InlineData("example.test/@user?to=mail@example.test", "https://example.test/@user?to=mail@example.test")]
    [InlineData("münchen.local:443/p?q=%41#here", "http://xn--mnchen-3ya.local:443/p?q=%41#here")]
    [InlineData("https://日本語.jp/p?q=%41&name=光#here", "https://xn--wgv71a119e.jp/p?q=%41&name=%E5%85%89#here")]
    public void PasteAndGoKeepsTheWholeWebDestination(string text, string expected) =>
        Assert.Equal(expected, Address.ForCopy(Assert.IsType<Uri>(Address.Pasted(text))));

    [Fact]
    public void InternationalLinkCleanupKeepsTheOriginalPathAndRemainingQuerySpelling()
    {
        const string start = "https://例え.jp:8443/a%2Fb?";
        const string end = "&utm_source=campaign&keep=a%2Bb&keep=%2F#section";
        var address = Address.Pasted(start + "%66bclid=click&?part=1" + end)!;
        Assert.Equal("https://xn--r8jz45g.jp:8443/a%2Fb??part=1" + end,
            Address.ForCopy(Shield.RemoveClickIdentifiers(address)));
        Assert.Equal("https://xn--r8jz45g.jp:8443/a%2Fb??part=1&keep=a%2Bb&keep=%2F#section",
            Address.ForCopy(Shield.CleanLink(address)));
        var signed = Address.Pasted(start + "gclid=click&%73ignature=abc#section")!;
        Assert.Same(signed, Shield.CleanLink(signed));
        Assert.Equal("https://xn--r8jz45g.jp:8443/a%2Fb?%73ignature=abc#section",
            Address.ForCopy(Shield.RemoveClickIdentifiers(signed)));
        Assert.Equal("https://xn--r8jz45g.jp:8443/a%2Fb?#section",
            Address.ForCopy(Shield.RemoveClickIdentifiers(Address.Pasted(start + "gclid=click&#section")!)));
    }

    [Theory]
    [InlineData("?__hsfp=x&__hssc=x&__hstc=x&__s=x&_hsenc=x&_openstat=x&hsCtaTracking=x&mkt_tok=x&s_cid=x", "")]
    [InlineData("?%6Dc_eid=x&ml_subscriber=x&ml_subscriber_hash=x&oly_anon_id=x&oly_enc_id=x&rb_clickid=x&vero_conv=x&vero_id=x&wickedid=x", "")]
    [InlineData("?dclid=x&fbclid=x&gbraid=x&gclid=x&msclkid=x&ttclid=x&twclid=x&wbraid=x&yclid=x", "")]
    [InlineData("?hs%43taTracking=x&hsctatracking=keep&gclid=x&GCLID=keep", "?hsctatracking=keep&GCLID=keep")]
    [InlineData("?gclid=000&fbclid=042&gclid=123&dclid=+42&msclkid=12&ttclid=0012", "?gclid=000&fbclid=042")]
    [InlineData("?gclid=255&gclid=042&fbclid=256&%64clid=123&msclkid=%31%32%33", "?gclid=255")]
    [InlineData("?gclid=abc&UTM_Source=campaign&si=shared&igsh=share&_hsmi=mail&other=gclid", "?UTM_Source=campaign&si=shared&igsh=share&_hsmi=mail&other=gclid")]
    public void NavigationCleanupUsesWebPrivacyRules(string query, string expected) =>
        Assert.Equal("https://example.com/p" + expected + "#section",
            Address.ForCopy(Shield.RemoveClickIdentifiers(new Uri("https://example.com/p" + query + "#section"))));

    [Theory]
    [InlineData("https://example.com/article?id=42&utm_source=newsletter#details", "https://example.com/article?id=42#details")]
    [InlineData("https://example.com/?b=2&utm_medium=x&a=1&fbclid=abc&gclid=1&z=%20y", "https://example.com/?b=2&a=1&z=%20y")]
    [InlineData("https://example.com/p?UTM_Campaign=Fall&mc_eid=9&igshid=q&msclkid=m", "https://example.com/p")]
    [InlineData("https://example.com/p?utm_source=a", "https://example.com/p")]
    [InlineData("https://youtu.be/abc?si=XyZ&t=30", "https://youtu.be/abc?t=30")]
    [InlineData("https://www.youtube.com/watch?v=abc&si=XyZ", "https://www.youtube.com/watch?v=abc")]
    [InlineData("https://open.spotify.com/track/1?si=abc", "https://open.spotify.com/track/1")]
    [InlineData("https://open.spotify.com./track/1?si=abc", "https://open.spotify.com./track/1")]
    public void CleanLinkOnlyRemovesTheReleaseTrackingFields(string raw, string expected) =>
        Assert.Equal(expected, Address.ForCopy(Shield.CleanLink(new Uri(raw))));

    [Theory]
    [InlineData("https://example.com/p?%75tm_source=x&value=%41&other=a+b&mark=%7e#section",
        "https://example.com/p?value=%41&other=a+b&mark=%7e#section")]
    [InlineData("https://example.com/p?gclid=click&%73ignature=abc&value=%41#section",
        "https://example.com/p?gclid=click&%73ignature=abc&value=%41#section")]
    [InlineData("https://name:password@例え.jp:8443/p?gclid=click&value=%41",
        "https://xn--r8jz45g.jp:8443/p?value=%41")]
    public void CleanClipboardTextKeepsTheOriginalQueryEscapes(string raw, string expected) =>
        Assert.Equal(expected, Shield.CleanLinkForCopy(new Uri(raw)));

    [Fact]
    public void InternationalPasteDisplayCopyAndCleanupKeepEscapedPathsAndFragments()
    {
        const string suffix = ":8443/%41/%2f?q=%41&utm_source=letter#%42";
        const string ascii = "xn--r8jz45g.jp";
        var host = InternationalDomain.CanCheckDisplay ? "例え.jp" : ascii;
        var pasted = Assert.IsType<Uri>(Address.Pasted("http://例え.jp" + suffix));
        Assert.Equal("http://" + host + suffix, Address.Editable(pasted));
        Assert.Equal("http://" + ascii + suffix, Address.ForCopy(pasted));
        var upgraded = Assert.IsType<Uri>(HTTPSFirst.Upgrade(pasted, true));
        const string expected = "https://" + ascii + ":8443/%41/%2f?q=%41#%42";
        Assert.Equal(expected, Address.ForCopy(Shield.CleanLink(upgraded)));
        Assert.Equal(expected, Shield.CleanLinkForCopy(upgraded));
        var signed = new Uri("https://user:pass@例え.jp" + suffix.Replace("#", "&sig=%43#"));
        Assert.Equal("https://" + ascii + suffix.Replace("#", "&sig=%43#"), Shield.CleanLinkForCopy(signed));
        Assert.Equal("https://example.test/ok#%41", Address.ForCopy(new Uri("https://example.test/a/%2e%2e/ok#%41")));
    }

    [Fact]
    public void PlainCopyAndNavigationKeepOriginalQueryEscapesOnInternationalLinks()
    {
        const string query = "gclid=click&value=%41&other=a+b&mark=%7e&utm_medium=share";
        const string host = "xn--r8jz45g.jp";
        var url = Assert.IsType<Uri>(Address.Pasted("http://例え.jp/doc?" + query + "#section"));
        Assert.Equal("http://" + host + "/doc?" + query + "#section", Address.ForCopy(url));
        Assert.Equal("http://例え.jp/doc?" + query + "#section", Address.Editable(url));
        var clean = Shield.RemoveClickIdentifiers(url);
        var upgraded = Assert.IsType<Uri>(HTTPSFirst.Upgrade(clean, enabled: true));
        Assert.Equal("https://" + host + "/doc?value=%41&other=a+b&mark=%7e&utm_medium=share#section",
            Address.ForCopy(upgraded));
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://example.com/?q=a+b&x=%2F#top")]
    [InlineData("https://example.com/?si=keep")]
    [InlineData("https://notyoutube.com/watch?si=1")]
    [InlineData("file:///Users/me/a.html?utm_source=x")]
    [InlineData("mailto:a@example.com?subject=utm_source")]
    [InlineData("https://bucket.s3.amazonaws.com/f.pdf?utm_source=x&X-Amz-Signature=abc")]
    [InlineData("https://storage.googleapis.com/b/o?X-Goog-Signature=1&utm_medium=y")]
    public void CleanLinkPreservesUntrackedAndSignedAddresses(string raw)
    {
        var address = new Uri(raw);
        Assert.Same(address, Shield.CleanLink(address));
    }

    [Theory]
    [InlineData("ɢoogle.com")]
    [InlineData("ᏚᎢᎵᎬᎢᎬᏒ.com")]
    [InlineData("αpple.com")]
    [InlineData("аррӏе.com")]
    [InlineData("pаypal.com")]
    [InlineData("١٠٥.com")]
    [InlineData("goog١e.com")]
    [InlineData("ınstagram.com")]
    [InlineData("ẹxample.com")]
    [InlineData("ｇoogle.com")]
    [InlineData("пример.дети")]
    public void LookalikeHostsKeepTheirAsciiSpelling(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var host = InternationalDomain.ToAscii(name);
        if (host == null || !host.Contains("xn--")) return;
        var page = new Uri("https://" + host + "/");
        Assert.Equal(page.AbsoluteUri, Address.Displayed(page));
        Assert.Equal(host, Address.Displayed(page, siteOnly: true));
    }

    [Theory]
    [InlineData("مثال.com")]
    [InlineData("例え.jp")]
    [InlineData("münchen.de")]
    [InlineData("한국.kr")]
    public void SafeNamesAreReadableWhenChecksAreAvailable(string name)
    {
        var page = new Uri("https://" + name + "/");
        Assert.Equal(InternationalDomain.CanCheckDisplay ? name : page.IdnHost, Address.Displayed(page, siteOnly: true));
    }

    [Fact]
    public void NeverCopiesCredentialsAndOnlyRemovesWwwInSiteOnlyMode()
    {
        var page = new Uri("https://username:secret@www.example.com:8443/path?q=%2F#b");
        var shown = Address.Editable(page);
        Assert.Equal("www.example.com:8443/path?q=%2F#b", shown);
        Assert.Equal("example.com", Address.Displayed(page, siteOnly: true));
        Assert.Equal("https://" + shown, Address.Copied(shown, 0, shown.Length, page));
    }
}
