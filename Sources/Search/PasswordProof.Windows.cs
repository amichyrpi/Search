using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Interop;
using Microsoft.Win32;
using global::Windows.Security.Credentials.UI;

namespace Search.Windows;

internal sealed class PasswordProofWindows
{
    internal static readonly PasswordProofWindows Shared = new();
    internal readonly PasswordProof Proof = new();
    private readonly object sessionGate = new();
    private bool locked;
    private bool disconnected;
    private bool suspended;

    private PasswordProofWindows()
    {
        Preferences.PasswordProofDisabled += Proof.Invalidate;
        try
        {
            SystemEvents.SessionSwitch += SessionChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
        }
        catch (Exception error) when (error is InvalidOperationException or ExternalException)
        {
            SystemEvents.SessionSwitch -= SessionChanged;
            SystemEvents.PowerModeChanged -= PowerChanged;
            Proof.SetSessionAvailable(false);
        }
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs args)
    {
        lock (sessionGate)
        {
            switch (args.Reason)
            {
                case SessionSwitchReason.SessionLock: locked = true; break;
                case SessionSwitchReason.SessionUnlock: locked = false; break;
                case SessionSwitchReason.SessionLogoff:
                case SessionSwitchReason.ConsoleDisconnect:
                case SessionSwitchReason.RemoteDisconnect: disconnected = true; break;
                case SessionSwitchReason.SessionLogon:
                case SessionSwitchReason.ConsoleConnect:
                case SessionSwitchReason.RemoteConnect: disconnected = false; break;
                default: return;
            }
            Proof.SetSessionAvailable(!locked && !disconnected && !suspended);
        }
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is not (PowerModes.Suspend or PowerModes.Resume)) return;
        lock (sessionGate)
        {
            suspended = args.Mode == PowerModes.Suspend;
            Proof.SetSessionAvailable(!locked && !disconnected && !suspended);
        }
    }

    internal static Task<bool> Verify(BrowserWindow window, string origin, Func<bool> isCurrent) =>
        VerifyAction(window, "fill a saved Search login for " + origin, isCurrent);

    internal static async Task<bool> VerifyAction(BrowserWindow window, string action, Func<bool> isCurrent)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || !window.IsActive) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;

        try
        {
            var available = await UserConsentVerifier.CheckAvailabilityAsync();
            if (available != UserConsentVerifierAvailability.Available || !isCurrent() || !window.IsActive ||
                new WindowInteropHelper(window).Handle != handle) return false;

            var request = UserConsentVerifierInterop.RequestVerificationForWindowAsync(handle,
                "Verify to " + action);
            return await request == UserConsentVerificationResult.Verified;
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or
            UnauthorizedAccessException or OperationCanceledException or TypeInitializationException or
            NotSupportedException)
        {
            return false;
        }
    }
}

internal sealed record SavedPasswordEntry(SavedLoginSite Site, Guid AccountId, Guid Revision, string? UserName)
{
    public string AccountLabel => UserName switch
    {
        null => "Older login (username unavailable)",
        "" => AccountId == Guid.Empty ? "Older login without a username" : "No username",
        _ => (AccountId == Guid.Empty ? "Older login for “" : "Username “") + UserName + "”"
    };

    public string DisplayLabel => Site.Origin + (Site.Http is { } http
        ? $" ({http.Method} sign-in{(http.Realm == null ? "" : " · " + http.Realm)})" : "") + " — " + AccountLabel;
}

internal enum SavedPasswordWriteResult { Saved, Duplicate, Changed }

internal sealed class WindowsSavedLoginStore
{
    private const int MaximumPartSize = 65536;
    private static ReadOnlySpan<byte> IndexedVersion => "SRCHLG2\0"u8;
    private static ReadOnlySpan<byte> AccountVersion => "SRCHLG3\0"u8;
    private static readonly object Changes = new();
    private readonly string directory;
    private readonly Func<byte[], byte[], byte[]> protect;
    private readonly Func<byte[], byte[], byte[]> unprotect;

    private sealed record Metadata(string Origin, string UserName, Guid Revision, Guid AccountId, HttpAuthSpace? Http = null);

    internal WindowsSavedLoginStore(string dataPath) : this(dataPath,
        (bytes, scope) => ProtectedData.Protect(bytes, scope, DataProtectionScope.CurrentUser),
        (bytes, scope) => ProtectedData.Unprotect(bytes, scope, DataProtectionScope.CurrentUser)) { }

    internal WindowsSavedLoginStore(string dataPath, Func<byte[], byte[], byte[]> protect,
        Func<byte[], byte[], byte[]> unprotect)
    {
        directory = Path.GetFullPath(Path.Combine(dataPath, "SavedLogins"));
        this.protect = protect;
        this.unprotect = unprotect;
    }

