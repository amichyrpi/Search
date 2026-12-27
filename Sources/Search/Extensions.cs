using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class ExtensionStore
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
            const listing = () => /^\/detail\/(?:[^/]+\/)?[a-p]{32}\/*$/.test(location.pathname);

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
            const visible = node => node.checkVisibility({ visibilityProperty: true });
            window.addEventListener('click', event => {
                if (event.target !== action) return;
                event.stopImmediatePropagation();
                if (event.isTrusted && listing() && visible(action))
                    post({ channel: {{JsonSerializer.Serialize(channel)}}, kind: 'storeAdd', value: '' });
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
        CancellationToken token)
    {
        var version = productVersion.Split(' ', 2)[0];
        if (!Version.TryParse(version, out _)) throw new InvalidOperationException("The WebView2 version is unavailable.");
        var request = new Uri("https://clients2.google.com/service/update2/crx?response=redirect&prodversion=" +
            Uri.EscapeDataString(version) + "&acceptformat=crx3&x=" + Uri.EscapeDataString($"id={id}&installsource=ondemand&uc"));
        for (var tries = 0; tries < 5; tries++)
        {
            using var response = await Client.GetAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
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

    internal static string ReadManifest(string directory)
    {
        var manifest = new FileInfo(Path.Combine(directory, "manifest.json"));
        if (manifest.Length > 1024 * 1024 || manifest.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Choose a regular extension manifest under 1 MiB.");
        return File.ReadAllText(manifest.FullName);
    }

    internal static (string Name, string Access) Manifest(string directory, string manifest)
    {
        using var json = JsonDocument.Parse(manifest, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
        var self = json.RootElement;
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
        var grants = new List<string>();
        Add(self, "permissions");
        Add(self, "host_permissions");
        Add(self, "optional_permissions");
        Add(self, "optional_host_permissions");
        if (self.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
            foreach (var script in scripts.EnumerateArray().Where(script => script.ValueKind == JsonValueKind.Object))
                Add(script, "matches");
        var access = string.Join(", ", grants.Select(Address.Clean).Distinct().Take(14));
        return (Address.Clean(title), access.Length == 0 ? "No permissions listed" : "Declared access  " + access);

        void Add(JsonElement obj, string property)
        {
            if (obj.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array)
                grants.AddRange(array.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).Where(value => value.Length < 250));
        }
    }
}

internal sealed partial class TabPage
{
    private bool OffersStoreInstall => !IsPeek && !popup && !Tab.Private && !owner.Transient && !ProxyWindows.Active;
    internal long StoreLocationRevision { get; private set; }

    internal bool StillOnStoreListing(string id, long revision) =>
        OffersStoreInstall && !disposed && visible && StoreLocationRevision == revision &&
        ExtensionStore.ListingId(Source, Source) == id;
}

internal sealed partial class App
{
    internal string PersonalProfileName => Address.Clean(Library("Default").ProfileLabel ?? "Personal");
    internal HashSet<(string Profile, string Id)> ExtensionInstalls { get; } = [];
}

internal sealed partial class BrowserWindow
{
    internal sealed record PersonalExtension(string Id, string Name, string Folder);

    internal bool CanInstallFromPersonal => !app.SeparateProfileExtensions && !ProxyWindows.Active && !app.IsExiting && !closed &&
        ExtensionButtonsVisible && CurrentProfile != "Default" && CurrentSignInStore == CurrentProfile &&
        !app.IsRetiredProfile(CurrentProfile);

    internal IEnumerable<PersonalExtension> PersonalExtensions()
    {
        if (!CanInstallFromPersonal) yield break;
        var personal = app.Library("Default");
        foreach (var (id, entry) in personal.ExtensionPages)
            if (entry.Enabled && ChromeExtensionPackage.StoreId(id) == id &&
                personal.ExtensionFolders.TryGetValue(id, out var folder) && !string.IsNullOrEmpty(folder) && Path.IsPathFullyQualified(folder))
                yield return new(id, entry.Name, folder);
    }

    internal async Task<bool> InstallFromPersonal(PersonalExtension source, Func<bool> isCurrent,
        Func<string, bool> confirm, Action<string> status)
    {
        if (!CanInstallFromPersonal) return false;
        var target = CurrentProfile;
        var library = CurrentExtensions;
        bool StillHere() => CanInstallFromPersonal && CurrentProfile == target && isCurrent() && PersonalExtensions().Contains(source);
        if (!StillHere()) return false;

        var destination = Address.Clean(app.Library(target).ProfileLabel ?? ActiveProfileSpace.Name);
        bool Approve(string title, string access) => confirm($"Install a copy of {title} in {destination}?\n\n" +
            $"{access}\n\nThe extension can access pages and data in this profile. Its settings and site permissions start fresh.");

        try
        {
            if (await BrowserProfile() is not { IsInPrivateModeEnabled: false } profile ||
                !profile.ProfileName.Equals(target, StringComparison.OrdinalIgnoreCase) || !StillHere())
                return false;
            if (ChromeExtensionPackage.IsManagedInstall(Path.Combine(app.DataPath, "Extensions"), source.Folder))
                return await AddStoreExtension(profile, library, source.Id, this, StillHere, isCurrent, status, Approve);

            // Unpacked installs use their original folder for stable Chromium IDs. Only the code directory is reused.
            var key = (profile.ProfileName, source.Id);
            if (!app.ExtensionInstalls.Add(key)) return false;
            try
            {
                var installed = await profile.GetBrowserExtensionsAsync();
                if (!StillHere() || AlreadyInstalled(installed, source.Id, status)) return false;
                var manifest = ExtensionStore.ReadManifest(source.Folder);
                var (title, access) = ExtensionStore.Manifest(source.Folder, manifest);
                if (!Approve(title, access + "\n\nTrust the files and future edits in this unpacked folder?\n" + source.Folder) || !StillHere())
                    return false;

                installed = await profile.GetBrowserExtensionsAsync();
                if (!StillHere() || AlreadyInstalled(installed, source.Id, status)) return false;
                if (ExtensionStore.ReadManifest(source.Folder) != manifest)
                    throw new InvalidDataException("The extension manifest changed during review. Review it again before installing.");
                var name = await InstallExtensionPackage(profile, library, source.Id, source.Folder);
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

    internal async Task InstallStoreExtension(TabPage page, string id, long revision)
    {
        bool StillHere() => !closed && !ProxyWindows.Active && ExtensionButtonsVisible && ActivePage == page &&
            page.StillOnStoreListing(id, revision);

        if (!IsActive || !StillHere() || page.Core is not { } core) return;
        await AddStoreExtension(core.Profile, app.ExtensionLibrary(page.Profile, page.RuntimeProfile), id, this, StillHere,
            () => IsActive, Status);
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
            var package = await ExtensionStore.Fetch(id, app.Runtime.BrowserVersionString, timeout.Token);
            if (!stillHere()) return false;
            install = await Task.Run(() => package.Unpack(directory), timeout.Token);
            var (name, access) = ExtensionStore.Manifest(install, ExtensionStore.ReadManifest(install));
            if (!canConfirm() || !stillHere() || !(approve?.Invoke(name, access) ?? ConfirmStoreInstall()) || !stillHere())
                return false;

            bool ConfirmStoreInstall() => MessageBox.Show(owner, $"Add {name}?\n\n{access}", "Search",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

            installed = await profile.GetBrowserExtensionsAsync();
            if (!stillHere() || AlreadyInstalled(installed, id, status)) return false;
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

    private async Task<string> InstallExtensionPackage(CoreWebView2Profile profile, ExtensionCatalog library, string id, string folder)
    {
        var extension = await profile.AddBrowserExtensionAsync(folder);
        if (extension.Id != id)
        {
            await extension.RemoveAsync();
            throw new InvalidDataException("WebView2 loaded the extension under a different ID.");
        }
        app.RegisterExtension(library, extension, folder);
        return extension.Name;
    }

    private static bool AlreadyInstalled(IEnumerable<CoreWebView2BrowserExtension> installed, string id, Action<string> status)
    {
        if (!installed.Any(extension => extension.Id == id)) return false;
        status("This extension is already installed in the selected profile.");
        return true;
    }
}
