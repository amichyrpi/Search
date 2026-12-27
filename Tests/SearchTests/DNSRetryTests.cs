using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class DNSRetryTests
{
    private static readonly Uri Site = new("https://www.example.org/page");

    [Theory]
    [InlineData("GET", false, false, false, true)]
    [InlineData("head", false, false, false, true)]
    [InlineData(null, false, false, false, true)]
    [InlineData("POST", false, false, true, false)]
    [InlineData("PUT", false, false, true, false)]
    [InlineData("GET", true, false, true, false)]
    [InlineData("GET", false, true, false, false)]
    [InlineData("GET", false, true, true, true)]
    public void OnlySafeRequestsToExplicitOrKnownSitesRetry(string? method, bool form, bool guessed, bool known, bool allowed)
    {
        var retry = new DNSRetry();
        Assert.Equal(allowed ? DNSRetry.Trying : DNSRetry.GaveUp, retry.Failed(Site, method, form, guessed, known, true));
        Assert.Equal(allowed, retry.Pending);
        Assert.Equal(allowed ? Site : null, retry.Fire(true));
        Assert.Null(retry.Fire(true));
    }

    [Theory]
    [InlineData("http://intranet")]
    [InlineData("http://intranet./")]
    [InlineData("ftp://www.example.org")]
    [InlineData("https://user:pass@www.example.org")]
    public void NeverRetriesInternalNamesOrNonWebTargets(string url) =>
        Assert.False(DNSRetry.MayRetry(new Uri(url), "GET", false, false, true));

    [Fact]
    public void SuccessCancelsAnOutstandingRetryAndResetsTheBudget()
    {
        var retry = new DNSRetry();
        retry.Failed(Site, "GET", false, false, false, true);
        Assert.Equal(Site, retry.Fire(true));
        retry.Failed(Site, "GET", false, false, false, true);
        retry.Stop();
        Assert.Null(retry.NextWait);
        Assert.Null(retry.Fire(true));
        Assert.False(retry.IsFailedAddress(Site));
        retry.Failed(Site, "GET", false, false, false, true);
        Assert.Equal(TimeSpan.FromSeconds(1), retry.NextWait);
    }

    [Fact]
    public void ThreeAttemptsBackOffThenStop()
    {
        var retry = new DNSRetry();
        foreach (var seconds in new[] { 1, 3, 8 })
        {
            retry.Going(Site);
            Assert.Equal("Couldn't find this site. Trying again…", retry.Failed(Site, "GET", false, false, false, true));
            Assert.Equal(TimeSpan.FromSeconds(seconds), retry.NextWait);
            Assert.Equal(Site, retry.Fire(true));
        }
        Assert.Equal("Couldn't find this site.\nCheck the address or your connection.",
            retry.Failed(Site, "GET", false, false, false, true));
        Assert.Equal(3, retry.Done);
        Assert.False(retry.Pending);
        Assert.Null(retry.Fire(true));
        Assert.Null(DNSRetry.Delay(10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HiddenTabsWaitWithoutConsumingAttemptsAndNavigationCancels(bool shownAtFailure)
    {
        var retry = new DNSRetry();
        retry.Failed(Site, "GET", false, false, false, shownAtFailure);
        Assert.Equal(!shownAtFailure, retry.WaitingForSight);
        Assert.Null(retry.Fire(false));
        Assert.True(retry.WaitingForSight);
        Assert.Equal(0, retry.Done);
        Assert.Equal(Site, retry.Fire(true));
        Assert.False(retry.Pending);
        retry.Failed(Site, "GET", false, false, false, true);
        retry.Going(new Uri(Site, "/other"));
        Assert.Null(retry.Fire(true));
        retry.Failed(Site, "GET", false, false, false, true);
        retry.Stop();
        Assert.Null(retry.Fire(true));
    }
}
