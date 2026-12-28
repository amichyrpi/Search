using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    internal static async Task ExerciseSavedPasswords(App app, CancellationToken token)
    {
        Check(app.IsTest, "Password manager fixtures require a disposable Search profile.");
        var data = Path.Combine(app.DataPath, "password-manager-" + Guid.NewGuid().ToString("N"));
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        var profile = window.CurrentProfile;
        var protection = new PasswordManagerProtection();
        var store = new WindowsSavedLoginStore(data, protection.Protect, protection.Unprotect);
        var proof = new PasswordProof();
        var prompts = 0;
        var confirmations = 0;
        var grant = false;
        var confirm = false;
        var copied = false;
        var confirmation = "";
        var export = Path.Combine(data, "synthetic-passwords.csv");
        TaskCompletionSource<bool>? pending = null;
        // The narrow match mode is mandatory on Windows. Do not expand
        // origin-scoped password choices to sibling subdomains.
        var fixture = "match-" + Guid.NewGuid().ToString("N");
        var admin = Site(fixture, "https://admin.vault-test.example");
        var qa = Site(fixture, "https://admin-qa.vault-test.example");
        var elsewhere = Site(fixture, "https://accounts.vault-test.example");
        try
        {
            Check(store.Save(admin, new("ada", "admin-fixture")) == SavedPasswordWriteResult.Saved &&
                store.Save(qa, new("ada", "qa-fixture")) == SavedPasswordWriteResult.Saved &&
                store.List(admin).Single().Site == admin && store.List(qa).Single().Site == qa &&
                store.List(elsewhere).Count == 0, "Sibling account names stay separate under exact host matching.");
        }
        finally { store.Clear(fixture); }
        var alpha = Site(profile, "https://alpha.example");
        var beta = Site(profile, "https://beta.example:444");
        var legacy = Site(profile, "https://legacy.example");
        var other = Site("other-profile", alpha.Origin);
        window.PasswordsForSmoke = new(store, proof, (_, isCurrent) =>
        {
            Check(isCurrent(), "Proof starts in the selected Passwords view.");
            prompts++;
            return pending?.Task ?? Task.FromResult(grant);
        }, message => { confirmation = message; confirmations++; return confirm; },
            value => copied = value == "alpha-secret-fixture", () => export);

        try
        {
            Check(store.Save(alpha, new("sample-alpha", "alpha-secret-fixture")) == SavedPasswordWriteResult.Saved &&
                store.Save(alpha, new("second-account", "second-secret-fixture")) == SavedPasswordWriteResult.Saved &&
                store.Save(alpha, new("sample-alpha", "duplicate-fixture")) == SavedPasswordWriteResult.Duplicate,
                "Adding a second account at one origin preserves the first and rejects duplicate usernames.");
            store.Save(other, new("separate-profile", "other-secret-fixture"));
            var legacyPath = WriteLegacyFixture(legacy, new("sample-legacy", "legacy-secret-fixture"), indexed: false);
            WriteLegacyFixture(beta, new("sample-beta", "beta-secret-fixture"), indexed: true);
            var reopened = new WindowsSavedLoginStore(data, protection.Protect, protection.Unprotect);
            var entries = reopened.List(profile, out var unlisted);
            Check(entries.Count == 3 && unlisted == 1 && protection.SecretReads == 0 &&
                reopened.List(alpha).Count == 2 &&
                reopened.List(other.Profile, out _).Single().Site == other,
                "A reopened store lists account metadata for the chosen profile without opening any password.");
            var raw = reopened.List(legacy).Single();
            Check(raw.UserName is null && protection.SecretReads == 0 &&
                store.Save(legacy, new("new-legacy-site-account", "coexisting-fixture")) == SavedPasswordWriteResult.Saved &&
                reopened.List(legacy).Count == 2,
                "A new account coexists with the unindexed account without reading its secret.");
            using (File.Open(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(reopened.Read(raw)?.UserName == "sample-legacy" && reopened.Contains(raw) &&
                    reopened.List(profile, out unlisted).Count == 4 && unlisted == 1,
                    "A temporary sharing conflict preserves the original and never exposes a partially indexed entry.");
            }
            Check(reopened.Read(raw)?.UserName == "sample-legacy", "The same selection remains readable after the file is released.");
            Check(reopened.List(profile, out unlisted).Count == 5 && unlisted == 0 &&
                reopened.List(legacy).Single(row => row.UserName == "sample-legacy").Revision == raw.Revision,
                "Opening an unindexed legacy account preserves its choice and indexes it beside a newer login.");
            var old = entries.Single(row => row.Site == beta);
            Check(reopened.Read(old)?.Password == "beta-secret-fixture" &&
                store.Save(beta, new("sample-beta", "replacement-fixture"), old) == SavedPasswordWriteResult.Saved &&
                !store.Remove(old) && store.Read(old) == null &&
                store.Save(beta, new("sample-beta", "stale-edit-fixture"), old) == SavedPasswordWriteResult.Changed,
                "Indexed legacy records can be read and edited, and stale rows cannot read, edit or remove their replacements.");
            var baseline = protection.SecretReads;

            window.Show();
            window.ShowSettingsCategory("Passwords");
            await Idle(window, token);
            var settingsTab = window.Active!;
            Click(window, "Open saved passwords");
            await Idle(window, token);
            Check(window.Active == settingsTab && settingsTab.Url == Address.Passwords &&
                Address.TryNavigate("search://passwords", out var typed) && typed.AbsoluteUri == Address.Passwords,
                "Settings opens the all-sites Passwords page in the same tab, at an internal address.");
            await window.StepPage(back: true, page: null);
            Check(window.Active == settingsTab && settingsTab.Url == Address.Settings, "Back returns to Settings.");
            await window.StepPage(back: false, page: null);
            await Idle(window, token);

            var view = VisualChildren(window).OfType<SavedPasswordsView>().Single();
            var list = Control<ListBox>(view, "Saved sites");
            var filter = Control<TextBox>(view, "Search sites and accounts");
            Check(list.Items.Count == 5 && protection.SecretReads == baseline, "Opening Passwords doesn’t read any password.");
            view.FilterSite(alpha);
            Check(list.Items.Count == 2 && list.SelectedItem is null &&
                list.Items.Cast<SavedPasswordEntry>().Select(row => row.DisplayLabel).Distinct().Count() == 2,
                "The site view displays both accounts with different labels and starts without a selection.");
            filter.Text = " SAMPLE-ALPHA ";
            Check(list.Items.Count == 1 && ((SavedPasswordEntry)list.Items[0]).Site == alpha,
                "Filtering matches the saved username, ignoring case and surrounding whitespace.");
            list.SelectedIndex = 0;
            Check(VisibleText(view, "••••••••••"), "The selected account shows a fixed mask by default.");
            Click(view, "Show password");
            Check(prompts == 1 && protection.SecretReads == baseline && VisibleText(view, "••••••••••"),
                "Denied reveal leaves the fixed mask and doesn’t read the password.");
            Click(view, "Copy password");
            Check(prompts == 2 && !copied && protection.SecretReads == baseline,
                "Denied copy doesn’t read a password or modify the test clipboard.");

            grant = true;
            Click(view, "Show password");
            Check(prompts == 3 && VisibleText(view, "alpha-secret-fixture"), "Verified reveal shows the selected password.");
            Click(view, "Hide password");
            Check(!VisibleText(view, "alpha-secret-fixture") && VisibleText(view, "••••••••••"), "Hide clears the revealed text.");
            Click(view, "Copy password");
            Check(prompts == 4 && copied, "Copy asks again and sends the selected password to the injected clipboard.");

            Click(view, "Show password");
            proof.SetSessionAvailable(false);
            await Idle(window, token);
            Check(!VisibleText(view, "alpha-secret-fixture") && VisibleText(view, "••••••••••"),
                "A locked session clears visible password text.");
            proof.SetSessionAvailable(true);

            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click(view, "Show password");
            var beforePending = protection.SecretReads;
            filter.Text = "second-account";
            list.SelectedIndex = 0;
            pending.SetResult(true);
            pending = null;
            await Idle(window, token);
            Check(list.Items.Count == 1 && ((SavedPasswordEntry)list.Items[0]).UserName == "second-account" &&
                protection.SecretReads == beforePending, "Changing accounts at the same origin during proof cancels the reveal.");
            Click(view, "Show password");
            Check(VisibleText(view, "second-secret-fixture"), "The other account reveals its own password.");

            filter.Text = "beta.example:444";
            Click(view, "Remove 1 saved password");
            Check(confirmations == 1 && store.List(beta).Count == 1, "Cancelling filtered removal leaves the entry in place.");
            confirm = true;
            grant = false;
            Click(view, "Remove 1 saved password");
            Check(confirmations == 2 && store.List(beta).Count == 1, "Denied proof leaves the confirmed batch in place.");
            grant = true;
            Click(view, "Remove 1 saved password");
            Check(store.List(beta).Count == 0 && store.List(alpha).Count == 2 &&
                store.List(legacy).Count == 2 && store.List(other).Count == 1,
                "Remove shown deletes the confirmed matches from the current profile.");

            filter.Text = alpha.Origin;
            Select("sample-alpha");
            var initial = store.List(alpha).Single(row => row.UserName == "sample-alpha");
            Click(view, "Edit saved login");
            view.UpdateLayout();
            Control<TextBox>(view, "Username (optional)").Text = "second-account";
            VisualChildren(view).OfType<PasswordBox>().Single().Password = "edited-fixture";
            Click(view, "Save login");
            Check(store.Contains(initial) && store.List(alpha).Count == 2, "Editing into another username leaves both accounts intact.");
            Control<TextBox>(view, "Username (optional)").Text = "renamed-alpha";
            Click(view, "Save login");
            var renamed = store.List(alpha).Single(row => row.UserName == "renamed-alpha");
            Check(renamed.AccountId == initial.AccountId && renamed.Revision != initial.Revision &&
                store.Read(renamed)?.Password == "edited-fixture" &&
                store.Read(store.List(alpha).Single(row => row.UserName == "second-account"))?.Password == "second-secret-fixture",
                "Editing one account keeps its identity and preserves the other account.");

            view.FilterSite(alpha);
            Click(view, "Add saved login");
            var readsBeforeTyping = (prompts, protection.SecretReads);
            ExerciseTypedPassword(view);
            Check((prompts, protection.SecretReads) == readsBeforeTyping, "A typed draft never requests proof or reads a saved secret.");
            Check(Control<TextBox>(view, "Site").Text == alpha.Origin, "Adding from a site view pre-fills its HTTPS origin.");
            Control<TextBox>(view, "Site").Text = "alpha.example:443/path";
            Control<TextBox>(view, "Username (optional)").Text = "renamed-alpha";
            const string draft = "Me\u0301lange-🔑";
            VisualChildren(view).OfType<PasswordBox>().Single().Password = draft;
            Click(view, "Show typed password");
            Click(view, "Save login");
            Check(store.Contains(renamed) && store.List(alpha).Count == 2, "Add leaves a duplicate account untouched.");
            Control<TextBox>(view, "Username (optional)").Text = " added-account ";
            Click(view, "Save login");
            Check(store.Read(store.List(alpha).Single(row => row.UserName == "added-account"))?.Password == draft &&
                draft != draft.Normalize() && list.Items.Count == 3,
                "Add saves the new account at the normalized origin without rewriting the password.");
            Select("added-account");
            Click(view, "Remove saved login");
            Check(confirmation.Contains("added-account", StringComparison.Ordinal) && store.Contains(renamed) &&
                list.Items.Count == 2 && store.List(alpha).All(row => row.UserName != "added-account"),
                "Confirmation identifies the selected account and removal leaves its neighbors intact.");

            filter.Clear();
            var imported = Site(profile, "https://imported.example");
            File.WriteAllText(export, "url,username,password\n" +
                "https://alpha.example/,renamed-alpha,ignored-fixture\n" +
                "https://alpha.example/,imported-alpha,other-import-fixture\n" +
                "https://alpha.example/,imported-alpha,ignored-fixture\n" +
                "https://imported.example/path,\"example,name\",\"fixture,with comma\"\n" +
                "http://imported.example/,unsupported,ignored-fixture\n");
            Click(view, "Import passwords from CSV");
            var import = Control<Button>(view, "Import passwords from CSV");
            using (var importTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                importTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                while (!import.IsEnabled) await Task.Delay(20, importTimeout.Token);
            }
            Check(store.Read(renamed)?.Password == "edited-fixture" && list.Items.Count == 6 &&
                store.Read(store.List(alpha).Single(row => row.UserName == "imported-alpha"))?.Password == "other-import-fixture" &&
                store.Read(store.List(imported).Single()) is { UserName: "example,name", Password: "fixture,with comma" },
                "Import keeps existing accounts, adds another at the same HTTPS origin and skips duplicate rows.");

            Click(view, "Remove all saved passwords");
            Check(list.Items.Count == 0 && store.List(other).Count == 1, "Remove all clears the shown profile and preserves other profiles.");

            // Exercise the same export through General, without discovering real browser data.
            window.TestBrowserImportSources = () => [];
            window.ShowSettingsCategory("General");
            await Idle(window, token);
            var bring = VisualChildren(window).OfType<Button>().Single(item => AutomationProperties.GetAutomationId(item) == "general.import");
            _ = window.Dispatcher.BeginInvoke(() => bring.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            Window? dialog;
            while ((dialog = app.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.Owner == window &&
                candidate.Title == "Bring things over")) == null) await Task.Delay(20, timeout.Token);
            try
            {
                var csvButton = Control<Button>(dialog, "Passwords CSV…");
                while (!csvButton.IsEnabled) await Task.Delay(20, timeout.Token);
                csvButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                while (store.List(imported).Count == 0) await Task.Delay(20, timeout.Token);
                Check(window.Library.LastImport("Passwords CSV") is { Passwords: > 0 } &&
                    window.Active?.Url == Address.Passwords && store.List(other).Count == 1 &&
                    store.Read(store.List(imported).Single())?.UserName == "example,name",
                    "General sends a selected passwords CSV to this profile's password manager.");
            }
            finally { if (dialog.IsVisible) dialog.Close(); }

            void Select(string account) => list.SelectedItem = list.Items.Cast<SavedPasswordEntry>().Single(row => row.UserName == account);
        }
        finally
        {
            window.CloseRequested();
        }

        static SavedLoginSite Site(string profile, string origin) => SavedLoginSite.For(profile, new Uri(origin), regular: true)!;
        static T Control<T>(DependencyObject root, string name) where T : FrameworkElement => VisualChildren(root).OfType<T>()
            .Single(item => AutomationProperties.GetName(item) == name);
        static void Click(DependencyObject root, string name) => Control<Button>(root, name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        static bool VisibleText(DependencyObject root, string text) => VisualChildren(root).OfType<TextBlock>()
            .Any(item => item.IsVisible && item.Text == text);

        string WriteLegacyFixture(SavedLoginSite site, SavedLogin login, bool indexed)
        {
            var scope = Encoding.UTF8.GetBytes("Search Saved Login v1\n" + profile + "\n" + site.Origin);
            var folder = Path.Combine(data, "SavedLogins", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile))));
            var filename = Convert.ToHexString(SHA256.HashData(scope)) + ".login";
            using var file = new BinaryWriter(File.Create(Path.Combine(folder, filename)));
            if (indexed)
            {
                var metadata = JsonSerializer.SerializeToUtf8Bytes(new { site.Origin, login.UserName, Revision = Guid.NewGuid() });
                var protectedMetadata = protection.Protect(metadata, Encoding.UTF8.GetBytes("Search Saved Login List v2\n" + profile));
                file.Write("SRCHLG2\0"u8);
                file.Write(protectedMetadata.Length);
                file.Write(protectedMetadata);
            }
            file.Write(protection.Protect(JsonSerializer.SerializeToUtf8Bytes(login), scope));
            return Path.Combine(folder, filename);
        }
    }

    private sealed class PasswordManagerProtection
    {
        private readonly Dictionary<Guid, (byte[] Bytes, byte[] Scope)> records = [];
        internal int SecretReads;

        internal byte[] Protect(byte[] bytes, byte[] scope)
        {
            var id = Guid.NewGuid();
            records.Add(id, (bytes.ToArray(), scope));
            return id.ToByteArray();
        }

        internal byte[] Unprotect(byte[] token, byte[] scope)
        {
            if (!records.TryGetValue(new Guid(token), out var record) || !record.Scope.AsSpan().SequenceEqual(scope))
                throw new CryptographicException("Synthetic storage scope mismatch.");
            if (scope.AsSpan().StartsWith("Search Saved Login v1\n"u8) ||
                scope.AsSpan().StartsWith("Search Saved Login v3\n"u8)) SecretReads++;
            return record.Bytes.ToArray();
        }
    }
}
