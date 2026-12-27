using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class SyncDefaultTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "search-sync-default-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshAndExistingProfilesNeedAnExplicitFolderChoice(bool existing)
    {
        var store = new Store(Path.Combine(root, "profile"));
        var share = Path.Combine(root, "share");
        Directory.CreateDirectory(share);
        if (existing)
        {
            store.Write("preferences", new Preferences { Welcomed = true });
            store.Write("session", new[] { new WindowSession() });
        }

        var preferences = store.ReadPreferences();
        Assert.Equal(existing, preferences.Welcomed);
        Assert.Null(SyncEnrollment.Read(store));
        store.Write("preferences", preferences);
        Assert.Equal(existing, new Store(store.DirectoryPath).ReadPreferences().Welcomed);

        // Simulate leaving the welcome and reopening Search with its saved preferences.
        preferences.Welcomed = true;
        store.Write("preferences", preferences);
        var reopened = new Store(store.DirectoryPath);
        Assert.True(reopened.ReadPreferences().Welcomed);
        Assert.Null(SyncEnrollment.Read(reopened));
        Assert.Empty(Directory.EnumerateFileSystemEntries(share));
    }

    [Fact]
    public void AChosenFolderResumesAcrossLaunchesAndDisconnectStaysOff()
    {
        var store = new Store(Path.Combine(root, "profile"));
        var share = Path.Combine(root, "share");
        Directory.CreateDirectory(share);
        Assert.Throws<IOException>(() => SyncFolder.Join(Path.Combine(root, "unavailable"), store.DirectoryPath));
        Assert.Null(SyncEnrollment.Read(store));

        var enrollment = SyncFolder.Join(share, store.DirectoryPath);
        var device = new SyncFolder(store.DirectoryPath, enrollment);
        device.CheckWritable();
        SyncEnrollment.Save(store, enrollment);
        var prefs = store.ReadPreferences();
        prefs.Welcomed = true;
        store.Write("preferences", prefs);

        var reopened = new Store(store.DirectoryPath);
        var saved = Assert.IsType<SyncEnrollment>(SyncEnrollment.Read(reopened));
        Assert.Equal(enrollment, saved);
        Assert.True(SyncFolder.IsLocalEnrollment(saved, reopened.DirectoryPath));
        var resumed = new SyncFolder(reopened.DirectoryPath, saved);
        Assert.Equal(device.Device, resumed.Device);
        Assert.Equal(device.Folder, resumed.Folder);
        const double now = 1_800_000_000;
        resumed.Publish(resumed.Read(SyncFolder.AppScope), new Dictionary<string, SyncEntry>
        {
            ["set:look"] = new("\"dark\"", now, resumed.Device)
        }, now);
        var copies = Path.Combine(share, SyncFolder.Inside, SyncFolder.AppScope);
        Assert.Single(Directory.EnumerateFiles(copies, "*.json"));

        SyncEnrollment.Save(reopened, null);
        resumed.Leave();
        Assert.Null(SyncEnrollment.Read(new Store(store.DirectoryPath)));
        Assert.True(reopened.ReadPreferences().Welcomed);
        Assert.Empty(Directory.EnumerateFiles(copies, "*.json"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
