using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed class CookiePolls
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, (DateTimeOffset Until, DateTimeOffset? Scroll)> active =
        new(StringComparer.OrdinalIgnoreCase);

    internal bool Idle => active.Count == 0;
    internal bool Contains(string name) => active.ContainsKey(name);
    internal void Remove(string name) => active.Remove(name);

    internal bool Arm(string name, DateTimeOffset now, bool scroll = false)
    {
        var (until, last) = active.GetValueOrDefault(name);
        if (scroll && last is { } previous && now >= previous && now - previous < TimeSpan.FromSeconds(1))
            return false;
        var expires = now.AddMinutes(1);
        active[name] = (expires > until ? expires : until, scroll ? now : last);
        return true;
    }

    internal void Expire(DateTimeOffset now, Func<string, bool> needsRetry)
    {
        foreach (var (name, activity) in active)
            if (activity.Until <= now && !needsRetry(name)) active.Remove(name);
    }
}

internal sealed class CookieWriteRetries
{
    private readonly Dictionary<string, (int Count, DateTimeOffset Due)> pending = new(StringComparer.OrdinalIgnoreCase);
    internal static TimeSpan Delay(int failures) => TimeSpan.FromSeconds(failures <= 0 ? 0 :
        Math.Min(300, 5 << Math.Min(failures - 1, 6)));

    internal void Failed(string name, DateTimeOffset now)
    {
        int count = Math.Min(7, pending.GetValueOrDefault(name).Count + 1);
        pending[name] = (count, now + Delay(count));
    }

    internal DateTimeOffset? Due(string name) => pending.TryGetValue(name, out var item) ? item.Due : null;
    internal void Succeeded(string name) => pending.Remove(name);
}

// A WebView2 profile can outlive its browser process. Only restore once per
// process so another tab cannot revive a cookie the user has just signed out of.
internal sealed class CookieRestoreSessions
{
    internal static readonly TimeSpan RestoreLimit = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(3);
    private readonly Dictionary<string, (uint Process, Task Ready)> entries = new(StringComparer.OrdinalIgnoreCase);

    internal Task BeforeLoad(CoreWebView2 core, SessionCookieArchive archive, bool resume)
    {
        var name = core.Profile.ProfileName;
        var process = core.BrowserProcessId;
        if (process == 0 || core.Profile.IsInPrivateModeEnabled) return Task.CompletedTask;
        var restarted = entries.TryGetValue(name, out var previous);
        if (restarted && previous.Process == process) return previous.Ready;
        var ready = restarted || resume ? Restore() : Task.CompletedTask;
        entries[name] = (process, ready);
        return ready;

        async Task Restore()
        {
            using var limit = new CancellationTokenSource(RestoreLimit);
            try { await archive.Restore(core, limit.Token); }
            catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
        }
    }

    internal Task Ready(string name) => entries.TryGetValue(name, out var entry) ? entry.Ready : Task.CompletedTask;
    internal void Remove(string name) => entries.Remove(name);
}

