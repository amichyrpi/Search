using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class ExtensionStore
{
    internal const string Downloading = "Downloading extension…";
    internal const string Home = "https://chromewebstore.google.com/category/extensions";
    private const string Host = "chromewebstore.google.com";

    internal static bool IsStoreSource(Uri? source) =>
        source is { IsAbsoluteUri: true, Scheme: "https", IdnHost: Host, IsDefaultPort: true, UserInfo: "" };

    internal static string? ListingId(Uri? source, Uri? sender)
    {
        if (source is null || sender is null || !IsStoreSource(source) || !IsStoreSource(sender)) return null;
        var id = ChromeExtensionPackage.StoreId(source.AbsoluteUri);
        return id != null && id == ChromeExtensionPackage.StoreId(sender.AbsoluteUri) ? id : null;
    }

    internal static string DocumentStart(string channel) => $$"""

        (() => {
            if (window !== window.top || location.origin !== 'https://{{Host}}' || !window.chrome?.webview) return;
            const hook = Symbol.for('search.extensionStore');
            if (window[hook]) {
                window[hook]();
                return;
            }
            const bridge = window.chrome.webview;
            const post = bridge.postMessage.bind(bridge);
            const listing = () => /^\/detail\/(?:[^/]+\/)?([a-p]{32})\/*$/.exec(location.pathname)?.[1];

            // Apply this before the Store renders its Chrome promotion. A card
            // hidden from the start can't take focus when its script opens it.
            // Constructed stylesheets also work under the Store's style CSP.
            const sheet = new CSSStyleSheet();
            sheet.replaceSync(`
                [role="dialog"]:has(img[src*="productlogos/chrome"]) { display: none !important; }
                button[data-search-store-native] { position: absolute !important; visibility: hidden !important; }
                button[data-search-store-action] {
                    background: #0b57d0; color: white; border: 0; border-radius: 20px; padding: 8px 24px;
                    box-sizing: border-box; min-block-size: 40px; inline-size: max-content; white-space: nowrap;
                    font: 500 14px system-ui; cursor: pointer; align-self: start;
                }
            `);
            document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

            const action = document.createElement('button');
            action.type = 'button';
            action.textContent = 'Add to Search';
            action.dataset.searchStoreAction = '';
            let currentId, installed = false;
            bridge.addEventListener('message', event => {
                const state = event.data;
                if (state?.type !== 'searchStoreStatus' || state.id !== listing()) return;
                currentId = state.id;
                installed = state.installed === true;
                const label = installed ? 'Remove from Search' : 'Add to Search';
                if (action.textContent !== label) action.textContent = label;
            });
            const visible = node => node.checkVisibility({ visibilityProperty: true });
            window.addEventListener('click', event => {
                if (event.target !== action) return;
                event.stopImmediatePropagation();
                if (event.isTrusted && listing() && visible(action))
                    post({ channel: {{JsonSerializer.Serialize(channel)}},
                        kind: currentId === listing() && installed ? 'storeRemove' : 'storeAdd', value: '' });
            }, true);

            let replaced;
            function replace(button) {
                if (replaced !== button) {
                    replaced?.removeAttribute('data-search-store-native');
                    replaced = button;
                }
                // The live Store hydrates its server-rendered button in place,
                // removing attributes even when the element identity is unchanged.
                if (button && !button.hasAttribute('data-search-store-native'))
                    button.dataset.searchStoreNative = '';
            }

            function place() {
                const heading = Array.from(document.querySelectorAll('h1')).find(visible);
                if (!heading) {
                    action.remove();
                    replace(undefined);
                    return;
                }

                // The install controller owns the title-row action across locales
                // and enabled states. The label also covers older Store markup.
                const header = heading.closest('section') || heading.parentElement;
                const install = Array.from(header.querySelectorAll('[jscontroller="ri2s0b"]')).find(visible);
                const slot = install && (Array.from(install.querySelectorAll('[data-is-touch-wrapper]')).find(visible) || install);
                const native = Array.from((slot || header).querySelectorAll('button:not([data-search-store-action])')).find(button =>
                    (button === replaced
                        ? button.checkVisibility() && getComputedStyle(button.parentElement).visibility === 'visible'
                        : visible(button)) &&
                    (slot || [button.getAttribute('aria-label'), button.textContent].some(label =>
                        /^(?:add to (?:google )?chrome|ajouter à (?:google )?chrome)$/i.test(label?.trim().replace(/\s+/g, ' ')))));
                const focused = document.activeElement === action || document.activeElement === native;
                replace(native);
                if (slot && !native) {
                    if (action.parentElement !== slot) slot.append(action);
                } else {
                    const anchor = native || heading;
                    if (action.previousElementSibling !== anchor) anchor.after(action);
                }
                if (focused && document.activeElement !== action && visible(action))
                    action.focus({ preventScroll: true });
            }
            const observer = new MutationObserver(place);
            let watching = false;
            function update() {
                // Watch listings only. Search suggestions can update on every keystroke.
                if (currentId !== listing()) {
                    currentId = undefined;
                    installed = false;
                    action.textContent = 'Add to Search';
                }
                if (!listing()) {
                    if (watching) {
                        observer.disconnect();
                        watching = false;
                        action.remove();
                        replace(undefined);
                    }
                    return;
                }
                if (!watching) {
                    // The Store can keep previous views in the DOM and hide them.
                    observer.observe(document, { childList: true, subtree: true,
                        characterData: true,
                        attributeFilter: ['aria-label', 'class', 'data-is-touch-wrapper', 'data-search-store-native', 'disabled', 'hidden', 'jscontroller', 'style'] });
                    watching = true;
                }
                place();
            }
            // Same-document category and listing changes also fire this event.
            window[hook] = update;
            window.navigation?.addEventListener('currententrychange', update);
            update();
        })();
        """;

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        UseCookies = false, AllowAutoRedirect = false
    }) { Timeout = TimeSpan.FromSeconds(45) };

    internal static async Task<ChromeExtensionPackage> Fetch(string id, string productVersion,
        CancellationToken token, HttpClient? transport = null)
    {
        var version = productVersion.Split(' ', 2)[0];
        if (!Version.TryParse(version, out _)) throw new InvalidOperationException("The WebView2 version is unavailable.");
        var request = new Uri("https://clients2.google.com/service/update2/crx?response=redirect&prodversion=" +
            Uri.EscapeDataString(version) + "&acceptformat=crx3&x=" + Uri.EscapeDataString($"id={id}&installsource=ondemand&uc"));
        for (var tries = 0; tries < 5; tries++)
        {
            using var response = await (transport ?? Client).GetAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location) throw new InvalidDataException("The store returned an empty redirect.");
                request = location.IsAbsoluteUri ? location : new Uri(request, location);
                var host = request.IdnHost;
                if (request.Scheme != "https" || request.UserInfo.Length > 0 || !request.IsDefaultPort ||
                    !(host.EndsWith(".google.com", StringComparison.Ordinal) ||
                      host.EndsWith(".googleusercontent.com", StringComparison.Ordinal) || host.EndsWith(".gvt1.com", StringComparison.Ordinal)))
                    throw new InvalidDataException("The Chrome Web Store returned an unrecognized download address.");
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The Chrome Web Store returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > ChromeExtensionPackage.MaximumDownloadSize)
                throw new InvalidDataException("The extension is too large to install.");
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int length;
            while ((length = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (output.Length + length > ChromeExtensionPackage.MaximumDownloadSize)
                    throw new InvalidDataException("The extension is too large to install.");
                output.Write(buffer, 0, length);
            }
            return ChromeExtensionPackage.Verify(output.ToArray(), id);
        }
        throw new HttpRequestException("The Chrome Web Store redirected the download too many times.");
    }

    internal static string ReadManifest(string directory) => ChromeExtensionPackage.ReadManifest(directory);

    internal static async Task<CoreWebView2BrowserExtension> Load(CoreWebView2Profile profile, string folder)
    {
        try { return await profile.AddBrowserExtensionAsync(folder); }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or
            IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // WebView2 reports load failures as HRESULTs, sometimes with only a generic message.
            throw new InvalidDataException(
                $"WebView2 couldn't load the extension (0x{error.HResult:X8}). {error.Message}", error);
        }
    }

    internal static (string Name, string Access) Manifest(string directory, string manifest)
    {
        using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
        var self = json.RootElement;
        var access = ExtensionSiteAccess.Read(self) ?? throw new InvalidDataException("Expected an extension manifest object.");
        var title = self.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()! : Path.GetFileName(directory);
        if (title.StartsWith("__MSG_", StringComparison.Ordinal) && title.EndsWith("__", StringComparison.Ordinal) &&
            self.TryGetProperty("default_locale", out var locale) && locale.ValueKind == JsonValueKind.String &&
            locale.GetString() is { Length: > 0 and < 24 } culture &&
            culture.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            var source = Path.Combine(directory, "_locales", culture, "messages.json");
            if (File.Exists(source) && new FileInfo(source).Length < 1024 * 1024)
            {
                using var messages = JsonDocument.Parse(File.ReadAllText(source));
                if (messages.RootElement.TryGetProperty(title[6..^2], out var item) &&
                    item.TryGetProperty("message", out var translated) && translated.ValueKind == JsonValueKind.String)
                    title = translated.GetString()!;
            }
        }
        return (Address.Clean(title), access.InstallSummary());
    }
}

