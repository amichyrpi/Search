using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // FormFieldCorpusTests.swift exercises the classifier, including the distinction
    // between a possible sign-in on this host and an unambiguous account field.
    // These results do not authorize any cross-origin Windows credential access.
    private static async Task ExerciseFormFieldCorpus(App app, CancellationToken token)
    {
        Check(app.IsTest, "Form field fixtures require a disposable profile.");
        const string prefix = "Search.Windows.FieldFixtures.";
        var assembly = typeof(SmokeTest).Assembly;
        var fixtures = assembly.GetManifestResourceNames()
            .Where(item => item.StartsWith(prefix, StringComparison.Ordinal) && item.EndsWith(".html", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(item =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(item)!);
                var html = reader.ReadToEnd();
                var file = item[prefix.Length..^5];
                var header = html.Split('\n', 2)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string? Field(string key)
                {
                    var i = Array.IndexOf(header, key + ":");
                    return i >= 0 && i + 1 < header.Length ? header[i + 1] : null;
                }
                var url = Field("url");
                var expect = Field("expect");
                var name = Field("name");
                var code = Field("code") == "true";
                Check(Uri.TryCreate(url, UriKind.Absolute, out _) && expect is "none" or "wide" or "exact" &&
                    name is null or "true" or "false", $"Invalid field fixture header in {file}.");
                Check((!file.StartsWith("code-", StringComparison.Ordinal) || code) &&
                    (!file.StartsWith("notcode-", StringComparison.Ordinal) || !code), $"Inconsistent code label in {file}.");
                return new { file, html, url, expect, code, name = name == null ? (bool?)null : name == "true" };
            }).ToArray();
        const string required = """
            amazon-search blanket-new-password-name blanket-new-password-pass checkout-email-step checkout-email
            code-adas-2factor code-aws code-bare-numeric-sso code-catalan-caption code-catalan-sso code-cells
            code-dutch code-french code-german code-github code-google code-italian code-keycloak code-masked-mixed
            code-masked-sms code-microsoft code-mislabelled-current-password code-plain-signin code-portuguese code-spanish
            gcloud-new-project github-new-repo gmail-compose-to google-identifier impots-identifier lone-email-exact
            microsoft-identifier newsletter-signup norma-password-only notcode-bare-numeric notcode-card
            notcode-catalan-postal notcode-dial notcode-footprint notcode-gutschein notcode-numeric-password
            notcode-passkey-row notcode-postal notcode-product notcode-promo notcode-recovery notcode-spanish-promo
            notcode-totp-setup notion-page-title okta-username signup-new-password signup-shown-new-password
            signup-twice-new-password slack-message urssaf-login-password urssaf-login
            """;
        var missing = required.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Except(fixtures.Select(f => f.file), StringComparer.Ordinal).ToArray();
        Check(missing.Length == 0, "Missing form field fixtures " + string.Join(", ", missing));

        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750, SpaceId = space.Id, Spaces = [space] }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            var page = window.GetPage(window.Active!);
            await page.StartAsync().WaitAsync(token);
            var core = page.Core!;
            // All fixture URLs remain strings used by the sign-in heuristics.
            // The one rendered document has no remote origin or external resources.
            const string address = "https://127.0.0.1:44995/field-fixtures";
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                const string body = """
                    <!doctype html><meta http-equiv="Content-Security-Policy"
                        content="default-src 'none'; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'">
                    <body id="field-fixtures"></body>
                    """;
                args.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(Encoding.UTF8.GetBytes(body)), 200, "OK", "Content-Type: text/html; charset=utf-8");
            };
            window.Navigate(address);
            await WaitFor(page, "/field-fixtures", token);
            await WaitForDocumentCheck(page, "document.body?.id === 'field-fixtures'", "Offline fixture document is ready.", token);
            using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").WaitAsync(token));
            var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var world = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
                JsonSerializer.Serialize(new { frameId, worldName = "Search.FieldCorpus" })).WaitAsync(token));
            using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.callFunctionOn",
                JsonSerializer.Serialize(new
                {
                    executionContextId = world.RootElement.GetProperty("executionContextId").GetInt32(),
                    functionDeclaration = JudgeFormFields,
                    arguments = new[] { new { value = fixtures } }, returnByValue = true
                })).WaitAsync(token));
            Check(!result.RootElement.TryGetProperty("exceptionDetails", out _), "The isolated field classifier runs without script errors.");
            var failures = result.RootElement.GetProperty("result").GetProperty("value").Deserialize<string[]>()!;
            Check(failures.Length == 0, "Form field classification failures • " + string.Join(", ", failures));
        }
        finally { window.CloseRequested(); }
    }

    private const string JudgeFormFields = """
        function(fixtures) {
          let location;
        """ + "\n" + ContactForms.Script + "\n" + """
          const failures = [];
          for (const f of fixtures) {
            function check(pass, label) { if (!pass) failures.push(f.file + ' ' + label); }
            location = new URL(f.url);
            document.body.innerHTML = f.html;
            const el = document.querySelector('[data-probe]');
            if (!el) { check(false, 'missing probe'); continue; }
            el.focus();
            let scans = 0, verdict;
            const query = Document.prototype.querySelectorAll;
            if (f.file === 'urssaf-login') {
              Document.prototype.querySelectorAll = function(selector) {
                if (selector.includes('input[type="password"]')) scans++;
                return query.call(this, selector);
              };
            }
            try { verdict = accountBox(el); } finally { Document.prototype.querySelectorAll = query; }
            if (f.file === 'urssaf-login') check(scans === 1, 'one password scan');
            const scope = !verdict ? 'none' : verdict.wide ? 'wide' : 'exact';
            check(scope === f.expect, 'account scope ' + scope);
            if (f.name !== null) check(verdict?.name === f.name, 'username only');
            check(codeBox(el) === f.code, 'verification field');
            if (f.code || f.file === 'notcode-card') check(contactBox(el) === null, 'no address offer');
            if (['code-keycloak', 'code-github', 'code-catalan-sso', 'code-adas-2factor'].includes(f.file))
              check(sureCode(el), 'explicit or corroborated code');
            if (['code-cells', 'code-french', 'code-bare-numeric-sso'].includes(f.file))
              check(!sureCode(el), 'ambiguous code');
            if (f.file === 'code-cells') check(cells(el)?.length === 6, 'six one-character fields');
            if (f.file === 'notcode-totp-setup') {
              for (const id of ['secret', 'seckey', 'dev', 'sms', 'method-other', 'label', 'confirm'])
                check(codeBox(document.getElementById(id)) === (id === 'confirm'), id);
            }
            if (f.file === 'notcode-numeric-password') {
              el.autocomplete = 'one-time-code';
              check(!accountBox(el) && codeBox(el), 'switched to a code');
              el.autocomplete = 'current-password';
              check(document.activeElement === el && accountBox(el)?.password && !codeBox(el), 'restored password');
              el.type = 'text';
              check(!accountBox(el) && !codeBox(el), 'revealed text cannot receive a password');
            }
            if (f.file === 'urssaf-login-password') {
              document.querySelector('main').remove();
              check(!accountBox(el), 'removed sign-in');
            }
          }
          document.body.replaceChildren();
          return failures;
        }
        """;
}