internal sealed class SessionCookieArchive(string dataPath)
{
    internal static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);
    internal static bool Fresh(TimeSpan age) => age >= TimeSpan.FromMinutes(-1) && age <= KeepFor;
    internal CookieWriteRetries Retries { get; } = new();
    private const int MaxCookieCount = 10000;
    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly string folder = Path.Combine(dataPath, "SessionCookies");
    private readonly Dictionary<string, Snapshot> written = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> versions = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record Cookie(string Name, string Value, string Domain, string Path, bool Secure, bool HttpOnly,
        string? SameSite)
    {
        internal Uri? Address => RequestAddress(Domain, Path, Secure);

        internal Dictionary<string, object> ToRequest()
        {
            var fields = new Dictionary<string, object>
            {
                ["name"] = Name, ["value"] = Value, ["url"] = Address!.AbsoluteUri,
                ["path"] = Path, ["secure"] = Secure, ["httpOnly"] = HttpOnly
            };
            // Leaving domain unset tells Chromium to recreate a host-only cookie.
            if (Domain.StartsWith('.')) fields["domain"] = Domain;
            if (SameSite is "Strict" or "Lax" or "None") fields["sameSite"] = SameSite;
            return fields;
        }
    }

    private sealed record Snapshot(DateTimeOffset Saved, Cookie[] Cookies);

    internal async Task Save(CoreWebView2 core, CancellationToken token)
    {
        var profile = core.Profile;
        if (!Accepts(profile)) return;
        var name = profile.ProfileName;
        var version = versions.GetValueOrDefault(name);
        var candidates = await profile.CookieManager.GetCookiesAsync(null).WaitAsync(token);
        // The native cookie list omits partition identity. Re-query its scopes
        // through this WebView's page endpoint and never copy partitioned cookies.
        // Read each COM property once and build one URI per distinct scope.
        // Count before deduplication so repeated entries still obey the cap.
        var keys = new HashSet<(string Name, string Value, string Domain, string Path)>();
        var scopes = new HashSet<(string Domain, string Path, bool Secure)>();
        var count = 0;
        foreach (var cookie in candidates)
        {
            if (!cookie.IsSession) continue;
            if (++count > MaxCookieCount) { Forget(name); return; }
            var domain = cookie.Domain;
            var path = cookie.Path;
            keys.Add((cookie.Name, cookie.Value, domain, path));
            scopes.Add((domain, path, cookie.IsSecure));
        }
        var addresses = scopes.Select(scope => RequestAddress(scope.Domain, scope.Path, scope.Secure))
            .OfType<Uri>().Select(address => address.AbsoluteUri).Distinct(StringComparer.Ordinal);
        var found = new Dictionary<(string Domain, string Path, string Name), Cookie>();
        foreach (var urls in addresses.Chunk(128))
        {
            using var reply = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync(
                "Network.getCookies", JsonSerializer.Serialize(new { urls })).WaitAsync(token));
            var cookies = reply.RootElement.GetProperty("cookies");
            foreach (var item in cookies.EnumerateArray())
            {
                if (item.GetProperty("session").ValueKind != JsonValueKind.True || Partitioned(item)) continue;
                var cookie = new Cookie(item.GetProperty("name").GetString() ?? "", item.GetProperty("value").GetString() ?? "",
                    item.GetProperty("domain").GetString() ?? "", item.GetProperty("path").GetString() ?? "/",
                    item.GetProperty("secure").GetBoolean(), item.GetProperty("httpOnly").GetBoolean(),
                    item.TryGetProperty("sameSite", out var sameSite) ? sameSite.GetString() : null);
                if (cookie.Name.Length != 0 && cookie.Address != null && keys.Contains((cookie.Name, cookie.Value, cookie.Domain, cookie.Path)))
                    found[(cookie.Domain, cookie.Path, cookie.Name)] = cookie;
            }
        }

        token.ThrowIfCancellationRequested();
        if (version != versions.GetValueOrDefault(name)) return;
        var snapshot = found.Values.OrderBy(cookie => cookie.Domain, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.Path, StringComparer.Ordinal).ThenBy(cookie => cookie.Name, StringComparer.Ordinal).ToArray();
        var saved = new Snapshot(DateTimeOffset.UtcNow, snapshot);
        if (written.TryGetValue(name, out var previous) && previous.Cookies.SequenceEqual(snapshot))
        {
            Retries.Succeeded(name);
            return;
        }
        try
        {
            if (snapshot.Length == 0) Forget(name);
            else if (!Write(name, saved)) throw new IOException("Session cookie archive exceeds its size limit.");
            written[name] = saved;
            Retries.Succeeded(name);
        }
        catch (Exception error) when (Unavailable(error))
        {
            Retries.Failed(name, DateTimeOffset.UtcNow);
            throw;
        }
    }

    internal async Task Restore(CoreWebView2 core, CancellationToken token)
    {
        var profile = core.Profile;
        if (!Accepts(profile)) return;
        var name = profile.ProfileName;
        var version = versions.GetValueOrDefault(name);
        var snapshot = Read(name);
        if (snapshot is null) return;
        var age = DateTimeOffset.UtcNow - snapshot.Saved;
        if (!Fresh(age)) { Forget(name); return; }
        written[name] = snapshot;
        // A partitioned cookie can have the same name and scope as a saved
        // unpartitioned cookie. Only an unpartitioned cookie can supersede it.
        using var existing = await ReadStoreCookies(core, token);
        var present = existing.RootElement.GetProperty("cookies").EnumerateArray().Where(item => !Partitioned(item))
            .ToLookup(item => item.GetProperty("name").GetString(), StringComparer.Ordinal);
        var cookies = snapshot.Cookies.Where(cookie => cookie.Address != null &&
            !present[cookie.Name].Any(current =>
                Overlaps(cookie, current.GetProperty("domain").GetString()!, current.GetProperty("path").GetString()!)))
            .Select(cookie => cookie.ToRequest()).ToArray();
        if (cookies.Length == 0 || version != versions.GetValueOrDefault(name)) return;
        foreach (var batch in cookies.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            if (version != versions.GetValueOrDefault(name)) return;
            await core.CallDevToolsProtocolMethodAsync("Network.setCookies", JsonSerializer.Serialize(new { cookies = batch }))
                .WaitAsync(token);
        }
    }

    internal static async Task<JsonDocument> ReadStoreCookies(CoreWebView2 core, CancellationToken token = default) =>
        JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Network.getAllCookies", "{}").WaitAsync(token));

    internal static bool Partitioned(JsonElement item) =>
        item.TryGetProperty("partitionKey", out _) ||
        item.TryGetProperty("partitionKeyOpaque", out var opaque) && opaque.ValueKind == JsonValueKind.True;

    private static bool Accepts(CoreWebView2Profile profile) =>
        !profile.IsInPrivateModeEnabled && Supported(profile.ProfileName);

    private static bool Supported(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static Uri? RequestAddress(string domain, string path, bool secure)
    {
        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(path) || !path.StartsWith('/')) return null;
        var host = domain.TrimStart('.');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) return null;
        return new UriBuilder(secure ? "https" : "http", host) { Path = path }.Uri;
    }

    internal static bool Overlaps(Cookie saved, string domain, string path)
    {
        var one = saved.Domain.TrimStart('.');
        var two = domain.TrimStart('.');
        var domains = one.Equals(two, StringComparison.OrdinalIgnoreCase) ||
            one.EndsWith("." + two, StringComparison.OrdinalIgnoreCase) || two.EndsWith("." + one, StringComparison.OrdinalIgnoreCase);
        var a = saved.Path.EndsWith('/') ? saved.Path : saved.Path + "/";
        var b = path.EndsWith('/') ? path : path + "/";
        return domains && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
    }

    private string Entry(string name) => Path.Combine(folder, name + ".cookies");
    private static byte[] Scope(string name) => Encoding.UTF8.GetBytes("Search.SessionCookies/v1/" + name.ToUpperInvariant());

    private Snapshot? Read(string name)
    {
        if (!File.Exists(Entry(name))) return null;
        using var entry = File.OpenRead(Entry(name));
        if (entry.Length is <= 0 or > MaxBytes) return null;
        var encrypted = new byte[entry.Length];
        entry.ReadExactly(encrypted);
        var clear = ProtectedData.Unprotect(encrypted, Scope(name), DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Snapshot>(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private bool Write(string name, Snapshot snapshot)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        byte[] encrypted;
        try
        {
            if (clear.Length > MaxBytes) return false;
            encrypted = ProtectedData.Protect(clear, Scope(name), DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
        if (encrypted.Length > MaxBytes) return false;
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{name}.cookies.{Guid.NewGuid():N}.writing");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, Entry(name), overwrite: true);
            return true;
        }
        finally { File.Delete(temp); }
    }

    internal void ForgetSite(string name, string site)
    {
        if (!Supported(name)) return;
        versions[name] = versions.GetValueOrDefault(name) + 1;
        Snapshot? saved;
        try { saved = written.GetValueOrDefault(name) ?? Read(name); }
        catch (Exception error) when (Unavailable(error)) { Forget(name); return; }
        if (saved == null) return;
        var kept = saved.Cookies.Where(c => !SiteDataReload.Includes(c.Domain, site)).ToArray();
        if (kept.Length == saved.Cookies.Length) return;
        if (kept.Length == 0) { Forget(name); return; }
        var rest = saved with { Cookies = kept };
        try
        {
            if (Write(name, rest)) { written[name] = rest; return; }
        }
        catch (Exception error) when (Unavailable(error)) { Forget(name); return; }
        Forget(name);
    }

    internal void Forget(string name)
    {
        if (!Supported(name)) return;
        versions[name] = versions.GetValueOrDefault(name) + 1;
        written.Remove(name);
        Retries.Succeeded(name);
        try
        {
            File.Delete(Entry(name));
            foreach (var file in Directory.EnumerateFiles(folder, $".{name}.cookies.*.writing"))
                File.Delete(file);
        }
        catch (DirectoryNotFoundException) { } // No sign-in has been archived yet.
    }

    internal void ClearLeftovers()
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, ".*.cookies.*.writing"))
        {
            var parts = Path.GetFileName(file).Split('.');
            if (parts.Length == 5 && Supported(parts[1]) && Guid.TryParseExact(parts[3], "N", out _))
                File.Delete(file);
        }
    }

    internal void ForgetAll()
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.cookies"))
            Forget(Path.GetFileNameWithoutExtension(file));
    }

    internal static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or
        COMException or InvalidOperationException or ArgumentException or JsonException or CryptographicException or
        KeyNotFoundException or NotSupportedException or OperationCanceledException or FormatException;
}

