using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ImportRecordTests
{
    [Fact]
    public void ReceiptsStayInTheirLibraryAndDoNotStoreSourcePaths()
    {
        const string folder = "Personal Cookie Folder";
        var first = new Library();
        first.NoteImport(folder, bookmarks: 3, places: 8, passwords: 2);
        first.NoteImport("Zen", spaces: 2, pins: 7, tabs: 3);
        first.NoteImport(folder, removed: 2, bookmarks: 1, places: 5);
        var json = JsonSerializer.Serialize(first);
        Assert.DoesNotContain(folder, json);
        var restored = JsonSerializer.Deserialize<Library>(json)!;
        Assert.Null(new Library().LastImport(folder));
        var receipt = Assert.IsType<ImportRecord>(restored.LastImport(folder));
        Assert.StartsWith("2 bookmarks, 13 places and 2 passwords, ", receipt.Summary());
        Assert.StartsWith("2 spaces, 7 pinned tabs and 3 open tabs, ", restored.LastImport("Zen")!.Summary());
        restored.NoteImport(folder, removed: 2);
        var after = restored.LastImport(folder)!;
        Assert.True(receipt.Date <= after.Date);
        Assert.Equal(0, after.Bookmarks);
        Assert.Equal(13, after.Places);
        Assert.Equal(2, after.Passwords);
    }

    [Fact]
    public void CountsAreBoundedAndReplacementCannotRemoveFreshAdditions()
    {
        var library = new Library();
        library.NoteImport("Arc", removed: 4, bookmarks: 1, pins: int.MaxValue);
        library.NoteImport("Arc", pins: 4);
        Assert.Equal(1, library.LastImport("Arc")!.Bookmarks);
        Assert.Equal(int.MaxValue, library.LastImport("Arc")!.Pins);
        library.NoteImport("Zen");
        Assert.StartsWith("Nothing new, ", library.LastImport("Zen")!.Summary());
        for (int i = 0; i < 140; i++) library.NoteImport($"copy-{i}");
        Assert.Equal(128, library.ImportRecords!.Count);
    }
}
