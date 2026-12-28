using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class TitlePersistenceTests
{
    [Fact]
    public void FirstTitleWritesWhileTitleChurnWaitsForQuit()
    {
        var directory = Directory.CreateTempSubdirectory("search-title-save-");
        try
        {
            var store = new Store(directory.FullName);
            const string page = "https://mail.example.test/inbox";
            const string profile = "library-Default";
            var file = Path.Combine(directory.FullName, profile + ".json");
            var library = new Library();
            library.Record(new Tab { Url = page });
            store.Write(profile, library);
            File.Delete(file);

            var firstTitleNeedsWrite = library.Retitle(page, "(1) Inbox");
            Assert.True(firstTitleNeedsWrite);
            if (firstTitleNeedsWrite) store.Write(profile, library);
            Assert.Contains("(1) Inbox", File.ReadAllText(file), StringComparison.Ordinal);
            File.Delete(file);

            foreach (var title in new[] { "(2) Inbox", "(3) Inbox" })
            {
                var needsWrite = library.Retitle(page, title);
                Assert.False(needsWrite);
                if (needsWrite) store.Write(profile, library);
            }
            Assert.False(File.Exists(file));

            store.Write(profile, library);
            Assert.Contains("(3) Inbox", File.ReadAllText(file), StringComparison.Ordinal);
        }
        finally { directory.Delete(recursive: true); }
    }
}
