using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using System.Xml;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class ExtensionStore
{
    internal static async Task<string?> CheckUpdate(string id, string installed, string browser, HttpClient? fixture,
        CancellationToken token)
    {
        using var request = ExtensionUpdate.Request(id, installed, browser);
        using var reply = await (fixture ?? Client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        await using var stream = await reply.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[256 * 1024 + 1];
        var size = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (size == buffer.Length) throw new InvalidDataException("The update reply was too large.");
        using var xml = new MemoryStream(buffer, 0, size, writable: false);
        return ExtensionUpdate.Read(xml, id, installed);
    }

    internal static bool Managed(string root, string id, string? folder)
    {
        try
        {
            return folder != null && ChromeExtensionPackage.StoreId(id) == id &&
                Path.GetFileName(folder).StartsWith(id + "-", StringComparison.Ordinal) &&
                ChromeExtensionPackage.IsManagedInstall(root, folder) && Directory.Exists(folder) &&
                !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint) &&
                !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        { return false; }
    }

    internal static string ManifestKey(string manifest, string? expectedVersion)
    {
        using var json = JsonDocument.Parse(manifest);
        var root = json.RootElement;
        if (root.TryGetProperty("version", out var version) && version.GetString() == expectedVersion &&
            root.TryGetProperty("key", out var key) && key.GetString() is { Length: > 0 } value) return value;
        throw new InvalidDataException("The extension identity or version has changed.");
    }
}

internal sealed partial class App
{
    internal HttpClient? ExtensionUpdateFixture { get; set; }
    internal Action<Window>? ReviewExtensionForTest { get; set; }
    internal DispatcherTimer? ExtensionUpdateClock { get; private set; }

    internal void StartExtensionUpdates()
    {
        if (ExtensionUpdateClock != null || IsTest && ExtensionUpdateFixture == null) return;
        ExtensionUpdateClock = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        ExtensionUpdateClock.Tick += (_, _) => CheckAutomaticExtensions();
        ExtensionUpdateClock.Start();
        CheckAutomaticExtensions();
    }

    internal void CheckAutomaticExtensions()
    {
        if (IsExiting || ProxyWindows.Active) return;
        foreach (var (profile, library) in libraries.ToArray())
        {
            if (IsRetiredProfile(profile)) continue;
            Check(profile, library);
            if (library.SeparateExtensionStores != null)
                foreach (var (store, catalog) in library.SeparateExtensionStores.ToArray()) Check(store, catalog);
        }

        void Check(string store, ExtensionCatalog catalog)
        {
            foreach (var (id, entry) in catalog.ExtensionPages.ToArray())
                if (entry.Update is { Automatic: true } update && update.Due(DateTimeOffset.UtcNow))
                    _ = CheckExtensionUpdate(store, catalog, id, entry, automatic: true);
        }
    }

    internal async Task<string> CheckExtensionUpdate(string store, ExtensionCatalog catalog, string id,
        ExtensionEntry entry, bool automatic = false)
    {
        if (!ExtensionInstalls.Add((store, id))) return "Already checking this extension.";
        try
        {
            var root = Path.Combine(DataPath, "Extensions");
            var folder = catalog.ExtensionFolders.GetValueOrDefault(id);
            bool Current() => !IsExiting && !IsRetiredProfileStore(store) && !IsRetiredProfile(store) &&
                !ProxyWindows.Active && (!IsTest || ExtensionUpdateFixture != null) &&
                (!automatic || entry.Update?.Automatic == true) && ReferenceEquals(catalog.ExtensionPages.GetValueOrDefault(id), entry) &&
                folder == catalog.ExtensionFolders.GetValueOrDefault(id);
            if (!Current() || entry.Version == null || !ExtensionStore.Managed(root, id, folder))
                return "This extension cannot be checked.";
            var update = entry.Update ??= new();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var available = await ExtensionStore.CheckUpdate(id, entry.Version, Runtime.BrowserVersionString,
                    IsTest ? ExtensionUpdateFixture : null, timeout.Token);
                if (!Current()) return "The installed extension changed.";
                update.Succeeded(DateTimeOffset.UtcNow, available);
                if (available != null) SyncExtensionCopies(catalog);
                Dirty();
                return available == null ? "This extension is up to date." : $"Version {available} is ready for review.";
            }
            catch (Exception error) when (UpdateProblem(error))
            {
                if (Current()) { update.Failed(DateTimeOffset.UtcNow); Dirty(); }
                return "Couldn't check for updates. " + error.Message;
            }
        }
        catch (Exception error) when (UpdateProblem(error)) { return error.Message; }
        finally { ExtensionInstalls.Remove((store, id)); }
    }

    internal static bool UpdateProblem(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or HttpRequestException or JsonException or XmlException or ArgumentException or
        InvalidOperationException or OperationCanceledException or COMException or NotSupportedException or NotImplementedException;

    internal async Task<bool> RegisterReplacement(ExtensionCatalog library, string id, ExtensionEntry previous,
        CoreWebView2BrowserExtension replacement, string folder)
    {
        if (replacement.Id != id) throw new InvalidDataException("WebView2 returned an unexpected extension ID.");
        // Adding a version implicitly enables it. Another window may have
        // disabled or removed the old registration while the add was pending.
        if (ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), previous) && !previous.Enabled && replacement.IsEnabled)
            await replacement.EnableAsync(false);
        if (!library.ExtensionPages.TryGetValue(id, out var current))
        {
            await replacement.RemoveAsync();
            return false;
        }
        if (!ReferenceEquals(current, previous)) return false;
        RegisterExtension(library, replacement, folder);
        return true;
    }
}

