using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PinCrossTests
{
    private const string Id = "abcdefghijklmnopabcdefghijklmnop";
    private static readonly Uri Home = ExtensionEntry.Page(Id, "options.html")!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoreAfterSigningInPreservesTheOriginalOptionsPin(bool shared)
    {
        var space = new Workspace();
        var browser = new Browser(new WindowSession { SpaceId = space.Id, Spaces = [space] }, new());
        var tab = browser.Open(Home.AbsoluteUri);
        tab.Title = "P";
        Assert.False(browser.CanChangePins([tab], pinned: true));
        tab.OpenedExtensionOptions = Home;
        if (shared) tab.SharedPinUrl = Home.AbsoluteUri;
        else Assert.True(browser.SetPins([tab], pinned: true));
        var identity = tab.LivePinId;
        tab.Url = "https://signin.example/";
        tab.Title = "Sign in";
        Assert.True(PinIconHome.Away(tab));
        var session = JsonSerializer.Deserialize<Workspace>(JsonSerializer.Serialize(space.Snapshot()))!;
        session.Validate(resetPins: true);
        session.Validate(resetPins: false);
        var restored = Assert.Single(session.Tabs);
        Assert.Null(restored.OpenedExtensionOptions);
        Assert.Equal(tab.Id, restored.Id);
        Assert.Equal(identity, restored.LivePinId);
        Assert.Equal(shared, restored.SharedPinUrl != null);
        Assert.Equal(!shared, restored.Pinned);
        Assert.True(restored.IsExtensionOptions(Home));
        Assert.Equal(Home.AbsoluteUri, restored.Url);
        Assert.False(PinIconHome.Away(restored));
        if (!shared) Assert.Equal("P", restored.PinTitle);
    }

    [Fact]
    public void TheCurrentCatalogMustStillDeclareTheExactPage()
    {
        var catalog = new ExtensionCatalog();
        var entry = new ExtensionEntry("Options", null, null, "options.html");
        catalog.ExtensionPages[Id] = entry;
        Assert.Same(entry, ExtensionEntry.OptionsFor(catalog, Home));
        Assert.Null(ExtensionEntry.OptionsFor(new ExtensionCatalog(), Home));
        Assert.Null(ExtensionEntry.OptionsFor(catalog, new Uri(Home.AbsoluteUri + "?site=other")));
        entry.Enabled = false;
        Assert.Null(ExtensionEntry.OptionsFor(catalog, Home));
        catalog.ExtensionPages[Id] = entry with { Enabled = true, Options = "settings.html" };
        Assert.Null(ExtensionEntry.OptionsFor(catalog, Home));
    }

    [Fact]
    public void TheOptionsCommandDoesNotEnableGeneralExtensionAddresses()
    {
        Assert.False(Address.IsPage(Home));
        Assert.False(Address.TryNavigate(Home.AbsoluteUri, out _));
        var tab = new Tab { Url = Home.AbsoluteUri, OpenedExtensionOptions = Home };
        Assert.True(tab.IsExtensionOptions(Home));
        Assert.False(tab.IsExtensionOptions(ExtensionEntry.Page(Id, "popup.html")!));
        Assert.False(tab.IsExtensionOptions(new Uri(Home.AbsoluteUri + "?site=other")));
        Assert.False(tab.IsExtensionOptions(new Uri(Home.AbsoluteUri + "#other")));
        Assert.False(tab.IsExtensionOptions(new Uri("chrome-extension://" + new string('a', 32) + "/options.html")));
        tab.Private = true;
        Assert.False(tab.IsExtensionOptions(Home));
        var workspace = new Workspace { Tabs = [
            new() { Url = Home.AbsoluteUri },
            new() { Url = "chrome-extension://other/options.html", Pinned = true, PinHome = Home.AbsoluteUri }
        ] };
        workspace.Validate();
        Assert.Empty(workspace.Tabs);
    }
}
