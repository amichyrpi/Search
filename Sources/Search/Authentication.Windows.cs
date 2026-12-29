using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed class AuthenticationDialog : Window
{
    private readonly StackPanel body = new() { Margin = new Thickness(22) };
    internal readonly TextBox NameField = new() { MaxLength = 512 };
    internal readonly PasswordBox Secret = new() { MaxLength = 4096 };
    internal readonly CheckBox Remember = new() { Content = "Remember this sign-in" };
    internal readonly ComboBox Identities = new() { DisplayMemberPath = nameof(ClientIdentity.Label) };

    private AuthenticationDialog(Window owner, string title, string origin)
    {
        Owner = owner;
        Title = title;
        ShowInTaskbar = false;
        Content = body;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        body.Children.Add(new TextBlock { Text = origin, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
    }

    private void Note(string text) => body.Children.Add(new TextBlock
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6), MaxHeight = 100
    });

    private void Actions(string label)
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        body.Children.Add(actions);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) });
        var accept = new Button { Content = label, IsDefault = true, Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(8, 0, 0, 0) };
        accept.Click += (_, _) => DialogResult = true;
        actions.Children.Add(accept);
    }

    internal AuthenticationDialog(Window owner, HttpAuthSpace space, bool retry, bool canRemember,
        bool proxy = false, bool shareWithBackground = false)
        : this(owner, proxy ? "Sign in to your HTTP proxy" : "Sign in to a website", space.Origin)
    {
        if (proxy) Note("Use your proxy credentials only. Search won’t save them to disk.");
        else if (space.Realm != null) Note("Site message: “" + space.Realm + "”");
        if (space.Origin.StartsWith("http://", StringComparison.Ordinal))
            Note("This connection is not secure. Others may be able to read your sign-in.");
        if (retry) Note("That wasn't accepted. Try again.");
        Note("Name");
        AutomationProperties.SetName(NameField, "Name");
        body.Children.Add(NameField);
        Note("Password");
        AutomationProperties.SetName(Secret, "Password");
        body.Children.Add(Secret);
        Remember.Margin = new Thickness(0, 12, 0, 0);
        Remember.IsEnabled = canRemember;
        Remember.ToolTip = canRemember ? "Save in Search Passwords for this website and realm." : "This sign-in is for this session only.";
        if (proxy && shareWithBackground)
        {
            Remember.Content = "Also use for Search’s background requests until exit";
            Remember.ToolTip = "Only for this regular HTTP proxy.";
            Remember.IsEnabled = true;
        }
        if (!proxy || shareWithBackground) body.Children.Add(Remember);
        Actions("Sign In");
        Loaded += (_, _) => NameField.Focus();
    }

    internal AuthenticationDialog(Window owner, string authority, ClientIdentity[] choices)
        : this(owner, "Choose a client certificate", authority)
    {
        Note("Choose a certificate to identify yourself to this site. It is sent only if you continue.");
        Identities.ItemsSource = choices;
        Identities.SelectedIndex = 0;
        AutomationProperties.SetName(Identities, "Client certificate");
        body.Children.Add(Identities);
        Actions("Continue");
    }
}

internal sealed partial class TabPage
{
    private static readonly ClientCertificateChoices RegularCertificates = new();
    private readonly ClientCertificateChoices privateCertificates = new();
    private readonly Dictionary<HttpAuthSpace, int> signInAttempts = [];
    private int proxyAttempts;
    private TaskCompletionSource<bool>? authenticationReady;
    private AuthenticationDialog? authenticationDialog;
    private bool declinedCertificate;
    private (string Host, int Port, TaskCompletionSource<ClientIdentity?> Answer)? certificateQuestion;

    private bool CanAskForAuthentication => !disposed && visible && control.IsVisible && !owner.IsClosed && owner.IsVisible &&
        owner.WindowState != WindowState.Minimized && (owner.Active == Tab || IsPeek);

    private void UpdateAuthenticationVisibility()
    {
        if (CanAskForAuthentication)
        {
            if (owner.IsActive || app.IsTest) authenticationReady?.TrySetResult(true);
        }
        else if (authenticationReady?.Task.IsCompleted == true) CancelAuthentication();
    }

    private void CancelAuthentication()
    {
        authenticationReady?.TrySetResult(false);
        authenticationReady = null;
        certificateQuestion?.Answer.TrySetResult(null);
        certificateQuestion = null;
        if (authenticationDialog is { IsVisible: true } dialog) dialog.Close();
        authenticationDialog = null;
    }

    private void ResetAuthentication(bool userNavigation)
    {
        CancelAuthentication();
        signInAttempts.Clear();
        proxyAttempts = 0;
        if (userNavigation) declinedCertificate = false;
    }

