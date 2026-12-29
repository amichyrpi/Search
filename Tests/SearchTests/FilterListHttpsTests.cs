using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Search.Core;
using Xunit;

namespace Search.Tests;

public sealed class FilterListHttpsTests
{
    private sealed class LoopbackTlsFactAttribute : FactAttribute
    {
        public LoopbackTlsFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SEARCH_TEST_TLS_NODE")))
                Skip = "Set SEARCH_TEST_TLS_NODE to the Node.js executable for the in-memory TLS fixture.";
        }
    }

    [LoopbackTlsFact]
    public async Task RedirectedHttpsListIsAppliedAndItsCacheSurvivesDowngrade()
    {
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var server = await ListServer.Start(token.Token);
        using var client = server.CreateClient();
        var root = Directory.CreateTempSubdirectory("Search-HTTPS-lists-");
        var list = server.Address + "/start";
        var prefs = new Preferences { UsesCustomFilters = true, FilterSubscriptions = [list] };
        try
        {
            using var service = new FilterService(root.FullName,
                (url, cancellation) => CustomFilters.Download(client, url, cancellation));
            await service.Update(prefs).WaitAsync(token.Token);
            Assert.Empty(service.Errors);
            Assert.Equal(["/start", "/relative", "/list"], server.Requests);
            Assert.Empty(server.Cookies);
            var updated = service.LastUpdated[list];
            var site = new Uri("https://example.test/");
            var tracker = new Uri(site, "redirect-test");
            Assert.True(service.Rules.Evaluate(tracker, site, "xhr").Blocked);

            server.Downgrade = true;
            await service.Update(prefs, force: true).WaitAsync(token.Token);
            Assert.Contains("redirect to HTTPS", service.Errors[list], StringComparison.Ordinal);
            Assert.Equal(updated, service.LastUpdated[list]);
            Assert.Equal(0, server.PlaintextHits);
            Assert.True(service.Rules.Evaluate(tracker, site, "xhr").Blocked);

            using var restored = new FilterService(root.FullName);
            await restored.Update(prefs, cacheOnly: true).WaitAsync(token.Token);
            Assert.Equal(updated, restored.LastUpdated[list]);
            Assert.True(restored.Rules.Evaluate(tracker, site, "xhr").Blocked);
        }
        finally { root.Delete(recursive: true); }
    }

    [LoopbackTlsFact]
    public async Task RedirectsWithCredentialsAndLoopsStopBeforeDownloadingAList()
    {
        using var token = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        await using var server = await ListServer.Start(token.Token);
        using var client = server.CreateClient();
        using var untrusted = CustomFilters.CreateClient(new HttpClientHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            CustomFilters.Download(untrusted, new Uri(server.Address + "/start"), token.Token));
        Assert.Empty(server.Requests);

        foreach (var path in new[] { "/credentials", "/relative-credentials", "/empty-credentials" })
        {
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() =>
                CustomFilters.Download(client, new Uri(server.Address + path), token.Token));
            Assert.Contains("without credentials", refused.Message, StringComparison.Ordinal);
        }
        var loop = await Assert.ThrowsAsync<InvalidDataException>(() =>
            CustomFilters.Download(client, new Uri(server.Address + "/loop"), token.Token));
        Assert.Contains("too many times", loop.Message, StringComparison.Ordinal);
        Assert.Equal(11, server.Requests.Count(path => path == "/loop"));
        Assert.DoesNotContain("/list", server.Requests);
    }

    [Fact]
    public async Task CancelledRefreshKeepsTheLastSuccessfulSubscriptionStatus()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("SEARCH_TEST_TEMP") ?? Path.GetTempPath(),
            "FilterListCancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var list = "https://filters.example.test/list.txt";
        var prefs = new Preferences { UsesCustomFilters = true, FilterSubscriptions = [list] };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var service = new FilterService(root, async (_, cancellation) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return "/cancel-status-rule$xhr";
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellation);
            return "";
        });
        try
        {
            await service.Update(prefs);
            var updated = service.LastUpdated[list];
            var refresh = service.Update(prefs, force: true);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            service.Dispose(); // Disposing the service cancels an in-flight update.
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(service.Busy);
            Assert.Empty(service.Errors);
            Assert.Equal(updated, service.LastUpdated[list]);
            Assert.True(service.Rules.Evaluate(new Uri("https://example.test/cancel-status-rule"),
                new Uri("https://example.test/"), "xhr").Blocked);
        }
        finally
        {
            service.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ListServer : IAsyncDisposable
    {
        // Schannel needs a persisted private key for SslStream on Windows.
        // Node terminates TLS with an in-memory key and forwards to this listener.
        private readonly TcpListener decrypted = new(IPAddress.Loopback, 0);
        private readonly TcpListener plaintext = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly Process terminator;
        private readonly X509Certificate2 certificate;
        private readonly Task serving;
        private int tlsPort;
        private volatile bool downgrade;
        private int plaintextHits;

        internal ConcurrentQueue<string> Requests { get; } = new();
        internal ConcurrentQueue<string> Cookies { get; } = new();
        internal int PlaintextHits => Volatile.Read(ref plaintextHits);
        internal bool Downgrade { set => downgrade = value; }
        internal string Address => $"https://127.0.0.1:{tlsPort}";

        private ListServer(Process terminator, X509Certificate2 certificate)
        {
            this.terminator = terminator;
            this.certificate = certificate;
            decrypted.Start();
            plaintext.Start();
            serving = Task.WhenAll(Serve(decrypted, encrypted: true), Serve(plaintext, encrypted: false));
        }

        internal static async Task<ListServer> Start(CancellationToken token)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("SEARCH_TEST_TLS_NODE")!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add("""
                const tls = require('node:tls'), net = require('node:net');
                require('node:readline').createInterface({ input: process.stdin }).once('line', json => {
                    const { key, cert, port } = JSON.parse(json);
                    const server = tls.createServer({ key, cert }, peer => {
                        const local = net.connect(port, '127.0.0.1');
                        peer.on('error', () => local.destroy());
                        local.on('error', () => peer.destroy());
                        peer.on('close', () => local.destroy());
                        peer.pipe(local).pipe(peer);
                    });
                    server.listen(0, '127.0.0.1', () => console.log(server.address().port));
                });
                """);
            var process = Process.Start(start) ?? throw new InvalidOperationException("The TLS fixture could not start.");
            var server = new ListServer(process, new X509Certificate2(generated.RawData));
            try
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    key = key.ExportPkcs8PrivateKeyPem(), cert = generated.ExportCertificatePem(), port = Port(server.decrypted)
                }).AsMemory(), token);
                process.StandardInput.Close();
                if (!int.TryParse(await process.StandardOutput.ReadLineAsync(token), out server.tlsPort))
                    throw new InvalidOperationException("The TLS fixture did not report a loopback port.");
                return server;
            }
            catch
            {
                await server.DisposeAsync();
                throw;
            }
        }

        internal HttpClient CreateClient() => CustomFilters.CreateClient(new HttpClientHandler
        {
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, errors) =>
                peer is not null && peer.RawData.AsSpan().SequenceEqual(certificate.RawData) &&
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None
        });

        private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task Serve(TcpListener listener, bool encrypted)
        {
            try
            {
                while (true)
                {
                    using var socket = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = socket.GetStream();
                    if (!encrypted) Interlocked.Increment(ref plaintextHits);
                    try { await Reply(stream, encrypted); }
                    catch (IOException) { } // The test client can close before reading the reply.
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        private async Task Reply(Stream stream, bool encrypted)
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(stop.Token) is not { } line) return;
            var path = line.Split(' ', 3)[1];
            while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 } header)
                if (header.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) Cookies.Enqueue(header);
            if (encrypted) Requests.Enqueue(path);
            var authority = $"localhost:{tlsPort}";
            var (status, target) = path switch
            {
                "/start" when downgrade => ("302 Found", $"http://127.0.0.1:{Port(plaintext)}/list"),
                "/start" => ("301 Moved Permanently", "/relative"),
                "/relative" => ("307 Temporary Redirect", $"https://{authority}/list"),
                "/credentials" => ("303 See Other", $"https://name:password@{authority}/list"),
                "/relative-credentials" => ("308 Permanent Redirect", $"//name@{authority}/list"),
                "/empty-credentials" => ("302 Found", $"//@{authority}/list"),
                "/loop" => ("302 Found", "/loop"),
                _ => ("200 OK", null)
            };
            const string filter = "/redirect-test$xhr";
            var body = target is null ? filter : "";
            var location = target is null ? "" : $"Location: {target}\r\nSet-Cookie: fixture=private; Secure\r\n";
            var reply = $"HTTP/1.1 {status}\r\n{location}Content-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), stop.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try { await serving; }
            finally
            {
                decrypted.Stop();
                plaintext.Stop();
                certificate.Dispose();
                if (!terminator.HasExited) terminator.Kill();
                await terminator.WaitForExitAsync();
                terminator.Dispose();
                stop.Dispose();
            }
        }
    }
}
