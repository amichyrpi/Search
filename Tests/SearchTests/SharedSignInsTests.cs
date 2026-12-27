using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SharedSignInsTests
{
    [Theory]
    [InlineData(".login.Example.COM", "example.com")]
    [InlineData("api.site.co.uk", "site.co.uk")]
    [InlineData("alice.github.io", "alice.github.io")]
    [InlineData("bob.github.io", "bob.github.io")]
    [InlineData("github.io", null)]
    [InlineData("com", null)]
    [InlineData(".co.uk", null)]
    [InlineData("127.0.0.1", null)]
    [InlineData("*.example.com", null)]
    [InlineData("example.com@other.org", null)]
    [InlineData("https://example.com", null)]
    public void ChoicesNeverIncludePublicSuffixesOrWildcards(string name, string? site) =>
        Assert.Equal(site, SharedSignIns.Site(name));

    [Fact]
    public void IndependentSpacesKeepTheirIdentityWithoutChangingTheirLogicalProfile()
    {
        var a = new Workspace();
        var b = new Workspace();
        Assert.True(a.SharesStore(b));
        b.SeparateSignIns = true;
        Assert.False(a.SharesStore(b));
        Assert.False(b.SharesStore(new Workspace { SeparateSignIns = true }));
        Assert.True(b.SharesStore(b.Snapshot()));
        Assert.Equal(b.SignInStore("Default"), b.Snapshot().SignInStore("Default"));
        Assert.NotEqual(b.SignInStore("Default"), b.SignInStore("Profile-2"));
        Assert.NotEqual(a.SignInStore("Default"), b.SignInStore("Default"));
    }

    [Fact]
    public void SourceUsesCurrentSpaceOnEnableAndPropagatesChangesAndSignOutAfterwards()
    {
        var state = new Dictionary<string, string> { ["primary"] = "previous", ["studio"] = "new" };
        string? Source(bool enable, string? previous = null) =>
            SharedSignIns.Source(state, "primary", "studio", previous, enable);
        Assert.Equal("studio", Source(true));
        Assert.Equal("primary", Source(false));
        Assert.Equal("studio", Source(false, "previous"));
        state["studio"] = "";
        Assert.Equal("studio", Source(false, "previous"));
        Assert.Equal("primary", Source(true));
        state["primary"] = "";
        state["studio"] = "previous";
        Assert.Equal("primary", Source(false, "previous"));
        state["primary"] = "previous";
        state["studio"] = "earlier-in-list";
        state["away"] = "";
        Assert.Equal("studio", Source(false, "previous"));
    }

    [Fact]
    public void InitialSourceUsesProfileThenTheFirstInactiveStoreWhenTheCurrentSpaceIsEmpty()
    {
        var state = new Dictionary<string, string>
        {
            ["inactive"] = "held", ["current"] = "", ["primary"] = "canonical", ["another"] = "another"
        };
        Assert.Equal("primary", SharedSignIns.Source(state, "primary", "current", null, enabling: true));
        state["primary"] = "";
        Assert.Equal("inactive", SharedSignIns.Source(state, "primary", "current", null, enabling: true));
        state["inactive"] = state["another"] = "";
        Assert.Equal("primary", SharedSignIns.Source(state, "primary", "current", null, enabling: true));
    }

    [Fact]
    public void IncompleteCopiesAndUnseededStoresCannotPublishTheirStaleCookies()
    {
        var state = new Dictionary<string, string> { ["primary"] = "partial", ["source"] = "current", ["fresh"] = "stale" };
        var confirmed = new HashSet<string> { "source" };
        string? Source() => SharedSignIns.Source(state, "primary", "primary", "current", enabling: false, confirmed);
        Assert.Equal("source", Source());
        state["source"] = "";
        Assert.Equal("source", Source());
        state["primary"] = "new-account";
        confirmed.Add("primary");
        Assert.Equal("primary", Source());
        Assert.Equal("primary", SharedSignIns.Source(state, "primary", "source", null, enabling: false));
        confirmed.Clear();
        Assert.Null(Source());
    }
}
