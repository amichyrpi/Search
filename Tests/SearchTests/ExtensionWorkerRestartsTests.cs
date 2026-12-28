using Search.Core;
using Xunit;
using Decision = Search.Core.ExtensionWorkerRestarts.Decision;

namespace Search.Tests;

public sealed class ExtensionWorkerRestartsTests
{
    private static DateTimeOffset At(int seconds) => DateTimeOffset.UnixEpoch.AddSeconds(seconds);

    [Fact]
    public void OnePendingTurnAndAnIndependentWorkerAreCountedSeparately()
    {
        var state = new ExtensionWorkerRestarts();
        Assert.Equal(Decision.Now, state.Ask(At(0)));
        Assert.Equal(1, state.Attempts);
        Assert.Equal(Decision.Later, state.Ask(At(10)));
        Assert.Equal(Decision.Waiting, state.Ask(At(20)));
        Assert.Equal(Decision.Waiting, state.Ask(At(59)));
        Assert.Equal(At(60), state.Pending);
        Assert.Equal(Decision.Now, new ExtensionWorkerRestarts().Ask(At(59)));
        Assert.Equal(Decision.Now, state.Ask(At(61)));
        Assert.Null(state.Pending);
        Assert.Equal(2, state.Attempts);
    }

    [Fact]
    public void AStartCancelsTheOutstandingTurnAndOnlyAHealthyStartClearsTheBackoff()
    {
        var state = new ExtensionWorkerRestarts();
        Assert.Equal(Decision.Now, state.Ask(At(0)));
        Assert.Equal(Decision.Later, state.Ask(At(5)));
        Assert.False(state.CanWake);
        state.Started(At(30));
        Assert.True(state.CanWake);
        Assert.Null(state.Pending);
        Assert.Equal(1, state.Attempts);
        Assert.Equal(Decision.Later, state.Ask(At(40)));
        Assert.Equal(At(60), state.Pending);
        foreach (var seconds in new[] { 60, 180, 420 })
            Assert.Equal(Decision.Now, state.Ask(At(seconds)));
        state.Started(At(440));
        Assert.Equal(4, state.Attempts);
        state.Started(At(420) + ExtensionWorkerRestarts.Healthy);
        Assert.Equal(0, state.Attempts);
        Assert.Equal(Decision.Now, state.Ask(At(1021)));
        Assert.Equal(Decision.Later, state.Ask(At(1022)));
        Assert.Equal(At(1081), state.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConsecutiveFailedOrShortLivedStartsStopAfterFiveAndRequireReload(bool shortLived)
    {
        var state = new ExtensionWorkerRestarts();
        var now = At(0);
        foreach (var seconds in new[] { 0, 60, 180, 420, 900 })
        {
            if (seconds > 0)
            {
                Assert.Equal(Decision.Later, state.Ask(now));
                Assert.Equal(At(seconds), state.Pending);
                now = state.Pending!.Value;
            }
            Assert.Equal(Decision.Now, state.Ask(now));
            if (shortLived) { now = now.AddSeconds(15); state.Started(now); }
        }
        Assert.Equal(Decision.GiveUp, state.Ask(now));
        Assert.True(state.GaveUp);
        Assert.Null(state.Pending);
        Assert.Equal(ExtensionWorkerRestarts.Limit, state.Attempts);
        state.Started(now.AddDays(1));
        Assert.False(state.CanWake);
        Assert.Equal(Decision.Stopped, state.Ask(now.AddDays(1)));
        Assert.Equal(Decision.Stopped, state.Ask(now.AddDays(2)));
        Assert.Equal(Decision.Now, new ExtensionWorkerRestarts().Ask(now));
        Assert.Equal(TimeSpan.Zero, ExtensionWorkerRestarts.WaitAfter(0));
        Assert.Equal(ExtensionWorkerRestarts.Longest, ExtensionWorkerRestarts.WaitAfter(1000));
    }
}
