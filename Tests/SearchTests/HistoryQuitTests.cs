using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class HistoryQuitTests
{
    [Fact]
    public void ImmediateProfileWriteIncludesTheLastVisitWithoutWaitingForATimer()
    {
        var directory = Directory.CreateTempSubdirectory("search-quit-");
        try
        {
            var store = new Store(directory.FullName);
            var library = new Library();
            library.Record(new Tab { Url = "https://example.com/", Title = "Last page" });
            store.Write("library-Default", library);
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory.FullName, "library-Default.json")));
            var visit = Assert.Single(json.RootElement.GetProperty("History").EnumerateArray());
            Assert.Equal("https://example.com/", visit.GetProperty("Url").GetString());
            Assert.Equal("Last page", visit.GetProperty("Title").GetString());
        }
        finally { directory.Delete(recursive: true); }
    }
}
