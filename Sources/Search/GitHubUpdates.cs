using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Search.Core;

// Read legacy installation names, but only offer published Windows releases.
internal static partial class GitHubUpdates
{
    internal const string Releases = "https://github.com/amichyrpi/Search/releases";
    private const string Feed = "https://api.github.com/repos/amichyrpi/Search/releases?per_page=100";
    private const int MaxPackage = 32 * 1024 * 1024;
    internal static string PackageName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "Search-win-x64.update",
        Architecture.Arm64 => "Search-win-arm64.update",
        _ => throw new PlatformNotSupportedException()
    };
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, AutomaticDecompression = DecompressionMethods.GZip,
        MaxAutomaticRedirections = 4
    }) { Timeout = TimeSpan.FromMinutes(2) };

    internal sealed record Release(Version Version, int Size, string Digest)
    {
        internal string Name => Version.ToString();
        internal string Tag => "v" + Name;
        internal string Url => $"{Releases}/download/{Tag}/{PackageName}";
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private sealed record Entry([property: JsonPropertyName("tag_name")] string? Tag, bool? Draft, bool? Prerelease, Asset?[]? Assets);
    private sealed record Asset(string? Name, string? State, long Size, string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? Url);

    [GeneratedRegex(@"^(?<version>\d+\.\d+\.\d+)(?:-beta(?<beta>[1-9][0-9]*))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    internal static (Version Version, int Beta)? Parse(string text)
    {
        var match = Number().Match(text);
        if (!match.Success || !Version.TryParse(match.Groups["version"].Value, out var version) ||
            version.ToString() != match.Groups["version"].Value) return null;
        if (!match.Groups["beta"].Success) return (version, 0);
        return int.TryParse(match.Groups["beta"].Value, out var n) ? (version, n) : null;
    }

    internal static bool IsUpgrade(Version release, (Version Version, int Beta) installed) =>
        release > installed.Version || release == installed.Version && installed.Beta > 0;

    internal static async Task<Release?> CheckAsync(string running, CancellationToken token, HttpClient? client = null)
    {
        var installed = Parse(running.Replace(" beta", "-beta", StringComparison.Ordinal))
            ?? throw new InvalidDataException("Unknown installed version.");
        var data = await Get(Feed, 4 * 1024 * 1024, token, client).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<Entry?[]>(data, JsonOptions)
            ?? throw new InvalidDataException("Invalid GitHub response.");
        Release? newest = null;
        foreach (var entry in entries)
        {
            if (entry is not { Draft: false, Prerelease: false, Tag: ['v', ..] } ||
                Parse(entry.Tag[1..]) is not { Beta: 0 } candidate || !IsUpgrade(candidate.Version, installed) ||
                newest != null && candidate.Version <= newest.Version) continue;
            var asset = entry.Assets?.FirstOrDefault(a => a?.Name == PackageName);
            // Releases before in-app updates only contain the first-install wizard.
            if (asset == null) continue;
            if (asset is not { State: "uploaded", Size: > 0 and <= MaxPackage, Digest: { Length: 71 } digest } ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit) ||
                asset.Url != $"{Releases}/download/{entry.Tag}/{PackageName}")
                throw new InvalidDataException("Incomplete Windows release.");
            newest = new(candidate.Version, (int)asset.Size, digest[7..]);
        }
        return newest;
    }

    internal static async Task<byte[]> DownloadAsync(Release release, CancellationToken token, HttpClient? client = null)
    {
        var bytes = await Get(release.Url, release.Size, token, client).ConfigureAwait(false);
        if (bytes.Length != release.Size ||
            !Convert.ToHexString(SHA256.HashData(bytes)).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update does not match the GitHub release.");
        return bytes;
    }

    private static async Task<byte[]> Get(string url, int limit, CancellationToken token, HttpClient? client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Search-Windows-Updater/1.0");
        using var response = await (client ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri is not { Scheme: "https", Host: "github.com" or "api.github.com" or
            "release-assets.githubusercontent.com" or "objects.githubusercontent.com" })
            throw new InvalidDataException("Unexpected update host.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Update exceeds expected size.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > limit) throw new InvalidDataException("Update exceeds expected size.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
