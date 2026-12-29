using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public class GitHubUpdatesTests
{
    private static readonly byte[] Package = "test payload"u8.ToArray();
    private const string Feed = "https://api.github.com/repos/amichyrpi/Search/releases?per_page=100";

    private sealed class Reply(Func<HttpRequestMessage, byte[]> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.NotEmpty(request.Headers.UserAgent);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request, Content = new ByteArrayContent(answer(request))
            });
        }
    }

    private static object Entry(string tag, bool draft = false, bool prerelease = false, string? url = null) => new
    {
        tag_name = tag, draft, prerelease,
        assets = new[] { new {
            name = GitHubUpdates.PackageName, size = Package.Length, state = "uploaded",
            browser_download_url = url ?? $"{GitHubUpdates.Releases}/download/{tag}/{GitHubUpdates.PackageName}",
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Package)).ToLowerInvariant()
        }}
    };

    [Theory]
    [InlineData("1.0.9", "1.0.31")]
    [InlineData("1.0.31 beta10", "1.0.31")]
    [InlineData("1.0.31-beta1", "1.0.31")]
    [InlineData("1.0.31", null)]
    [InlineData("1.0.32 beta1", null)]
    public async Task StableReleasesSupersedeSameVersionBetasAndSkipUnpublishedBuilds(string running, string? expected)
    {
        using var client = new HttpClient(new Reply(request =>
        {
            Assert.Equal(Feed, request.RequestUri!.AbsoluteUri);
            return JsonSerializer.SerializeToUtf8Bytes(new[] {
                Entry("v2.0.0", draft: true), Entry("v1.0.31"), Entry("v1.0.32", prerelease: true),
                Entry("v1.0.32-beta10"), Entry("v1.0.033"), Entry("v1.0.30"), Entry("v1.0.32-test")
            });
        }));
        Assert.Equal(expected, (await GitHubUpdates.CheckAsync(running, default, client))?.Name);
    }

    [Fact]
    public async Task IgnoresLegacySetupAndOtherProcessors()
    {
        var other = GitHubUpdates.PackageName.Contains("arm64") ? "Search-win-x64.update" : "Search-win-arm64.update";
        var assets = new[] { new { name = "SearchInstall.exe" }, new { name = other } };
        using var client = new HttpClient(new Reply(_ => JsonSerializer.SerializeToUtf8Bytes(new[] {
            new { tag_name = "v1.0.31", draft = false, prerelease = false, assets }
        })));
        Assert.Null(await GitHubUpdates.CheckAsync("1.0.31 beta1", default, client));
    }

    [Theory]
    [InlineData("../Search.exe")]
    [InlineData("SearchInstall.exe")]
    [InlineData("Search.exe")]
    public void InvalidPayloadDoesNotReplaceCurrentBuild(string entry)
    {
        var root = Directory.CreateTempSubdirectory("Search-update-");
        try
        {
            var store = root.CreateSubdirectory(".search-updates");
            var pointer = Path.Combine(store.FullName, "current");
            File.WriteAllText(pointer, "1.0.31-beta1");
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (var output = zip.CreateEntry(entry).Open()) output.Write(Package);
            var release = new GitHubUpdates.Release(new Version(1, 0, 31), (int)stream.Length, "");
            Assert.Throws<InvalidDataException>(() => DesktopUpdate.Install(root.FullName, release, stream.ToArray(), default));
            Assert.Equal("1.0.31-beta1", File.ReadAllText(pointer));
            Assert.Single(store.GetFileSystemInfos());
            Assert.False(File.Exists(Path.Combine(root.FullName, "Search.exe")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void ActivationOnlyUsesANewerLocalBuild()
    {
        var root = Directory.CreateTempSubdirectory("Search-update-");
        try
        {
            var store = root.CreateSubdirectory(".search-updates");
            var pointer = Path.Combine(store.FullName, "current");
            foreach (var tag in new[] { "../other", "1.0.30-beta5", "1.0.31-beta2", "1.0.31-beta3/../../other" })
            {
                File.WriteAllLines(pointer, [tag, "invalid"]);
                Assert.Null(DesktopUpdate.NextExecutable(root.FullName, "1.0.31 beta2"));
            }
            Assert.Equal(root.FullName, DesktopUpdate.InstallRoot(Path.Combine(store.FullName, "1.0.31-beta2")));
            Assert.Equal(root.FullName, DesktopUpdate.InstallRoot(Path.Combine(store.FullName, "1.0.31")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task DownloadsOnlyTheExactPackageWithMatchingSizeAndDigest()
    {
        byte[] response = Package;
        using var client = new HttpClient(new Reply(request =>
        {
            if (request.RequestUri!.AbsoluteUri == Feed) return JsonSerializer.SerializeToUtf8Bytes(new[] { Entry("v1.0.31") });
            Assert.Equal($"https://github.com/amichyrpi/Search/releases/download/v1.0.31/{GitHubUpdates.PackageName}", request.RequestUri.AbsoluteUri);
            return response;
        }));
        var release = Assert.IsType<GitHubUpdates.Release>(await GitHubUpdates.CheckAsync("1.0.30 beta22", default, client));
        Assert.Equal(Package, await GitHubUpdates.DownloadAsync(release, default, client));
        foreach (var size in new[] { Package.Length, Package.Length - 1, Package.Length + 1 })
        {
            response = new byte[size];
            await Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.DownloadAsync(release, default, client));
        }
    }

    [Theory]
    [InlineData("https://example.org/SearchInstall.exe")]
    [InlineData("https://github.com/amichyrpi/Search/releases/download/v1.0.30-beta1/SearchInstall.exe")]
    public async Task RejectsUnrelatedAssets(string url)
    {
        using var client = new HttpClient(new Reply(_ => JsonSerializer.SerializeToUtf8Bytes(new[] { Entry("v1.0.30", url: url) })));
        await Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.CheckAsync("1.0.30 beta1", default, client));
    }
}