internal sealed partial class TabPage
{
    private bool OffersStoreInstall => !IsPeek && !popup && !Tab.Private && !owner.Transient && !ProxyWindows.Active;
    internal long StoreLocationRevision { get; private set; }
    private long storeStatusRequest;

    internal bool StillOnStoreListing(string id, long revision) =>
        OffersStoreInstall && !disposed && visible && StoreLocationRevision == revision &&
        ExtensionStore.ListingId(Source, Source) == id;

    internal async Task RefreshStoreListing(bool installBridge = false)
    {
        if (!OffersStoreInstall || disposed || !ExtensionStore.IsStoreSource(Source) || Core is not { } core) return;
        var revision = StoreLocationRevision;
        if (installBridge) await PageScripts.EvaluatePassive(core, ExtensionStore.DocumentStart(channel));
        if (revision != StoreLocationRevision || ExtensionStore.ListingId(Source, Source) is not { } id) return;
        var request = ++storeStatusRequest;
        try
        {
            var profile = core.Profile;
            if (profile.IsInPrivateModeEnabled) return;
            var installed = (await profile.GetBrowserExtensionsAsync()).Any(extension => extension.Id == id);
            if (disposed || Core != core || revision != StoreLocationRevision || request != storeStatusRequest) return;
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "searchStoreStatus", id, installed }));
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotSupportedException) { }
    }
}

