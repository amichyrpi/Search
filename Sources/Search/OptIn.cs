using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Search.Core;

public static class OptIn
{
    public enum Failure { NotAnEmail, TooMany, Unreachable }

    public const string JoinedKey = "optin.joined";
    public static Uri Privacy { get; } = new("https://searchbrowser.app/privacy");

    private const string StoreName = "optin";
    private static readonly object FlagWrite = new();
    private static readonly Uri NewsEndpoint = new("https://searchbrowser.app/api/mac-list");
    private static readonly Regex EmailShape = new("""^[^\s@<>()\[\]\\,;:"]+@[^\s@<>()\[\]\\,;:"]+\.[a-z]{2,}$""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool Joined(Store store)
    {
        lock (FlagWrite) return ReadFlags(store).GetValueOrDefault(JoinedKey);
    }

    private static Dictionary<string, bool> ReadFlags(Store store) =>
        store.Read<Dictionary<string, bool>>(StoreName, () => new());

    public static void Remember(Store store)
    {
        lock (FlagWrite)
        {
            var flags = ReadFlags(store);
            if (flags.GetValueOrDefault(JoinedKey)) return;
            flags[JoinedKey] = true;
            store.Write(StoreName, flags, keepBackup: false);
        }
    }

    public static string? Cleaned(string email)
    {
        email = email.Trim().ToLowerInvariant();
        return new StringInfo(email).LengthInTextElements <= 254 && EmailShape.IsMatch(email) ? email : null;
    }

    public static string? SuggestEmail(string email, string? shownFor)
    {
        email = email.Trim();
        if (email == shownFor || Cleaned(email) is null) return null;
        var at = email.LastIndexOf('@');
        var domain = email[(at + 1)..].ToLowerInvariant();
        if (domain.StartsWith('.') || domain.EndsWith('.')) return null;
        return EmailTypo.Fix(domain) is { } correction ? email[..(at + 1)] + correction : null;
    }

    private static string ArchitectureValue(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "intel",
        Architecture.Arm64 => "arm64",
        _ => architecture.ToString().ToLowerInvariant()
    };

    public static HttpRequestMessage Request(string email, Architecture architecture)
    {
        var body = new
        {
            email,
            source = "app-settings",
            arch = ArchitectureValue(architecture)
        };

        var request = new HttpRequestMessage(HttpMethod.Post, NewsEndpoint)
        {
            Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body)),
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.UserAgent.ParseAdd("Search");
        request.Headers.AcceptLanguage.ParseAdd("en");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        request.Headers.ConnectionClose = true;
        return request;
    }

    public static SocketsHttpHandler CreateReleaseTransport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null,
        Credentials = null,
        DefaultProxyCredentials = null,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    };

    public static string FailureLine(Failure failure) => failure switch
    {
        Failure.NotAnEmail => "That doesn't look like an email address.",
        Failure.TooMany => "Too many tries just now. Wait a few minutes.",
        Failure.Unreachable => "Couldn't reach searchbrowser.app. Try again in a moment.",
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    public sealed class Client(HttpMessageHandler transport) : IDisposable
    {
        private readonly HttpClient http = new(transport) { Timeout = TimeSpan.FromSeconds(15) };

        public async Task<Failure?> Send(string email)
        {
            if (Cleaned(email) is not { } address) return Failure.NotAnEmail;
            using var request = Request(address, RuntimeInformation.ProcessArchitecture);
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                return response.StatusCode switch
                {
                    HttpStatusCode.OK => null,
                    HttpStatusCode.BadRequest => Failure.NotAnEmail,
                    HttpStatusCode.TooManyRequests => Failure.TooMany,
                    _ => Failure.Unreachable
                };
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
            {
                return Failure.Unreachable;
            }
        }

        public void Dispose() => http.Dispose();
    }

    private static class EmailTypo
    {
        private static readonly string[] Providers =
        [
            "gmail.com", "icloud.com", "me.com", "mac.com", "outlook.com", "hotmail.com",
            "live.com", "yahoo.com", "proton.me", "protonmail.com", "pm.me", "fastmail.com",
            "hey.com", "aol.com", "gmx.com", "web.de", "qq.com", "163.com"
        ];
        private static readonly HashSet<string> OtherProviders =
        ["mail.com", "email.com", "ymail.com", "foxmail.com", "googlemail.com", "126.com", "msn.com", "gmx.de", "gmx.net"];
        private static readonly string[] Endings = ["com", "co", "net", "org", "io", "me", "app", "dev", "fr", "de", "uk"];
        private static readonly Dictionary<string, string> Slips = new()
        {
            ["gmail.con"] = "gmail.com", ["gmail.cin"] = "gmail.com", ["gnail.com"] = "gmail.com",
            ["gmial.com"] = "gmail.com", ["gmal.com"] = "gmail.com", ["gamil.com"] = "gmail.com",
            ["icloud.con"] = "icloud.com", ["iclod.com"] = "icloud.com", ["outlok.com"] = "outlook.com",
            ["hotmial.com"] = "hotmail.com", ["yaho.com"] = "yahoo.com"
        };

        internal static string? Fix(string domain)
        {
            if (Providers.Contains(domain) || OtherProviders.Contains(domain)) return null;
            if (Slips.TryGetValue(domain, out var correction)) return correction;

            string? closest = null;
            var best = int.MaxValue;
            foreach (var provider in Providers)
            {
                var reach = provider.Length >= 9 ? 2 : provider.Length >= 7 ? 1 : 0;
                if (Math.Abs(domain.Length - provider.Length) > reach) continue;
                var distance = Distance(domain, provider);
                if (distance > reach || distance >= best) continue;
                closest = provider;
                best = distance;
            }
            if (closest is not null) return closest;

            var dot = domain.LastIndexOf('.');
            var ending = domain[(dot + 1)..];
            if (ending.Length < 3 || Endings.Contains(ending)) return null;
            var better = ending is "col" or "cmo" or "vom" ? "com" :
                Endings.FirstOrDefault(candidate => candidate.Length >= 3 && Distance(ending, candidate) == 1);
            return better is null ? null : domain[..(dot + 1)] + better;
        }

        private static int Distance(string left, string right)
        {
            var distances = new int[left.Length + 1, right.Length + 1];
            for (var row = 1; row <= left.Length; row++) distances[row, 0] = row;
            for (var column = 1; column <= right.Length; column++) distances[0, column] = column;
            for (var row = 1; row <= left.Length; row++)
            {
                for (var column = 1; column <= right.Length; column++)
                {
                    var cost = left[row - 1] == right[column - 1] ? 0 : 1;
                    var distance = Math.Min(distances[row - 1, column] + 1, distances[row, column - 1] + 1);
                    distance = Math.Min(distance, distances[row - 1, column - 1] + cost);
                    if (row > 1 && column > 1 && left[row - 1] == right[column - 2] && left[row - 2] == right[column - 1])
                        distance = Math.Min(distance, distances[row - 2, column - 2] + 1);
                    distances[row, column] = distance;
                }
            }
            return distances[left.Length, right.Length];
        }
    }
}
