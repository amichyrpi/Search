using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class AutosaveTests : IDisposable
{
    private readonly Store store = new(Path.Combine(Path.GetTempPath(), "search-save-" + Guid.NewGuid().ToString("N")));
    private string Primary => Path.Combine(store.DirectoryPath, "data.json");
    private string Backup => Primary + ".bak";

    [Fact]
    public void SkipsOnlyWhenBothCopiesMatch()
    {
        store.Autosave("data", "one");
        store.Autosave("data", "two");
        Assert.Equal("one", store.ReadBackup("data", () => ""));
        store.Autosave("data", "two");
        Assert.Equal("two", store.ReadBackup("data", () => ""));
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Primary, old);
        File.SetLastWriteTimeUtc(Backup, old);
        store.Autosave("data", "two");
        Assert.Equal(old, File.GetLastWriteTimeUtc(Primary));
        Assert.Equal(old, File.GetLastWriteTimeUtc(Backup));
        store.Autosave("data", "six");
        Assert.Equal("six", store.Read("data", () => ""));
        Assert.Equal("two", store.ReadBackup("data", () => ""));
    }

    [Fact]
    public void RecoveryAndPrivacyClearsAlwaysWrite()
    {
        store.Write("data", "old");
        store.Write("data", "old");
        File.WriteAllText(Primary, "!!!!!");
        Assert.Equal("old", store.Read("data", () => ""));
        store.Autosave("data", "old");
        Assert.Equal("old", store.ReadBackup("data", () => ""));
        Assert.Equal(File.ReadAllText(Primary), File.ReadAllText(Backup));
        store.Autosave("data", "old", keepBackup: false);
        Assert.False(File.Exists(Backup));
    }

    [Fact]
    public void UnchangedVisitLibrarySkipsDiskFlushButSameSizeEditsRotate()
    {
        var rows = Enumerable.Range(1, History.Cap).Select(n =>
            new Visit($"Page {n}", $"https://example.test/visit/{n}", DateTimeOffset.UnixEpoch)).ToList();
        store.Write("data", rows);
        store.Write("data", rows);
        Assert.True(new FileInfo(Primary).Length > 65536);
        var old = DateTime.UnixEpoch.AddYears(40);
        File.SetLastWriteTimeUtc(Primary, old);
        File.SetLastWriteTimeUtc(Backup, old);
        store.Autosave("data", rows);
        Assert.Equal(old, File.GetLastWriteTimeUtc(Primary));
        Assert.Equal(old, File.GetLastWriteTimeUtc(Backup));
        var last = rows[^1];
        rows[^1] = last with { Title = last.Title.Replace("Page", "Here") };
        store.Autosave("data", rows);
        Assert.Equal(rows[^1], store.Read("data", () => new List<Visit>())[^1]);
        Assert.Equal(last, store.ReadBackup("data", () => new List<Visit>())[^1]);
    }

    [Fact]
    public void GrowingPastTheBufferPreservesCompleteData()
    {
        store.Write("data", "a");
        store.Write("data", "a");
        var big = new string('b', 100_000);
        store.Autosave("data", big);
        Assert.Equal(big, store.Read("data", () => ""));
        Assert.Equal("a", store.ReadBackup("data", () => ""));
    }

    public void Dispose()
    {
        if (Directory.Exists(store.DirectoryPath)) Directory.Delete(store.DirectoryPath, recursive: true);
    }
}
