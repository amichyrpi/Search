using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class WindowRoomTests
{
    [Fact]
    public void GradientKeepsItsPublishedSizeDuringSubHalfPointJitter()
    {
        var room = new WindowRoom();
        Assert.True(room.Update(1200, 800));
        Assert.False(room.Update(1200.3, 800.4));
        Assert.Equal((1200d, 800d), room.Size);
        Assert.True(room.Update(1700, 1050));
        Assert.Equal((1700d, 1050d), room.Size);
    }

    [Theory]
    [InlineData(1200.5, 800)]
    [InlineData(1199.5, 800)]
    [InlineData(1200, 800.5)]
    [InlineData(1200, 799.5)]
    public void AccumulatedMovementOnEitherAxisReachesTheThreshold(double width, double height)
    {
        var room = new WindowRoom();
        Assert.False(room.Update(0, 0));
        Assert.True(room.Update(1200, 800));
        Assert.False(room.Update((width + 1200) / 2, (height + 800) / 2));
        Assert.True(room.Update(width, height));
        Assert.Equal((width, height), room.Size);
        Assert.False(room.Update(width, height));
    }
}