internal sealed partial class App
{
    internal string PersonalProfileName => Address.Clean(Library("Default").ProfileLabel ?? "Personal");
    // WebView2 can return the same profile name in lower case. Its install
    // and Search's update must still contend for the same extension.
    internal HashSet<(string Profile, string Id)> ExtensionInstalls { get; } =
        new(EqualityComparer<(string Profile, string Id)>.Create(
            (a, b) => a.Id == b.Id && StringComparer.OrdinalIgnoreCase.Equals(a.Profile, b.Profile),
            key => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Profile), key.Id)));

    internal void LinkExtensionCopy(ExtensionCatalog copy, string id, ExtensionEntry original)
    {
        var personal = Library("Default");
        if (SeparateProfileExtensions || copy == personal ||
            !ReferenceEquals(personal.ExtensionPages.GetValueOrDefault(id), original) ||
            !copy.ExtensionPages.ContainsKey(id)) return;
        var groups = personal.ExtensionCopyGroups ??= new();
        if (!groups.TryGetValue(id, out var group) || group == Guid.Empty) groups[id] = group = Guid.NewGuid();
        (copy.ExtensionCopyGroups ??= new())[id] = group;
        SyncExtensionCopies(personal);
        Dirty();
    }

    private static IEnumerable<ExtensionCatalog> ExtensionCatalogs(Library library)
    {
        yield return library;
        if (library.SeparateExtensionStores != null)
            foreach (var space in library.SeparateExtensionStores.Values) yield return space;
    }

    // A closed profile catches up from Personal before it can publish its
    // saved pins. This also handles a restart after separation was turned off.
    private void RestoreExtensionCopies(Library library)
    {
        if (SeparateProfileExtensions) return;
        foreach (var copy in ExtensionCatalogs(library))
        {
            if (copy.ExtensionCopyGroups is not { Count: > 0 }) continue;
            var personal = Library("Default");
            if (copy != personal) ShareExtensionChoices(personal, copy);
        }
    }

    private void SyncExtensionCopies(ExtensionCatalog changed)
    {
        if (SeparateProfileExtensions || changed.ExtensionCopyGroups is not { Count: > 0 }) return;
        var personal = Library("Default");
        var refresh = new HashSet<ExtensionCatalog>();
        if (changed != personal && ShareExtensionChoices(changed, personal)) refresh.Add(personal);
        foreach (var copy in libraries.Values.SelectMany(ExtensionCatalogs))
            if (copy != personal && ShareExtensionChoices(personal, copy)) refresh.Add(copy);
        refresh.Remove(changed);
        if (refresh.Count > 0)
            foreach (var window in windows.Where(w => !w.IsClosed && refresh.Contains(w.CurrentExtensions)).ToArray())
                window.RefreshExtensionViews();
    }

    // The only shared state is a toolbar pin and a version to offer for
    // review. Never copy a manifest, grant, enabled flag or runtime data.
    private bool ShareExtensionChoices(ExtensionCatalog from, ExtensionCatalog to)
    {
        if (from.ExtensionCopyGroups == null || to.ExtensionCopyGroups == null) return false;
        var changed = false;
        var root = Path.Combine(DataPath, "Extensions");
        foreach (var (id, group) in from.ExtensionCopyGroups)
        {
            if (group == Guid.Empty || to.ExtensionCopyGroups.GetValueOrDefault(id) != group ||
                !from.ExtensionPages.TryGetValue(id, out var source) || !to.ExtensionPages.TryGetValue(id, out var target)) continue;
            if (source.Pinned != target.Pinned)
            {
                to.PinExtension(id, source.Pinned);
                changed = true;
            }
            var version = ExtensionUpdate.Newer(source.Update?.Available, source.Version) ? source.Update!.Available : source.Version;
            if (!ExtensionUpdate.Newer(version, target.Version) ||
                target.Update?.Available is { } offered && !ExtensionUpdate.Newer(version, offered)) continue;
            if (!ExtensionStore.Managed(root, id, from.ExtensionFolders.GetValueOrDefault(id)) ||
                !ExtensionStore.Managed(root, id, to.ExtensionFolders.GetValueOrDefault(id))) continue;
            (target.Update ??= new()).Available = version;
            changed = true;
        }
        return changed;
    }

    internal async Task RemoveUnpackedCopy(string id, string folder)
    {
        var root = Path.Combine(DataPath, "Unpacked");
        if (!ChromeExtensionPackage.IsManagedInstall(root, folder)) return;
        // Install from Personal can share the code directory between several
        // independent WebView2 stores, including profiles that have not opened.
        var open = libraries.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (await Task.Run(() => UnpackedExtension.ClosedProfileUses(DataPath, open, id))) return;
        if (ExtensionInstalls.Any(key => key.Id == id) || libraries.Values.Any(library =>
            library.ExtensionFolders.ContainsKey(id) ||
            library.SeparateExtensionStores?.Values.Any(other => other.ExtensionFolders.ContainsKey(id)) == true)) return;
        ChromeExtensionPackage.RemoveInstall(root, folder);
    }

    internal async Task RemoveProfileExtension(CoreWebView2BrowserExtension extension, ExtensionCatalog library)
    {
        var id = extension.Id;
        await extension.RemoveAsync();
        var copied = library.ExtensionPages.GetValueOrDefault(id)?.UnpackedSource != null;
        library.ForgetExtension(id);
        try
        {
            if (library.ExtensionFolders.Remove(id, out var folder))
            {
                if (copied) await RemoveUnpackedCopy(id, folder);
                else ChromeExtensionPackage.RemoveInstall(Path.Combine(DataPath, "Extensions"), folder);
            }
        }
        finally { ExtensionsChanged(library); }
    }
}

