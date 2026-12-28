using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PageQuestionsTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"SiteNotifications":false}""", false)]
    [InlineData("""{"notifications.ask":false}""", false)]
    [InlineData("""{"SiteNotifications":false,"notifications.ask":true}""", true)]
    [InlineData("""{"notifications.ask":false,"SiteNotifications":true}""", false)]
    public void NotificationQuestionsKeepTheReleaseSettingAcrossUpgrades(string json, bool allowed)
    {
        var prefs = JsonSerializer.Deserialize<Preferences>(json)!;
        Assert.Equal(allowed, prefs.SiteNotifications);
        var saved = JsonSerializer.SerializeToElement(prefs);
        Assert.False(saved.TryGetProperty("SiteNotifications", out _));
        Assert.Equal(allowed, saved.GetProperty("notifications.ask").GetBoolean());
    }
}
