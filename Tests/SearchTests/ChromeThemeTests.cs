using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ChromeThemeTests
{
    [Fact]
    public void AChromeThemeIsRefusedBeforeReviewWithDirectionsToSearchThemes()
    {
        var folder = Directory.CreateTempSubdirectory("search-theme-");
        var path = Path.Combine(folder.FullName, "manifest.json");
        try
        {
            Assert.Throws<FileNotFoundException>(() => ChromeExtensionPackage.ReadManifest(folder.FullName));
            const string extension = """{"manifest_version":3,"name":"Tool","version":"1","action":{}}""";
            File.WriteAllText(path, extension);
            Assert.Equal(extension, ChromeExtensionPackage.ReadManifest(folder.FullName));

            File.WriteAllText(path, """
                {"manifest_version":3,"name":"Ocean","version":"1",
                 "theme":{"colors":{"frame":[10,40,90],"toolbar":[20,60,120]}}}
                """);
            var error = Assert.Throws<InvalidDataException>(() => ChromeExtensionPackage.ReadManifest(folder.FullName));
            Assert.Contains("themes aren't supported", error.Message);
            Assert.Contains("Settings › Themes", error.Message);

            File.WriteAllText(path, """{"manifest_version":3, /* local theme */ "theme": {},}""");
            Assert.Throws<InvalidDataException>(() => ChromeExtensionPackage.ReadManifest(folder.FullName));
        }
        finally
        {
            File.Delete(path);
            folder.Delete();
        }
    }
}