internal sealed partial class BrowserWindow
{
    internal sealed record PersonalExtension(string Id, string Name, string Folder);

    internal bool CanInstallFromPersonal => !app.SeparateProfileExtensions && !ProxyWindows.Active && !app.IsExiting && !closed &&
        ExtensionButtonsVisible && CurrentSignInStore != "Default" &&
        !app.IsRetiredProfile(CurrentProfile) && !app.IsRetiredProfileStore(CurrentSignInStore);

    internal IEnumerable<PersonalExtension> PersonalExtensions()
    {
        if (!CanInstallFromPersonal) yield break;
        foreach (var (id, entry) in app.Library("Default").ExtensionPages)
            if (PersonalExtensionFor(id) is { } source && (entry.Enabled || PersonalExtensionLinked(source) == true))
                yield return source;
    }

    private PersonalExtension? PersonalExtensionFor(string id)
    {
        var personal = app.Library("Default");
        return personal.ExtensionPages.TryGetValue(id, out var entry) && ChromeExtensionPackage.StoreId(id) == id &&
            personal.ExtensionFolders.TryGetValue(id, out var folder) && !string.IsNullOrEmpty(folder) && Path.IsPathFullyQualified(folder)
            ? new(id, entry.Name, folder) : null;
    }

    // Older copies had no link. Offer linking only for the same developer
    // folder or two Store packages, and never infer consent from an ID.
    internal bool? PersonalExtensionLinked(PersonalExtension source)
    {
        if (!CanInstallFromPersonal || PersonalExtensionFor(source.Id) != source) return null;
        var catalog = CurrentExtensions;
        if (!catalog.ExtensionPages.ContainsKey(source.Id) ||
            !catalog.ExtensionFolders.TryGetValue(source.Id, out var folder)) return null;
        var personal = app.Library("Default");
        // Keep Unlink available even when Personal has disabled the source.
        if (personal.ExtensionCopyGroups?.GetValueOrDefault(source.Id) is { } group &&
            group != Guid.Empty && catalog.ExtensionCopyGroups?.GetValueOrDefault(source.Id) == group) return true;
        if (!personal.ExtensionPages[source.Id].Enabled) return null;
        var root = Path.Combine(app.DataPath, "Extensions");
        if (!string.Equals(folder, source.Folder, StringComparison.OrdinalIgnoreCase) &&
            !(ExtensionStore.Managed(root, source.Id, folder) && ExtensionStore.Managed(root, source.Id, source.Folder))) return null;
        return false;
    }

