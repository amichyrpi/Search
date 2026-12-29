using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Search.Core;

// Keep the originally installed Search.exe as the stable Windows entry point.
// One atomic pointer selects a complete, verified build on the next launch.
internal static class DesktopUpdate
{
    private const string Updates = ".search-updates";
    private const string Current = "current";
    private const int MaxExpanded = 96 * 1024 * 1024;
    private static readonly string[] Files =
    [
        "Search.exe", "Search.dll", "Search.Core.dll", "Search.deps.json", "Search.runtimeconfig.json",
        "WebView2Loader.dll", "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll",
        "Microsoft.Web.WebView2.WinForms.dll", "Microsoft.Windows.SDK.NET.dll", "WinRT.Runtime.dll",
        "LICENSE", "README.md"
    ];

    private static bool IsBuild(string name) =>
        GitHubUpdates.Parse(name) is { Beta: > 0 } number && name == $"{number.Version}-beta{number.Beta}";

    internal static string InstallRoot(string directory)
    {
        var here = new DirectoryInfo(directory);
        return here.Parent is { Name: Updates, Parent: { } root } && IsBuild(here.Name) ? root.FullName : here.FullName;
    }

    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected link in the update directory.");
    }

    private static string Fingerprint(string folder)
    {
        RejectLink(folder);
        if (Directory.GetFileSystemEntries(folder).Length != Files.Length)
            throw new InvalidDataException("Unexpected files in update directory.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in Files)
        {
            var file = Path.Combine(folder, name);
            RejectLink(file);
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void Extract(byte[] bytes, string folder, string version, CancellationToken token)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        var remaining = new HashSet<string>(Files, StringComparer.Ordinal);
        long budget = MaxExpanded;
        var buffer = new byte[81920];
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!remaining.Remove(entry.FullName) || entry.Length <= 0 || entry.Length > budget)
                throw new InvalidDataException("Unexpected update entry.");
            using var input = entry.Open();
            using var output = new FileStream(Path.Combine(folder, entry.FullName), FileMode.CreateNew, FileAccess.Write);
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                if ((budget -= count) < 0) throw new InvalidDataException("Update is too large.");
                output.Write(buffer, 0, count);
            }
            if (output.Length != entry.Length) throw new InvalidDataException("Truncated update.");
        }
        if (remaining.Count != 0 || FileVersionInfo.GetVersionInfo(Path.Combine(folder, "Search.dll"))
            .ProductVersion?.Split('+')[0] != version) throw new InvalidDataException("Wrong or incomplete Search version.");
        foreach (var name in new[] { "Search.exe", "WebView2Loader.dll" })
        {
            using var file = File.OpenRead(Path.Combine(folder, name));
            using var image = new PEReader(file);
            if (image.PEHeaders.CoffHeader.Machine !=
                (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64))
                throw new InvalidDataException("Wrong update architecture.");
        }
    }

    internal static void Install(string root, GitHubUpdates.Release release, byte[] bytes, CancellationToken token)
    {
        var version = $"{release.Version}-beta{release.Beta}";
        if (!IsBuild(version) || release.Tag != "v" + version) throw new InvalidDataException("Invalid update version.");
        token.ThrowIfCancellationRequested();
        var store = Directory.CreateDirectory(Path.Combine(root, Updates)).FullName;
        RejectLink(store);
        var stage = Path.Combine(store, Guid.NewGuid().ToString("N"));
        var pointer = Path.Combine(store, Current);
        var destination = Path.Combine(store, version);
        Directory.CreateDirectory(stage);
        try
        {
            Extract(bytes, stage, version, token);
            var fingerprint = Fingerprint(stage);
            File.WriteAllLines(stage + ".tmp", [version, fingerprint]);
            token.ThrowIfCancellationRequested();
            using var gate = new FileStream(Path.Combine(store, "lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (File.Exists(pointer) && File.ReadLines(pointer).FirstOrDefault() is { } active &&
                GitHubUpdates.Parse(active) is { } installed && installed.CompareTo((release.Version, release.Beta)) > 0)
                throw new InvalidDataException("A newer build is already installed.");
            // A previous shutdown can interrupt the tiny interval between the two moves.
            if (!Directory.Exists(destination)) Directory.Move(stage, destination);
            else if (Fingerprint(destination) != fingerprint) throw new InvalidDataException("Conflicting update files.");
            File.Move(stage + ".tmp", pointer, overwrite: true);
            RetireOldBuilds(store, version);
        }
        finally
        {
            File.Delete(stage + ".tmp");
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    // Keep the installed launcher and the build currently running. Remove only
    // obsolete application files, never a profile or an unfamiliar directory.
    private static void RetireOldBuilds(string store, string version)
    {
        try
        {
            var running = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            foreach (var folder in Directory.EnumerateDirectories(store))
            {
                var name = Path.GetFileName(folder);
                if (!IsBuild(name) || name == version || folder.Equals(running, StringComparison.OrdinalIgnoreCase)) continue;
                RejectLink(folder);
                // Another process may still be using this release.
                using (File.Open(Path.Combine(folder, "Search.exe"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                foreach (var file in Files) File.Delete(Path.Combine(folder, file));
                Directory.Delete(folder);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    internal static string? NextExecutable(string root, string running)
    {
        var store = Path.Combine(root, Updates);
        var pointer = Path.Combine(store, Current);
        if (!File.Exists(pointer)) return null;
        RejectLink(store);
        RejectLink(pointer);
        if (new FileInfo(pointer).Length > 256 || File.ReadAllLines(pointer) is not [var version, var fingerprint] ||
            !IsBuild(version) || GitHubUpdates.Parse(running.Replace(" beta", "-beta", StringComparison.Ordinal)) is not { } current ||
            GitHubUpdates.Parse(version) is not { } next || next.CompareTo(current) <= 0) return null;
        var folder = Path.Combine(store, version);
        return Fingerprint(folder) == fingerprint ? Path.Combine(folder, "Search.exe") : null;
    }
}