internal sealed partial class BrowserWindow
{
    // Signed store packages have a separate update flow. A sanitized copy
    // can be shared by other profiles and cannot be replaced in place.
    internal bool CanReloadExtension(ExtensionCatalog library, string id, ExtensionEntry entry) =>
        ExtensionButtonsVisible && CurrentExtensions == library && entry.Enabled && entry.UnpackedSource == null &&
        ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) &&
        library.ExtensionFolders.TryGetValue(id, out var folder) && !string.IsNullOrEmpty(folder) &&
        Path.IsPathFullyQualified(folder) &&
        !ChromeExtensionPackage.IsManagedInstall(Path.Combine(app.DataPath, "Extensions"), folder) &&
        !ChromeExtensionPackage.IsManagedInstall(Path.Combine(app.DataPath, "Unpacked"), folder);

    internal async Task<string> ReloadExtension(ExtensionCatalog library, string id, ExtensionEntry entry, Func<bool> onPage)
    {
        var store = CurrentSignInStore;
        var folder = library.ExtensionFolders.GetValueOrDefault(id);
        bool Current() => !app.IsExiting && IsVisible && (IsActive || app.IsTest) &&
            !app.IsRetiredProfileStore(store) && !app.IsRetiredProfile(CurrentProfile) && CurrentSignInStore == store &&
            CanReloadExtension(library, id, entry) && library.ExtensionFolders.GetValueOrDefault(id) == folder && onPage();
        if (folder == null || !Current()) return "This extension cannot be reloaded.";
        if (!app.ExtensionInstalls.Add((store, id))) return "An extension change is already in progress.";
        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile ||
                !profile.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase))
                return "The original extension profile is unavailable.";
            async Task<bool> Enabled()
            {
                var installed = await profile.GetBrowserExtensionsAsync();
                return Current() && installed.Any(extension => extension.Id == id && extension.IsEnabled);
            }
            if (!await Enabled()) return "Reload cancelled.";
            var manifest = await Task.Run(() => UnpackedExtension.ReadInstalledManifest(folder, id));
            if (!Current()) return "Reload cancelled.";
            var (name, _) = ExtensionStore.Manifest(folder, manifest);
            var candidate = ExtensionEntry.Read(name, manifest);
            if (candidate.SiteAccess?.RequiresReview(entry.SiteAccess) != false &&
                !ConfirmExtensionUpdate(entry, candidate, folder)) return "Reload cancelled.";
            if (!Current() || await Task.Run(() => UnpackedExtension.ReadInstalledManifest(folder, id)) != manifest ||
                !await Enabled()) return "The extension changed. Reload cancelled.";

            // WebView2 reinstalls from the same directory. Removing first
            // would clear storage and could lose a working registration.
            var refreshed = await ExtensionStore.Load(profile, folder);
            if (!await app.RegisterReplacement(library, id, entry, refreshed, folder)) return "Reload cancelled.";
            return $"{name} reloaded.";
        }
        catch (Exception error) when (App.UpdateProblem(error)) { return "Couldn't reload the extension. " + error.Message; }
        finally { app.ExtensionInstalls.Remove((store, id)); }
    }

    internal async Task<string> ReviewExtensionUpdate(ExtensionCatalog library, string id, ExtensionEntry entry,
        Func<bool> onPage)
    {
        var store = CurrentSignInStore;
        var directory = Path.Combine(app.DataPath, "Extensions");
        var old = library.ExtensionFolders.GetValueOrDefault(id);
        var version = entry.Update?.Available;
        var fixture = app.IsTest ? app.ExtensionUpdateFixture : null;
        bool Current() => !app.IsExiting && ExtensionsAvailable && IsVisible && (IsActive || app.IsTest) &&
            !app.IsRetiredProfileStore(store) && !app.IsRetiredProfile(CurrentProfile) && CurrentSignInStore == store &&
            CurrentExtensions == library && ReferenceEquals(library.ExtensionPages.GetValueOrDefault(id), entry) &&
            library.ExtensionFolders.GetValueOrDefault(id) == old && entry.Update?.Available == version && onPage();
        if (version == null || !ExtensionUpdate.Newer(version, entry.Version) || !Current() ||
            app.IsTest && fixture == null) return "This update is unavailable.";
        if (!app.ExtensionInstalls.Add((store, id))) return "An update is already in progress.";
        string? staged = null;
        try
        {
            if (!ExtensionStore.Managed(directory, id, old) ||
                await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile ||
                !profile.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase))
                return "The original extension profile is unavailable.";
            async Task<bool> Enabled()
            {
                var installed = await profile.GetBrowserExtensionsAsync();
                return Current() && installed.Any(extension => extension.Id == id && extension.IsEnabled);
            }
            // WebView2 enables newly added versions immediately. Updating a
            // disabled extension would run it without the user's permission.
            if (!await Enabled()) return "Enable this extension before updating it.";
            var before = ExtensionStore.ReadManifest(old!);
            var expectedKey = ExtensionStore.ManifestKey(before, entry.Version);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var package = await ExtensionStore.Fetch(id, app.Runtime.BrowserVersionString, timeout.Token, fixture);
            if (!Current()) return "The extension changed.";
            staged = await Task.Run(() => package.Unpack(directory), timeout.Token);
            var manifest = ExtensionStore.ReadManifest(staged);
            var (name, _) = ExtensionStore.Manifest(staged, manifest);
            var candidate = ExtensionEntry.Read(name, manifest);
            if (package.Id != id || candidate.Version != version || !ExtensionUpdate.Newer(candidate.Version, entry.Version) ||
                ExtensionStore.ManifestKey(manifest, version) != expectedKey)
                return "The signed package version changed. Check for updates again.";
            if (!Current() || !ConfirmExtensionUpdate(entry, candidate) || !Current()) return "Update cancelled.";
            if (!await Enabled() || !ExtensionStore.Managed(directory, id, old) || !ExtensionStore.Managed(directory, id, staged) ||
                ExtensionStore.ReadManifest(old!) != before || ExtensionStore.ReadManifest(staged) != manifest)
                return "The extension changed. Check for updates again.";

            // Add the signed version from a different folder with the same key.
            // Never remove the old registration or modify its live folder before
            // WebView2 accepts the new one. Removal also clears extension storage.
            // A dormant profile or its library backup can still use the old path.
            var replacement = await ExtensionStore.Load(profile, staged);
            var installedFolder = staged;
            staged = null;
            if (!await app.RegisterReplacement(library, id, entry, replacement, installedFolder))
            {
                // A concurrent removal also released the newly loaded folder.
                if (!library.ExtensionPages.ContainsKey(id)) staged = installedFolder;
                return "Update cancelled.";
            }
            var update = new ExtensionUpdate { Automatic = entry.Update?.Automatic == true };
            update.Succeeded(DateTimeOffset.UtcNow, null);
            library.ExtensionPages[id].Update = update;
            app.Dirty();
            return $"{name} updated to {version}.";
        }
        catch (Exception error) when (App.UpdateProblem(error)) { return "Couldn't update the extension. " + error.Message; }
        finally
        {
            app.ExtensionInstalls.Remove((store, id));
            if (staged != null) ChromeExtensionPackage.RemoveInstall(directory, staged);
        }
    }

    private bool ConfirmExtensionUpdate(ExtensionEntry installed, ExtensionEntry candidate, string? reloadFolder = null)
        => ReviewExtensionChange(this, reloadFolder == null ? "Update" : "Reload",
            reloadFolder == null ? $"Update {installed.Name} from {installed.Version} to {candidate.Version}?"
                : $"Reload {installed.Name} with the permissions below?",
            ExtensionSiteAccessView.Details(candidate.SiteAccess, true), reloadFolder,
            candidate.Name != installed.Name ? candidate.Name : null);

    private bool ReviewExtensionChange(Window owner, string verb, string question, FrameworkElement details,
        string? reloadFolder = null, string? newName = null)
    {
        if (app.IsTest && app.ReviewExtensionForTest == null) return false;
        var content = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Owner = owner, ShowInTaskbar = false, Content = content, Title = verb == "Add" ? "Add extension" : "Review " + verb,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Width = 480, FontFamily = FontFamily
        };
        Design.Apply(dialog, Prefs.Look);
        Design.Use(dialog, BackgroundProperty, "Ground");
        var heading = Design.Text(question, "Ink", 16);
        heading.MaxHeight = 88;
        heading.TextWrapping = TextWrapping.Wrap;
        content.Children.Add(heading);
        if (reloadFolder != null)
        {
            var path = Design.Text(reloadFolder, "Muted", 12);
            path.TextWrapping = TextWrapping.Wrap;
            content.Children.Add(path);
        }
        if (newName != null) content.Children.Add(Design.Text("New name: " + newName));
        content.Children.Add(new ScrollViewer
        {
            Content = details,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 340, Margin = new Thickness(0, 10, 0, 14)
        });
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = Design.Button("Cancel", "Cancel", () => dialog.DialogResult = false);
        cancel.IsDefault = cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(Design.Button(verb, verb + " extension", () => dialog.DialogResult = true, "Tile"));
        content.Children.Add(actions);
        if (app.IsTest) dialog.ContentRendered += (_, _) => app.ReviewExtensionForTest?.Invoke(dialog);
        return dialog.ShowDialog() == true;
    }
}