    private string ExtensionDestination
    {
        get
        {
            var profile = Address.Clean(app.Library(CurrentProfile).ProfileLabel ??
                (CurrentProfile == "Default" ? "Personal" : ActiveProfileSpace.Name));
            if (CurrentSignInStore == CurrentProfile) return profile;
            var space = Address.Clean(ActiveProfileSpace.Name);
            return (space == profile ? space : profile + " · " + space) + " (separate sign-ins)";
        }
    }

    internal bool ChangePersonalExtensionLink(PersonalExtension source, bool link, Func<bool> isCurrent, Func<string, bool> confirm)
    {
        if (!isCurrent() || PersonalExtensionLinked(source) is not { } linked || linked == link) return false;
        var copy = CurrentExtensions;
        var original = app.Library("Default").ExtensionPages[source.Id];
        var entry = copy.ExtensionPages[source.Id];
        if (link)
        {
            if (!confirm($"Link {entry.Name} in {ExtensionDestination} with {app.PersonalProfileName}?\n\n" +
                $"Use {app.PersonalProfileName}’s current toolbar pin and share future pin changes and update notices. " +
                "Data, permissions and update approvals stay separate.") || !isCurrent() || CurrentExtensions != copy ||
                PersonalExtensionLinked(source) != false || !ReferenceEquals(copy.ExtensionPages[source.Id], entry) ||
                !ReferenceEquals(app.Library("Default").ExtensionPages[source.Id], original)) return false;
            app.LinkExtensionCopy(copy, source.Id, original);
        }
        else
        {
            copy.ExtensionCopyGroups!.Remove(source.Id);
            app.Dirty();
        }
        return true;
    }

