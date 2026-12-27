using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class OptInTests : IDisposable
{
    private readonly Store store = new(Path.Combine(Path.GetTempPath(), "search-opt-in-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void FreshProfilesRememberOnlyTheNewsFlag()
    {
        Assert.False(OptIn.Joined(store));
        OptIn.Remember(store);
        var reopened = new Store(store.DirectoryPath);
        OptIn.Remember(reopened);
        Assert.True(OptIn.Joined(reopened));
        var flag = Assert.Single(StoredFlags());
        Assert.Equal(OptIn.JoinedKey, flag.Name);
        Assert.True(flag.Value.GetBoolean());
        Assert.Single(Directory.EnumerateFiles(store.DirectoryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacySignupFlagsKeepTheirNewsStatus(bool joined)
    {
        store.Write("optin", new Dictionary<string, bool>
        {
            ["optin.iphoneBeta"] = true,
            ["optin.shown"] = true,
            [OptIn.JoinedKey] = joined
        });
        Assert.Equal(joined, OptIn.Joined(store));
        OptIn.Remember(store);
        Assert.True(OptIn.Joined(new Store(store.DirectoryPath)));
        var flags = StoredFlags();
        Assert.Equal(new[] { "optin.iphoneBeta", OptIn.JoinedKey, "optin.shown" }, flags.Select(property => property.Name).Order());
        Assert.All(flags, property => Assert.Equal(JsonValueKind.True, property.Value.ValueKind));
    }

    [Fact]
    public void ConcurrentNewsSignupsRememberOneFlag()
    {
        Parallel.Invoke(() => OptIn.Remember(store), () => OptIn.Remember(new Store(store.DirectoryPath)));
        Assert.True(OptIn.Joined(store));
        Assert.Single(StoredFlags());
    }

    [Theory]
    [InlineData(Architecture.X64, "intel")]
    [InlineData(Architecture.Arm64, "arm64")]
    public async Task NewsBodyIsEmailSourceArchOnly(Architecture architecture, string arch)
    {
        using var request = OptIn.Request("test+a@example.com", architecture);
        Assert.Equal("https://searchbrowser.app/api/mac-list", request.RequestUri?.AbsoluteUri);
        Assert.Equal(HttpMethod.Post, request.Method);
        var body = await Body(request);
        Assert.Equal(new[] { "arch", "email", "source" }, Keys(body));
        Assert.Equal("test+a@example.com", body.GetProperty("email").GetString());
        Assert.Equal("app-settings", body.GetProperty("source").GetString());
        Assert.Equal(arch, body.GetProperty("arch").GetString());
    }

    [Fact]
    public void HeadersCarryNoVersionLanguageProfileOrCookies()
    {
        using var request = OptIn.Request("test+d@example.com", Architecture.X64);
        Assert.Equal("Search", request.Headers.UserAgent.ToString());
        Assert.Equal("en", request.Headers.AcceptLanguage.ToString());
        Assert.Equal("application/json", request.Content?.Headers.ContentType?.ToString());
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.Null(request.Headers.Authorization);
        Assert.True(request.Headers.CacheControl?.NoStore == true);
        using var transport = OptIn.CreateReleaseTransport();
        Assert.False(transport.UseCookies);
        Assert.False(transport.AllowAutoRedirect);
        Assert.Null(transport.ActivityHeadersPropagator);
        Assert.Null(transport.Credentials);
        Assert.Null(transport.DefaultProxyCredentials);
    }

    [Fact]
    public void EmailIsCheckedBeforeSending()
    {
        Assert.Equal("test+e@example.com", OptIn.Cleaned("  Test+E@Example.COM "));
        Assert.Null(OptIn.Cleaned("not an email"));
        Assert.Null(OptIn.Cleaned("a@b"));
        Assert.Null(OptIn.Cleaned(""));
        Assert.Null(OptIn.Cleaned(new string('a', 250) + "@example.com"));
    }

    [Fact]
    public async Task OneRequestPerPressWithTheBodyOnly()
    {
        var site = new Site();
        using var client = new OptIn.Client(site);
        Assert.Null(await client.Send("  Test+F@Example.com "));
        var seen = Assert.Single(site.Seen);
        Assert.Equal("https://searchbrowser.app/api/mac-list", seen.Url);
        Assert.Equal(new[] { "arch", "email", "source" }, Keys(seen.Json));
        Assert.Equal("test+f@example.com", seen.Json.GetProperty("email").GetString());
        Assert.False(seen.HadCookies);
    }

    [Fact]
    public async Task FailuresAreNotRetried()
    {
        var site = new Site { Status = HttpStatusCode.InternalServerError };
        using var client = new OptIn.Client(site);
        Assert.Equal(OptIn.Failure.Unreachable, await Send());
        Assert.Single(site.Seen);
        site.Status = HttpStatusCode.BadRequest;
        Assert.Equal(OptIn.Failure.NotAnEmail, await Send());
        site.Status = HttpStatusCode.TooManyRequests;
        Assert.Equal(OptIn.Failure.TooMany, await Send());
        site.Status = HttpStatusCode.TemporaryRedirect;
        Assert.Equal(OptIn.Failure.Unreachable, await Send());
        Assert.Equal(4, site.Seen.Count);

        Task<OptIn.Failure?> Send() => client.Send("test+g@example.com");
    }

    [Fact]
    public async Task ABadAddressSendsNothing()
    {
        var site = new Site();
        using var client = new OptIn.Client(site);
        Assert.Equal(OptIn.Failure.NotAnEmail, await client.Send("nope"));
        Assert.Empty(site.Seen);
    }

    [Fact]
    public async Task FailureLeavesNothingRemembered()
    {
        var site = new Site { Status = HttpStatusCode.ServiceUnavailable };
        using var client = new OptIn.Client(site);
        Assert.Equal(OptIn.Failure.Unreachable, await client.Send("test+h@example.com"));
        Assert.False(OptIn.Joined(store));
        Assert.False(Directory.Exists(store.DirectoryPath));
    }

    private JsonProperty[] StoredFlags()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(store.DirectoryPath, "optin.json")));
        return json.RootElement.Clone().EnumerateObject().ToArray();
    }

    private static async Task<JsonElement> Body(HttpRequestMessage request)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private static IEnumerable<string> Keys(JsonElement body) => body.EnumerateObject().Select(property => property.Name).Order();

    public void Dispose()
    {
        if (Directory.Exists(store.DirectoryPath)) Directory.Delete(store.DirectoryPath, recursive: true);
    }

    private sealed class Site : HttpMessageHandler
    {
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal List<(string Url, JsonElement Json, bool HadCookies)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Seen.Add((request.RequestUri!.AbsoluteUri, await Body(request), request.Headers.Contains("Cookie")));
            return new HttpResponseMessage(Status);
        }
    }
}