internal sealed partial class App
{
    private SessionCookieArchive? sessionCookies;
    private DispatcherTimer? sessionCookieTimer;
    private readonly CookiePolls sessionCookieActivity = new();
    private readonly CookieRestoreSessions sessionCookieRestores = new();
    private readonly SemaphoreSlim sessionCookieSaves = new(1, 1);
    private bool quitting;
    private bool replaysSessionCookies;
    private SessionCookieArchive CookieArchive => sessionCookies ??= new(DataPath);
    internal bool TestSessionSignIns { get; set; }
    private bool KeepsSessionCookies => (!IsTest || TestSessionSignIns) &&
        Prefs.RestoreSession && Prefs.StartupMode == StartupMode.ContinueLast;

    internal void StartSessionSignIns(bool restoringWindows)
    {
        replaysSessionCookies = restoringWindows && KeepsSessionCookies;
        try { CookieArchive.ClearLeftovers(); }
        catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
        if (KeepsSessionCookies) return;
        try { CookieArchive.ForgetAll(); }
        catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
    }

    internal Task RestoreSessionSignIn(CoreWebView2 core, string profile)
    {
        if (!KeepsSessionCookies || IsRetiredProfileStore(profile) ||
            core.Profile.IsInPrivateModeEnabled || core.Profile.ProfileName != profile)
            return Task.CompletedTask;
        return sessionCookieRestores.BeforeLoad(core, CookieArchive, replaysSessionCookies);
    }

