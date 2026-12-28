using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class WindowCarryTests
{
    [Fact]
    public void RepeatedSavesDuringRestoreKeepEveryPendingWindowOnceAndLiveGeometryWins()
    {
        var first = new WindowSession();
        var a = new WindowSession();
        var b = new WindowSession();
        var c = new WindowSession();
        var added = new WindowSession();
        List<WindowSession> saved = [first.Snapshot(), a.Snapshot(), b, c, b.Snapshot(), c.Snapshot()];
        for (var pass = 1; pass <= 6; pass++)
        {
            first.Left = pass;
            a.Top = 10 + pass;
            added.Width = 800 + pass;
            var carried = OneWindow.Carry([first.Snapshot(), added.Snapshot(), a.Snapshot()], saved);
            saved = JsonSerializer.Deserialize<List<WindowSession>>(JsonSerializer.Serialize(carried))!;
            Assert.Equal([first.WindowId, added.WindowId, a.WindowId, b.WindowId, c.WindowId],
                saved.Select(window => window.WindowId));
            Assert.Equal((double)pass, saved[0].Left);
            Assert.Equal(800 + pass, saved[1].Width);
            Assert.Equal((double)(10 + pass), saved[2].Top);
        }
    }

    [Fact]
    public void LegacyWindowsAndProfileSplitsGetIndependentIdentities()
    {
        var saved = JsonSerializer.Deserialize<List<WindowSession>>("[{},{}]")!;
        Assert.NotEqual(saved[0].WindowId, saved[1].WindowId);
        Assert.Equal(saved, OneWindow.Carry(saved, []));
        saved[0].Spaces = [new Workspace(), new Workspace { Profile = "Work" }];
        var split = OneWindow.Restore([saved[0], saved[0].Snapshot()], enabled: true);
        Assert.Equal(2, split.Select(window => window.WindowId).Distinct().Count());
        Assert.Equal(saved[0].WindowId, split[0].WindowId);
        Assert.Equal(2, OneWindow.Restore(split, enabled: true).Count);
    }

    [Fact]
    public void LaunchConsolidatesStoredCopiesAndSkipsPrivateRecords()
    {
        var a = new WindowSession();
        var b = new WindowSession();
        var hidden = new WindowSession { PrivateWindow = true };
        var prefs = new Preferences { RestoreSession = true, StartsFresh = false };
        Assert.Equal([a, b], WindowSession.AtLaunch([a, b, b.Snapshot(), hidden, a.Snapshot()], prefs));
        Assert.Equal([a, b], OneWindow.Carry([a, hidden], [b, hidden]));
    }
}