    internal SavedLogin? Read(SavedPasswordEntry expected)
    {
        lock (Changes)
        {
            SavedPasswordEntry current;
            SavedLogin? login;
            using (var file = OpenEntry(Entry(expected.Site, expected.AccountId)))
            {
                if (file is null || ReadMetadata(file, expected.Site.Profile, expected.Site, out var modern) is not { } found ||
                    !Matches(expected, found)) return null;
                current = found;
                var scope = modern ? AccountScope(current) : SiteScope(current.Site);
                login = ReadLogin(ReadPart(file, file.Length - file.Position), scope);
            }
            if (login is not { IsValid: true } || current.UserName != null && current.UserName != login.UserName)
                return null;
            if (current.UserName is null)
            {
                // This format can only be discovered at a known origin. Index it after
                // an authorized read and keep its identity and revision for this choice.
                try { WriteEntry(current with { UserName = login.UserName }, login, overwrite: true); }
                catch (Exception error) when (Unavailable(error)) { }
            }
            return login;
        }
    }

    internal bool Contains(SavedPasswordEntry expected)
    {
        using var file = OpenEntry(Entry(expected.Site, expected.AccountId));
        return file != null && ReadMetadata(file, expected.Site.Profile, expected.Site, out _) is { } current &&
            Matches(expected, current);
    }

    private static bool Matches(SavedPasswordEntry expected, SavedPasswordEntry current) =>
        expected.Site == current.Site && expected.AccountId == current.AccountId && expected.Revision == current.Revision &&
        (expected.UserName is null || expected.UserName == current.UserName);

