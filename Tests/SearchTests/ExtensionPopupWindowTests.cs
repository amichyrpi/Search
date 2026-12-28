using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionPopupWindowTests
{
    [Fact]
    public void RequestedPopupSizesAreBoundedByAvailableScreenSpace()
    {
        Assert.Equal(new PopupSize(800, 850), PopupSize.WindowSize(800, 850, 1440, 900));
        Assert.Equal(new PopupSize(400, 900), PopupSize.WindowSize(400, 2000, 1440, 900));
        Assert.Equal(new PopupSize(1440, 900), PopupSize.WindowSize(4000, 2000, 1440, 900));
        Assert.Null(PopupSize.WindowSize(double.NaN, double.NaN, 1440, 900));
        Assert.Null(PopupSize.WindowSize(50, 50, 1440, 900));
        Assert.Null(PopupSize.WindowSize(150, 300, 1440, 900));
        Assert.Null(PopupSize.WindowSize(300, 100, 1440, 900));
    }
}
