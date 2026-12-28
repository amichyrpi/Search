using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Search.Core;

// WebView2 loads an unpacked directory by reference. Preserve live editing
// for ordinary folders, but isolate packages containing links or a supplied
// store key in a private copy. Never edit the user's development tree.
internal sealed class UnpackedExtension : IDisposable
{
    internal string Source { get; }
    internal string Folder { get; }
    internal string Manifest { get; }
    internal string Id { get; }
    internal string SourceId { get; }
    internal bool Copied => Source != Folder;
    private bool keep;

    internal UnpackedExtension(string source, string root)
    {
        Source = RealPath(source);
        SourceId = PathId(Source);
        var text = ChromeExtensionPackage.ReadManifest(Source);
        var json = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        }) as JsonObject ?? throw new InvalidDataException("Expected an extension manifest object.");
        if (!json.Remove("key") && !HasLinks(Source))
        {
            Folder = Source;
            Id = SourceId;
            Manifest = text;
            return;
        }

        var directory = Path.GetFullPath(root);
        if (Under(Source, directory) || directory.Equals(Source, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose the extension itself, not a parent of the installation folder.");
        Directory.CreateDirectory(directory);
        if (RealPath(directory) != directory) throw new InvalidDataException("The extensions directory is redirected.");
        Folder = Path.Combine(directory, SourceId + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        try
        {
            Id = PathId(Folder);
            var count = 0;
            long bytes = 0;
            Copy(Source, Folder, new HashSet<string>(StringComparer.OrdinalIgnoreCase), ref count, ref bytes);
            Manifest = json.ToJsonString();
            File.WriteAllText(Path.Combine(Folder, "manifest.json"), Manifest);
        }
        catch { Dispose(); throw; }
    }

    // Chromium hashes the native FilePath bytes on Windows (UTF-16LE),
    // normalizing the drive letter. A manifest key is not a folder identity.
    internal static string PathId(string folder)
    {
        var path = RealPath(folder);
        if (OperatingSystem.IsWindows() && path.Length > 1 && path[1] == ':')
            path = char.ToUpperInvariant(path[0]) + path[1..];
        var hash = SHA256.HashData((OperatingSystem.IsWindows() ? Encoding.Unicode : Encoding.UTF8).GetBytes(path));
        return string.Concat(hash.Take(16).SelectMany(b => new[] { (char)('a' + (b >> 4)), (char)('a' + (b & 15)) }));
    }

    private static string RealPath(string folder)
    {
        var full = Path.GetFullPath(folder);
        var current = Path.GetPathRoot(full)!;
        foreach (var piece in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var child = new DirectoryInfo(Path.Combine(current, piece));
            if (!child.Exists) throw new DirectoryNotFoundException("The selected extension folder no longer exists.");
            current = child.Attributes.HasFlag(FileAttributes.ReparsePoint)
                ? child.ResolveLinkTarget(true)?.FullName ?? throw new InvalidDataException("Unsupported folder link.")
                : child.FullName;
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    internal static bool HasLinks(string folder)
    {
        if (!string.Equals(RealPath(folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
            StringComparison.OrdinalIgnoreCase)) return true;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(folder));
        var entries = 0;
        while (pending.TryPop(out var dir))
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                if (++entries > 10000) throw new InvalidDataException("The unpacked extension contains too many files.");
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
                if (item is DirectoryInfo sub) pending.Push(sub);
            }
        return false;
    }

    private static bool Under(string root, string path) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // Resolve each component, including links inside another link's target.
    // Never open a destination outside the selected package.
    private FileSystemInfo? LocalTarget(FileSystemInfo item)
    {
        var suffix = "";
        for (var hop = 0; hop < 40; hop++)
        {
            if (!item.Attributes.HasFlag(FileAttributes.ReparsePoint)) return item;
            if (item.LinkTarget is not { } link) return null;
            var target = Path.GetFullPath(Path.Combine(link, suffix), Path.GetDirectoryName(item.FullName)!);
            if (!Under(Source, target)) return null;
            var current = Source;
            var parts = target[(Source.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < parts.Length; index++)
            {
                var name = parts[index];
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
                var entry = new DirectoryInfo(current).EnumerateFileSystemInfos(name)
                    .FirstOrDefault(candidate => candidate.Name == name);
                if (entry == null) return null;
                item = entry;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    suffix = Path.Combine(parts[(index + 1)..]);
                    break;
                }
                if (index < parts.Length - 1 && entry is not DirectoryInfo) return null;
                current = entry.FullName;
            }
        }
        return null;
    }

    private void Copy(string from, string to, HashSet<string> parents, ref int count, ref long bytes)
    {
        if (parents.Count >= 128) throw new InvalidDataException("The unpacked extension is nested too deeply.");
        parents.Add(from);
        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            if (++count > 10000) throw new InvalidDataException("The unpacked extension contains too many files.");
            if (LocalTarget(entry) is not { } item) continue;
            var target = Path.Combine(to, entry.Name);
            if (item is DirectoryInfo directory)
            {
                if (parents.Contains(directory.FullName)) continue;
                Directory.CreateDirectory(target);
                Copy(directory.FullName, target, parents, ref count, ref bytes);
            }
            else if (item is FileInfo file)
            {
                using var input = file.OpenRead();
                if (input.Length > 256 * 1024 * 1024 - bytes)
                    throw new InvalidDataException("The unpacked extension is too large.");
                bytes += input.Length;
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }
        parents.Remove(from);
    }

    internal void CheckReview()
    {
        if (HasLinks(Folder) || PathId(Folder) != Id || ChromeExtensionPackage.ReadManifest(Folder) != Manifest)
            throw new InvalidDataException("The extension changed during review. Review it again before installing.");
    }

    internal static string ReadInstalledManifest(string folder, string id)
    {
        if (HasLinks(folder) || PathId(folder) != id)
            throw new InvalidDataException("This extension folder changed. Review it with Load unpacked.");
        var text = ChromeExtensionPackage.ReadManifest(folder);
        using var manifest = JsonDocument.Parse(text, new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (manifest.RootElement.ValueKind != JsonValueKind.Object || manifest.RootElement.TryGetProperty("key", out _))
            throw new InvalidDataException("This manifest cannot be loaded with the original folder identity.");
        return text;
    }

    internal void Keep() => keep = true;

    private sealed class FolderIndex
    {
        public Dictionary<string, string>? ExtensionFolders { get; init; }
        public Dictionary<string, FolderIndex>? SeparateExtensionStores { get; init; }
    }

    internal static bool ClosedProfileUses(string data, HashSet<string> openProfiles, string id)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(data, "library-*.json"))
            {
                if (openProfiles.Contains(Path.GetFileNameWithoutExtension(path)["library-".Length..])) continue;
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return true;
                using var input = File.OpenRead(path);
                var catalog = JsonSerializer.Deserialize<FolderIndex>(input);
                if (catalog == null || catalog.ExtensionFolders?.ContainsKey(id) == true ||
                    catalog.SeparateExtensionStores?.Values.Any(item => item?.ExtensionFolders?.ContainsKey(id) == true) == true)
                    return true;
            }
            return false;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable profile may still depend on this directory.
            return true;
        }
    }

    public void Dispose()
    {
        if (keep || !Copied) return;
        ChromeExtensionPackage.RemoveInstall(Path.GetDirectoryName(Folder)!, Folder);
    }
}
