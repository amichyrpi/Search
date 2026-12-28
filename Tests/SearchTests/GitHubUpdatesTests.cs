using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public class GitHubUpdatesTests
{
    private static readonly byte[] Installer = "test payload"u8.ToArray();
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

    private static object Beta(string tag, bool draft = false, string? url = null) => new
    {
        tag_name = tag, draft, prerelease = true,
        assets = new[] { new {
            name = "SearchInstall.exe", size = Installer.Length, state = "uploaded",
            browser_download_url = url ?? $"{GitHubUpdates.Releases}/download/{tag}/SearchInstall.exe",
            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Installer)).ToLowerInvariant()
        }}
    };

    [Theory]
    [InlineData("1.0.30", "1.0.30 beta10")]
    [InlineData("1.0.30 beta9", "1.0.30 beta10")]
    [InlineData("1.0.30-beta10", null)]
    [InlineData("1.0.31 beta1", null)]
    public async Task ComparesNumericBetasAndSkipsDraftsAndOtherChannels(string running, string? expected)
    {
        using var client = new HttpClient(new Reply(request =>
        {
            Assert.Equal(Feed, request.RequestUri!.AbsoluteUri);
            return JsonSerializer.SerializeToUtf8Bytes(new[] {
                Beta("v2.0.0-beta1", draft: true), Beta("v1.0.31"), Beta("v1.0.30-beta10"),
                Beta("v1.0.30-beta9"), Beta("v1.0.30-beta11-test"), Beta("v1.0.29-beta50")
            });
        }));
        Assert.Equal(expected, (await GitHubUpdates.CheckAsync(running, default, client))?.Name);
    }

    [Fact]
    public async Task DownloadsOnlyTheExactInstallerWithMatchingSizeAndDigest()
    {
        byte[] response = Installer;
        using var client = new HttpClient(new Reply(request =>
        {
            if (request.RequestUri!.AbsoluteUri == Feed) return JsonSerializer.SerializeToUtf8Bytes(new[] { Beta("v1.0.31-beta1") });
            Assert.Equal("https://github.com/amichyrpi/Search/releases/download/v1.0.31-beta1/SearchInstall.exe", request.RequestUri.AbsoluteUri);
            return response;
        }));
        var release = Assert.IsType<GitHubUpdates.Release>(await GitHubUpdates.CheckAsync("1.0.30 beta22", default, client));
        Assert.Equal(Installer, await GitHubUpdates.DownloadAsync(release, default, client));
        foreach (var size in new[] { Installer.Length, Installer.Length - 1, Installer.Length + 1 })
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
        using var client = new HttpClient(new Reply(_ => JsonSerializer.SerializeToUtf8Bytes(new[] { Beta("v1.0.30-beta2", url: url) })));
        await Assert.ThrowsAsync<InvalidDataException>(() => GitHubUpdates.CheckAsync("1.0.30 beta1", default, client));
    }
}
