using Search.Core;
using Xunit;

namespace Search.Tests;

// Windows keeps the extension catalog in the profile library. Exercise the
// actual atomic store, including the backup used for profile recovery.
public sealed class InstalledListGuardTests : IDisposable
{
    private const string Profile = "library-Default";
    private const string Id = "abcdefghijklmnopabcdefghijklmnop";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("search-extension-catalog-");
    private string FileName => Path.Combine(root.FullName, Profile + ".json");
    private Store Disk => new(root.FullName);
    private Library Open(Store disk) => disk.Read(Profile, () => new Library());

    private void Add(Library library)
    {
        library.ExtensionPages[Id] = ExtensionEntry.Read("One", """{"version":"1","permissions":["storage"]}""");
        library.ExtensionFolders[Id] = Path.Combine(root.FullName, "One");
        library.PinExtension(Id, true);
    }

    [Fact]
    public void FirstLaunchAndReopenPreserveTheExtensionList()
    {
        var disk = Disk;
        var library = Open(disk);
        Assert.Empty(library.ExtensionPages);
        Assert.Null(disk.ReadWarning);
        Add(library);
        disk.Write(Profile, library);
        Assert.Equal(FileName, Assert.Single(Directory.GetFiles(root.FullName)));
        var saved = Open(Disk);
        Assert.Equal("One", saved.ExtensionPages[Id].Name);
        Assert.Equal("1", saved.ExtensionPages[Id].Version);
        Assert.Equal(library.ExtensionFolders[Id], saved.ExtensionFolders[Id]);
        Assert.Equal(Id, Assert.Single(saved.PinnedExtensionIds()));
    }

    [Fact]
    public void BrokenCatalogSurvivesFirstSaveAndAReadableBackupIsRecovered()
    {
        var bad = """{"ExtensionPages":{"abcdefghijklmnopabcdefghijklmnop":{"Name":"One","""u8.ToArray();
        File.WriteAllBytes(FileName, bad);
        var disk = Disk;
        var fresh = Open(disk);
        Assert.Empty(fresh.ExtensionPages);
        Assert.Contains(Profile, disk.ReadWarning);
        Add(fresh);
        disk.Write(Profile, fresh);
        Assert.Equal(bad, File.ReadAllBytes(FileName + ".bak"));
        Assert.Equal("One", Open(Disk).ExtensionPages[Id].Name);
        disk.Write(Profile, fresh);
        File.WriteAllBytes(FileName, bad);
        var recovered = Open(disk);
        Assert.Equal("One", recovered.ExtensionPages[Id].Name);
        disk.Write(Profile, recovered);
        Assert.Equal("One", disk.ReadBackup(Profile, () => new Library()).ExtensionPages[Id].Name);
    }

    [Fact]
    public void AnUnreplaceableCatalogIsNeverTruncated()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(FileName, "not json");
        var disk = Disk;
        using var held = new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        var library = Open(disk);
        Add(library);
        var failure = Record.Exception(() => disk.Write(Profile, library));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal("not json", File.ReadAllText(FileName));
        Assert.Empty(Directory.GetFiles(root.FullName, "*.tmp"));
    }

    public void Dispose() => root.Delete(true);
}
