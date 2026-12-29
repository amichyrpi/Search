using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class App
{
    internal void ApplyPasswordSaving(CoreWebView2Profile profile)
    {
        profile.IsPasswordAutosaveEnabled = !profile.IsInPrivateModeEnabled && Prefs.SavePasswords;
    }
}

internal sealed partial class BrowserWindow
{
    internal void ManageSavedLoginForCurrentTab()
    {
        if (app.IsTest || !IsActive) return;
        if (ActivePage is { } page) page.ManageSavedLogin();
        else Status("Open a regular HTTPS tab to manage its saved logins.");
    }

    internal async void FillSavedLoginForCurrentTab()
    {
        if (app.IsTest || !IsActive) return;
        if (ActivePage is { } page) await page.FillSavedLogin();
        else Status("Open a regular HTTPS tab to fill a saved login.");
    }

    internal bool ClearSearchLogins(string logicalProfile)
    {
        if (app.IsTest) return true;
        try
        {
            PasswordProofWindows.Shared.Proof.Invalidate();
            new WindowsSavedLoginStore(app.DataPath).Clear(App.ProfileName(logicalProfile));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

internal sealed partial class TabPage
{
    private const string PasswordFillWorld = "Search Saved Logins";
    private readonly Dictionary<int, string> passwordFillContexts = [];
    private readonly Dictionary<int, (string FrameId, string Origin)> passwordFillFrameContexts = [];
    private long passwordDocumentRevision;
    private ulong? passwordLoadedNavigation;
    private bool passwordCertificateError;
    private bool fillingSavedLogin;

    private sealed record SavedLoginDocument(CoreWebView2 Core, BrowserWindow Window, Tab Tab,
        long Revision, string Address, SavedLoginSite Site);

    private async Task InstallPasswordProof(CoreWebView2 core)
    {
        if (Tab.Private || IsPeek) return;
        core.GetDevToolsProtocolEventReceiver("Runtime.executionContextCreated").DevToolsProtocolEventReceived += (_, args) =>
        {
            using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
            var context = json.RootElement.GetProperty("context");
            if (args.SessionId.Length != 0)
            {
                if (paymentSessions.TryGetValue(args.SessionId, out var provider)) provider.Created(context);
                return;
            }
            if (context.GetProperty("name").GetString() == PasswordFillWorld &&
                context.TryGetProperty("uniqueId", out var unique) && unique.GetString() is { Length: > 0 } id)
            {
                passwordFillContexts[context.GetProperty("id").GetInt32()] = id;
                if (!context.TryGetProperty("auxData", out var aux)) return;
                passwordFillFrameContexts[context.GetProperty("id").GetInt32()] =
                    (aux.TryGetProperty("frameId", out var frame) ? frame.GetString() ?? "" : "",
                     context.TryGetProperty("origin", out var origin) ? origin.GetString() ?? "" : "");
            }
        };
        core.GetDevToolsProtocolEventReceiver("Runtime.executionContextDestroyed").DevToolsProtocolEventReceived += (_, args) =>
        {
            using var json = JsonDocument.Parse(args.ParameterObjectAsJson);
            var root = json.RootElement;
            var context = root.GetProperty("executionContextId").GetInt32();
            if (args.SessionId.Length != 0)
            {
                if (paymentSessions.TryGetValue(args.SessionId, out var provider) &&
                    provider.Contexts.TryGetValue(context, out var descriptor) &&
                    (!root.TryGetProperty("executionContextUniqueId", out var destroyed) || destroyed.GetString() == descriptor.Unique))
                {
                    provider.Contexts.Remove(context);
                    if (provider.WorldFor(context) is not { } world) return;
                    if (world.Owner.Frame == provider.Frame) RemovePaymentSession(core, provider);
                    else provider.Forget(world);
                }
                return;
            }
            if (passwordFillContexts.TryGetValue(context, out var saved) &&
                (!root.TryGetProperty("executionContextUniqueId", out var unique) || unique.GetString() == saved))
            {
                passwordFillContexts.Remove(context);
                passwordFillFrameContexts.Remove(context);
            }
        };
        core.GetDevToolsProtocolEventReceiver("Runtime.executionContextsCleared").DevToolsProtocolEventReceived += (_, args) =>
        {
            if (args.SessionId.Length != 0)
            {
                if (paymentSessions.TryGetValue(args.SessionId, out var provider))
                {
                    provider.Contexts.Clear();
                    if (provider.Worlds.Values.Any(world => world.Context != null)) RemovePaymentSession(core, provider);
                }
                return;
            }
            passwordFillContexts.Clear();
            passwordFillFrameContexts.Clear();
        };
        try
        {
            await EnableRuntimeEvents(core);
            if (disposed) return;
            await core.CallDevToolsProtocolMethodAsync("Page.addScriptToEvaluateOnNewDocument",
                JsonSerializer.Serialize(new { worldName = PasswordFillWorld, source = PasswordFillFields }));
            if (disposed) return;
            core.NavigationStarting += (_, args) =>
            {
                DismissLoginOffer();
                if (!args.IsRedirected) passwordCertificateError = false;
                passwordDocumentRevision++;
            };
            core.SourceChanged += (_, _) => { DismissLoginOffer(); passwordDocumentRevision++; };
            control.IsVisibleChanged += (_, _) => { DismissLoginOffer(); passwordDocumentRevision++; };
            control.SizeChanged += (_, _) => DismissLoginOffer();
            control.ZoomFactorChanged += (_, _) => DismissLoginOffer();
            core.ServerCertificateErrorDetected += (_, _) =>
            {
                passwordCertificateError = true;
                passwordLoadedNavigation = null;
                passwordDocumentRevision++;
            };
            core.NavigationCompleted += (_, args) =>
            {
                if (args.NavigationId == currentNavigationId)
                    passwordLoadedNavigation = args.IsSuccess && !passwordCertificateError ? args.NavigationId : null;
            };
            await InstallLoginOffers(core);
            if (!disposed) ObservePaymentFrames(core);
            if (!disposed) await InstallCardSubmissionWatcher(core);
        }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
    }

    internal void ManageSavedLogin()
    {
        if (app.IsTest) return;
        if (PasswordDocument() is not { } target)
        {
            owner.Status("Open a regular HTTPS tab to manage its saved logins.");
            return;
        }
        owner.OpenPasswordsForSite(target.Site);
    }

    internal async Task FillSavedLogin()
    {
        if (app.IsTest || fillingSavedLogin || !app.Prefs.FillsPasswords) return;
        var window = owner;
        if (PasswordDocument() is not { } target)
        {
            window.Status("Open a regular HTTPS tab to fill a saved login.");
            return;
        }

        fillingSavedLogin = true;
        try
        {
            var store = new WindowsSavedLoginStore(app.DataPath);
            var result = await FillSavedLogin(target, PasswordProofWindows.Shared.Proof, store,
                (site, choices) => SavedLoginPicker.Show(window, site, choices),
                isCurrent => PasswordProofWindows.Verify(window, target.Site.Origin, isCurrent));
            if (result == SavedLoginFillResult.Cancelled || window.IsClosed || window.Active != target.Tab) return;
            window.Status(result switch
            {
                SavedLoginFillResult.Filled => "Saved login filled.",
                SavedLoginFillResult.VerificationFailed => "Windows Hello didn’t verify this fill.",
                SavedLoginFillResult.SiteChanged => "The page changed while Search was preparing to fill.",
                SavedLoginFillResult.Unavailable => "No saved login is available to fill for this site.",
                _ => "Focus the password field in a sign-in form for this site and check that its fields are empty."
            });
        }
        catch (Exception error) when (SavedLoginUnavailable(error))
        {
            if (!window.IsClosed && window.Active == target.Tab) window.Status("Search couldn’t fill this saved login.");
        }
        finally
        {
            fillingSavedLogin = false;
        }
    }

    internal Task<SavedLoginFillResult> FillSavedLoginForSmoke(PasswordProof proof, WindowsSavedLoginStore store,
        Func<SavedLoginSite, IReadOnlyList<SavedPasswordEntry>, SavedPasswordEntry?> choose, Func<Task<bool>> verify) =>
        app.IsTest && PasswordDocument() is { } target
            ? FillSavedLogin(target, proof, store, choose, _ => verify())
            : Task.FromResult(SavedLoginFillResult.SiteChanged);

    private SavedLoginDocument? PasswordDocument()
    {
        if (disposed || !visible || !control.IsVisible || Loading || IsPeek || Tab.Private || owner.PrivateWindow ||
            Profile != owner.CurrentProfile || app.IsRetiredProfile(Profile) ||
            owner.IsClosed || !owner.IsVisible || owner.WindowState == WindowState.Minimized ||
            owner.WebsitePopup || owner.LittlePreview || owner.Active != Tab ||
            passwordLoadedNavigation != currentNavigationId || Core is not { } core ||
            core.Profile.IsInPrivateModeEnabled || Source is not { } source ||
            SavedLoginSite.For(Profile, source, regular: true) is not { } site) return null;

        return new(core, owner, Tab, passwordDocumentRevision, source.AbsoluteUri, site);
    }

    private async Task<SavedLoginFillResult> FillSavedLogin(SavedLoginDocument target, PasswordProof proof,
        WindowsSavedLoginStore store, Func<SavedLoginSite, IReadOnlyList<SavedPasswordEntry>, SavedPasswordEntry?> choose,
        Func<Func<bool>, Task<bool>> verify, string offer = "", string typed = "")
    {
        if (!app.Prefs.FillsPasswords) return SavedLoginFillResult.Unavailable;
        var revision = app.Prefs.PasswordFillRevision;
        var requireProof = app.Prefs.ProvePasswordFill;
        var choices = store.List(target.Site).OrderBy(entry => entry.UserName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.UserName, StringComparer.Ordinal).ToArray();
        if (choices.Length == 0) return SavedLoginFillResult.Unavailable;
        var token = Guid.NewGuid().ToString("N");
        var core = target.Core;
        var origin = target.Site.Origin;
        var context = await PasswordFillContext(core).WaitAsync(TimeSpan.FromSeconds(2));
        if (!StillHere()) return SavedLoginFillResult.SiteChanged;
        if (context is null || !await PasswordFillCall(core, context,
            "function (token, origin, offer, typed) { return globalThis.searchSavedLogins?.prepare(token, origin, offer, typed) === true; }",
            token, origin, offer, typed).WaitAsync(TimeSpan.FromSeconds(2))) return SavedLoginFillResult.FieldsChanged;

        if (!StillHere()) return SavedLoginFillResult.SiteChanged;
        if (choose(target.Site, choices) is not { } selected) return SavedLoginFillResult.Cancelled;
        if (!choices.Contains(selected)) return SavedLoginFillResult.Unavailable;

        return await proof.FillAsync(target.Window, requireProof, StillHere, () => verify(StillHere),
            () => store.Contains(selected), () => store.Read(selected), login => PasswordFillCall(core, context,
                "function (token, origin, sentAt, name, password) { " +
                "return globalThis.searchSavedLogins?.fill(token, origin, sentAt, name, password) === true; }",
                token, origin, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                login.UserName, login.Password).WaitAsync(TimeSpan.FromSeconds(2)));

        bool StillHere() => app.Prefs.FillsPasswords && app.Prefs.PasswordFillRevision == revision &&
            app.Prefs.ProvePasswordFill == requireProof && PasswordDocument() == target;
    }

    private async Task<string?> PasswordFillContext(CoreWebView2 core)
    {
        using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
        var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        using var world = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
            JsonSerializer.Serialize(new { frameId, worldName = PasswordFillWorld })));
        return world.RootElement.TryGetProperty("executionContextId", out var id)
            ? passwordFillContexts.GetValueOrDefault(id.GetInt32()) : null;
    }

    private static async Task<bool> PasswordFillCall(CoreWebView2 core, string uniqueContextId,
        string functionDeclaration, params string[] arguments)
    {
        return await CallFillWorld(core, null, uniqueContextId, functionDeclaration, arguments);
    }

    private static async Task<bool> CallFillWorld(CoreWebView2 core, string? session, string uniqueContextId,
        string functionDeclaration, params string[] arguments)
    {
        var request = JsonSerializer.Serialize(new
        {
            uniqueContextId,
            functionDeclaration,
            arguments = arguments.Select(value => new { value }).ToArray(),
            returnByValue = true,
            silent = true
        });
        var reply = session == null ? await core.CallDevToolsProtocolMethodAsync("Runtime.callFunctionOn", request)
            : await core.CallDevToolsProtocolMethodForSessionAsync(session, "Runtime.callFunctionOn", request);
        using var json = JsonDocument.Parse(reply);
        return !json.RootElement.TryGetProperty("exceptionDetails", out _) &&
            json.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("value", out var value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool SavedLoginUnavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or ExternalException or InvalidOperationException or
            ArgumentException or KeyNotFoundException or JsonException or TimeoutException or CryptographicException or
            OperationCanceledException or NotImplementedException or NotSupportedException;

    private const string PasswordFillFields = """
        (() => {
          if (location.protocol !== 'https:' || !isSecureContext) return;
          const formElements = Object.getOwnPropertyDescriptor(HTMLFormElement.prototype, 'elements').get;
          const setValue = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
          let selected;

          function autocomplete(box) {
            return (box.getAttribute('autocomplete') ?? '').trim().toLowerCase()
              .replace(/^section-\S+\s+/, '').replace(/\s+webauthn$/, '');
          }

          function postsHere(action, method, target) {
            if (method?.toLowerCase() !== 'post' || (target && target.toLowerCase() !== '_self')) return false;
            const url = action ? URL.parse(action, document.baseURI) : URL.parse(location.href);
            return url?.protocol === 'https:' && url.origin === location.origin && !url.username && !url.password;
          }

          function canFill(box) {
            return box.getRootNode() === document && !box.hasAttribute('is') &&
              !box.matches(':disabled, :autofill') && !box.readOnly &&
              !box.closest('[hidden], [inert], [aria-hidden="true" i]') &&
              box.checkVisibility({ opacityProperty: true, visibilityProperty: true }) &&
              box.getBoundingClientRect().width > 3 && box.getBoundingClientRect().height > 3;
          }

          function emptyCopy(box) {
            const probe = box.cloneNode(false);
            probe.required = true;
            return probe.validity.valueMissing ? probe : null;
          }

          function accepts(box, value, typed = '') {
            if ((box.maxLength >= 0 && value.length > box.maxLength) || box.minLength > value.length) return false;
            const probe = typed === '' ? emptyCopy(box) : box.value === typed ? box.cloneNode(false) : null;
            if (!probe) return false;
            probe.required = true;
            setValue.call(probe, value);
            return probe.validity.valid;
          }

          function signIn(password, focused) {
            if (window !== window.top || !(password instanceof HTMLInputElement) || focused !== document.activeElement ||
                password.type !== 'password' || !['', 'on', 'off', 'current-password'].includes(autocomplete(password)) ||
                !canFill(password) || !password.form) return null;
            const form = password.form;
            const action = form.getAttribute('action');
            const method = form.getAttribute('method');
            const target = form.getAttribute('target') ?? document.querySelector('base[target]')?.getAttribute('target');
            if (!postsHere(action, method, target)) return null;
            const controls = Array.from(formElements.call(form));
            const submits = controls.filter(box => box.type === 'submit').concat(
              Array.from(document.querySelectorAll('input[type="image"]')).filter(box => box.form === form));
            if (submits.some(box => !postsHere(box.getAttribute('formaction') ?? action,
                box.getAttribute('formmethod') ?? method, box.getAttribute('formtarget') ?? target))) return null;
            if (controls.filter(box => box instanceof HTMLInputElement && box.type === 'password').length !== 1 ||
                controls.some(box => autocomplete(box) === 'new-password')) return null;
            const textFields = controls.filter(box => box instanceof HTMLInputElement &&
              ['text', 'email', 'tel'].includes(box.type) && canFill(box));
            const explicitNames = textFields.filter(box => autocomplete(box) === 'username');
            const names = explicitNames.length ? explicitNames : textFields.filter(box =>
              ['', 'on', 'off', 'email'].includes(autocomplete(box)));
            const name = names.length === 1 ? names[0] : null;
            if (focused !== password && focused !== name) return null;
            // Keep the Windows origin, POST and consent requirements. The release
            // judge can only exclude fields, including masked verification codes.
            if (!contacts.accountBox(focused) ||
                (focused !== password && contacts.reservedBox(password)) ||
                (name && focused !== name && contacts.reservedBox(name))) return null;
            return { form, name };
          }

          const contacts = (() => {
        """ + "\n" + ContactForms.Script + "\n" + """
            return Object.freeze({ contactBox, contactKind, fillContact, boxId, seen, accountBox, reservedBox });
          })();

          // Only a trusted click can ask the native view to display account names.
          // Keep the offer tied to the exact controls, including across DOM replacement.
          let offered, serial = 0;
          function dismiss(event) {
            if (!offered || (event?.key === 'Shift' && offered.id.startsWith('contact:'))) return;
            offered = null;
            globalThis.__searchLoginOffer?.('');
          }
          addEventListener('click', event => {
            if (!event.isTrusted) return;
            dismiss();
            const focused = document.activeElement;
            if (event.button !== 0 || event.target !== focused || !navigator.userActivation.isActive ||
                !(focused instanceof HTMLInputElement || focused instanceof HTMLTextAreaElement) ||
                !globalThis.__searchLoginOffer) return;
            const rect = focused.getBoundingClientRect();
            if (window === window.top && focused.type === 'password' && /(?:^|\s)new-password$/i.test(focused.autocomplete)) {
              offered = { id: 'generate', focused };
              globalThis.__searchLoginOffer(JSON.stringify([offered.id, rect.left, rect.top, rect.bottom, rect.width]));
              return;
            }
            const password = focused.form && Array.from(formElements.call(focused.form)).find(box =>
              box instanceof HTMLInputElement && box.type === 'password');
            if (password) {
              const fields = signIn(password, focused);
              if (!fields || !emptyCopy(password) || (fields.name && !emptyCopy(fields.name))) return;
              offered = { id: String(++serial), focused, password, typed: '', ...fields };
            } else {
              // Classification is requested by the native view only if the user opted in.
              if (!['text', 'email', 'tel', 'textarea', 'number'].includes(focused.type)) return;
              offered = { id: 'contact:' + (++serial), focused, form: focused.form, href: location.href };
            }
            const id = offered.id;
            globalThis.__searchLoginOffer(JSON.stringify([id, rect.left, rect.top, rect.bottom, rect.width]));
          }, true);
          addEventListener('keydown', event => {
            if (offered?.name === event.target && offered.focused === event.target &&
                !['Escape', 'Tab', 'Enter'].includes(event.key)) return;
            dismiss(event);
          }, true);
          addEventListener('input', event => {
            // Never observe a password or a code. Only a trusted edit of the
            // original, still eligible username field can narrow this picker.
            if (!event.isTrusted || !offered?.name || offered.name !== event.target ||
                offered.focused !== event.target ||
                signIn(offered.password, offered.focused)?.name !== offered.name ||
                offered.name.value.length > 256) return dismiss();
            offered.typed = offered.name.value;
            globalThis.__searchLoginOffer?.('filter:' + JSON.stringify([offered.id, offered.typed]));
          }, true);
          for (const event of ['focusout', 'scroll', 'resize', 'pagehide', 'pointerdown'])
            addEventListener(event, dismiss, true);

          function cardTarget(id) {
            return typeof id === 'string' && id.startsWith('contact:') && offered?.id === id &&
              offered.href === location.href && offered.focused === document.activeElement &&
              offered.focused.form === offered.form && canFill(offered.focused);
          }
          function contactKind(id) {
            if (window !== window.top || !cardTarget(id) || !contacts.seen(offered.focused)) return null;
            // A field can change from shipping to billing without losing
            // focus, its form owner or its autocomplete kind.
            const field = contacts.contactKind(offered.focused);
            if (!field || (offered.group !== undefined && offered.group !== field.group)) return null;
            offered.group = field.group;
            return contacts.contactBox(offered.focused);
          }
          globalThis.searchSavedLogins = Object.freeze({
            contactKind, cardTarget,
            contact(id, kind, data, alone) {
              if (!kind || contactKind(id) !== kind) return false;
              const box = contacts.boxId(offered.focused);
              offered = null;
              return contacts.fillContact(JSON.parse(data), alone === '1', box, 'rgba(86,156,255,0.28)') > 0;
            },
            prepare(token, origin, offer, typed) {
              selected = null;
              if (location.origin !== origin) return false;
              const focused = document.activeElement;
              const password = offer ? offered?.password : focused;
              const fields = signIn(password, focused);
              if (!fields || !emptyCopy(password)) return false;
              if (offer && (offered?.id !== offer || offered.focused !== focused ||
                  fields.name !== offered.name || fields.form !== offered.form ||
                  offered.typed !== typed || (fields.name && fields.name.value !== typed))) return false;
              offered = null;
              selected = { token, typed, href: location.href, focused: new WeakRef(focused), password: new WeakRef(password),
                form: new WeakRef(fields.form), name: fields.name ? new WeakRef(fields.name) : null };
              return true;
            },
            fill(token, origin, sentAt, name, password) {
              const picked = selected;
              selected = null;
              // A stalled renderer must discard a fill that Search has already timed out.
              if (!picked || Math.abs(Date.now() - Number(sentAt)) >= 2000 ||
                  picked.token !== token || picked.href !== location.href || location.origin !== origin)
                return false;
              const box = picked.password.deref();
              const fields = signIn(box, picked.focused.deref());
              if (!fields || fields.form !== picked.form.deref() || !accepts(box, password)) return false;
              const nameBox = fields.name;
              if (picked.typed && !name) return false;
              if (name && (!nameBox || nameBox !== picked.name?.deref() || !accepts(nameBox, name, picked.typed))) return false;
              if (name) setValue.call(nameBox, name);
              setValue.call(box, password);
              // Leave input events and submission to the user and the site.
              return true;
            }
          });
        })();
        """;
}

internal static class SavedLoginPicker
{
    internal static SavedPasswordEntry? Show(Window owner, SavedLoginSite site, IReadOnlyList<SavedPasswordEntry> choices)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Owner = owner, Title = "Choose a saved login", ShowInTaskbar = false, Content = panel, Width = 440,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        panel.Children.Add(new TextBlock
        {
            Text = site.Origin, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold
        });
        var list = new ListBox
        {
            ItemsSource = choices, DisplayMemberPath = nameof(SavedPasswordEntry.AccountLabel),
            MaxHeight = 240, Margin = new Thickness(0, 12, 0, 12)
        };
        AutomationProperties.SetName(list, "Saved accounts");
        panel.Children.Add(list);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(actions);
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(12, 4, 12, 4) });
        var fill = new Button
        {
            Content = "Fill login", IsDefault = true, IsEnabled = false, Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(5, 0, 0, 0)
        };
        actions.Children.Add(fill);
        list.SelectionChanged += (_, _) => fill.IsEnabled = list.SelectedItem is SavedPasswordEntry;
        fill.Click += (_, _) => { if (list.SelectedItem is SavedPasswordEntry) dialog.DialogResult = true; };
        return dialog.ShowDialog() == true ? list.SelectedItem as SavedPasswordEntry : null;
    }
}
