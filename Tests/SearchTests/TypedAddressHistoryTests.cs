using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TypedAddressHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Uri Source = new("http://127.0.0.1:8080/redirect");
    private static readonly Uri Final = new("http://localhost:8080/done");

    [Fact]
    public void TheFirstRequestClaimsTheSourceAndRedirectsKeepItsNavigationId()
    {
        var navigation = new TypedAddressNavigation();
        var submission = new TypedAddressNavigation.Submission(Source, Now);
        navigation.Issue(Source, submission);
        navigation.Starting(Source, 10, redirected: false, browserDocument: true);
        navigation.Starting(Final, 10, redirected: true, browserDocument: true);

        Assert.Null(navigation.Complete(9, Now));
        Assert.Equal(submission, navigation.Complete(10, Now));
        Assert.Null(navigation.Complete(10, Now));
    }

    [Fact]
    public void AFailedOrSupersededNavigationCannotCreditANewerLoad()
    {
        var navigation = new TypedAddressNavigation();
        var submission = new TypedAddressNavigation.Submission(Source, Now);
        navigation.Issue(Source, submission);
        navigation.Starting(Source, 10, redirected: false, browserDocument: true);
        _ = navigation.Complete(10, Now); // The failed load consumes the attribution.
        navigation.Starting(Final, 11, redirected: false, browserDocument: true);
        Assert.Null(navigation.Complete(11, Now));

        navigation.Issue(Source, submission);
        navigation.Starting(Source, 12, redirected: false, browserDocument: true);
        navigation.Starting(Final, 13, redirected: false, browserDocument: true);
        Assert.Null(navigation.Complete(12, Now));
        Assert.Null(navigation.Complete(13, Now));
    }

    [Fact]
    public void UnrelatedStartsAndExpiredSubmissionsDoNotClaimTheSource()
    {
        var navigation = new TypedAddressNavigation();
        var submission = new TypedAddressNavigation.Submission(Source, Now);
        navigation.Issue(Source, submission);
        navigation.Starting(Final, 10, redirected: false, browserDocument: true);
        Assert.Null(navigation.Complete(10, Now));

        navigation.Issue(Source, submission);
        navigation.Starting(Source, 11, redirected: false, browserDocument: false);
        Assert.Null(navigation.Complete(11, Now));

        navigation.Issue(Source, submission);
        navigation.Starting(Source, 12, redirected: false, browserDocument: true);
        Assert.Null(navigation.Complete(12, Now.AddSeconds(30)));
    }

    [Fact]
    public void ARedirectFromABareHostStillCreditsThatHost()
    {
        var bare = new Uri("http://127.0.0.1:8080");
        var navigation = new TypedAddressNavigation();
        navigation.Issue(bare, new(bare, Now));
        navigation.Starting(new Uri(bare.AbsoluteUri), 10, redirected: false, browserDocument: true);
        navigation.Starting(Final, 10, redirected: true, browserDocument: true);

        var library = new Library();
        library.Record(new Tab { Url = Final.AbsoluteUri, Title = "Done" }, Now,
            typedAddress: navigation.Complete(10, Now)?.Address);
        Assert.Equal(1, History.Visits(library.History, ["127.0.0.1"])["127.0.0.1"]);
        Assert.Contains(History.Everything(library.History), visit => visit.Url == Final.AbsoluteUri);
    }

    [Fact]
    public void HistoryKeepsTheCrossSiteSourceAndSkipsHostAliasesAndPrivateTabs()
    {
        var library = new Library();
        library.Record(new Tab { Url = "https://example.com/done", Title = "Done" }, Now,
            typedAddress: new Uri("http://www.example.com/old"));
        library.Record(new Tab { Url = Final.AbsoluteUri, Title = "Done" }, Now, typedAddress: Source);
        library.Record(new Tab { Url = "https://example.net/private", Private = true }, Now, typedAddress: Source);

        Assert.Collection(History.Everything(library.History),
            visit => { Assert.Equal(Source.AbsoluteUri, visit.Url); Assert.Equal(1, visit.Count); },
            visit => Assert.Equal(Final.AbsoluteUri, visit.Url),
            visit => Assert.Equal("https://example.com/done", visit.Url));
    }
}
