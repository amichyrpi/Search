using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionPagesTests
{
    private const string Id = "abcdefghijklmnopabcdefghijklmnop";

    [Theory]
    [InlineData("chrome://extensions")]
    [InlineData("chrome://extensions/")]
    [InlineData("CHROME://Extensions/?id=bhfeceecialgilpedkoflminjgcjljll")]
    [InlineData("search://settings/extensions")]
    public async Task ExtensionsSettingsStayOutOfSidePanelsAndAgentRequests(string address)
    {
        Assert.False(Address.TryNavigate("chrome://flags", out _));
        Assert.False(Address.TryNavigate("chrome://settings", out _));
        Assert.False(WebPanelSites.Allowed(new Uri(address)));
        Assert.Null(WebPanelSites.OpenAddress(address));
        Assert.Null(WebPanelSites.Target(address));
        await using var agent = new AgentControlTests.Session();
        await agent.CallAsync("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"fixture","version":"1"},"capabilities":{}}}
            """);
        var response = await agent.CallAsync(System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "open", arguments = new { url = address } }
        }));
        Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Empty(agent.Requests);
    }

    [Fact]
    public void LiveActionsMustBelongToTheirOwnExtensionAndStayOutOfSavedSettings()
    {
        var entry = new ExtensionEntry("Search fixture", null, null, null);
        var entries = new Dictionary<string, ExtensionEntry> { [Id] = entry };
        Assert.Empty(AddressCommands.Extensions("fixture", entries));
        entry.LiveAction = ExtensionAction.Read(Id, "Amethyst\u202e status", "4\n2",
            $"chrome-extension://{Id}/ui/live.html?query=test#part");
        Assert.Equal("/ui/live.html?query=test#part", entry.ActionPopup);
        Assert.Equal("42", entry.LiveAction?.Badge);
        Assert.Equal("Amethyst status", entry.ActionLabel);
        Assert.Equal(Id, AddressCommands.Extensions("amet sta", entries).Single().Key);
        Assert.DoesNotContain("Amethyst", System.Text.Json.JsonSerializer.Serialize(entry));
        entry.LiveAction = entry.LiveAction! with { Enabled = false };
        Assert.True(entry.Enabled);
        Assert.Empty(AddressCommands.Extensions("amet sta", entries, includeDisabled: true));
        Assert.Null(ExtensionAction.Read(Id, "", "", $"chrome-extension://{new string('a', 32)}/other.html"));
        Assert.Null(ExtensionAction.Read(Id, "", "", "https://example.test/"));
        Assert.Null(ExtensionAction.Read(Id, "", "", "../page.html"));
        Assert.Null(ExtensionAction.Read(Id, "", new string('a', 129), "popup.html"));
        entry.LiveAction = ExtensionAction.Read(Id, "Other", "", "");
        Assert.Empty(AddressCommands.Extensions("fixture", entries));
    }

    [Fact]
    public void TabActionsUseTheirOwnTitleRouteAndEnabledStateWithoutChangingTheCatalog()
    {
        var entry = ExtensionEntry.Read("Quartz", """
            {"action":{"default_title":"Violet","default_popup":"popup.html"},
             "side_panel":{"default_path":"panel.html"}}
            """);
        var entries = new Dictionary<string, ExtensionEntry> { [Id] = entry };
        var scoped = ExtensionAction.Read(Id, "Peridot", "17", "", panel: "alternate.html", openPanelOnClick: true)!;
        Assert.True(entry.HasAction);
        Assert.Equal("panel.html", entry.DefaultAction.Panel);
        Assert.Same(entry, AddressCommands.Extensions("per", entries, actionFor: _ => scoped).Single().Value);
        Assert.Empty(AddressCommands.Extensions("vio", entries, actionFor: _ => scoped));
        Assert.Empty(AddressCommands.Extensions("per", entries, actionFor: _ => scoped with { Enabled = false }));
        Assert.Empty(AddressCommands.Extensions("per", entries, actionFor: _ => scoped with { OpenPanelOnClick = false }));
        Assert.Empty(AddressCommands.Extensions("per", entries));
        Assert.Same(entry, AddressCommands.Extensions("vio", entries).Single().Value);
        Assert.Null(entry.LiveAction);
        Assert.Equal("popup.html", entry.ActionPopup);
        Assert.Null(ExtensionAction.Read(Id, "Peridot", "", "", panel: "../bad.html"));
        Assert.Null(ExtensionAction.Read(Id, "Peridot", "", "", panel: "https://example.test/"));
        Assert.Null(ExtensionAction.Read(Id, "Peridot", "", "", panel: $"chrome-extension://{new string('a',32)}/other.html"));
    }

    [Fact]
    public void ExtensionPagesMustBelongToTheirOwnWebViewOrigin()
    {
        Assert.Equal($"chrome-extension://{Id}/ui/a.html?q=b#page", ExtensionEntry.Page(Id, "/ui/a.html?q=b#page")?.AbsoluteUri);
        Assert.Null(ExtensionEntry.Page("bad-id", "popup.html"));
        foreach (var path in new[] { null, "", "/", "//other.site/p", "https://example.test/", @"C:\windows", "../page",
            "popup/../../other", "popup/%2e%2e/other", "file:///x", "javascript:alert(1)", "data:text/html,test",
            "chrome-extension://another/popup", "%2f%2fother", "x%00" })
            Assert.Null(ExtensionEntry.Page(Id, path));
    }

    [Fact]
    public void BothManifestVersionsAreRecognized()
    {
        var old = ExtensionEntry.Read("old", """
            { "browser_action": { "default_popup": "popup.html" }, "options_page": "settings.html",
              "sidebar_action": { "default_panel": "sidebar.html" } }
            """);
        Assert.Equal("popup.html", old.Popup);
        Assert.Equal("settings.html", old.Options);
        Assert.Equal("sidebar.html", old.Panel);
        var entry = ExtensionEntry.Read("new", """
            {"action":{"default_popup":"p.html"},"side_panel":{"default_path":"s.html"},"options_ui":{"page":"o.html"}}
            """);
        Assert.Equal("p.html", entry.Popup);
        Assert.Equal("s.html", entry.Panel);
        Assert.Equal("o.html", entry.Options);
    }

    [Fact]
    public void RememberedSizeAlwaysFitsTheReleaseBounds()
    {
        Assert.Equal(new PopupSize(25, 25), PopupSize.Bounded(0, -5));
        Assert.Equal(new PopupSize(800, 600), PopupSize.Bounded(1e6, 1e6));
        Assert.Null(PopupSize.Bounded(double.NaN, 300));
        Assert.Null(PopupSize.Bounded(300, double.PositiveInfinity));
        Assert.Equal(new PopupSize(360, 480), PopupSize.Bounded(359.1, 480));
    }
}