    internal async Task<bool> InstallFromPersonal(PersonalExtension source, Func<bool> isCurrent,
        Func<string, bool> confirm, Action<string> status)
    {
        if (!CanInstallFromPersonal) return false;
        var target = CurrentProfile;
        var store = CurrentSignInStore;
        var library = CurrentExtensions;
        if (!app.Library("Default").ExtensionPages.TryGetValue(source.Id, out var original)) return false;
        bool StillHere() => CanInstallFromPersonal && original.Enabled && CurrentProfile == target && CurrentSignInStore == store &&
            CurrentExtensions == library && isCurrent() && PersonalExtensionFor(source.Id) == source &&
            ReferenceEquals(app.Library("Default").ExtensionPages.GetValueOrDefault(source.Id), original);
        if (!StillHere()) return false;

        var destination = ExtensionDestination;
        bool Approve(string title, string access) => confirm($"Install a copy of {title} in {destination}?\n\n" +
            $"{access}\n\nThe extension can access pages and data here. This copy shares toolbar pin changes and update notices " +
            $"with {app.PersonalProfileName} and its linked copies. Settings, permissions and update approvals stay separate.");

        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile ||
                !profile.ProfileName.Equals(store, StringComparison.OrdinalIgnoreCase) || !StillHere())
                return false;
            if (ChromeExtensionPackage.IsManagedInstall(Path.Combine(app.DataPath, "Extensions"), source.Folder))
            {
                if (!await AddStoreExtension(profile, library, source.Id, this, StillHere, isCurrent, status, Approve)) return false;
                app.LinkExtensionCopy(library, source.Id, original);
                return true;
            }

