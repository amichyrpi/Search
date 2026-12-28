using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PrintOriginTests
{
    [Fact]
    public void LeavingAnOriginClearsTheBlockEvenIfTheNextPageNeverPrints()
    {
        var requests = new PrintRequests();
        requests.Committed(new Uri("https://example.test/one"));
        Assert.False(requests.Complete(requests.Begin()!, false, 10));
        requests.Committed(new Uri("https://EXAMPLE.test:443/two?new"));
        Assert.False(requests.Complete(requests.Begin()!, false, 10009));
        Assert.True(requests.Blocked);
        Assert.Null(requests.Begin());
        requests.Committed(new Uri("https://example.test/three"));
        Assert.Null(requests.Begin());
        requests.Committed(new Uri("https://example.test:444/other"));
        requests.Committed(new Uri("https://example.test/one"));
        Assert.NotNull(requests.Begin());
    }

    [Fact]
    public void StrictTenSecondWindowAndOneOutstandingQuestionPerTab()
    {
        var requests = new PrintRequests();
        requests.Committed(new Uri("http://example.test/"));
        var first = requests.Begin()!;
        Assert.Null(requests.Begin());
        Assert.False(requests.Complete(first, false, 0));
        Assert.False(requests.Complete(requests.Begin()!, false, 10000));
        Assert.True(requests.Complete(requests.Begin()!, true, 10001));
        Assert.False(requests.Blocked);
        requests.Committed(new Uri("https://example.test/"));
        Assert.False(requests.Complete(requests.Begin()!, false, 10002));
        Assert.False(requests.Blocked);
    }

    [Fact]
    public void AStaleCompletionCannotReleaseOrAuthorizeTheNextDocument()
    {
        var requests = new PrintRequests();
        requests.Committed(new Uri("https://a.test/"));
        var old = requests.Begin()!;
        requests.Retire();
        requests.Committed(new Uri("https://b.test/"));
        var current = requests.Begin()!;
        Assert.False(requests.Complete(old, true, 0));
        Assert.Null(requests.Begin());
        Assert.True(requests.Complete(current, true, 10));
        Assert.False(requests.Complete(current, true, 11));
    }
}
