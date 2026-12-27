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

internal sealed record SavedPasswordEntry(SavedLoginSite Site, string UserName, Guid Revision);

internal sealed class WindowsSavedLoginStore : ISavedLoginStore
{
    private const int MaximumPartSize = 65536;
    private static ReadOnlySpan<byte> Version => "SRCHLG2\0"u8;
    private readonly string directory;
    private readonly Func<byte[], byte[], byte[]> protect;
    private readonly Func<byte[], byte[], byte[]> unprotect;

    private sealed record Metadata(string Origin, string UserName, Guid Revision);

    internal WindowsSavedLoginStore(string dataPath) : this(dataPath,
        (bytes, scope) => ProtectedData.Protect(bytes, scope, DataProtectionScope.CurrentUser),
        (bytes, scope) => ProtectedData.Unprotect(bytes, scope, DataProtectionScope.CurrentUser)) { }

    internal WindowsSavedLoginStore(string dataPath, Func<byte[], byte[], byte[]> protect,
        Func<byte[], byte[], byte[]> unprotect)
    {
        directory = Path.Combine(dataPath, "SavedLogins");
        this.protect = protect;
        this.unprotect = unprotect;
    }

    public bool Contains(SavedLoginSite site) => File.Exists(Entry(site));

    public SavedLogin? Read(SavedLoginSite site)
    {
        SavedPasswordEntry? metadata;
        byte[] encrypted;
        using (var entry = OpenEntry(site))
        {
            if (entry is null) return null;
            metadata = ReadMetadata(entry, site.Profile);
            if (metadata != null && metadata.Site != site) return null;
            encrypted = ReadPart(entry, entry.Length - entry.Position);
        }
        var login = ReadLogin(site, encrypted);
        if (metadata is null && login is { IsValid: true })
        {
            // Older files only reveal their origin when it is already known by a caller.
            // Preserve the encrypted login and index it after a successful read at its site.
            try { WriteEntry(site, login.UserName, encrypted); }
            catch (Exception error) when (Unavailable(error)) { }
        }
        return login;
    }

    internal SavedLogin? Read(SavedPasswordEntry expected)
    {
        using var entry = OpenEntry(expected.Site);
        if (entry is null || ReadMetadata(entry, expected.Site.Profile) != expected) return null;
        return ReadLogin(expected.Site, ReadPart(entry, entry.Length - entry.Position));
    }

    internal bool Contains(SavedPasswordEntry expected)
    {
        using var entry = OpenEntry(expected.Site);
        return entry != null && ReadMetadata(entry, expected.Site.Profile) == expected;
    }

    private SavedLogin? ReadLogin(SavedLoginSite site, byte[] encrypted)
    {
        var clear = unprotect(encrypted, Scope(site));
        try
        {
            return JsonSerializer.Deserialize<SavedLogin>(clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    public void Save(SavedLoginSite site, SavedLogin login)
    {
        if (!login.IsValid) throw new ArgumentException("The saved login has an invalid field.", nameof(login));
        var clear = JsonSerializer.SerializeToUtf8Bytes(login);
        byte[] encrypted;
        try
        {
            encrypted = protect(clear, Scope(site));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }
        WriteEntry(site, login.UserName, encrypted);
    }

    private void WriteEntry(SavedLoginSite site, string userName, byte[] encrypted)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(new Metadata(site.Origin, userName, Guid.NewGuid()));
        byte[] metadata;
        try { metadata = protect(clear, ListScope(site.Profile)); }
        finally { CryptographicOperations.ZeroMemory(clear); }

        var profile = ProfileDirectory(site.Profile);
        Directory.CreateDirectory(profile);
        var temporary = Path.Combine(profile, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Version);
                Span<byte> size = stackalloc byte[sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(size, metadata.Length);
                file.Write(size);
                file.Write(metadata);
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, Entry(site), overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal IReadOnlyList<SavedPasswordEntry> List(string profile, out int unlisted)
    {
        var entries = new List<SavedPasswordEntry>();
        unlisted = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(ProfileDirectory(profile), "*.login"))
            {
                try
                {
                    using var file = OpenEntry(path);
                    if (file is null) continue;
                    var entry = ReadMetadata(file, profile);
                    if (entry != null && string.Equals(Path.GetFileName(path), Path.GetFileName(Entry(entry.Site)),
                        StringComparison.OrdinalIgnoreCase)) entries.Add(entry);
                    else unlisted++;
                }
                catch (Exception error) when (Unavailable(error)) { unlisted++; }
            }
        }
        catch (DirectoryNotFoundException) { }
        return entries;
    }

    private SavedPasswordEntry? ReadMetadata(FileStream file, string profile)
    {
        Span<byte> version = stackalloc byte[Version.Length];
        if (file.Length < version.Length) return null;
        file.ReadExactly(version);
        if (!version.SequenceEqual(Version))
        {
            file.Position = 0;
            return null;
        }

        Span<byte> size = stackalloc byte[sizeof(int)];
        file.ReadExactly(size);
        var clear = unprotect(ReadPart(file, BinaryPrimitives.ReadInt32LittleEndian(size)), ListScope(profile));
        try
        {
            var value = JsonSerializer.Deserialize<Metadata>(clear);
            if (value is not { UserName.Length: <= 512 } || value.Revision == Guid.Empty ||
                value.UserName.IndexOfAny(['\0', '\r', '\n']) >= 0 ||
                !Uri.TryCreate(value.Origin, UriKind.Absolute, out var address) ||
                SavedLoginSite.For(profile, address, regular: true) is not { } site || site.Origin != value.Origin ||
                file.Length - file.Position is <= 0 or > MaximumPartSize)
                throw new InvalidDataException("Invalid saved login metadata.");
            return new(site, value.UserName, value.Revision);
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
        if (!Contains(expected)) return false;
        Remove(expected.Site);
        return true;
    }

    public void Remove(SavedLoginSite site)
    {
        try { File.Delete(Entry(site)); }
        catch (DirectoryNotFoundException) { }
    }

    internal void Clear(string profile)
    {
        var folder = ProfileDirectory(profile);
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
                if (Path.GetExtension(file) is ".login" or ".tmp") File.Delete(file);
        }
        catch (DirectoryNotFoundException) { }
    }

    private FileStream? OpenEntry(SavedLoginSite site) => OpenEntry(Entry(site));

    private static FileStream? OpenEntry(string path)
    {
        try { return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static byte[] Scope(SavedLoginSite site) =>
        Encoding.UTF8.GetBytes("Search Saved Login v1\n" + site.Profile + "\n" + site.Origin);

    private static byte[] ListScope(string profile) => Encoding.UTF8.GetBytes("Search Saved Login List v2\n" + profile);

    internal static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or CryptographicException or JsonException;

    private string ProfileDirectory(string profile) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile))));

    private string Entry(SavedLoginSite site) =>
        Path.Combine(ProfileDirectory(site.Profile), Convert.ToHexString(SHA256.HashData(Scope(site))) + ".login");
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
