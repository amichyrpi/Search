using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class ExtensionFolderLinkTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("search-unpacked-");
    private readonly Stack<string> junctions = new();
    private string Staging => Path.Combine(root.FullName, "staged");
    private const string Manifest = """{"name":"Example","manifest_version":3,"version":"1"}""";

    private string Folder(string name, bool keyed = false)
    {
        var path = root.CreateSubdirectory(name).FullName;
        var text = keyed ? """{"name":"Example","manifest_version":3,"version":"1","key":"AQID"}""" : Manifest;
        File.WriteAllText(Path.Combine(path, "manifest.json"), text);
        return path;
    }

    [Fact]
    public void InternalLinksAreMaterializedAndOutsideDanglingAndCyclicLinksAreOmitted()
    {
        var source = Folder("package");
        var scripts = Directory.CreateDirectory(Path.Combine(source, "scripts")).FullName;
        File.WriteAllText(Path.Combine(scripts, "a.js"), "0");
        var outside = root.CreateSubdirectory("package-other").FullName;
        var secret = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secret, "untouched");
        Link(Path.Combine(source, "inside"), scripts);
        Link(Path.Combine(source, "chain"), Path.Combine(source, "inside"));
        Link(Path.Combine(source, "folder"), outside);
        Link(Path.Combine(scripts, "cycle"), source);
        var missing = root.CreateSubdirectory("gone").FullName;
        Link(Path.Combine(source, "broken"), missing);
        Directory.Delete(missing);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(source, "in.js"), "scripts/a.js");
            File.CreateSymbolicLink(Path.Combine(source, "chain.js"), "in.js");
            File.CreateSymbolicLink(Path.Combine(source, "out.js"), secret);
            File.CreateSymbolicLink(Path.Combine(source, "via.js"), "folder/secret.txt");
            File.CreateSymbolicLink(Path.Combine(scripts, "escape.js"), "../../package-other/secret.txt");
        }
        using (var snapshot = new UnpackedExtension(source, Staging))
        {
            Assert.True(snapshot.Copied);
            Assert.False(UnpackedExtension.HasLinks(snapshot.Folder));
            foreach (var dir in new[] { "scripts", "inside", "chain" })
                Assert.Equal("0", File.ReadAllText(Path.Combine(snapshot.Folder, dir, "a.js")));
            if (!OperatingSystem.IsWindows())
                Assert.Equal("0", File.ReadAllText(Path.Combine(snapshot.Folder, "chain.js")));
            foreach (var path in new[] { "folder", "broken", "scripts/cycle", "out.js", "via.js", "scripts/escape.js" })
                Assert.False(Path.Exists(Path.Combine(snapshot.Folder, path)));
            snapshot.CheckReview();
        }
        Assert.Empty(Directory.GetFileSystemEntries(Staging));
        Assert.Equal("untouched", File.ReadAllText(secret));
        Assert.True(Directory.Exists(Path.Combine(source, "folder")));
    }

    [Fact]
    public void AFolderIdIgnoresTheManifestKeyAndFollowsTheRealFolder()
    {
        var one = Folder("One", keyed: true);
        var two = Folder("Two", keyed: true);
        var link = Path.Combine(root.FullName, "link");
        Link(link, one);
        var id = UnpackedExtension.PathId(one);
        Assert.Matches("^[a-p]{32}$", id);
        Assert.NotEqual(id, UnpackedExtension.PathId(two));
        Assert.Equal(id, UnpackedExtension.PathId(link));
        using (var reviewed = new UnpackedExtension(one, Staging))
        {
            Assert.True(reviewed.Copied);
            using var json = JsonDocument.Parse(reviewed.Manifest);
            Assert.False(json.RootElement.TryGetProperty("key", out _));
            Assert.Contains("AQID", File.ReadAllText(Path.Combine(one, "manifest.json")));
        }
        File.WriteAllText(Path.Combine(one, "manifest.json"), Manifest);
        Assert.Equal(id, UnpackedExtension.PathId(one));
        using var original = new UnpackedExtension(link, Staging);
        Assert.False(original.Copied);
        Assert.Equal(id, original.Id);
        var moved = Path.Combine(root.FullName, "Moved");
        Directory.Move(one, moved);
        Link(one, moved);
        Assert.NotEqual(id, UnpackedExtension.PathId(one));
        Assert.Throws<InvalidDataException>(original.CheckReview);
    }

    [Fact]
    public void DormantProfileCopiesSurviveUntilTheirLastRegistrationGoesAway()
    {
        var storage = new Store(root.FullName);
        var closed = new Library();
        const string id = "abcdefghijklmnopabcdefghijklmnop";
        storage.Write("library-Other", closed);
        var open = new HashSet<string>();
        Assert.False(UnpackedExtension.ClosedProfileUses(root.FullName, open, id));
        var other = closed.ExtensionsFor("Other", "separate");
        other.ExtensionFolders[id] = Staging;
        storage.Write("library-Other", closed);
        Assert.True(UnpackedExtension.ClosedProfileUses(root.FullName, open, id));
        Assert.False(UnpackedExtension.ClosedProfileUses(root.FullName, ["Other"], id));
        other.ExtensionFolders.Clear();
        storage.Write("library-Other", closed);
        Assert.False(UnpackedExtension.ClosedProfileUses(root.FullName, open, id));
        File.WriteAllText(Path.Combine(root.FullName, "library-Other.json"), "{");
        Assert.True(UnpackedExtension.ClosedProfileUses(root.FullName, open, id));
    }

    [Fact]
    public void ReloadRejectsAnIdentityChangeOrAKeyAddedToALiveFolder()
    {
        var source = Folder("Live");
        var id = UnpackedExtension.PathId(source);
        Assert.Equal(Manifest, UnpackedExtension.ReadInstalledManifest(source, id));
        var other = Folder("Other");
        Assert.Throws<InvalidDataException>(() => UnpackedExtension.ReadInstalledManifest(other, id));
        Folder("Live", keyed: true);
        Assert.Throws<InvalidDataException>(() => UnpackedExtension.ReadInstalledManifest(source, id));
    }

    [Fact]
    public void AddingALinkDuringReviewCannotChangeTheApprovedDirectory()
    {
        var source = Folder("Live");
        using var review = new UnpackedExtension(source, Staging);
        Assert.False(review.Copied);
        Link(Path.Combine(source, "new"), Folder("External"));
        Assert.Throws<InvalidDataException>(review.CheckReview);
        Assert.Throws<InvalidDataException>(() => UnpackedExtension.ReadInstalledManifest(source, review.Id));
    }

    // Windows directory junctions exercise reparse points without requiring
    // Administrator privileges or Developer Mode on the test host.
    private void Link(string path, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(path, target); return; }
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /v:off /c mklink /J \"%LINK_PATH%\" \"%LINK_TARGET%\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        start.Environment["LINK_PATH"] = path;
        start.Environment["LINK_TARGET"] = target;
        using var command = Process.Start(start)!;
        command.WaitForExit();
        Assert.True(command.ExitCode == 0, command.StandardError.ReadToEnd());
        junctions.Push(path);
    }

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern bool RemoveJunction(string path);

    public void Dispose()
    {
        // Recursive Directory.Delete tries to unmount a volume on encountering
        // a junction. Remove just our named junctions first, even dangling ones.
        while (junctions.TryPop(out var path))
            if (!RemoveJunction(path)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        root.Delete(true);
    }
}