    internal void QueueSessionCookieSave(string profile, bool scroll = false)
    {
        if (!KeepsSessionCookies || IsExiting || quitting || IsRetiredProfileStore(profile)) return;
        if (!sessionCookieActivity.Arm(profile, DateTimeOffset.UtcNow, scroll)) return;
        if (sessionCookieTimer == null)
        {
            sessionCookieTimer = new DispatcherTimer { Interval = CookiePolls.Interval };
            sessionCookieTimer.Tick += async (_, _) =>
            {
                sessionCookieActivity.Expire(DateTimeOffset.UtcNow, key =>
                    KeepsSessionCookies && CookieArchive.Retries.Due(key) != null &&
                    windows.Any(window => !window.IsClosed && window.SessionCookiePages().Any(page => page.RuntimeProfile == key)));
                if (sessionCookieActivity.Idle) sessionCookieTimer.Stop();
                else
                {
                    // Coalesce periodic profile reads with a pause in scrolling.
                    // Explicit saves on close and quit never wait for this delay.
                    for (var i = 0; i < 3 && WheelActive; i++)
                        await Task.Delay(300);
                    if (!IsExiting && !quitting && !sessionCookieActivity.Idle)
                        await SaveSessionSignIns(all: false);
                }
            };
        }
        sessionCookieTimer.Start();
    }

    internal bool SavesSignInBeforeDisposing(BrowserWindow owner, TabPage page)
    {
        if (!KeepsSessionCookies || quitting || IsExiting || owner.PrivateWindow || owner.Transient ||
            page.Tab.Private || IsRetiredProfileStore(page.RuntimeProfile) || page.Core is not { } core || windows.Any(window => !window.IsClosed &&
                window.SessionCookiePages().Any(other => other.RuntimeProfile == page.RuntimeProfile))) return false;

        var profile = page.RuntimeProfile;
        page.SetVisible(false);
        page.DisposeForSignInCapture();
        _ = SaveClosingPage();
        return true;

        async Task SaveClosingPage()
        {
            using var limit = new CancellationTokenSource(CookieRestoreSessions.CloseLimit);
            try
            {
                await sessionCookieSaves.WaitAsync(limit.Token);
                try
                {
                    await sessionCookieRestores.Ready(profile).WaitAsync(limit.Token);
                    if (KeepsSessionCookies) await SaveSessionSignInPage(core, profile, limit.Token);
                }
                finally { sessionCookieSaves.Release(); }
            }
            catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
            finally { page.CloseRetainedSignInController(); }
        }
    }

    private async Task SaveSessionSignInPage(CoreWebView2? core, string profile, CancellationToken token)
    {
        try
        {
            if (!IsRetiredProfileStore(profile) && core != null && core.Profile.ProfileName == profile)
                await CookieArchive.Save(core, token);
        }
        catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
    }

