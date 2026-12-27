using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed record SignInSite(string Site, int CookieCount, IReadOnlyList<string> Places, bool Shared);
internal sealed record SignInKeeper(string Store, string Place);

internal sealed partial class App
{
    // Choices belong only to this device. Exclude them from both folder sync
    // and space imports. Never put cookie values or snapshots in our store.
    private readonly Dictionary<string, HashSet<string>> sharedSites = new();
    internal readonly SemaphoreSlim SignInGate = new(1, 1);
    internal readonly Dictionary<(string Profile, string Site), (string Digest, HashSet<string> Stores)> SignInVersions = [];
    private DispatcherTimer? sharedSignInTimer;

    internal bool RetainsSignInStore(string profile, string store) =>
        BrowsingDataStores(profile).Contains(store, StringComparer.OrdinalIgnoreCase) ||
        windows.Any(window => !window.IsClosed && window.HasSignInStorePage(store));

    internal HashSet<string> SharedSites(string profile)
    {
        if (!sharedSites.TryGetValue(profile, out var sites))
        {
            sites = store.Read<string[]>("shared-signins-" + profile, () => [])
                .Where(site => !string.IsNullOrEmpty(site) && SharedSignIns.Site(site) == site)
                .ToHashSet(StringComparer.Ordinal);
            sharedSites.Add(profile, sites);
        }
        if (sites.Count > 0) StartSignInTimer();
        return sites;
    }

    internal event Action<string>? SharedSitesChanged;

    internal void RememberSharedSites(string profile, HashSet<string> sites)
    {
        store.Write("shared-signins-" + profile, sites.Order(StringComparer.Ordinal).ToArray(), keepBackup: false);
        sharedSites[profile] = sites;
        if (sites.Count > 0) StartSignInTimer();
        else if (sharedSites.Values.All(s => s.Count == 0)) sharedSignInTimer?.Stop();
        SharedSitesChanged?.Invoke(profile);
    }

    // Sample opted-in profiles from a regular window, including their inactive stores.
    private void StartSignInTimer()
    {
        if (sharedSignInTimer == null)
        {
            sharedSignInTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            sharedSignInTimer.Tick += async (_, _) =>
            {
                if (exiting || !Prefs.UsesSpaces || SignInGate.CurrentCount == 0) return;
                foreach (var profile in sharedSites.Where(item => item.Value.Count > 0).Select(item => item.Key).ToArray())
                {
                    var window = windows.FirstOrDefault(w => !w.IsClosed && !w.PrivateWindow && !w.Transient &&
                        w.SpaceRows.Any(space => ProfileName(space.Profile) == profile));
                    if (window != null) await window.PrepareSharedSignInsAsync(profile, profile);
                }
            };
        }
        if (!sharedSignInTimer.IsEnabled) sharedSignInTimer.Start();
    }
}

internal sealed partial class BrowserWindow
{
    internal string CurrentSignInStore => browser.Space.SignInStore(CurrentProfile);

    internal bool HasSignInStorePage(string store) => web.Values.Concat(peekStacks.Values.SelectMany(stack => stack))
        .Any(page => !page.IsDisposed && !page.Tab.Private && page.RuntimeProfile.Equals(store, StringComparison.OrdinalIgnoreCase));

