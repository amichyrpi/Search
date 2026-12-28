using System.Text;
using System.Text.Json;
using System.Xml;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionUpdateTests
{
    private const string Id = "abcdefghijklmnopabcdefghijklmnop";

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 20)]
    [InlineData(40, 20)]
    public void FailedCheckRetriesSoonerThenBacksOff(int failures, int hours) =>
        Assert.Equal(TimeSpan.FromHours(hours), ExtensionUpdate.RetryDelay(failures));

    [Fact]
    public void RecentStartupStillSchedulesLaterChecks()
    {
        var now = DateTimeOffset.UtcNow;
        var update = new ExtensionUpdate();
        Assert.False(update.Automatic);
        Assert.True(update.Due(now));
        update.Succeeded(now, "2");
        Assert.False(update.Due(now.AddHours(1)));
        Assert.False(update.Due(now.AddHours(20)));
        Assert.True(update.Due(now.AddHours(21)));
        update.Failed(now);
        Assert.Equal(now, update.Checked);
        Assert.Equal("2", update.Available);
        Assert.False(update.Due(now.AddMinutes(54)));
        Assert.True(update.Due(now.AddMinutes(55)));
        update.Failed(now);
        Assert.Equal(now.AddHours(2), update.Retry);
        update.Checked = now.AddDays(-4);
        Assert.False(update.Due(now.AddHours(1)));
        update.Succeeded(now, null);
        Assert.Null(update.Retry);
        Assert.Null(update.Available);
        Assert.Equal(0, update.Failures);
    }

    [Fact]
    public void HeldReviewAndOptInBelongToOneInstalledEntry()
    {
        var entry = new ExtensionEntry("Search", null, null, null)
        {
            Pinned = true, Version = "1", Update = new() { Automatic = true, Available = "2" }
        };
        var saved = JsonSerializer.Deserialize<ExtensionEntry>(JsonSerializer.Serialize(entry));
        Assert.True(saved is { Version: "1", Pinned: true, Update: { Automatic: true, Available: "2" } });
        Assert.Null(ExtensionEntry.Read("Search", """{"version":"2"}""").Update);
    }

    [Fact]
    public void ForegroundStoreQueryEncodesOneExtensionAndNoUsageData()
    {
        using var request = ExtensionUpdate.Request(Id, "12.3", "132.0.2751.2 stable");
        Assert.Equal("https://clients2.google.com/service/update2/crx", request.RequestUri!.GetLeftPart(UriPartial.Path));
        var query = request.RequestUri.Query[1..].Split('&').Select(value => value.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
        Assert.Equal("updatecheck", query["response"]);
        Assert.Equal("win", query["os"]);
        Assert.Equal("crx3", query["acceptformat"]);
        Assert.Equal($"id={Id}&v=12.3&installsource=ondemand&installedby=internal&uc", query["x"]);
        Assert.Equal("fg", request.Headers.GetValues("X-Goog-Update-Interactivity").Single());
        Assert.Equal(Id, request.Headers.GetValues("X-Goog-Update-AppId").Single());
        Assert.Equal("chromecrx-132.0.2751.2", request.Headers.GetValues("X-Goog-Update-Updater").Single());
        Assert.DoesNotContain("ping", request.RequestUri.Query);
        Assert.Throws<InvalidDataException>(() => ExtensionUpdate.Request(Id, "1&ping=x", "132.0"));
        Assert.Throws<InvalidDataException>(() => ExtensionUpdate.Request(Id + "&ping=x", "1", "132.0"));
    }

    [Theory]
    [InlineData("2", "1.9", true)]
    [InlineData("2.10", "2.9", true)]
    [InlineData("1.0.0.1", "1", true)]
    [InlineData("1.0.0.0", "1", false)]
    [InlineData("1", "1.0.0.0", false)]
    [InlineData("1", "1.1", false)]
    [InlineData("65536", "1", false)]
    [InlineData("02", "1", false)]
    [InlineData("2..1", "1", false)]
    [InlineData("2.1.1.1.1", "1", false)]
    [InlineData("2", "0", false)]
    [InlineData("2", null, false)]
    public void OnlyStrictlyNewerManifestVersionsQualify(string version, string? current, bool expected) =>
        Assert.Equal(expected, ExtensionUpdate.Newer(version, current));

    [Fact]
    public void OnlyTheRequestedAppsUpdateCheckCanOfferAVersion()
    {
        string? Read(string child, string id = Id) => Parse($"""
            <?xml version="1.0"?>
            <gupdate xmlns="http://www.google.com/update2/response"><app appid="{id}" status="ok">{child}</app></gupdate>
            """);
        Assert.Equal("2.10", Read("<updatecheck status='ok' version='2.10' codebase='https://invalid.test/a.crx'/>"));
        Assert.Null(Read("<updatecheck status='noupdate' version='8'/>"));
        Assert.Null(Read("<updatecheck status='ok' version='1'/>"));
        Assert.Throws<InvalidDataException>(() => Read("<updatecheck status='ok' version='9'/>", new string('a', 32)));
        Assert.Throws<InvalidDataException>(() => Read("<updatecheck status='ok'/>"));
        Assert.Throws<InvalidDataException>(() => Read("<updatecheck status='ok' version='9e4'/>"));
        Assert.Throws<InvalidDataException>(() => Read("<updatecheck status='noupdate'/><updatecheck status='ok' version='9'/>"));
        Assert.Throws<InvalidDataException>(() => Read(""));
        Assert.Throws<XmlException>(() => Parse("<!DOCTYPE gupdate><gupdate/>"));
        Assert.Throws<XmlException>(() => Parse("<gupdate>"));
        static string? Parse(string xml)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
            return ExtensionUpdate.Read(stream, Id, "2.9");
        }
    }
}
