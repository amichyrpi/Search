using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private const string CardSaveBinding = "__searchCheckoutCard";
    private string? cardSaveContext;
    private bool? cardSaveEnabled;
    private Border? cardSavePrompt;
    private CheckoutCard? checkoutCard;
    private DispatcherTimer? cardSaveTimeout;
    private SavedLoginDocument? cardSaveDocument;
    private long? cardSaveNavigatingAt;

    private sealed record CheckoutCard(SavedLoginSite Site, CardSecret Secret, long PreferenceRevision);

#if SEARCH_SMOKE_TESTS
    internal SavedCards? TestCheckoutCards { get; set; }
    internal PasswordProof? TestCheckoutCardProof { get; set; }
    internal Func<Task<bool>>? TestCheckoutCardVerification { get; set; }
#endif

    private bool CanOfferCheckoutCard()
    {
        if (disposed || !app.Prefs.FillsSavedAddresses || app.AgentFor(owner) != null) return false;
        if (!app.IsTest) return true;
#if SEARCH_SMOKE_TESTS
        return TestCheckoutCards != null && TestCheckoutCardProof != null && TestCheckoutCardVerification != null;
#else
        return false;
#endif
    }

    private async Task InstallCardSubmissionWatcher(CoreWebView2 core)
    {
        await core.CallDevToolsProtocolMethodAsync("Runtime.addBinding", JsonSerializer.Serialize(new
        {
            name = CardSaveBinding, executionContextName = PasswordFillWorld
        }));
        if (disposed) return;
        core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled").DevToolsProtocolEventReceived += (_, args) =>
        {
            if (disposed || args.SessionId.Length != 0) return;
            try
            {
                using var notification = JsonDocument.Parse(args.ParameterObjectAsJson);
                var message = notification.RootElement;
                if (message.GetProperty("name").GetString() != CardSaveBinding ||
                    !passwordFillContexts.TryGetValue(message.GetProperty("executionContextId").GetInt32(), out var context))
                    return;
                var payload = message.GetProperty("payload").GetString();
                if (payload == "ready")
                {
                    cardSaveContext = context;
                    cardSaveEnabled = null;
                    RefreshCheckoutCardSetting();
                }
                else if (context == cardSaveContext && payload is { Length: > 0 and <= 4096 } &&
                    CanOfferCheckoutCard() && owner.IsActive &&
                    (PasswordDocument() ?? DepartingCheckoutDocument()) is { } target)
                    OfferSubmittedCard(target, payload);
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { }
        };
        core.NavigationStarting += (_, args) =>
        {
            var nextSite = Uri.TryCreate(args.Uri, UriKind.Absolute, out var address)
                ? SavedLoginSite.For(Profile, address, regular: true) : null;
            if (cardSaveDocument?.Site != nextSite)
                cardSaveDocument = null;
            cardSaveNavigatingAt = cardSaveDocument != null ? Environment.TickCount64 : null;
            if (checkoutCard is { } offer && nextSite != offer.Site)
                DismissCheckoutCard();
            else
                HideCheckoutCardPrompt();
        };
        core.NavigationCompleted += (_, args) =>
        {
            var navigation = args.NavigationId;
            // Let the browser's navigation handler clear Loading before checking the receipt.
            _ = control.Dispatcher.InvokeAsync(() =>
            {
                if (disposed || navigation != currentNavigationId) return;
                cardSaveDocument = PasswordDocument();
                cardSaveNavigatingAt = null;
                RefreshCheckoutCardSetting();
                ShowCheckoutCardPrompt();
            });
        };
        core.ServerCertificateErrorDetected += (_, _) => CancelCheckoutCapture();
        control.IsVisibleChanged += (_, _) => { if (!control.IsVisible) CancelCheckoutCapture(); };
        await core.CallDevToolsProtocolMethodAsync("Page.addScriptToEvaluateOnNewDocument",
            JsonSerializer.Serialize(new { worldName = PasswordFillWorld, source = WatchCardSubmissions }));
    }

    // The WebView and Runtime callbacks arrive on separate channels. A same-origin
    // POST can start while the isolated submit binding is already in transit.
    private SavedLoginDocument? DepartingCheckoutDocument() =>
        cardSaveDocument is { } document && cardSaveNavigatingAt is { } since &&
        Environment.TickCount64 - since < 1500 && !passwordCertificateError && visible &&
        control.IsVisible && owner == document.Window && owner.Active == Tab &&
        owner.CurrentProfile == document.Site.Profile && !app.IsRetiredProfile(Profile)
            ? document : null;

    private void CancelCheckoutCapture()
    {
        cardSaveDocument = null;
        cardSaveNavigatingAt = null;
        DismissCheckoutCard();
    }

    private void RefreshCheckoutCardSetting()
    {
        _ = FindPaymentFrames();
        var enabled = CanOfferCheckoutCard() && (Source is not { } address ||
            owner.Site(this, address)?.NoCheckoutCardOffers != true);
        if (!enabled) DismissCheckoutCard();
        if (Core is not { } core || cardSaveContext is not { } context || cardSaveEnabled == enabled) return;
        cardSaveEnabled = enabled;
        _ = Configure();
        async Task Configure()
        {
            try
            {
                await PasswordFillCall(core, context, "function(flag) { globalThis.searchWatchCards?.(flag === '1'); return true; }",
                    enabled ? "1" : "0");
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { }
        }
    }

    private void OfferSubmittedCard(SavedLoginDocument target, string payload)
    {
        if (checkoutCard != null || owner.Site(this, new Uri(target.Address))?.NoCheckoutCardOffers == true) return;
        using var fields = JsonDocument.Parse(payload);
        var values = fields.RootElement;
        if (values.GetArrayLength() != 6 || values[0].GetString() != target.Address ||
            values[1].GetString() is not { Length: <= 32 } rawNumber || CardNumber.Clean(rawNumber) is not { } number ||
            values[2].GetString() is not { Length: <= 128 } holder) return;
        var expiryText = values[3].GetString();
        if (string.IsNullOrEmpty(expiryText)) expiryText = values[4].GetString() + "/" + values[5].GetString();
        if (expiryText.Length > 16 || CardExpiry.Parse(expiryText) is not { } expiry || expiry.Expired(DateTime.Now))
            return;
#if SEARCH_SMOKE_TESTS
        var store = app.IsTest ? TestCheckoutCards! : new SavedCards(app.DataPath);
#else
        var store = new SavedCards(app.DataPath);
#endif
        if (store.Known(number, expiry)) return;

        checkoutCard = new(target.Site, new(number, holder.Trim(), expiry), app.Prefs.AddressFillRevision);
        cardSaveTimeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        cardSaveTimeout.Tick += (_, _) => DismissCheckoutCard();
        cardSaveTimeout.Start();
        ShowCheckoutCardPrompt();
    }

    private void ShowCheckoutCardPrompt()
    {
        if (cardSavePrompt != null || checkoutCard is not { } offer || !CanOfferCheckoutCard() ||
            PasswordDocument() is not { } target || target.Site != offer.Site) return;
        var description = CardNumber.Brand(offer.Secret.Number) + " ending in " + offer.Secret.Number[^4..];
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var content = new StackPanel
        {
            Children = { Design.Text("Save this payment card?"), Design.Text(description),
                Design.Text(offer.Site.Origin, "Muted", 11), actions }
        };
        var never = Design.ActionPill("Never here", "Never offer to save payment cards on this site", NeverOfferCheckoutCard);
        var dismiss = Design.ActionPill("Not now", "Don't save this payment card", DismissCheckoutCard);
        var save = Design.ActionPill("Save", "Save this payment card", () => _ = SaveCheckoutCard(), filled: true);
        never.Margin = new Thickness(0, 8, 6, 0);
        dismiss.Margin = new Thickness(0, 8, 6, 0);
        save.Margin = new Thickness(0, 8, 0, 0);
        actions.Children.Add(never);
        actions.Children.Add(dismiss);
        actions.Children.Add(save);
        var popup = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(16), Padding = new Thickness(14), CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1), Child = content
        };
        Design.Use(popup, Border.BackgroundProperty, "Ground");
        Design.Use(popup, Border.BorderBrushProperty, "Hairline");
        AutomationProperties.SetAutomationId(popup, "SaveCheckoutCard");
        Panel.SetZIndex(popup, 90);
        cardSavePrompt = popup;
        container.Children.Add(popup);
    }

    private void NeverOfferCheckoutCard()
    {
        if (checkoutCard is not { } offer || PasswordDocument() is not { } target || target.Site != offer.Site ||
            owner.Site(this, new Uri(target.Address), create: true) is not { } site) return;
        site.NoCheckoutCardOffers = true;
        RefreshCheckoutCardSetting();
        app.Dirty();
    }

    private async Task SaveCheckoutCard()
    {
        if (checkoutCard is not { } offer || PasswordDocument() is not { } target || target.Site != offer.Site) return;
        bool Current() => ReferenceEquals(checkoutCard, offer) && CanOfferCheckoutCard() &&
            app.Prefs.AddressFillRevision == offer.PreferenceRevision && PasswordDocument() == target;
        if (!owner.IsActive || !Current() || cardSavePrompt is not { IsEnabled: true } prompt) return;
        prompt.IsEnabled = false;
        try
        {
            SavedCards store = new(app.DataPath);
            var proof = PasswordProofWindows.Shared.Proof;
            Func<Task<bool>> verify = () => PasswordProofWindows.VerifyAction(owner, "save a payment card for " + offer.Site.Origin, Current);
#if SEARCH_SMOKE_TESTS
            if (app.IsTest)
            {
                store = TestCheckoutCards!;
                proof = TestCheckoutCardProof!;
                verify = TestCheckoutCardVerification!;
            }
#endif
            bool stored = false;
            if (await proof.ManageAsync(Current, verify, () => stored = store.Keep(offer.Secret, "") != null) && stored)
                DismissCheckoutCard();
        }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
        finally
        {
            if (cardSavePrompt == prompt) prompt.IsEnabled = true;
        }
    }

    private void HideCheckoutCardPrompt()
    {
        if (cardSavePrompt != null) container.Children.Remove(cardSavePrompt);
        cardSavePrompt = null;
    }

    private void DismissCheckoutCard()
    {
        cardSaveTimeout?.Stop();
        cardSaveTimeout = null;
        checkoutCard = null;
        HideCheckoutCardPrompt();
    }

    private const string WatchCardSubmissions = """
        (() => {
          if (window !== window.top || location.protocol !== 'https:' || !isSecureContext) return;
          const limits = { 'cc-number': 32, 'cc-name': 128, 'cc-exp': 16, 'cc-exp-month': 2, 'cc-exp-year': 4 };
          const kind = field => field.getAttribute('autocomplete')?.trim().toLowerCase().split(/\s+/).pop();
          const normalized = (role, value) => role === 'cc-number' ? value.replace(/[ -]/g, '') : value;
          const eligible = (field, role) => Object.hasOwn(limits, role) &&
            (field instanceof HTMLInputElement && ['text', 'tel', 'number', 'month'].includes(field.type) ||
             field instanceof HTMLSelectElement && ['cc-exp-month', 'cc-exp-year'].includes(role));
          let enabled = false, typed = new WeakMap();
          globalThis.searchWatchCards = value => {
            enabled = value;
            if (!enabled) typed = new WeakMap();
          };
          // A trusted click on Pay does not prove that the user entered a
          // card. Match each submitted value to a trusted edit of that field.
          addEventListener('input', event => {
            if (!enabled || !event.isTrusted) return;
            const field = event.target;
            if (!(field instanceof HTMLInputElement || field instanceof HTMLSelectElement)) return;
            typed.delete(field);
            const role = kind(field);
            if (!eligible(field, role) || field.value.length > limits[role]) return;
            typed.set(field, {role, value:normalized(role, field.value.trim())});
          }, true);
          addEventListener('submit', event => {
            if (!enabled || !event.isTrusted || !navigator.userActivation.isActive ||
                !(event.target instanceof HTMLFormElement) || !event.submitter) return;
            const form = event.target;
            const method = event.submitter.getAttribute('formmethod') ?? form.method;
            if (method.toLowerCase() !== 'post') return;
            const action = event.submitter.getAttribute('formaction') ?? form.action;
            if (new URL(action || location.href, document.baseURI).origin !== location.origin ||
                form.elements.length > 128) return;
            const fields = Object.create(null);
            for (const field of form.elements) {
              const role = kind(field);
              if (!eligible(field, role) || field.matches(':disabled') ||
                  !field.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
              if (Object.hasOwn(fields, role)) return;
              const value = field.value.trim();
              if (value.length > limits[role]) return;
              const edit = typed.get(field);
              if (!edit || edit.role !== role || edit.value !== normalized(role, value)) continue;
              fields[role] = value;
            }
            if (!fields['cc-number'] || !(fields['cc-exp'] || fields['cc-exp-month'] && fields['cc-exp-year'])) return;
            globalThis.__searchCheckoutCard(JSON.stringify([
              location.href, fields['cc-number'], fields['cc-name'] || '', fields['cc-exp'] || '',
              fields['cc-exp-month'] || '', fields['cc-exp-year'] || ''
            ]));
          }, true);
          globalThis.__searchCheckoutCard('ready');
        })();
        """;
}
