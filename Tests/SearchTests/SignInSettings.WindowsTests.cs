using System.Windows.Automation;
using System.Windows.Controls.Primitives;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSignInSettings(App app, CancellationToken token)
    {
        Check(app.IsTest && !app.AgentsEnabled, "Settings checks require a fresh disposable browser.");
        var prefs = app.Prefs;
        var before = (prefs.ProvePasswordFill, prefs.OffersMessageCodes, prefs.UsesSpaces, prefs.FillsPasswords, prefs.SavePasswords, prefs.FillsSavedAddresses);
        var window = app.OpenWindow(new WindowSession { Width = 1040, Height = 750 }, show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        try
        {
            prefs.ProvePasswordFill = prefs.OffersMessageCodes = false;
            prefs.UsesSpaces = true;
            prefs.SavePasswords = prefs.FillsSavedAddresses = false;
            async Task Show(string name)
            {
                window.ShowSettingsCategory(name);
                await Idle(window, token);
            }

            T Control<T>(string name) where T : FrameworkElement => VisualChildren(window).OfType<WpfSettings>()
                .SelectMany(view => VisualChildren(view).OfType<T>()).Single(item => AutomationProperties.GetName(item) == name);
            async Task Toggle(string name, bool on)
            {
                var item = Control<CheckBox>(name);
                Check(item.IsEnabled && item.IsChecked != on, "An available switch for " + name);
                item.IsChecked = on;
                item.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                await Idle(window, token);
            }
            await Show("Passwords");
            var passkeys = Control<Button>("Manage Windows passkeys");
            Check(passkeys.IsVisible && (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22631) || passkeys.IsEnabled),
                "Passwords exposes Windows passkey management independently of saved password filling.");
            Check(!VisualChildren(window).OfType<CheckBox>().Any(item =>
                    AutomationProperties.GetName(item) == "Offer passkeys"),
                "Windows exposes passkey management without implying Search can switch off WebAuthn prompts.");
            var passkeyHelp = Control<Button>("More about Offer passkeys");
            passkeyHelp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(VisualChildren(window).OfType<TextBlock>().Any(label =>
                    label.Text.Contains("Search cannot turn passkey prompts on or off", StringComparison.Ordinal)),
                "The passkey explanation identifies Windows and WebView2 as the owners of sign-in prompts.");
            passkeyHelp.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Toggle("Require Windows Hello to fill Search logins", true);
            await Toggle("Fill in sign-ins", false);
            Check(!prefs.FillsPasswords && !Control<CheckBox>("Require Windows Hello to fill Search logins").IsEnabled &&
                !Control<CheckBox>("Suggest strong passwords").IsEnabled, "Disabling sign-in filling gates dependent controls.");
            await Toggle("Fill in sign-ins", true);
            Check(Control<CheckBox>("Require Windows Hello to fill Search logins").IsChecked == true,
                "Enabling filling restores the verification choice.");
            Check(!Control<CheckBox>("Suggest strong passwords").IsEnabled, "Saving must be enabled for generation.");
            await Toggle("Offer to save sign-ins", true);
            Check(Control<CheckBox>("Suggest strong passwords").IsEnabled, "Generation is available with saving and filling.");
            await Toggle("Offer to save sign-ins", false);
            Check(!VisualChildren(window).OfType<CheckBox>().Any(item =>
                AutomationProperties.GetName(item) == "Fill in your contact details"),
                "Windows offers saved addresses without a separate Contacts integration.");
            var nativeAutofill = prefs.NativeAutofill;
            var settings = VisualChildren(window).OfType<WpfSettings>().Single();
            var find = Control<TextBox>("Find a setting");
            foreach (var query in new[] { "credit card", "cards.fill" })
            {
                find.Text = query;
                await WaitForSettingsSearch(window, settings, query, token);
                Check(Control<CheckBox>("Addresses and cards saved in Search").IsChecked == false &&
                    VisualChildren(settings).OfType<TextBlock>().Any(label =>
                        label.Text.Contains("choose a saved payment card", StringComparison.Ordinal)),
                    "A payment card search explains how to fill a card in Windows.");
            }
            settings.SwitchTo("Passwords");
            await Idle(window, token);
            await Toggle("Addresses and cards saved in Search", true);
            Check(prefs.FillsSavedAddresses && Control<Button>("Manage addresses and cards…").IsEnabled,
                "Saved addresses can be used without access to Windows Contacts.");
            Check(prefs.NativeAutofill == nativeAutofill &&
                Control<CheckBox>("Use WebView2 form autofill").IsChecked == nativeAutofill,
                "Address filling leaves WebView2 form storage unchanged.");
            await Toggle("Addresses and cards saved in Search", false);
            await Toggle("Offer codes from Messages", true);

            Check(prefs.ProvePasswordFill && prefs.OffersMessageCodes, "Both password switches update the live settings.");
            await Show("Spaces & Pins");
            Check(Control<Button>("Manage shared sign-ins").IsEnabled, "Space settings expose the shared site picker.");
            await Show("About");
            await Toggle("Let coding agents use Search", true);
            Check(app.AgentsEnabled && !app.HasAgent && Control<Button>("Copy command").IsEnabled,
                "Enabling the local connector only exposes its command.");
            await Toggle("Let coding agents use Search", false);
            Check(!app.AgentsEnabled, "The Settings switch removes the agent listener.");
            await Show("Passwords");
            await Toggle("Offer codes from Messages", false);
            await Toggle("Require Windows Hello to fill Search logins", false);

            // Exercise the real user-scoped Windows storage API with invented
            // values only. This folder belongs to the disposable test profile.
            var folder = Path.Combine(app.DataPath, "login-fixture-" + Guid.NewGuid().ToString("N"));
            var vault = new WindowsSavedLoginStore(folder);
            var first = SavedLoginSite.For("A", new Uri("https://one.example/login"), regular: true)!;
            var other = SavedLoginSite.For("B", new Uri("https://one.example/login"), regular: true)!;
            vault.Save(first, new SavedLogin("test-one", "synthetic-entry"));
            var saved = vault.List(first).Single();
            Check(vault.List(other).Count == 0 && new WindowsSavedLoginStore(folder).Read(saved) is
                { UserName: "test-one", Password: "synthetic-entry" }, "Protected logins survive a reopen within their own profile.");
            vault.Save(first, new SavedLogin("test-replaced", "updated-fixture"), saved);
            vault.Save(other, new SavedLogin("test-two", "second-fixture"));
            var secondProfile = vault.List(other).Single();
            Check(vault.Read(vault.List(first).Single())?.Password == "updated-fixture", "An edit replaces the selected account.");
            vault.Clear("A");
            Check(vault.List(first).Count == 0 && vault.Read(secondProfile)?.UserName == "test-two", "Clear only removes the chosen profile.");
            vault.Remove(secondProfile);
            Check(vault.Read(secondProfile) == null, "Removing an account forgets the stored login.");
        }
        finally
        {
            app.SetAgentsEnabled(false);
            (prefs.ProvePasswordFill, prefs.OffersMessageCodes, prefs.UsesSpaces, prefs.FillsPasswords, prefs.SavePasswords, prefs.FillsSavedAddresses) = before;
            if (!window.IsClosed) window.CloseRequested();
            app.PreferencesChanged();
        }
    }
}
