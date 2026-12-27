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
        var export = Path.Combine(data, "synthetic-passwords.csv");
        TaskCompletionSource<bool>? pending = null;
        var alpha = Site(profile, "https://alpha.example");
        var beta = Site(profile, "https://beta.example:444");
        var legacy = Site(profile, "https://legacy.example");
        var other = Site("other-profile", alpha.Origin);
        window.PasswordsForSmoke = new(store, proof, (_, isCurrent) =>
        {
            Check(isCurrent(), "Proof starts in the selected Passwords view.");
            prompts++;
            return pending?.Task ?? Task.FromResult(grant);
        }, _ => { confirmations++; return confirm; }, value => copied = value == "alpha-secret-fixture", () => export);

        try
        {
            store.Save(alpha, new("sample-alpha", "alpha-secret-fixture"));
            store.Save(beta, new("sample-beta", "beta-secret-fixture"));
            store.Save(other, new("separate-profile", "other-secret-fixture"));
            WriteLegacyFixture();
            var reopened = new WindowsSavedLoginStore(data, protection.Protect, protection.Unprotect);
            var entries = reopened.List(profile, out var unlisted);
            Check(entries.Count == 2 && unlisted == 1 && protection.SecretReads == 0 &&
                reopened.List(other.Profile, out _).Single().Site == other,
                "A reopened store lists account metadata for the chosen profile without opening any password.");
            Check(reopened.Read(legacy)?.UserName == "sample-legacy" &&
                reopened.List(profile, out unlisted).Count == 3 && unlisted == 0,
                "Reading an older login at its known origin adds it to the manager.");
            var old = entries.Single(row => row.Site == beta);
            store.Save(beta, new("sample-beta", "replacement-fixture"));
            Check(!store.Remove(old) && store.Read(old) == null, "A stale row can’t read or remove a replacement login.");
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
            Check(list.Items.Count == 3 && protection.SecretReads == baseline, "Opening Passwords doesn’t read any password.");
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
            filter.Text = "beta.example:444";
            pending.SetResult(true);
            pending = null;
            await Idle(window, token);
            Check(list.Items.Count == 1 && ((SavedPasswordEntry)list.Items[0]).Site == beta &&
                protection.SecretReads == beforePending, "Changing the search during proof cancels a stale reveal.");

            Click(view, "Remove 1 saved password");
            Check(confirmations == 1 && store.Contains(beta), "Cancelling filtered removal leaves the entry in place.");
            confirm = true;
            grant = false;
            Click(view, "Remove 1 saved password");
            Check(confirmations == 2 && store.Contains(beta), "Denied proof leaves the confirmed batch in place.");
            grant = true;
            Click(view, "Remove 1 saved password");
            Check(!store.Contains(beta) && store.Contains(alpha) && store.Contains(legacy) && store.Contains(other),
                "Remove shown deletes the confirmed matches in the current profile only.");

            filter.Clear();
            Click(view, "Add saved login");
            Control<TextBox>(view, "Site").Text = "new.example:8443/path";
            Control<TextBox>(view, "Username (optional)").Text = " added-account ";
            VisualChildren(view).OfType<PasswordBox>().Single().Password = "created-fixture";
            Click(view, "Save login");
            var added = Site(profile, "https://new.example:8443");
            Check(store.Read(added)?.UserName == "added-account" && list.Items.Count == 3,
                "Add saves and lists the normalized HTTPS origin and account through the existing store.");
            list.SelectedItem = list.Items.Cast<SavedPasswordEntry>().Single(item => item.Site == added);
            Click(view, "Remove saved login");
            Check(!store.Contains(added) && list.Items.Count == 2, "Removing a selected login updates the site list.");

            var imported = Site(profile, "https://imported.example");
            File.WriteAllText(export, "url,username,password\n" +
                "https://alpha.example/,duplicate,ignored-fixture\n" +
                "https://imported.example/path,\"example,name\",\"fixture,with comma\"\n" +
                "http://imported.example/,unsupported,ignored-fixture\n");
            Click(view, "Import passwords from CSV");
            var import = Control<Button>(view, "Import passwords from CSV");
            using (var importTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                importTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                while (!import.IsEnabled) await Task.Delay(20, importTimeout.Token);
            }
            Check(store.Read(alpha)?.UserName == "sample-alpha" && list.Items.Count == 3 &&
                store.Read(imported) is { UserName: "example,name", Password: "fixture,with comma" },
                "Import accepts quoted CSV fields and HTTPS origins, and skips existing sites and unsupported rows.");

            Click(view, "Remove all saved passwords");
            Check(list.Items.Count == 0 && store.Contains(other), "Remove all clears the shown profile and preserves other profiles.");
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

        void WriteLegacyFixture()
        {
            var scope = Encoding.UTF8.GetBytes("Search Saved Login v1\n" + profile + "\n" + legacy.Origin);
            var folder = Path.Combine(data, "SavedLogins", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile))));
            var filename = Convert.ToHexString(SHA256.HashData(scope)) + ".login";
            var clear = JsonSerializer.SerializeToUtf8Bytes(new SavedLogin("sample-legacy", "legacy-secret-fixture"));
            File.WriteAllBytes(Path.Combine(folder, filename), protection.Protect(clear, scope));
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
            if (scope.AsSpan().StartsWith("Search Saved Login v1\n"u8)) SecretReads++;
            return record.Bytes.ToArray();
        }
    }
}
