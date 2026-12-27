using System.Runtime.InteropServices;
using WindowsLauncher = global::Windows.System.Launcher;
using LauncherOptions = global::Windows.System.LauncherOptions;

namespace Search.Windows;

internal sealed partial class App
{
    internal Func<MailRoute, bool>? ConfirmMailForTest { get; set; }
    internal Action<MailRoute, Tab?>? DeliverMailForTest { get; set; }
    internal Func<Uri, Uri>? ComposePageForTest { get; set; }
    internal Func<string, DefaultBrowser.AssociationString, string?>? DefaultAssociationForTest { get; set; }

    private void OpenExternalMail(string raw) =>
        DeliverEmail(raw, window: null, source: null, userInitiated: true, external: true);

    internal async void DeliverEmail(string raw, BrowserWindow? window, Tab? source, bool userInitiated, bool external)
    {
        var provider = Prefs.EmailLinks;
        var choose = provider == Webmail.WindowsDefault && DefaultBrowser.PickMailApp;
        var route = Mail.Route(provider, raw, userInitiated, external, choose);
        if (route == null)
        {
            window?.Status("This email link couldn't be opened.");
            return;
        }
        // Smoke runs use the same tab and window routing with a local compose page.
        if (IsTest)
        {
            if (route.Confirm && ConfirmMailForTest?.Invoke(route) != true) return;
            DeliverMailForTest?.Invoke(route, source);
            if (route.Delivery == MailDelivery.Compose && ComposePageForTest is { } fixture)
                OpenComposeTarget(fixture(route.Target), window, source);
            return;
        }
        if (route.Confirm)
        {
            if (window == null || window.IsClosed) return;
            var question = route.Delivery == MailDelivery.Compose
                ? $"This page wants to start an email in {provider.Title()}. Open a draft?"
                : "Open an email app for this link?";
            if (MessageBox.Show(window, question, "Search", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes || window.IsClosed || Prefs.EmailLinks != provider) return;
        }
        if (route.Delivery == MailDelivery.Compose)
        {
            OpenComposeTarget(route.Target, window, source);
            return;
        }
        try
        {
            var options = new LauncherOptions
            {
                DisplayApplicationPicker = route.Delivery == MailDelivery.PickApp || DefaultBrowser.PickMailApp
            };
            if ((window ?? NextRegularWindow()) is { } owner)
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(owner).EnsureHandle();
                global::WinRT.Interop.InitializeWithWindow.Initialize(options, handle);
            }
            if (!await WindowsLauncher.LaunchUriAsync(route.Target, options))
                (window ?? NextRegularWindow())?.Status("No email app opened this link.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            (window ?? NextRegularWindow())?.Status("Windows couldn't open this email link.");
        }
    }

    private void OpenComposeTarget(Uri compose, BrowserWindow? window, Tab? source)
    {
        if (window == null) OpenExternal(compose.AbsoluteUri);
        else window.OpenCompose(compose, source);
    }
}

internal sealed partial class BrowserWindow
{
    internal void FollowEmailLink(string raw, Tab source, bool userInitiated = true)
    {
        if (closed || !MailDraft.IsMailto(raw)) return;
        app.DeliverEmail(raw, this, source, userInitiated, external: false);
    }

    internal void OpenCompose(Uri compose, Tab? source)
    {
        if (closed) return;
        if (PrivateWindow || Transient)
        {
            app.RegularWindow(CurrentProfile).OpenTab(compose.AbsoluteUri, isPrivate: false);
            return;
        }
        if (source != null && browser.Space.Tabs.Contains(source))
            Select(Mail.InsertCompose(browser.Space, source, compose));
        else OpenTab(compose.AbsoluteUri, isPrivate: false);
    }
}
