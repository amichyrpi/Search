using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private DNSRetry? dnsRetry;
    private DispatcherTimer? dnsTimer;
    private BrowserWindow? lookupWindow;
    private string? guessedHost;
    private bool browserGet;
    private bool watchingNetwork;

    private bool DNSVisible => visible && control.IsVisible && owner.WindowState != WindowState.Minimized;

    internal static bool IsLookupFailure(CoreWebView2WebErrorStatus error) =>
        error == CoreWebView2WebErrorStatus.HostNameNotResolved;

    private void ResetLookup()
    {
        CancelLookupWait();
        dnsRetry?.Stop();
        guessedHost = null;
    }

    private void BeginLookup(Uri url, bool redirected)
    {
        CancelLookupWait();
        dnsRetry?.Going(url);
        if (url.IdnHost != guessedHost) guessedHost = null;
        // WebView2 doesn't distinguish a GET form submission from a link in
        // NavigationStarting. Only replay loads Search itself issued as GETs.
        if (!redirected) browserGet = pending == url;
    }

    private void LookupFailed(Uri url)
    {
        dnsRetry ??= new();
        var guessed = guessedHost == url.IdnHost;
        var known = !guessed || !Tab.Private && History.Visits(owner.VisitLibrary.History, [url.IdnHost])[url.IdnHost] > 0;
        var message = dnsRetry.Failed(url, "GET", !browserGet, guessed, known, DNSVisible);
        if (dnsRetry.NextWait is { } wait)
        {
            control.IsVisibleChanged += LookupVisibilityChanged;
            WatchLookupWindow();
            if (!dnsRetry.WaitingForSight)
            {
                dnsTimer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = wait };
                dnsTimer.Tick += LookupTick;
                dnsTimer.Start();
                try
                {
                    NetworkChange.NetworkAddressChanged += AddressChanged;
                    watchingNetwork = true;
                }
                catch (NetworkInformationException) { }
            }
        }
        Fail(message);
    }

    private void WatchLookupWindow()
    {
        if (lookupWindow == owner) return;
        if (lookupWindow != null) lookupWindow.StateChanged -= LookupWindowChanged;
        lookupWindow = owner;
        lookupWindow.StateChanged += LookupWindowChanged;
    }

    private void LookupWindowChanged(object? sender, EventArgs args) => LookupShown();
    private void LookupVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => LookupShown();
    private void LookupShown()
    {
        WatchLookupWindow();
        if (dnsRetry?.WaitingForSight == true && DNSVisible) RetryLookup();
    }

    private void AddressChanged(object? sender, EventArgs args)
    {
        if (NetworkInterface.GetIsNetworkAvailable()) NetworkRestored();
    }

    internal void NetworkRestored()
    {
        if (owner.Dispatcher.HasShutdownStarted) return;
        var timer = dnsTimer;
        _ = owner.Dispatcher.BeginInvoke(() =>
        {
            if (timer != null && dnsTimer == timer && DNSVisible) RetryLookup();
        });
    }

    private void LookupTick(object? sender, EventArgs args)
    {
        if (sender != dnsTimer) return;
        dnsTimer?.Stop();
        RetryLookup();
    }

    private void RetryLookup()
    {
        if (disposed || dnsRetry?.Fire(DNSVisible) is not { } target) return;
        CancelLookupWait();
        if (Core is not { } core || navigationSite != target || Loading) return;
        try
        {
            pending = target;
            core.Navigate(Address.ForCopy(target));
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            pending = null;
            Fail(DNSRetry.GaveUp);
        }
    }

    private void CancelLookupWait()
    {
        if (dnsRetry == null) return;
        control.IsVisibleChanged -= LookupVisibilityChanged;
        if (lookupWindow != null) lookupWindow.StateChanged -= LookupWindowChanged;
        lookupWindow = null;
        dnsTimer?.Stop();
        dnsTimer = null;
        if (!watchingNetwork) return;
        watchingNetwork = false;
        NetworkChange.NetworkAddressChanged -= AddressChanged;
    }
}