    // Leave the WebView2 callback before starting any modal UI. A background
    // challenge can wait for its own tab but cannot appear over another tab.
    private async Task<bool> WaitToAsk(TaskCompletionSource<bool> ready)
    {
        authenticationReady = ready;
        await Dispatcher.Yield(DispatcherPriority.Background);
        var window = owner;
        void Activated(object? sender, EventArgs args) => UpdateAuthenticationVisibility();
        void Visible(object sender, DependencyPropertyChangedEventArgs args) => UpdateAuthenticationVisibility();
        window.Activated += Activated;
        control.IsVisibleChanged += Visible;
        try
        {
            if (CanAskForAuthentication && (window.IsActive || app.IsTest)) ready.TrySetResult(true);
            return await ready.Task && owner == window && authenticationReady == ready && CanAskForAuthentication &&
                (window.IsActive || app.IsTest);
        }
        finally
        {
            window.Activated -= Activated;
            control.IsVisibleChanged -= Visible;
        }
    }

    private static bool AuthenticationUnavailable(Exception error) => WindowsSavedLoginStore.Unavailable(error) ||
        error is InvalidOperationException or COMException or OperationCanceledException or ArgumentException;

    private async void SignInRequested(object? sender, CoreWebView2BasicAuthenticationRequestedEventArgs args)
    {
        var privateRoute = Tab.Private || owner.PrivateWindow;
        var proxy = ProxyWindows.IsProxyAuthentication(args.Uri, privateRoute);
        if (disposed || authenticationReady != null ||
            !Uri.TryCreate(args.Uri, UriKind.Absolute, out var server) || app.IsTest && !server.IsLoopback ||
            HttpAuthSpace.Parse(server, args.Challenge) is not { } space ||
            proxy && (!CanAskForAuthentication || !ProxyWindows.CanAskForProxyLogin(server, navigationSite ?? Source, space)) ||
            !visible && !HTTPAuthentication.forPage((navigationSite ?? Source)?.IdnHost, server.IdnHost))
        {
            args.Cancel = true;
            return;
        }
        var attempts = proxy ? proxyAttempts : signInAttempts.GetValueOrDefault(space);
        using var deferral = args.GetDeferral();
        var submitted = false;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AuthenticationDialog? dialog = null;
        try
        {
            var shareWithBackground = proxy && !privateRoute && !owner.Transient && !IsPeek &&
                Core?.Profile.IsInPrivateModeEnabled == false;
            // A repeat challenge can reject a credential the user also offered
            // for regular background requests. Forget it even on cancellation.
            if (shareWithBackground && attempts > 0) ProxyWindows.SetRegularLogin(server, null);
            if (attempts >= 2 || !await WaitToAsk(ready)) return;
            var window = owner;
            var site = proxy ? null : SavedLoginSite.ForHttp(Profile, space, navigationSite ?? Source,
                !app.IsTest && !Tab.Private && !owner.PrivateWindow && !owner.Transient && !IsPeek && !passwordCertificateError &&
                Profile == owner.CurrentProfile && !app.IsRetiredProfile(Profile) && Core?.Profile.IsInPrivateModeEnabled == false);
            bool Current() => authenticationReady == ready && CanAskForAuthentication && owner == window &&
                (site == null || !passwordCertificateError && Profile == owner.CurrentProfile && !app.IsRetiredProfile(Profile) &&
                    space.CanRemember(navigationSite ?? Source, true));

            var store = site == null ? null : new WindowsSavedLoginStore(app.DataPath);
            var entries = site == null ? [] : store!.ListSignIns(site);
            dialog = authenticationDialog = new AuthenticationDialog(window, space, attempts > 0, site != null,
                proxy, shareWithBackground);
            if (entries.FirstOrDefault() is { } kept)
            {
                dialog.NameField.Text = kept.UserName ?? "";
                dialog.Remember.IsChecked = true;
                var proof = app.Prefs.ProvePasswordFill;
                await PasswordProofWindows.Shared.Proof.FillAsync(window, proof,
                    () => Current() && proof == app.Prefs.ProvePasswordFill,
                    () => PasswordProofWindows.Verify(window, space.Origin, Current),
                    () => store!.Contains(kept), () => store!.Read(kept),
                    login => { dialog.Secret.Password = login.Password; return Task.FromResult(true); });
            }
            if (!Current() || dialog.ShowDialog() != true || !Current()) return;
            var login = new SavedLogin(dialog.NameField.Text, dialog.Secret.Password);
            if (login.UserName.Length == 0 && login.Password.Length == 0) return;
            if (proxy && (login.UserName.Length == 0 || login.UserName.Contains(':') ||
                login.UserName.Any(char.IsControl) || login.Password.Any(char.IsControl))) return;
            if (store != null && site != null)
            {
                try
                {
                    if (!SubmitSignIn(store, site, entries, login, dialog.Remember.IsChecked == true))
                        owner.Status("The saved sign-in changed. This sign-in is for this session only.");
                    PasswordProofWindows.Shared.Proof.Invalidate();
                }
                catch (Exception error) when (WindowsSavedLoginStore.Unavailable(error))
                {
                    owner.Status("Search couldn't update this sign-in. It will be used for this session.");
                }
            }
            args.Response.UserName = login.UserName;
            args.Response.Password = login.Password;
            submitted = true;
            if (proxy)
            {
                proxyAttempts++;
                if (shareWithBackground)
                    ProxyWindows.SetRegularLogin(server, dialog.Remember.IsChecked == true
                        ? new System.Net.NetworkCredential(login.UserName, login.Password) : null);
            }
            else signInAttempts[space] = attempts + 1;
        }
        catch (Exception error) when (AuthenticationUnavailable(error)) { }
        finally
        {
            if (!submitted)
                try { args.Cancel = true; }
                catch (Exception error) when (AuthenticationUnavailable(error)) { }
            dialog?.Secret.Clear();
            if (authenticationReady == ready) CancelAuthentication();
        }
    }

