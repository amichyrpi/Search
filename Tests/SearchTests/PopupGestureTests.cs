using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class PopupGestureTests
{
    [Fact]
    public void LinkActionsRequireOneRecentPressOnTheSameTarget()
    {
        var gesture = new PopupGesture();
        var link = new Uri("https://example.test/one#two");
        gesture.Record("https://example.test", "input", 1, mainFrame: true, link: link);
        Assert.False(gesture.TakeLink(new Uri("https://example.test/one#three"), 1.1));
        Assert.True(gesture.TakeLink(link, 1.2));
        Assert.False(gesture.TakeLink(link, 1.3));
        Assert.False(gesture.Take("https://example.test", 1.4));
        gesture.Record("https://example.test", "input", 2, mainFrame: true, link: link);
        Assert.False(gesture.TakeLink(link, 8));
    }

    [Theory]
    [InlineData("input", "input", false, false)]
    [InlineData("input+cmd", "input", true, false)]
    [InlineData("middle+cmd+shift", "middle", true, true)]
    [InlineData("click+shift", "click", false, true)]
    public void ReadCommands(string body, string kind, bool command, bool shift)
    {
        Assert.Equal(new PopupGestureRelay.Press(kind, command, shift, false, null), PopupGestureRelay.Read(body));
        Assert.Null(PopupGestureRelay.Read("other+cmd"));
        Assert.Null(PopupGestureRelay.Read("input+opt"));
        Assert.Equal(new PopupGestureRelay.Press("input", false, false, true, null), PopupGestureRelay.Read("input+mouse"));
        var link = new Uri("https://example.com/a?b=1");
        Assert.Equal(new PopupGestureRelay.Press("click", true, false, true, link),
            PopupGestureRelay.Read("click+cmd+mouse\n" + link.AbsoluteUri));
    }

    [Fact]
    public void OnlyAnUnsizedWindowOutsideThePageFrameAndPressedLinkIsAPopUnder()
    {
        var page = new Uri("https://www.video.example/watch");
        bool Refused(string target, string? link = null, string frame = "video.example", bool sized = false) =>
            PopUnders.Refuses(new(target), page, new("https://" + frame), link == null ? null : new(link), sized);
        Assert.True(Refused("https://worncalmy.cfd/x"));
        Assert.False(Refused("https://cdn.video.example/more"));
        Assert.False(Refused("https://other.example/x", "https://www.other.example/x"));
        Assert.False(Refused("https://accounts.google.com/o/oauth2", sized: true));
        Assert.False(Refused("https://player.example/x", frame: "player.example"));
        Assert.False(Refused("about:blank"));
    }

    [Fact]
    public void FragmentJumpsKeepTheDocumentButOtherNavigationsAndSubmissionsLeave()
    {
        var page = new Uri("https://teams.example/v2/");
        var anchor = new Uri(page, "#signin");
        Assert.False(PopupGesture.LeavesDocument(anchor, page, false, "GET"));
        Assert.False(PopupGesture.LeavesDocument(anchor, page, false, null));
        Assert.True(PopupGesture.LeavesDocument(anchor, page, true, "GET"));
        Assert.True(PopupGesture.LeavesDocument(anchor, page, false, "POST"));
        Assert.True(PopupGesture.LeavesDocument(page, page, false, "GET"));
        Assert.True(PopupGesture.LeavesDocument(new(page, "/other#signin"), page, false, "GET"));
        Assert.True(PopupGesture.LeavesDocument(new("https://login.example/#signin"), page, false, "GET"));
        Assert.True(PopupGesture.LeavesDocument(anchor, null, false, "GET"));
    }

    [Fact]
    public void ADownloadGestureAppliesOnceToTheSelectedAddress()
    {
        var link = new Uri("https://files.example/report.pdf");
        var gesture = new PopupGesture();
        gesture.Record(PopupGesture.Origin(link), "click", 10, link: link);
        Assert.False(gesture.TakeDownload(new Uri(link, "/other.pdf"), 11));
        Assert.True(gesture.TakeDownload(link, 11));
        Assert.False(gesture.TakeDownload(link, 12));
        gesture.Record(PopupGesture.Origin(link), "input", 20, link: link);
        Assert.False(gesture.TakeDownload(link, 26));
    }
}
