using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ArchiveTests
{
    [Fact]
    public void RepeatingAPageMovesItsSanitizedAddressToTheTopAndNeverRecordsPrivatePages()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        library.ArchiveTab(new Tab { Url = "https://alice:secret@example.test/a", Title = "Old" }, now.AddHours(-2));
        library.ArchiveTab(new Tab { Url = "https://example.test/b" }, now.AddHours(-1));
        library.ArchiveTab(new Tab { Url = "https://example.test/a", Title = "New" }, now);
        library.ArchiveTab(new Tab { Url = "https://example.test/c", Private = true }, now);
        library.ArchiveTab(new Tab { Url = Address.Settings }, now);
        Assert.Equal(2, library.ArchivedTabs.Count);
        Assert.Equal("New", library.ArchivedTabs[0].Title);
        Assert.Equal("https://example.test/a", library.ArchivedTabs[0].Url);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(library));
    }

    [Fact]
    public void AddingAnOlderCloseKeepsTheArchiveNewestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        library.ArchiveTab(new Tab { Url = "https://example.test/newer", Title = "Newer" }, now);
        library.ArchiveTab(new Tab { Url = "https://example.test/older", Title = "Older" }, now.AddMinutes(-1));

        Assert.Equal(["Newer", "Older"], library.ArchivedTabs.Select(item => item.Title));
        Assert.Equal([now, now.AddMinutes(-1)], library.ArchivedTabs.Select(item => item.Closed));
        library.ArchiveTab(new Tab { Url = "https://example.test/tied", Title = "Tied" }, now);
        Assert.Equal(["Tied", "Newer", "Older"], library.ArchivedTabs.Select(item => item.Title));
    }

    [Fact]
    public void InsertsKeepAtMostTheNewestArchiveEntries()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        for (var index = 0; index <= Archive.Cap; index++)
            library.ArchiveTab(new Tab { Url = $"https://example.test/{index}" }, now.AddSeconds(-index));
        Assert.Equal(Archive.Cap, library.ArchivedTabs.Count);
        Assert.Equal(now.AddSeconds(1 - Archive.Cap), library.ArchivedTabs[^1].Closed);
        Assert.True(library.ArchivedTabs.Remove(library.ArchivedTabs[0]));
        Assert.Equal(now.AddSeconds(-1), library.ArchivedTabs[0].Closed);
    }

    [Fact]
    public void LoadingSortsTrimsAndLimitsTheList()
    {
        var now = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(0, 605).Select(index =>
            new Archived(Guid.NewGuid(), $"https://example.test/{index}", "Item", now.AddMinutes(-index))).Reverse();
        var result = Archive.Trimmed(rows, now);
        Assert.Equal(500, result.Count);
        Assert.Equal(now, result[0].Closed);
        Assert.Equal(now.AddMinutes(-499), result[^1].Closed);
        Assert.Single(Archive.Trimmed([result[0] with { Closed = now.AddDays(-30) },
            result[1] with { Closed = now.AddDays(-30).AddSeconds(-1) }], now));
    }

    [Fact]
    public void SearchSpansTitleAndUrlAndExpiredEntriesDisappearWithoutAnEdit()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        library.ArchiveTab(new Tab { Url = "https://book.example.test/part-one", Title = "Spring Garden" }, now.AddDays(-29));
        library.ArchiveTab(new Tab { Url = "https://book.example.test/two", Title = "Reading" }, now);
        Assert.Equal("Spring Garden", Assert.Single(Archive.Listed(library.ArchivedTabs, "PART-one  garden", now)).Title);
        Assert.Empty(Archive.Listed(library.ArchivedTabs, "garden two", now));
        Assert.Single(Archive.Listed(library.ArchivedTabs, "", now.AddDays(2)));
    }

    [Fact]
    public void ListingIncludesTheExactLifetimeBoundaryAndDoesNotMutateStoredRows()
    {
        var now = DateTimeOffset.UtcNow;
        var boundary = new Archived(Guid.NewGuid(), "https://example.test/boundary", "Boundary", now - Archive.Lifetime);
        var expired = boundary with { Id = Guid.NewGuid(), Url = "https://example.test/expired", Closed = boundary.Closed.AddTicks(-1) };
        var entries = new[] { boundary, expired };

        Assert.Equal(boundary, Assert.Single(Archive.Listed(entries, "", now)));
        Assert.Equal(2, entries.Length);
    }

    [Fact]
    public void ClearingSinceKeepsOlderRowsAndClearingAllEmptiesOnlyThatLibrary()
    {
        var now = DateTimeOffset.UtcNow;
        var library = new Library();
        var other = new Library();
        library.ArchiveTab(new Tab { Url = "https://example.test/older" }, now.AddMinutes(-2));
        library.ArchiveTab(new Tab { Url = "https://example.test/cutoff" }, now.AddMinutes(-1));
        library.ArchiveTab(new Tab { Url = "https://example.test/newer" }, now);
        other.ArchiveTab(new Tab { Url = "https://example.test/other" }, now);

        library.ClearArchive(now.AddMinutes(-1));
        Assert.Equal("https://example.test/older", Assert.Single(library.ArchivedTabs).Url);
        Assert.Single(other.ArchivedTabs);

        library.ClearArchive();
        Assert.Empty(library.ArchivedTabs);
        Assert.Single(other.ArchivedTabs);
    }

    [Fact]
    public void ArchivedPagesSurviveRelaunchAndFollowThisProfilesHistoryCutoff()
    {
        var now = DateTimeOffset.UtcNow;
        var directory = Directory.CreateTempSubdirectory("search-archive-");
        try
        {
            const string firstKey = "library-first";
            const string otherKey = "library-other";
            var store = new Store(directory.FullName);
            var first = new Library();
            first.ArchiveTab(new Tab { Url = "https://example.test/older" }, now.AddDays(-1));
            first.ArchiveTab(new Tab { Url = "https://example.test/recent" }, now);
            store.Write(firstKey, first);

            var other = new Library();
            other.ArchiveTab(new Tab { Url = "https://other.example.test/kept" }, now);
            store.Write(otherKey, other);

            var reopened = new Store(directory.FullName);
            var restored = reopened.Read(firstKey, () => new Library());
            Assert.Equal(first.ArchivedTabs, restored.ArchivedTabs);
            Assert.Equal(now, restored.ArchivedTabs[0].Closed);
            restored.ForgetHistorySince(now);
            Assert.Equal("https://example.test/older", Assert.Single(restored.ArchivedTabs).Url);

            restored.ForgetHistorySince(null);
            reopened.Write(firstKey, restored);
            var afterClear = new Store(directory.FullName);
            Assert.Empty(afterClear.Read(firstKey, () => new Library()).ArchivedTabs);
            Assert.Equal(other.ArchivedTabs, afterClear.Read(otherKey, () => new Library()).ArchivedTabs);
        }
        finally { directory.Delete(recursive: true); }
    }
}
