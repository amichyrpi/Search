using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePasskeyBehavior(App app, string origin, CancellationToken token)
    {
        var host = new Uri(origin);
        Check(app.IsTest && host is { Scheme: "http", Host: "127.0.0.1", IsLoopback: true, UserInfo: "" },
            "Passkey fixtures require the disposable loopback test server.");
        // The RP ID is a domain, while the policy frames use the numeric
        // origin of the same test server. Neither contacts an outside site.
        var site = $"http://localhost:{host.Port}";
        var path = "/passkeys-" + Guid.NewGuid().ToString("N");
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N") };
        var window = app.OpenWindow(new WindowSession { SpaceId = space.Id, Spaces = [space] }, show: false);
        var originalFill = app.Prefs.FillsPasswords;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        token = limit.Token;
        try
        {
            window.ShowActivated = window.ShowInTaskbar = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -30000;
            window.Show();
            var page = window.GetPage(window.OpenTab(site + path));
            await WaitFor(page, path, token);
            var core = page.Core!;
            Check(core.Source == site + path && core.Profile.ProfileName == space.Profile &&
                await core.ExecuteScriptAsync("isSecureContext").WaitAsync(token) == "true",
                "The passkey test requires the fresh localhost profile and secure context.");
            Task<string> Call(string method, object args) =>
                core.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(args)).WaitAsync(token);

            // Never issue a credentials request unless the virtual environment
            // and its authenticator are both installed on this exact document.
            await Call("WebAuthn.enable", new { enableUI = false });
            try
            {
                await Call("Emulation.setFocusEmulationEnabled", new { enabled = true });
                var platform = await Authenticator(true);
                var roaming = await Authenticator(false);
                var delegates = await CheckPasskeyFrames(core, origin, token);
                File.WriteAllText(Path.Combine(app.DataPath, "passkey-behavior.json"),
                    JsonSerializer.Serialize(new { platform, roaming, delegates }));
            }
            finally
            {
                await core.CallDevToolsProtocolMethodAsync("WebAuthn.disable", "{}");
            }

            async Task<JsonElement> Authenticator(bool internalKey)
            {
                var added = await Call("WebAuthn.addVirtualAuthenticator", new { options = new
                {
                    protocol = "ctap2", ctap2Version = "ctap2_1", transport = internalKey ? "internal" : "usb",
                    hasResidentKey = internalKey, hasLargeBlob = internalKey, hasUserVerification = true,
                    isUserVerified = true, automaticPresenceSimulation = true
                } });
                using var result = JsonDocument.Parse(added);
                var id = result.RootElement.GetProperty("authenticatorId").GetString();
                Check(!string.IsNullOrEmpty(id), "No virtual authenticator. Refusing to make a WebAuthn request.");
                try
                {
                    app.Prefs.FillsPasswords = false;
                    window.RefreshPreferences();
                    var registrations = new List<JsonElement>();
                    foreach (var preference in new[] { "none", "indirect", "enterprise", "direct" })
                    {
                        var registered = await Run("create", preference);
                        Check(registered.GetProperty("valid").GetBoolean(), "Registration failed. " + registered);
                        registrations.Add(registered);
                    }
                    JsonElement? unnamed = internalKey ? await Run("unnamedWrite") : null;
                    var disabled = await Run("get");
                    app.Prefs.FillsPasswords = true;
                    window.RefreshPreferences();
                    var enabled = await Run("get");
                    var summary = JsonSerializer.SerializeToElement(new { registrations, unnamed, disabled, enabled });
                    if (internalKey)
                        Check(registrations.All(item => item.GetProperty("blob").GetBoolean()) &&
                            unnamed!.Value.GetProperty("rejected").GetBoolean(),
                            "A large-blob write must identify exactly one credential. " + summary);
                    foreach (var assertion in new[] { disabled, enabled })
                    {
                        Check(assertion.GetProperty("valid").GetBoolean() &&
                            (!internalKey || assertion.GetProperty("emptyBlob").GetBoolean()) &&
                            assertion.GetProperty("handle").GetString() == (internalKey ? "-_8" : null),
                            "A native assertion preserves its handle or absence regardless of saved-login filling. " + summary);
                    }
                    return summary;

                    async Task<JsonElement> Run(string operation, string? attestation = null)
                    {
                        Check(core.Source == site + path, "The synthetic passkey page changed.");
                        var options = JsonSerializer.Serialize(new { internalKey, operation, attestation, expected = site + path });
                        var evaluation = await Call("Runtime.evaluate", new
                        {
                            expression = $"({PasskeyOperation})({options})", awaitPromise = true, returnByValue = true
                        });
                        using var reply = JsonDocument.Parse(evaluation);
                        var answer = reply.RootElement.GetProperty("result");
                        Check(answer.TryGetProperty("value", out var value) && !value.TryGetProperty("error", out _),
                            $"Virtual WebAuthn {operation} failed. " + answer);
                        return value.Clone();
                    }
                }
                finally
                {
                    await core.CallDevToolsProtocolMethodAsync("WebAuthn.removeVirtualAuthenticator", JsonSerializer.Serialize(new { authenticatorId = id }));
                }
            }
        }
        finally
        {
            app.Prefs.FillsPasswords = originalFill;
            window.Close();
        }
    }

    private const string PasskeyOperation = """
        async ({internalKey, operation, expected, attestation}) => {
            if (location.href !== expected || !isSecureContext || window !== top) return {error:'Wrong document'};
            const attachment = internalKey ? 'platform' : 'cross-platform';
            const encode = bytes => btoa(String.fromCharCode(...new Uint8Array(bytes)))
                .replaceAll('+','-').replaceAll('/','_').replaceAll('=','');
            const challenge = crypto.getRandomValues(new Uint8Array(32));
            const client = (cred, type) => {
                const data = JSON.parse(new TextDecoder().decode(cred.response.clientDataJSON));
                return cred.type === 'public-key' && cred.authenticatorAttachment === attachment &&
                    data.type === 'webauthn.' + type && data.origin === location.origin && data.challenge === encode(challenge);
            };
            const signal = AbortSignal.timeout(6000);
            try {
                if (operation === 'create') {
                    const credential = await navigator.credentials.create({signal, publicKey:{
                        challenge, rp:{id:'localhost',name:'Search fixture'},
                        user:{id:new Uint8Array([251,255]), name:'synthetic', displayName:'Synthetic fixture'},
                        pubKeyCredParams:[{type:'public-key',alg:-7}], attestation,
                        authenticatorSelection:{authenticatorAttachment:attachment,userVerification:'required',
                            residentKey:internalKey ? 'required' : 'discouraged'},
                        extensions:internalKey ? {largeBlob:{support:'preferred'}} : {}
                    }});
                    window.fixtureCredential = credential.rawId;
                    return {valid:client(credential,'create') && credential.response.attestationObject.byteLength > 0 &&
                        credential.response.getAuthenticatorData().byteLength > 0, attachment, attestation,
                        blob:credential.getClientExtensionResults().largeBlob?.supported === true};
                }
                const id = window.fixtureCredential;
                if (operation === 'unnamedWrite') {
                    // This is the virtual platform device only. Without an
                    // allow-list entry a write must never reach the picked key.
                    try {
                        const reply = await navigator.credentials.get({signal,publicKey:{
                            challenge, rpId:'localhost', allowCredentials:[],
                            extensions:{largeBlob:{write:new Uint8Array([1])}}
                        }});
                        return {rejected:reply.getClientExtensionResults().largeBlob?.written === false};
                    } catch (e) {
                        return {rejected:e.name === 'NotSupportedError' || e.name === 'NotAllowedError',reason:e.name};
                    }
                }
                const credential = await navigator.credentials.get({signal,publicKey:{
                    challenge, rpId:'localhost', userVerification:'required',
                    allowCredentials:[{type:'public-key',id}],
                    extensions:internalKey ? {largeBlob:{read:true}} : {}
                }});
                const response = credential.response, largeBlob = credential.getClientExtensionResults().largeBlob;
                return {valid:client(credential,'get') && credential.id === encode(id) &&
                    response.authenticatorData.byteLength > 0 && response.signature.byteLength > 0,
                    handle:response.userHandle === null ? null : encode(response.userHandle),
                    emptyBlob:!!largeBlob && largeBlob.blob == null};
            } catch (e) {return {error:e.name, reason:e.message, attachment};}
        }
        """;

    private static async Task<Dictionary<string, bool>> CheckPasskeyFrames(CoreWebView2 core, string origin, CancellationToken token)
    {
        const string feature = "publickey-credentials-get";
        var cases = new (string Name, string Allow, bool Expected)[]
        {
            ("unlisted", "", false), ("listed", feature, true), ("none", feature + " 'none'", false),
            ("wrong", feature + " " + new Uri(core.Source).GetLeftPart(UriPartial.Authority), false),
            ("explicit", feature + " " + origin, true), ("source", feature + " 'src'", true),
            ("wildcard", "camera; " + feature + " *", true), ("create", "publickey-credentials-create", false)
        };
        var frames = new List<CoreWebView2Frame>();
        void Created(object? sender, CoreWebView2FrameCreatedEventArgs args) => frames.Add(args.Frame);
        core.FrameCreated += Created;
        try
        {
            var fixture = JsonSerializer.Serialize(cases.Select(test => new { src = origin + "/passkey-" + test.Name, allow = test.Allow }));
            await core.ExecuteScriptAsync($$"""
                window.loadedPolicies = 0;
                for (const {src,allow} of {{fixture}}) {
                    const frame = document.createElement('iframe');
                    if (allow) frame.allow = allow;
                    frame.src = src;
                    frame.onload = () => window.loadedPolicies++;
                    document.body.appendChild(frame);
                }
                """).WaitAsync(token);
            while (await core.ExecuteScriptAsync("window.loadedPolicies").WaitAsync(token) != cases.Length.ToString())
                await Task.Delay(35, token);
            var results = new Dictionary<string, bool>();
            foreach (var frame in frames)
            {
                var state = await frame.ExecuteScriptAsync("""
                    ({url:location.href,allowed:document.featurePolicy.allowsFeature('publickey-credentials-get')})
                    """).WaitAsync(token);
                using var reply = JsonDocument.Parse(state);
                var url = reply.RootElement.GetProperty("url").GetString();
                var test = cases.Single(c => url == origin + "/passkey-" + c.Name);
                var allowed = reply.RootElement.GetProperty("allowed").GetBoolean();
                Check(test.Expected == allowed, "Unexpected WebAuthn frame policy for " + test.Name);
                results.Add(test.Name, allowed);
            }
            Check(results.Count == cases.Length, "All independent frame policy decisions must be observable.");
            return results;
        }
        finally { core.FrameCreated -= Created; }
    }
}
