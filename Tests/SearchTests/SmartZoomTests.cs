using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SmartZoomTests
{
    [Fact]
    public void FitsTheColumnAndReversesAroundThePointer()
    {
        var zoom = PageZoom.SmartTarget(300, 160, 1, 1000, 162, 476, 0, 1000);
        Assert.Equal((2d, 150d, 1080d), zoom);
        Assert.Equal((1d, 0d, 1000d), PageZoom.SmartTarget(300, 160, zoom.Scale, 1000, 12, 476, zoom.X, zoom.Y));
    }

    [Fact]
    public void ResolvesTheTapInLayoutPixelsAfterPageZoom()
    {
        const double pageZoom = 1.25;
        var zoom = PageZoom.SmartTarget(300 / pageZoom, 160 / pageZoom, 1, 1000 / pageZoom, 162, 476, 0, 1000);
        Assert.Equal((1.6d, 150d, 1048d), zoom);
    }

    [Fact]
    public void BroadColumnsDoubleAndNarrowColumnsStopAtThree()
    {
        Assert.Equal((2d, 0d, 50d), PageZoom.SmartTarget(50, 100, 1, 1000, 0, 960, 0, 0));
        Assert.Equal(3, PageZoom.SmartTarget(50, 100, 1, 1000, 0, 250, 0, 0).Scale);
    }
}