    internal static bool SubmitSignIn(WindowsSavedLoginStore store, SavedLoginSite site,
        IReadOnlyList<SavedPasswordEntry> entries, SavedLogin login, bool remember)
    {
        if (site.Http == null || entries.Any(entry => entry.Site != site)) return false;
        var existing = entries.FirstOrDefault(entry => entry.UserName == login.UserName);
        if (remember) return login.Password.Length == 0 || login.IsValid &&
            store.Save(site, login, existing) == SavedPasswordWriteResult.Saved;
        var removed = true;
        foreach (var entry in entries.Where(item => item == existing || item == entries[0]))
            removed &= store.Remove(entry);
        return removed;
    }

    private async void CertificateRequested(object? sender, CoreWebView2ClientCertificateRequestedEventArgs args)
    {
        // Handled with no selection continues without identifying the user.
        args.Handled = true;
        if (disposed || app.IsTest || args.IsProxy || owner.Transient || declinedCertificate) return;
        using var deferral = args.GetDeferral();
        try
        {
            var offered = args.MutuallyTrustedCertificates.Select(cert =>
            {
                var id = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(cert.ToPemEncoding())));
                return (Certificate: cert, Identity: new ClientIdentity(id, cert.DisplayName, cert.Issuer,
                    cert.ValidFrom.ToUniversalTime(), cert.ValidTo.ToUniversalTime()));
            }).ToArray();
            var eligible = ClientIdentity.Eligible(offered.Select(pair => pair.Identity), DateTime.UtcNow);
            if (eligible.Length == 0) return;
            var navigation = currentNavigationId;
            var choice = await ChooseCertificate(args.Host, args.Port, eligible);
            if (!disposed && navigation == currentNavigationId && choice != null &&
                ClientIdentity.Eligible(eligible, DateTime.UtcNow).Contains(choice))
                args.SelectedCertificate = offered.First(pair => pair.Identity == choice).Certificate;
        }
        catch (Exception error) when (AuthenticationUnavailable(error)) { }
    }

    internal async Task<ClientIdentity?> ChooseCertificate(string host, int port, ClientIdentity[] eligible)
    {
        if (declinedCertificate || eligible.Length == 0) return null;
        var choices = Tab.Private || owner.PrivateWindow || IsPeek ? privateCertificates : RegularCertificates;
        if (choices.Recall(runtimeProfile, host, port, eligible) is { } remembered) return remembered;
        if (certificateQuestion is { } existing)
        {
            if (existing.Host != host || existing.Port != port) return null;
            var answer = await existing.Answer.Task;
            return eligible.FirstOrDefault(c => c.Fingerprint == answer?.Fingerprint);
        }
        if (authenticationReady != null) return null;
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<ClientIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        certificateQuestion = (host, port, reply);
        try
        {
            if (!await WaitToAsk(ready)) return null;
            var authority = new UriBuilder("https", host, port).Uri.GetLeftPart(UriPartial.Authority);
            var dialog = authenticationDialog = new AuthenticationDialog(owner, authority, eligible);
            var accepted = dialog.ShowDialog() == true;
            if (authenticationReady != ready || !CanAskForAuthentication) return null;
            if (!accepted || dialog.Identities.SelectedItem is not ClientIdentity selected)
            {
                declinedCertificate = true;
                return null;
            }
            choices.Remember(runtimeProfile, host, port, selected);
            reply.TrySetResult(selected);
            return selected;
        }
        finally
        {
            if (authenticationReady == ready) CancelAuthentication();
        }
    }
}