    internal bool SavesSessionSignInsOnClose(BrowserWindow window) =>
        KeepsSessionCookies && !quitting && !IsExiting && !IsClosingOneWindowMember(window) &&
        !window.PrivateWindow && !window.Transient &&
        (window.SessionCookiePages().Any() || !window.IsTucked && ProfileSiblings(window).Any(other => other.SessionCookiePages().Any()));

    internal async Task SaveSessionSignIns(bool all, BrowserWindow? only = null)
    {
        if (!KeepsSessionCookies || !all && sessionCookieSaves.CurrentCount == 0) return;
        using var limit = new CancellationTokenSource(CookieRestoreSessions.CloseLimit);
        try { await sessionCookieSaves.WaitAsync(limit.Token); }
        catch (OperationCanceledException) { return; }
        try
        {
            var merge = only is { IsTucked: false } ? only.ProfileMergeId : null;
            var views = windows.Where(window => (only == null || window == only || merge != null && window.ProfileMergeId == merge) &&
                    !window.IsClosed && !window.PrivateWindow && !window.Transient)
                .SelectMany(window => window.SessionCookiePages()).DistinctBy(page => page.RuntimeProfile)
                .Where(page => (all || sessionCookieActivity.Contains(page.RuntimeProfile) &&
                    !(CookieArchive.Retries.Due(page.RuntimeProfile) > DateTimeOffset.UtcNow)) &&
                    sessionCookieRestores.Ready(page.RuntimeProfile).IsCompleted)
                .ToArray();
            await Task.WhenAll(views.Select(page => SaveSessionSignInPage(page.Core, page.RuntimeProfile, limit.Token)));
        }
        finally { sessionCookieSaves.Release(); }
    }

    internal async Task ClearSessionSignIn(CoreWebView2Profile profile, CoreWebView2BrowsingDataKinds kinds)
    {
        const CoreWebView2BrowsingDataKinds clearing = CoreWebView2BrowsingDataKinds.Cookies |
            CoreWebView2BrowsingDataKinds.AllSite | CoreWebView2BrowsingDataKinds.AllProfile;
        if (!profile.IsInPrivateModeEnabled && (kinds & clearing) != 0)
        {
            var name = profile.ProfileName;
            await sessionCookieRestores.Ready(name);
            ForgetSessionSignIn(name);
            try { await profile.ClearBrowsingDataAsync(kinds); }
            finally { ForgetSessionSignIn(name); }
        }
        else await profile.ClearBrowsingDataAsync(kinds);
    }

    internal void ForgetSessionSignIn(string profile)
    {
        try { CookieArchive.Forget(profile); }
        catch (Exception error) when (SessionCookieArchive.Unavailable(error)) { }
    }

    internal void ForgetSharedSignInCookieCopy(string store, string site)
    {
        if (!IsRetiredProfileStore(store)) CookieArchive.ForgetSite(store, site);
    }

    internal async Task SaveSharedSignInCookieCopy(CoreWebView2 core, string site)
    {
        var profile = core.Profile;
        if (profile.IsInPrivateModeEnabled || IsRetiredProfileStore(profile.ProfileName)) return;
        var store = profile.ProfileName;
        // An inactive store has no page for the regular save timer to poll.
        // Invalidate captures that may have started before this copy finished.
        ForgetSharedSignInCookieCopy(store, site);
        if (!KeepsSessionCookies || IsExiting || quitting) return;
        using var limit = new CancellationTokenSource(CookieRestoreSessions.CloseLimit);
        try
        {
            await sessionCookieSaves.WaitAsync(limit.Token);
            try { await SaveSessionSignInPage(core, store, limit.Token); }
            finally { sessionCookieSaves.Release(); }
        }
        catch (OperationCanceledException) { }
    }

    private void ForgetProfileArchives(ProfileRemoval removal)
    {
        foreach (var name in removal.Stores())
        {
            sessionCookieActivity.Remove(name);
            sessionCookieRestores.Remove(name);
            // Forget invalidates cookie operations already in flight. Let I/O failures reach the deletion retry.
            CookieArchive.Forget(name);
        }
        if (sessionCookieActivity.Idle) sessionCookieTimer?.Stop();
    }
}

internal sealed partial class BrowserWindow
{
    internal IEnumerable<TabPage> SessionCookiePages() =>
        web.Values.Where(page => !page.Tab.Private && !page.IsDisposed && page.Core is not null);
}
