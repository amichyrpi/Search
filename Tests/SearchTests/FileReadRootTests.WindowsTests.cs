using System.Diagnostics;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseFileReadRoot(App app, CancellationToken token)
    {
        Check(app.IsTest, "Local pages require a disposable home folder.");
        var home = app.DataPath;
        var docs = Directory.CreateDirectory(Path.Combine(home, "Docs-" + Guid.NewGuid().ToString("N")));
        var site = docs.CreateSubdirectory("site");
        var a = site.CreateSubdirectory("a");
        var b = a.CreateSubdirectory("b");
        var link = Path.Combine(site.FullName, "link");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /v:off /c mklink /J \"%SEARCH_TEST_LINK%\" \"%SEARCH_TEST_HOME%\"")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = docs.FullName
        };
        start.Environment["SEARCH_TEST_LINK"] = link;
        start.Environment["SEARCH_TEST_HOME"] = home;
        using var command = Process.Start(start) ?? throw new InvalidOperationException("Could not start mklink.");
        await command.WaitForExitAsync(token);
        Check(command.ExitCode == 0, "Create the disposable home junction.");
        try
        {
            string? Root(string path) => FileReadRoot.ForFolder(path, home);
            Check(Root(b.CreateSubdirectory("c").FullName) == a.FullName &&
                Root(b.FullName) == site.FullName && Root(a.FullName) == site.FullName,
                "Ascend at most two folders and never expand to a child of home.");
            var linkedSite = Path.Combine(link, docs.Name, "site");
            Check(Root(Path.Combine(linkedSite, "a")) == linkedSite &&
                Root(a.FullName.ToUpperInvariant()) == site.FullName.ToUpperInvariant(),
                "Home boundaries survive junctions and alternate case.");
            Check(FileReadRoot.FinalPath(link) == FileReadRoot.FinalPath(home) && Root(link) == null &&
                FileReadRoot.FinalPath(docs.FullName) != FileReadRoot.FinalPath(home) &&
                FileReadRoot.FinalPath(Path.Combine(home, "missing")) == null && Root(Path.GetPathRoot(home)!) == null,
                "Recognize real folder identities, missing items and volume roots.");

            File.WriteAllText(Path.Combine(site.FullName, "allowed.js"), "window.allowed=true");
            File.WriteAllText(Path.Combine(docs.FullName, "outside.js"), "window.outside=true");
            var file = Path.Combine(b.FullName, "index #1.html");
            File.WriteAllText(file, $$"""
                <title>Local page</title>
                <script src="../../allowed.js"></script>
                <script src="../../../outside.js"></script>
                <script src="../../link/{{docs.Name}}/outside.js"></script>
                """);
            var address = new Uri(Path.Combine(linkedSite, "a", "b", Path.GetFileName(file))).AbsoluteUri + "?tab=2#top";
            var tab = new Tab { Url = address };
            var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Tabs = [tab], ActiveId = tab.Id };
            var window = app.OpenWindow(new WindowSession { Spaces = [space], SpaceId = space.Id }, show: false);
            try
            {
                PresentTwinWindow(window);
                var page = window.GetPage(tab);
                await WaitFor(page, address, token);
                Check(await page.Execute("location.search==='?tab=2' && location.hash==='#top' && window.allowed===true && !window.outside") == "true",
                    "A junction-spelled page keeps its query and fragment, loads site assets and rejects traversal and junction escapes.");
            }
            finally { window.CloseRequested(); }
        }
        finally { Directory.Delete(link); }
    }
}
