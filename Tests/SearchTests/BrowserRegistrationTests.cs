using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class BrowserRegistrationTests
{
    private const string Program = @"W:\Test Programs\Search\Search.exe";

    [Fact]
    public void BrowserPlanAdvertisesWebLinksAndDocumentsOnly()
    {
        var entries = BrowserRegistration.Plan(Program, includeMail: false);
        var associations = entries.Where(entry => entry.Key.EndsWith("Associations", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Name, entry => entry.Value);
        Assert.Equal([".htm", ".html", "http", "https"], associations.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(BrowserRegistration.Protocol, associations["http"]);
        Assert.Equal(BrowserRegistration.Document, associations[".html"]);
        Assert.DoesNotContain(entries, entry => entry.Key.Contains("UserChoice") || entry.Name == "mailto");
        Assert.All(entries, entry => Assert.StartsWith(@"Software\", entry.Key));
        var app = Assert.Single(entries, entry => entry.Key == @"Software\RegisteredApplications");
        Assert.Equal(BrowserRegistration.ApplicationName, app.Name);
        Assert.Contains(entries, e => e.Key == app.Value && e.Name == "ApplicationName");
        Assert.Equal("ms-settings:defaultapps?registeredAppUser=Search%20Browser", BrowserRegistration.SettingsUri);
    }

    [Fact]
    public void OnlyTheEmailActionAddsMailtoAndItNeverSetsTheDefaultDirectly()
    {
        var entries = BrowserRegistration.Plan(Program, includeMail: true);
        var protocol = Assert.Single(entries, entry => entry.Name == "mailto");
        Assert.Equal(BrowserRegistration.MailProtocol, protocol.Value);
        Assert.Contains(entries, e => e.Key == @"Software\Classes\" + protocol.Value && e.Name == "URL Protocol");
        var commands = entries.Where(e => e.Key.StartsWith(@"Software\Classes\", StringComparison.Ordinal) &&
            e.Key.EndsWith(@"\shell\open\command", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, commands.Length);
        Assert.All(commands, command => Assert.Equal($"\"{Program}\" --open-url \"%1\"", command.Value));
        Assert.DoesNotContain(entries, entry => entry.Key.Contains("UserChoice") || entry.Key == @"Software\Classes\mailto");
    }

    [Fact]
    public void RegistrationWritesPreserveDefaultChoicesAndKeepMailWorkingAfterAMove()
    {
        const string urlAssociations = @"Software\Clients\StartMenuInternet\SearchBrowser\Capabilities\URLAssociations";
        const string mailCommand = @"Software\Classes\SearchBrowser.Mailto\shell\open\command";
        const string browserCommand = @"Software\Classes\SearchBrowser.URL\shell\open\command";
        const string htmlCommand = @"Software\Classes\SearchBrowser.HTML\shell\open\command";
        const string userChoice = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\mailto\UserChoice";
        const string moved = @"W:\New Copy\Search.exe";
        var registry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? Read(string key, string name) => registry.GetValueOrDefault(key + "|" + name);
        void Write(BrowserRegistration.Entry entry) => registry[entry.Key + "|" + entry.Name] = entry.Value;
        Write(new(userChoice, "ProgId", "AnotherApp.Mailto"));
        Write(new(userChoice, "Hash", "unchanged"));
        Write(new(@"Software\RegisteredApplications", "Another App", @"Software\AnotherApp\Capabilities"));

        BrowserRegistration.Write(Program, includeMail: false, Read, Write);
        Assert.Null(Read(urlAssociations, "mailto"));
        Assert.Null(Read(mailCommand, ""));
        BrowserRegistration.Write(Program, includeMail: true, Read, entry =>
        {
            if (entry.Name == "mailto") Assert.Equal($"\"{Program}\" --open-url \"%1\"", Read(mailCommand, ""));
            Write(entry);
        });
        Assert.Equal(BrowserRegistration.MailProtocol, Read(urlAssociations, "mailto"));
        var count = registry.Count;

        BrowserRegistration.Write(moved, includeMail: false, Read, Write);
        foreach (var command in new[] { mailCommand, browserCommand, htmlCommand })
            Assert.Equal($"\"{moved}\" --open-url \"%1\"", Read(command, ""));
        Assert.Equal(count, registry.Count);
        Assert.Equal("AnotherApp.Mailto", Read(userChoice, "ProgId"));
        Assert.Equal("unchanged", Read(userChoice, "Hash"));
        Assert.Equal(@"Software\AnotherApp\Capabilities", Read(@"Software\RegisteredApplications", "Another App"));
    }

    [Fact]
    public void ProtocolLaunchAcceptsOnlyOneSupportedTarget()
    {
        const string mail = "MAILTO:one@example.test,two@example.test?subject=Hello%20there";
        var flag = BrowserRegistration.LaunchSwitch;
        Assert.Equal(mail, BrowserRegistration.LaunchTarget([flag, mail]));
        Assert.Equal("https://example.test/", BrowserRegistration.LaunchTarget([flag, "https://example.test"]));
        Assert.Null(BrowserRegistration.LaunchTarget([flag, "javascript:alert(1)"]));
        Assert.Null(BrowserRegistration.LaunchTarget([flag, "--data-dir"]));
        Assert.Null(BrowserRegistration.LaunchTarget([flag, mail, "--smoke-test"]));
        Assert.Null(BrowserRegistration.LaunchTarget([flag, mail + "\r\n--data-dir"]));
        Assert.Null(BrowserRegistration.LaunchTarget(["--smoke-test", mail]));
        Assert.Null(BrowserRegistration.LaunchTarget([flag]));
    }

    [Fact]
    public void DocumentLaunchAcceptsLocalHtmlPathsAndFileUrls()
    {
        var fixture = Directory.CreateTempSubdirectory("search-browser-registration-");
        var html = Path.Combine(fixture.FullName, "local test.HTML");
        var text = Path.ChangeExtension(html, ".txt");
        try
        {
            File.WriteAllText(html, "<!doctype html><title>Local fixture</title>");
            File.WriteAllText(text, "fixture");
            var file = new Uri(html).AbsoluteUri;
            var flag = BrowserRegistration.LaunchSwitch;
            Assert.Equal(file, BrowserRegistration.LaunchTarget([flag, html]));
            Assert.Equal(file, BrowserRegistration.LaunchTarget([flag, file]));
            Assert.Null(BrowserRegistration.LaunchTarget([flag, new Uri(text).AbsoluteUri]));
            Assert.Null(BrowserRegistration.LaunchTarget([flag, "file://example.test/share/local.html"]));
        }
        finally
        {
            File.Delete(html);
            File.Delete(text);
            fixture.Delete();
        }
    }

    [Fact]
    public void HandlerChecksRecogniseOtherSearchCopiesAndRequireBothWebSchemes()
    {
        Assert.True(BrowserRegistration.HandlesWeb("SearchBrowser.URL", "searchbrowser.url"));
        Assert.False(BrowserRegistration.HandlesWeb("SearchBrowser.URL", "AnotherWebApp"));
        Assert.True(BrowserRegistration.HandlesMail("SearchBrowser.Mailto", null));
        Assert.True(BrowserRegistration.HandlesMail("OtherId", @"W:\Other Build\Search.exe"));
        Assert.False(BrowserRegistration.HandlesMail("ExampleMail", @"W:\Other Build\Mail.exe"));
        Assert.False(BrowserRegistration.HandlesMail(null, null));
    }

    [Theory]
    [InlineData("Search.exe")]
    [InlineData(@"W:\runtime\dotnet.exe")]
    [InlineData("W:\\bad\"path\\Search.exe")]
    [InlineData(@"\\server\share\Search.exe")]
    public void NonAppOrNonLocalLaunchPathsCannotBeRegistered(string candidate) =>
        Assert.Throws<InvalidOperationException>(() => BrowserRegistration.Plan(candidate, includeMail: true));
}
