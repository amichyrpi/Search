using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class LocalServersTests
{
    private static readonly Uri Studio = new("https://studio.example.com/thread?x=1");

    [Theory]
    [InlineData("https://studio.example.com", true)]
    [InlineData("https://STUDIO.example.com:443", true)]
    [InlineData("https://studio.example.com:8443", false)]
    [InlineData("http://studio.example.com", false)]
    [InlineData("https://ads.example.net", false)]
    [InlineData("https://user@studio.example.com", false)]
    [InlineData("null", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyTheHttpsPagesOwnOriginCanUseTheGrant(string? requester, bool expected)
    {
        var prefs = new Preferences();
        var mode = new DevMode(() => prefs);
        mode.Set(true, Studio, false);
        Assert.False(mode.AllowsLoopback(Studio, requester, false));
        mode.SetReachesLocal(true, Studio, false);
        Assert.Equal(expected, mode.AllowsLoopback(Studio, requester, false));
        Assert.False(mode.AllowsLoopback(null, requester, false));
        Assert.False(mode.AllowsLoopback(Studio, requester, true));
    }

    [Fact]
    public void SavedAndPrivateGrantsAreSeparateAndLeavingDeveloperModeRevokesAccess()
    {
        var prefs = new Preferences();
        var mode = new DevMode(() => prefs);
        mode.SetReachesLocal(true, Studio, false);
        Assert.False(mode.ReachesLocal(Studio, false));
        mode.Set(true, Studio, false);
        prefs = JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prefs))!;
        Assert.True(mode.ReachesLocal(Studio, false));
        Assert.False(mode.ReachesLocal(new Uri("http://studio.example.com"), false));
        Assert.False(mode.ReachesLocal(new Uri("https://example.com"), false));
        Assert.False(mode.ReachesLocal(Studio, true));
        mode.SetReachesLocal(true, Studio, true);
        Assert.True(mode.ReachesLocal(Studio, true));
        Assert.False(new DevMode(() => prefs).ReachesLocal(Studio, true));
        mode.Set(false, Studio, false);
        mode.Set(true, Studio, false);
        Assert.False(mode.ReachesLocal(Studio, false));
        Assert.False(JsonSerializer.SerializeToElement(prefs).TryGetProperty(DevMode.ReachKey, out _));
        mode.Set(false, Studio, true);
        mode.Set(true, Studio, true);
        Assert.False(mode.ReachesLocal(Studio, true));
    }
}