    private SavedLogin? ReadLogin(byte[] encrypted, byte[] scope)
    {
        var clear = unprotect(encrypted, scope);
        try
        {
            return JsonSerializer.Deserialize<SavedLogin>(clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    internal SavedPasswordWriteResult Save(SavedLoginSite site, SavedLogin login, SavedPasswordEntry? expected = null)
    {
        if (!login.IsValid) throw new ArgumentException("The saved login has an invalid field.", nameof(login));
        lock (Changes)
        {
            if (expected != null && (expected.Site != site || !Contains(expected))) return SavedPasswordWriteResult.Changed;
            if (List(site).Any(entry => entry.UserName == login.UserName && entry.AccountId != expected?.AccountId))
                return SavedPasswordWriteResult.Duplicate;

            var entry = new SavedPasswordEntry(site, expected?.AccountId ?? Guid.NewGuid(), Guid.NewGuid(), login.UserName);
            WriteEntry(entry, login, overwrite: expected != null);
            return SavedPasswordWriteResult.Saved;
        }
    }

    private void WriteEntry(SavedPasswordEntry entry, SavedLogin login, bool overwrite)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(login);
        byte[] encrypted;
        try
        {
            encrypted = protect(clear, AccountScope(entry));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
        clear = JsonSerializer.SerializeToUtf8Bytes(new Metadata(entry.Site.Origin, login.UserName, entry.Revision,
            entry.AccountId, entry.Site.Http));
        byte[] metadata;
        try { metadata = protect(clear, ListScope(entry.Site.Profile, modern: true)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        if (metadata.Length is <= 0 or > MaximumPartSize || encrypted.Length is <= 0 or > MaximumPartSize)
            throw new InvalidDataException("Invalid saved login size.");

        var profile = ProfileDirectory(entry.Site.Profile);
        Directory.CreateDirectory(profile);
        var temporary = Path.Combine(profile, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(AccountVersion);
                Span<byte> size = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(size, metadata.Length);
                file.Write(size);
                file.Write(metadata);
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, Entry(entry.Site, entry.AccountId), overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal IReadOnlyList<SavedPasswordEntry> List(string profile, out int unlisted) =>
        List(profile, "*.login", null, out unlisted);

    internal IReadOnlyList<SavedPasswordEntry> List(SavedLoginSite site) =>
        List(site.Profile, EntryPrefix(site) + "*.login", site, out _);

    internal IReadOnlyList<SavedPasswordEntry> ListSignIns(SavedLoginSite site) =>
        site.Http == null ? [] : List(site).OrderByDescending(entry =>
            File.GetLastWriteTimeUtc(Entry(site, entry.AccountId))).ToArray();

    private IReadOnlyList<SavedPasswordEntry> List(string profile, string pattern, SavedLoginSite? site, out int unlisted)
    {
        var entries = new List<SavedPasswordEntry>();
        unlisted = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(ProfileDirectory(profile), pattern))
            {
                try
                {
                    using var file = OpenEntry(path);
                    if (file is null) continue;
                    var entry = ReadMetadata(file, profile, site, out _);
                    if (entry != null && (site is null || entry.Site == site) &&
                        string.Equals(path, Entry(entry.Site, entry.AccountId), StringComparison.OrdinalIgnoreCase))
                        entries.Add(entry);
                    else unlisted++;
                }
                catch (Exception error) when (Unavailable(error)) { unlisted++; }
            }
        }
        catch (DirectoryNotFoundException) { }
        return entries;
    }

    private SavedPasswordEntry? ReadMetadata(FileStream file, string profile, SavedLoginSite? knownSite, out bool modern)
    {
        Span<byte> version = stackalloc byte[AccountVersion.Length];
        var header = file.Length >= version.Length;
        if (header) file.ReadExactly(version);
        modern = header && version.SequenceEqual(AccountVersion);
        if (!modern && !(header && version.SequenceEqual(IndexedVersion)))
        {
            if (knownSite is null || !string.Equals(file.Name, Entry(knownSite, Guid.Empty), StringComparison.OrdinalIgnoreCase))
                return null;
            file.Position = 0;
            // The original file has no revision. Bind a choice to its opaque bytes.
            var revision = new Guid(SHA256.HashData(ReadPart(file, file.Length)).AsSpan(0, 16));
            file.Position = 0;
            return new(knownSite, Guid.Empty, revision, null);
        }

        Span<byte> size = stackalloc byte[sizeof(int)];
        file.ReadExactly(size);
        var clear = unprotect(ReadPart(file, BinaryPrimitives.ReadInt32LittleEndian(size)), ListScope(profile, modern));
        try
        {
            var value = JsonSerializer.Deserialize<Metadata>(clear);
            if (value is not { UserName.Length: <= 512 } || !modern && (value.AccountId != Guid.Empty || value.Revision == Guid.Empty) ||
                value.UserName.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                !Uri.TryCreate(value.Origin, UriKind.Absolute, out var address) ||
                (value.Http == null ? SavedLoginSite.For(profile, address, regular: true) :
                    SavedLoginSite.ForHttp(profile, value.Http, address, regular: true)) is not { } site || site.Origin != value.Origin ||
                file.Length - file.Position is <= 0 or > MaximumPartSize)
                throw new InvalidDataException("Invalid saved login metadata.");
            return new(site, value.AccountId, value.Revision, value.UserName);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private static byte[] ReadPart(FileStream file, long length)
    {
        if (length is <= 0 or > MaximumPartSize || length > file.Length - file.Position)
            throw new InvalidDataException("Invalid saved login size.");
        var bytes = new byte[length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal bool Remove(SavedPasswordEntry expected)
    {
        lock (Changes)
        {
            if (!Contains(expected)) return false;
            File.Delete(Entry(expected.Site, expected.AccountId));
            return true;
        }
    }

    internal void Clear(string profile)
    {
        lock (Changes)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(ProfileDirectory(profile)))
                    if (Path.GetExtension(file) is ".login" or ".tmp") File.Delete(file);
            }
            catch (DirectoryNotFoundException) { }
        }
    }


    private static FileStream? OpenEntry(string path)
    {
        try { return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static byte[] SiteScope(SavedLoginSite site) =>
        Encoding.UTF8.GetBytes("Search Saved Login v1\n" + site.Profile + "\n" + site.StorageScope);

    private static byte[] AccountScope(SavedPasswordEntry entry) => Encoding.UTF8.GetBytes(
        $"Search Saved Login v3\n{entry.Site.Profile}\n{entry.Site.StorageScope}\n{entry.AccountId:N}\n{entry.Revision:N}");

    private static byte[] ListScope(string profile, bool modern) =>
        Encoding.UTF8.GetBytes((modern ? "Search Saved Login List v3\n" : "Search Saved Login List v2\n") + profile);

    internal static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or CryptographicException or JsonException;

    private string ProfileDirectory(string profile) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile))));

    private static string EntryPrefix(SavedLoginSite site) => Convert.ToHexString(SHA256.HashData(SiteScope(site)));

    private string Entry(SavedLoginSite site, Guid accountId) => Path.Combine(ProfileDirectory(site.Profile),
        EntryPrefix(site) + (accountId == Guid.Empty ? "" : "." + accountId.ToString("N")) + ".login");
}

internal sealed partial class WpfSettings
{
    private void PasswordProofSetting(Func<string, bool> found)
    {
        const string title = "Require Windows Hello to fill Search logins";
        const string detail = "Applies to saved Search logins. " +
            "Requires Windows 11 with Windows Hello set up. Verification lasts one minute in this window and ends when Windows locks or sleeps. " +
            "WebView2 and extensions manage their own autofill.";
        if (!found(title + " passwords.fill.prove autofill verify authenticate biometrics PIN fingerprint")) return;
        var toggle = Design.Toggle(title, Prefs.ProvePasswordFill);
        toggle.IsEnabled = Prefs.FillsPasswords;
        toggle.ToolTip = detail;
        AutomationProperties.SetHelpText(toggle, detail);
        toggle.Click += (_, _) =>
        {
            Prefs.ProvePasswordFill = toggle.IsChecked == true;
            Changed();
        };
        Row(title, toggle, subrow: detail);
    }
}