            var key = (profile.ProfileName, source.Id);
            if (!app.ExtensionInstalls.Add(key)) return false;
            try
            {
                var installed = await profile.GetBrowserExtensionsAsync();
                if (!StillHere() || AlreadyInstalled(installed, source.Id, status)) return false;
                var manifest = await Task.Run(() => UnpackedExtension.ReadInstalledManifest(source.Folder, source.Id));
                if (!StillHere()) return false;
                var (title, access) = ExtensionStore.Manifest(source.Folder, manifest);
                access = ExtensionNames.Review(title, source.Id, installed.Select(item => (item.Id, item.Name)), access);
                if (!Approve(title, access + "\n\nTrust the files and future edits in this unpacked folder?\n" + source.Folder) || !StillHere())
                    return false;

                installed = await profile.GetBrowserExtensionsAsync();
                if (!StillHere() || AlreadyInstalled(installed, source.Id, status)) return false;
                if (await Task.Run(() => UnpackedExtension.ReadInstalledManifest(source.Folder, source.Id)) != manifest)
                    throw new InvalidDataException("The extension manifest changed during review. Review it again before installing.");
                if (!StillHere()) return false;
                var name = await InstallExtensionPackage(profile, library, source.Id, source.Folder, original.UnpackedSource);
                app.LinkExtensionCopy(library, source.Id, original);
                if (StillHere()) status(name + " installed.");
                return true;
            }
            finally { app.ExtensionInstalls.Remove(key); }
        }
        catch (Exception error) when (error is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or COMException)
        {
            if (StillHere()) status(error.Message);
            return false;
        }
    }

    internal void OpenExtensionStore()
    {
        if (!ExtensionButtonsVisible || ProxyWindows.Active) return;
        CloseSpacesSpread();
        OpenTab(ExtensionStore.Home);
    }

    internal async Task<bool> InstallUnpacked(string folder, Func<bool> current, Func<string, bool> approve, Action<string> status)
    {
        var catalog = CurrentExtensions;
        bool Here() => ExtensionsAvailable && !app.IsExiting && !app.IsRetiredProfile(CurrentProfile) &&
            CurrentExtensions == catalog && current();
        if (!Here()) return false;
        var root = Path.Combine(app.DataPath, "Unpacked");
        using var package = await Task.Run(() => new UnpackedExtension(folder, root));
        if (!Here() || await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile || !Here()) return false;
        var key = (profile.ProfileName, package.SourceId);
        if (!app.ExtensionInstalls.Add(key)) return false;
        try
        {
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!Here() || AlreadyInstalled(installed, package.SourceId, status)) return false;
            if (installed.Any(extension => catalog.ExtensionFolders.TryGetValue(extension.Id, out var saved) &&
                ChromeExtensionPackage.IsManagedInstall(root, saved) &&
                Path.GetFileName(saved).StartsWith(package.SourceId + "-", StringComparison.Ordinal)))
            {
                status("This folder is already installed in the selected profile.");
                return false;
            }
            var (title, access) = ExtensionStore.Manifest(package.Folder, package.Manifest);
            access = ExtensionNames.Review(title, package.Id, installed.Select(item => (item.Id, item.Name)), access);
            var trust = package.Copied
                ? "Search will load a copy without external links or a supplied extension key."
                : "Only load this folder if you trust its files and future edits.";
            if (!approve($"Load {title}?\n\n{access}\n\n{trust}\n{package.Source}") || !Here()) return false;
            installed = await profile.GetBrowserExtensionsAsync();
            if (!Here() || AlreadyInstalled(installed, package.Id, status)) return false;
            await Task.Run(package.CheckReview);
            if (!Here()) return false;
            var name = await InstallExtensionPackage(profile, catalog, package.Id, package.Folder,
                package.Copied ? package.Source : null);
            package.Keep();
            if (Here()) status(name + " installed.");
            return true;
        }
        finally { app.ExtensionInstalls.Remove(key); }
    }

    internal async Task<bool> InstallStoreLink(string link, Func<bool> isCurrent, Action<string> status)
    {
        if (!ExtensionsAvailable || ChromeExtensionPackage.StoreId(link) is not { } id) return false;
        var library = CurrentExtensions;
        var tab = Active;
        bool StillHere() => ExtensionsAvailable && Active == tab && CurrentExtensions == library && isCurrent();
        if (!StillHere() || await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile || !StillHere())
            return false;
        if (app.ExtensionInstalls.Contains((profile.ProfileName, id)))
        {
            status("This extension is already being installed.");
            return false;
        }
        // Direct entry and listing clicks share the signed package and permission review path.
        return await AddStoreExtension(profile, library, id, this, StillHere, () => IsActive, status);
    }

    internal async Task ChangeStoreExtension(TabPage page, string id, long revision, bool remove)
    {
        bool StillHere() => !closed && !ProxyWindows.Active && ExtensionButtonsVisible && ActivePage == page &&
            page.StillOnStoreListing(id, revision);

        if (!IsActive || !StillHere() || page.Core is not { } core) return;
        try
        {
            var profile = core.Profile;
            if (profile.IsInPrivateModeEnabled) return;
            var library = app.ExtensionLibrary(page.Profile, page.RuntimeProfile);
            if (!remove)
            {
                await AddStoreExtension(profile, library, id, this, StillHere, () => IsActive, Status);
                return;
            }
            var installKey = (profile.ProfileName, id);
            if (!app.ExtensionInstalls.Add(installKey)) return;
            try
            {
                var extension = (await profile.GetBrowserExtensionsAsync()).FirstOrDefault(item => item.Id == id);
                if (extension == null || !IsActive || !StillHere()) return;
                var details = Design.Text("This removes the extension from this profile.", "Ink", 13);
                if (ReviewExtensionChange(this, "Remove", $"Remove {extension.Name}?", details) && IsActive && StillHere())
                    await app.RemoveProfileExtension(extension, library);
            }
            finally { app.ExtensionInstalls.Remove(installKey); }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or IOException or UnauthorizedAccessException)
        {
            if (StillHere()) Status("Search couldn't change this extension.");
        }
        finally { if (StillHere()) _ = page.RefreshStoreListing(); }
    }

    private async Task<bool> AddStoreExtension(CoreWebView2Profile profile, ExtensionCatalog library, string id, Window owner,
        Func<bool> stillHere, Func<bool> canConfirm, Action<string> status, Func<string, string, bool>? approve = null)
    {
        if (profile.IsInPrivateModeEnabled || !stillHere()) return false;
        var key = (profile.ProfileName, id);
        if (!app.ExtensionInstalls.Add(key)) return false;

        var directory = Path.Combine(app.DataPath, "Extensions");
        string? install = null;
        try
        {
            var installed = await profile.GetBrowserExtensionsAsync();
            if (!stillHere() || AlreadyInstalled(installed, id, status)) return false;

            status(ExtensionStore.Downloading);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var package = await ExtensionStore.Fetch(id, app.Runtime.BrowserVersionString, timeout.Token,
                app.IsTest ? app.ExtensionUpdateFixture : null);
            if (!stillHere()) return false;
            install = await Task.Run(() => package.Unpack(directory), timeout.Token);
            var manifest = ExtensionStore.ReadManifest(install);
            var (name, access) = ExtensionStore.Manifest(install, manifest);
            access = ExtensionNames.Review(name, id, installed.Select(item => (item.Id, item.Name)), access);
            if (!canConfirm() || !stillHere() || !(approve?.Invoke(name, access) ?? ConfirmStoreInstall()) || !stillHere())
                return false;

            bool ConfirmStoreInstall()
            {
                var details = Design.Text(access, "Ink", 13);
                details.TextWrapping = TextWrapping.Wrap;
                return ReviewExtensionChange(owner, "Add", $"Add {name}?", details);
            }

            installed = await profile.GetBrowserExtensionsAsync();
            if (!stillHere() || AlreadyInstalled(installed, id, status)) return false;
            if (!ExtensionStore.Managed(directory, id, install) || ExtensionStore.ReadManifest(install) != manifest)
                throw new InvalidDataException("The extension changed during review. Review it again before installing.");
            var installedName = await InstallExtensionPackage(profile, library, id, install);
            install = null;
            if (stillHere()) status(installedName + " installed.");
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or
            JsonException or InvalidOperationException or OperationCanceledException or COMException)
        {
            if (stillHere()) status(error is OperationCanceledException ? "The extension download timed out." : error.Message);
            return false;
        }
        finally
        {
            if (install is not null) ChromeExtensionPackage.RemoveInstall(directory, install);
            app.ExtensionInstalls.Remove(key);
        }
    }

    private async Task<string> InstallExtensionPackage(CoreWebView2Profile profile, ExtensionCatalog library, string id,
        string folder, string? unpackedSource = null)
    {
        var extension = await ExtensionStore.Load(profile, folder);
        if (extension.Id != id)
        {
            await extension.RemoveAsync();
            throw new InvalidDataException("WebView2 loaded the extension under a different ID.");
        }
        app.RegisterExtension(library, extension, folder, unpackedSource);
        return extension.Name;
    }

    private static bool AlreadyInstalled(IEnumerable<CoreWebView2BrowserExtension> installed, string id, Action<string> status)
    {
        if (!installed.Any(extension => extension.Id == id)) return false;
        status("This extension is already installed in the selected profile.");
        return true;
    }
}
