using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseAuthentication(App app, BrowserWindow window, CancellationToken token)
    {
        Check(app.IsTest, "Authentication fixtures require the isolated smoke profile.");
        var folder = Path.Combine(app.DataPath, "auth-fixture-" + Guid.NewGuid().ToString("N"));
        var vault = new WindowsSavedLoginStore(folder);
        var address = new Uri("https://auth.example:8443/path");
        var form = SavedLoginSite.For("A", address, true)!;
        var space = HttpAuthSpace.Parse(address, "Basic realm=\"Team\"")!;
        var http = SavedLoginSite.ForHttp("A", space, address, true)!;
        var other = SavedLoginSite.ForHttp("A", space with { Realm = "Other" }, address, true)!;
        vault.Save(form, new("fixture", "form-example"));
        Check(TabPage.SubmitSignIn(vault, http, [], new("fixture", "auth-example"), true) &&
            TabPage.SubmitSignIn(vault, other, [], new("fixture", "other-example"), true),
            "Each realm can keep a separate protected sign-in for the same account.");
        vault = new WindowsSavedLoginStore(folder);
        Check(vault.Read(vault.List(form).Single())?.Password == "form-example" &&
            vault.Read(vault.List(http).Single())?.Password == "auth-example" &&
            vault.Read(vault.List(other).Single())?.Password == "other-example" &&
            vault.List("A", out var hidden).Count == 3 && hidden == 0 && vault.List("B", out _).Count == 0,
            "The vault lists HTTP and form passwords together but keeps reads scoped to profile, site and realm.");
        Check(TabPage.SubmitSignIn(vault, http, vault.ListSignIns(http), new("fixture", "updated-example"), true) &&
            vault.Read(vault.ListSignIns(http).Single())?.Password == "updated-example" &&
            vault.ListSignIns(form).Count == 0, "Updating HTTP credentials leaves the form login out of sign-in choices.");
        Check(TabPage.SubmitSignIn(vault, http, vault.ListSignIns(http), new("renamed", "session-example"), false) &&
            vault.List(http).Count == 0 && vault.List(form).Count == 1 && vault.List(other).Count == 1,
            "Clearing Remember forgets the prefilled sign-in after the name changes, without touching other spaces.");
        vault.Clear("A");

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var fixture = lifetime.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var nonce = RandomNumberGenerator.GetHexString(32);
        var basicAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var digestAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Serve();
        var previous = window.Active;
        var tab = window.OpenTab(origin + "/ready");
        var page = window.GetPage(tab);
        var challenged = false;
        HttpAuthSpace? recognized = null;
        var dialogCount = 0;
        try
        {
            await WaitFor(page, "/ready", token);
            page.Core!.BasicAuthenticationRequested += (_, args) =>
            {
                challenged = true;
                recognized = HttpAuthSpace.Parse(new Uri(args.Uri), args.Challenge);
            };
            await SignIn("/basic/members", "BASIC", "Team", "fixture", "loopback-only", basicAccepted.Task);
            await SignIn("/digest/members", "DIGEST", "Projects", "digest-fixture", "digest-only", digestAccepted.Task);

            var now = DateTime.UtcNow;
            var first = new ClientIdentity("001", "Same", "Test issuer", now.AddDays(-1), now.AddDays(1));
            var second = first with { Fingerprint = "002" };
            var request = page.ChooseCertificate("identity.example", 443, [first, second]);
            var joined = page.ChooseCertificate("identity.example", 443, [second]);
            var excluded = page.ChooseCertificate("identity.example", 443, [first]);
            Check(await page.ChooseCertificate("other.example", 443, [first]) == null,
                "Another site cannot stack a second certificate dialog.");
            var picker = await Dialog();
            Check(picker.Identities.Items.Count == 2, "Two certificates with the same name remain separate choices.");
            picker.Identities.SelectedIndex = 1;
            Accept(picker);
            Check(await request == second && await joined == second && await excluded == null &&
                await page.ChooseCertificate("identity.example", 443, [first, second]) == second,
                "Concurrent requests only receive a choice they offered. The same profile reuses it on that site.");
            var declined = page.ChooseCertificate("identity.example", 8443, [first, second]);
            (await Dialog()).Close();
            Check(await declined == null && await page.ChooseCertificate("other.example", 443, [first]) == null,
                "A new port requires consent. Declining suppresses repeated questions on the current page.");
        }
        finally
        {
            foreach (var dialog in window.OwnedWindows.OfType<AuthenticationDialog>().ToArray()) dialog.Close();
            if (window.Active == tab) window.ExecuteCommand("closeTab");
            if (previous != null) window.Select(previous);
            lifetime.Cancel();
            await server;
        }

        async Task SignIn(string path, string method, string realm, string name, string password, Task accepted)
        {
            challenged = false;
            recognized = null;
            window.Navigate(origin + path);
            var prompt = await Dialog();
            var labels = VisualChildren(prompt).OfType<TextBlock>().Select(t => t.Text).ToArray();
            Check(recognized == new HttpAuthSpace(origin, method, realm) &&
                labels.Contains(origin) && labels.Any(t => t.Contains(realm)) && !prompt.Remember.IsEnabled &&
                prompt.NameField.Text.Length == 0 && prompt.Secret.Password.Length == 0,
                $"The {method} dialog identifies its loopback origin and realm, with no remembered values.");
            prompt.NameField.Text = name;
            prompt.Secret.Password = password;
            Accept(prompt);
            Check(await Task.WhenAny(accepted, Task.Delay(TimeSpan.FromSeconds(8), token)) == accepted,
                $"The loopback server did not receive a valid {method} response.");
            await WaitFor(page, path, token);
            Check(await page.Execute("document.title") == "\"Accepted\"",
                $"WebView2 completed the {method} challenge through Search's sign-in dialog.");
        }

        async Task<AuthenticationDialog> Dialog()
        {
            dialogCount++;
            for (var n = 0; n < 400; n++)
            {
                if (window.OwnedWindows.OfType<AuthenticationDialog>().FirstOrDefault(d => d.IsVisible) is { } dialog)
                    return dialog;
                await Task.Delay(25, token);
            }
            throw new InvalidOperationException($"Authentication question {dialogCount} missing. " +
                $"Challenge seen {challenged}, recognized {recognized}, visible {page.View.IsVisible}, " +
                $"selected {window.Active == tab}, loading {page.Loading}, owner visible {window.IsVisible}.");
        }

        static void Accept(AuthenticationDialog dialog) =>
            VisualChildren(dialog).OfType<Button>().Single(button => button.IsDefault)
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        async Task Serve()
        {
            var requests = new List<Task>();
            try
            {
                while (!fixture.IsCancellationRequested)
                    requests.Add(Respond(await listener.AcceptTcpClientAsync(fixture).ConfigureAwait(false)));
            }
            catch (OperationCanceledException) when (fixture.IsCancellationRequested) { }
            finally { await Task.WhenAll(requests).ConfigureAwait(false); }
        }

        async Task Respond(TcpClient client)
        {
            using (client)
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(fixture).ConfigureAwait(false);
                if (line == null) return;
                var basic = line.StartsWith("GET /basic/members ", StringComparison.Ordinal);
                var digest = line.StartsWith("GET /digest/members ", StringComparison.Ordinal);
                var authorized = false;
                while (await reader.ReadLineAsync(fixture).ConfigureAwait(false) is { Length: > 0 } header)
                {
                    if (!header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase) ||
                        !AuthenticationHeaderValue.TryParse(header["Authorization:".Length..].Trim(), out var auth)) continue;
                    authorized = basic && auth.Scheme == "Basic" && auth.Parameter == Convert.ToBase64String("fixture:loopback-only"u8) ||
                        digest && auth.Scheme == "Digest" && ValidDigest(auth.Parameter);
                }
                if (authorized) (digest ? digestAccepted : basicAccepted).TrySetResult();
                var challenge = digest
                    ? $"Digest realm=\"Projects\", nonce=\"{nonce}\", algorithm=SHA-256, qop=\"auth\""
                    : "Basic realm=\"Team\"";
                var status = !(basic || digest) || authorized ? "200 OK" :
                    "401 Unauthorized\r\nWWW-Authenticate: " + challenge;
                var body = authorized ? "<title>Accepted</title>" : "";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n" +
                    $"Cache-Control: no-store\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\n\r\n{body}"),
                    fixture).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (fixture.IsCancellationRequested) { }
            catch (IOException) { }
        }

        // Only this synthetic request and these comma-free fixture values are supported.
        // WebView2 owns the client side of the challenge, including its client nonce.
        bool ValidDigest(string? parameters)
        {
            if (parameters == null) return false;
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in parameters.Split(','))
                if (!NameValueHeaderValue.TryParse(item.Trim(), out var field) || field.Value == null ||
                    !fields.TryAdd(field.Name, field.Value.Trim('"'))) return false;
            if (fields.GetValueOrDefault("username") != "digest-fixture" || fields.GetValueOrDefault("realm") != "Projects" ||
                fields.GetValueOrDefault("nonce") != nonce || fields.GetValueOrDefault("uri") != "/digest/members" ||
                fields.GetValueOrDefault("algorithm") != "SHA-256" || fields.GetValueOrDefault("qop") != "auth" ||
                fields.GetValueOrDefault("cnonce") is not { Length: > 0 } client ||
                fields.GetValueOrDefault("nc") is not { Length: 8 } count ||
                !uint.TryParse(count, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var n) || n == 0)
                return false;
            // WebView2 may increment the nonce count before the first response
            // reaches this listener. Verify the exact count sent on the wire.
            var account = Hash("digest-fixture:Projects:digest-only");
            var request = Hash("GET:/digest/members");
            return fields.GetValueOrDefault("response") == Hash($"{account}:{nonce}:{count}:{client}:auth:{request}");

            static string Hash(string value) =>
                Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(value))).ToLowerInvariant();
        }
    }
}
