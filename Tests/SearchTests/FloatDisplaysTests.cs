using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class FloatDisplaysTests
{
    // The second panel starts 102 DIPs lower than the first, using WPF's
    // downward Y axis for the two screens in FloatDisplaysTests.swift.
    private static readonly FloatFrame Left = new(0, 0, 1512, 982);
    private static readonly FloatFrame Right = new(1512, 102, 1920, 1080);

    [Fact]
    public void CrossingIsSymmetricAndLimitedToTheSharedEdge()
    {
        var over = new FloatFrame(1300, 435, 440, 247);
        Assert.True(over.Crosses(over with { X = 1066 }, Left, [Left, Right]));
        var back = over with { X = 1400 };
        Assert.True(back.Crosses(back with { X = 1518 }, Right, [Left, Right]));
        var high = over with { Y = 22, Height = 60 };
        Assert.False(high.Crosses(high with { X = 1066 }, Left, [Left, Right]));
        Assert.False(over.Crosses(over with { X = 1066 }, Left, [Left]));
        Assert.False(over.Crosses(over, Left, [Left, Right]));
    }

    [Fact]
    public void OutsideEdgesHoldThePlayerUnlessAnotherScreenTouchesThem()
    {
        var off = new FloatFrame(-60, 435, 440, 247);
        Assert.False(off.Crosses(off with { X = 6 }, Left, [Left, Right]));
        var up = off with { X = 300, Y = -165 };
        Assert.False(up.Crosses(up with { Y = 6 }, Left, [Left, Right]));
        var above = new FloatFrame(0, -900, 1440, 900);
        Assert.True(up.Crosses(up with { Y = 6 }, Left, [Left, Right, above]));
        Assert.False(up.Crosses(up with { Y = 6 }, Left, [Left, Right, above with { Y = -920 }]));
    }
}