    private async Task<bool> DeleteSeparateSignInStore(string logicalProfile, string store)
    {
        await app.SignInGate.WaitAsync();
        try
        {
            if (app.IsExiting || closed) return false;
            if (app.RetainsSignInStore(logicalProfile, store)) return true;
            var target = await StoreProfileAsync(store);
            if (app.IsExiting || closed || target.IsInPrivateModeEnabled ||
                !target.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase)) return false;
            if (app.RetainsSignInStore(logicalProfile, store)) return true;
            target.Delete();
            app.ForgetSessionSignIn(store);
            app.Library(logicalProfile).SeparateExtensionStores?.Remove(store);
            app.Dirty();
            settingsProfiles.Remove(store);
            foreach (var (_, stores) in app.SignInVersions.Where(entry => entry.Key.Profile == logicalProfile)
                         .Select(entry => entry.Value))
                stores.Remove(store);
            return true;
        }
        catch (Exception error) when (SignInFailure(error)) { return false; }
        finally { app.SignInGate.Release(); }
    }

    private sealed record SignInJar(string Store, string[] Places, CoreWebView2 Core,
        ILookup<string, SignInCookie> Cookies)
    {
        internal string Place => Places.Length switch
        {
            0 => "Signed-in spaces",
            1 => Places[0],
            _ => "Signed-in spaces (" + string.Join(", ", Places) + ")"
        };
    }

    private sealed record SignInCookie(string Name, string Value, string Domain, string Path, bool Secure,
        bool HttpOnly, string? SameSite, double Expires, string? Priority, string? SourceScheme, int? SourcePort)
    {
        internal (string Domain, string Path, string Name) Key => (Domain, Path, Name);

        internal Dictionary<string, object> ToRequest(bool clear = false)
        {
            var cookie = new SessionCookieArchive.Cookie(Name, clear ? "" : Value, Domain, Path, Secure, HttpOnly, SameSite);
            var fields = cookie.ToRequest();
            if (clear) fields["expires"] = 1;
            else if (Expires >= 0) fields["expires"] = Expires;
            if (Priority != null) fields["priority"] = Priority;
            if (SourceScheme != null) fields["sourceScheme"] = SourceScheme;
            if (SourcePort != null) fields["sourcePort"] = SourcePort.Value;
            return fields;
        }
    }

    private bool MaySetSharedSignIns(string profile, string currentStore) =>
        !closed && !app.IsExiting && !app.IsRetiredProfile(profile) && !PrivateWindow && !Transient &&
        Active?.Private != true && Prefs.UsesSpaces &&
        CurrentProfile == profile && CurrentSignInStore == currentStore;

    private void AddSharedSignInChoice(StackPanel panel, TabPage target, Uri uri)
    {
        var profile = CurrentProfile;
        var store = CurrentSignInStore;
        bool Current()
        {
            if (target.IsDisposed || target.Tab.Private || peek != null || target != ActivePage ||
                target.Source != uri || !MaySetSharedSignIns(profile, store)) return false;
            var spaces = app.ProfileSpaces(profile).ToArray();
            return spaces.Length > 1 && spaces.Any(space => space.SeparateSignIns);
        }
        if (!Current() || SharedSignIns.Site(uri.IdnHost) is not { } site) return;

        var refreshing = false;
        var busy = false;
        var toggle = SiteCardMenu.AddSwitch(panel, "Share This Sign-In", app.SharedSites(profile).Contains(site), Change,
            help: "Signing in or out here changes it across spaces in this profile. Only cookies are shared.");
        toggle.Loaded += (_, _) => { app.SharedSitesChanged += Refresh; Refresh(profile); };
        toggle.Unloaded += (_, _) => app.SharedSitesChanged -= Refresh;

        void Refresh(string changedProfile)
        {
            if (changedProfile == profile) Update(toggle);
        }

        void Update(CheckBox control)
        {
            if (busy || closed) return;
            refreshing = true;
            control.IsEnabled = Current();
            control.IsChecked = control.IsEnabled && app.SharedSites(profile).Contains(site);
            refreshing = false;
        }

        async void Change(CheckBox control)
        {
            if (refreshing || busy) return;
            if (!Current()) { Update(control); return; }
            busy = true;
            control.IsEnabled = false;
            try
            {
                var choice = control.IsChecked == true ? new SignInChange(true)
                    : await WpfSettings.ConfirmStopAsync(this, this, site, Current);
                if (choice != null && Current())
                    await SetSharedSignInAsync(site, choice.Share, choice.KeepStore);
            }
            finally
            {
                busy = false;
                Update(control);
            }
        }
    }

    private async Task<List<SignInJar>> SignInJars(string profile)
    {
        var result = new List<SignInJar>();
        var places = app.ProfileSpaces(profile).ToLookup(s => s.SignInStore(profile), s => s.Name);
        foreach (var key in places.Select(group => group.Key).Prepend(profile).Distinct())
        {
            if (closed || app.IsExiting) throw new InvalidOperationException();
            var core = await StoreCoreAsync(key);
            if (core.Profile.IsInPrivateModeEnabled || !core.Profile.ProfileName.Equals(key, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected sign-in store changed.");
            result.Add(new(key, places[key].Distinct().ToArray(), core, await ReadSignInCookies(core)));
        }
        return result;
    }

    private static async Task<ILookup<string, SignInCookie>> ReadSignInCookies(CoreWebView2 core)
    {
        // This page endpoint is scoped to the WebView's store and exposes the
        // partition key, which CookieManager does not expose.
        using var limit = new CancellationTokenSource(CookieRestoreSessions.CloseLimit);
        using var reply = await SessionCookieArchive.ReadStoreCookies(core, limit.Token);
        var cookies = new List<(string Site, SignInCookie Cookie)>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var item in reply.RootElement.GetProperty("cookies").EnumerateArray())
        {
            if (SessionCookieArchive.Partitioned(item)) continue;
            var domain = item.GetProperty("domain").GetString()!;
            var name = item.GetProperty("name").GetString()!;
            var expires = item.GetProperty("session").GetBoolean() ? -1 : item.GetProperty("expires").GetDouble();
            if (name.Length == 0 || (expires >= 0 && expires <= now) || SharedSignIns.Site(domain) is not { } site) continue;
            cookies.Add((site, new(name, item.GetProperty("value").GetString()!, domain,
                item.GetProperty("path").GetString()!, item.GetProperty("secure").GetBoolean(),
                item.GetProperty("httpOnly").GetBoolean(), Text("sameSite"), expires, Text("priority"), Text("sourceScheme"),
                item.TryGetProperty("sourcePort", out var port) ? port.GetInt32() : null)));

            string? Text(string key) => item.TryGetProperty(key, out var field) ? field.GetString() : null;
        }
        return cookies.ToLookup(entry => entry.Site, entry => entry.Cookie, StringComparer.Ordinal);
    }

    internal async Task<IReadOnlyList<SignInSite>> SignInSitesAsync()
    {
        var profile = CurrentProfile;
        var current = CurrentSignInStore;
        if (!MaySetSharedSignIns(profile, current)) return [];
        await app.SignInGate.WaitAsync();
        try
        {
            if (!MaySetSharedSignIns(profile, current)) return [];
            var jars = await SignInJars(profile);
            if (!MaySetSharedSignIns(profile, current)) return [];
            var shared = app.SharedSites(profile);
            return jars.SelectMany(j => j.Cookies.Select(g => g.Key)).Concat(shared).Distinct()
                .Select(site => new SignInSite(site,
                    jars.SelectMany(j => j.Cookies[site]).Select(cookie => cookie.Key).Distinct().Count(),
                    jars.Where(j => j.Cookies.Contains(site)).SelectMany(j => j.Places.DefaultIfEmpty(j.Place)).Distinct().ToArray(),
                    shared.Contains(site)))
                .OrderByDescending(entry => entry.Shared).ThenBy(entry => entry.Site, StringComparer.Ordinal).ToArray();
        }
        finally { app.SignInGate.Release(); }
    }

    internal async Task<SignInKeeper?> SignInKeeperAsync(string site)
    {
        var profile = CurrentProfile;
        var current = CurrentSignInStore;
        if (SharedSignIns.Site(site) != site || !MaySetSharedSignIns(profile, current)) return null;
        await app.SignInGate.WaitAsync();
        try
        {
            if (!MaySetSharedSignIns(profile, current) || !app.SharedSites(profile).Contains(site)) return null;
            var jars = await SignInJars(profile);
            if (!MaySetSharedSignIns(profile, current)) return null;
            var source = SharedSignIns.Source(SiteSnapshots(jars, site), profile, current, null, enabling: true);
            var keeper = jars.First(jar => jar.Store == source);
            return keeper.Cookies.Contains(site) ? new(keeper.Store, keeper.Place) : null;
        }
        finally { app.SignInGate.Release(); }
    }

    internal async Task<bool> SetSharedSignInAsync(string site, bool share, string? keepStore = null)
    {
        var profile = CurrentProfile;
        var current = CurrentSignInStore;
        if (SharedSignIns.Site(site) != site || !MaySetSharedSignIns(profile, current)) return false;
        await app.SignInGate.WaitAsync();
        var sharingStarted = false;
        try
        {
            if (!MaySetSharedSignIns(profile, current)) return false;
            var chosen = new HashSet<string>(app.SharedSites(profile), StringComparer.Ordinal);
            if (chosen.Contains(site) == share) return keepStore == null;
            if (share)
            {
                var jars = await SignInJars(profile);
                if (!MaySetSharedSignIns(profile, current)) return false;
                var primary = jars[0];
                var snapshots = SiteSnapshots(jars, site);
                var source = SharedSignIns.Source(snapshots, profile, current, null, enabling: true) ?? profile;
                var wanted = jars.First(jar => jar.Store == source).Cookies[site];
                var digest = snapshots[source];
                if (!await CopySiteAsync(site, wanted, primary, digest)) return false;
                snapshots[profile] = digest;

                chosen.Add(site);
                app.RememberSharedSites(profile, chosen);
                sharingStarted = true;
                await SpreadSiteAsync(profile, site, jars, source, snapshots);
            }
            else
            {
                var jars = keepStore == null ? new List<SignInJar>() : await SignInJars(profile);
                if (!MaySetSharedSignIns(profile, current) || keepStore != null &&
                    !jars.Any(jar => jar.Store == keepStore && jar.Cookies.Contains(site))) return false;
                chosen.Remove(site);
                app.RememberSharedSites(profile, chosen);
                app.SignInVersions.Remove((profile, site));
                var copied = true;
                foreach (var jar in jars.Where(jar => jar.Store != keepStore))
                {
                    // This includes archives of inactive stores and takes
                    // place even when the live store read back empty.
                    try
                    {
                        if (!jar.Cookies.Contains(site)) app.ForgetSharedSignInCookieCopy(jar.Store, site);
                        copied &= await CopySiteAsync(site, [], jar, "");
                    }
                    catch (Exception error) when (SignInFailure(error)) { copied = false; }
                }
                return copied;
            }
            return true;
        }
        catch (Exception error) when (SignInFailure(error)) { return sharingStarted; }
        finally { app.SignInGate.Release(); }
    }

    internal async Task PrepareSharedSignInsAsync(string profile, string runtime)
    {
        if (closed || PrivateWindow || Transient || !Prefs.UsesSpaces || app.IsExiting) return;
        try
        {
            if (app.SharedSites(profile).Count == 0) return;
            await app.SignInGate.WaitAsync();
            try
            {
                if (app.IsRetiredProfile(profile) || app.SharedSites(profile).Count == 0 ||
                    !app.ProfileSpaces(profile).Any(space => space.SeparateSignIns)) return;
                var jars = await SignInJars(profile);
                if (closed || !Prefs.UsesSpaces || app.IsExiting || !jars.Any(j => j.Store == runtime)) return;
                foreach (var site in app.SharedSites(profile))
                {
                    var previous = app.SignInVersions.GetValueOrDefault((profile, site));
                    var snapshots = SiteSnapshots(jars, site);
                    if (SharedSignIns.Source(snapshots, profile, profile, previous.Digest, enabling: false, previous.Stores)
                        is not { } source) continue;
                    var digest = snapshots[source];
                    if (digest != previous.Digest)
                        await app.SaveSharedSignInCookieCopy(jars.First(jar => jar.Store == source).Core, site);
                    await SpreadSiteAsync(profile, site, jars, source, snapshots);
                }
            }
            finally { app.SignInGate.Release(); }
        }
        catch (Exception error) when (SignInFailure(error))
        {
            // A controller may have closed during the read. Retry on the next
            // refresh without treating a failed read as a sign-out.
        }
    }

    internal static bool SignInFailure(Exception error) => error is InvalidOperationException or ArgumentException or
        COMException or IOException or UnauthorizedAccessException or NotImplementedException or NotSupportedException or
        JsonException or KeyNotFoundException or TimeoutException or OperationCanceledException;

    private static Dictionary<string, string> SiteSnapshots(List<SignInJar> jars, string site) =>
        jars.ToDictionary(jar => jar.Store, jar => Fingerprint(jar.Cookies[site]), StringComparer.Ordinal);

    private async Task SpreadSiteAsync(string profile, string site, List<SignInJar> jars, string source,
        Dictionary<string, string> snapshots)
    {
        var wanted = jars.First(jar => jar.Store == source).Cookies[site];
        var digest = snapshots[source];
        var confirmed = snapshots.Where(entry => entry.Value == digest)
            .Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        // Record the version and confirmations before copying. A partial write
        // must never become the next source, including a failed profile copy.
        app.SignInVersions[(profile, site)] = (digest, confirmed);
        foreach (var target in jars)
        {
            if (closed || app.IsExiting || !Prefs.UsesSpaces) return;
            if (confirmed.Contains(target.Store) || !app.RetainsSignInStore(profile, target.Store)) continue;
            try
            {
                if (await CopySiteAsync(site, wanted, target, digest)) confirmed.Add(target.Store);
            }
            catch (Exception error) when (SignInFailure(error))
            {
                // Retry unconfirmed stores at the next refresh.
            }
            if (target.Store == profile && !confirmed.Contains(profile)) return;
        }
    }

    private async Task<bool> CopySiteAsync(string site, IEnumerable<SignInCookie> wanted, SignInJar target, string digest)
    {
        var present = target.Cookies[site].ToLookup(cookie => cookie.Key);
        var desired = wanted.ToLookup(cookie => cookie.Key);
        // Expire only the exact unpartitioned identity. CookieManager's
        // deletion API lacks a partition selector.
        var changes = present.Where(group => !desired.Contains(group.Key)).SelectMany(group => group)
            .Select(cookie => cookie.ToRequest(clear: true))
            .Concat(wanted.Where(cookie => !present[cookie.Key].Contains(cookie)).Select(cookie => cookie.ToRequest())).ToArray();
        if (changes.Length == 0) return true;
        app.ForgetSharedSignInCookieCopy(target.Store, site);
        foreach (var batch in changes.Chunk(128))
        {
            if (closed || app.IsExiting) return false;
            await target.Core.CallDevToolsProtocolMethodAsync("Network.setCookies", JsonSerializer.Serialize(new { cookies = batch }))
                .WaitAsync(CookieRestoreSessions.CloseLimit);
        }
        if (Fingerprint((await ReadSignInCookies(target.Core))[site]) != digest) return false;
        await app.SaveSharedSignInCookieCopy(target.Core, site);
        return true;
    }

    private static string Fingerprint(IEnumerable<SignInCookie> cookies)
    {
        var ordered = cookies.OrderBy(cookie => cookie.Domain, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.Path, StringComparer.Ordinal).ThenBy(cookie => cookie.Name, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.SourceScheme, StringComparer.Ordinal).ThenBy(cookie => cookie.SourcePort).ToArray();
        if (ordered.Length == 0) return "";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ordered);
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
