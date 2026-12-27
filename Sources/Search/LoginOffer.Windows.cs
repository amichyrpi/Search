using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private Border? loginOffer;
    private Window? loginOfferOwner;
    private int loginOfferRevision;
    internal WindowsSavedLoginStore? TestOfferStore { get; set; }

    private async Task InstallLoginOffers(CoreWebView2 core)
    {
        const string binding = "__searchLoginOffer";
        await core.CallDevToolsProtocolMethodAsync("Runtime.addBinding", JsonSerializer.Serialize(new
        {
            name = binding, executionContextName = PasswordFillWorld
        }));
        if (disposed) return;
        core.GetDevToolsProtocolEventReceiver("Runtime.bindingCalled").DevToolsProtocolEventReceived += async (_, args) =>
        {
            if (disposed) return;
            try
            {
                using var notification = JsonDocument.Parse(args.ParameterObjectAsJson);
                var message = notification.RootElement;
                if (message.GetProperty("name").GetString() != binding ||
                    !passwordFillContexts.TryGetValue(message.GetProperty("executionContextId").GetInt32(), out var context))
                    return;
                DismissLoginOffer();
                if (message.GetProperty("payload").GetString() is not { Length: > 0 and < 256 } payload ||
                    fillingSavedLogin || !owner.IsActive ||
                    PasswordDocument() is not { } target) return;
                var revision = loginOfferRevision;
                var fillRevision = app.Prefs.PasswordFillRevision;
                var contactRevision = app.Prefs.ContactFillRevision;
                using var json = JsonDocument.Parse(payload);
                var box = json.RootElement;
                if (box.GetArrayLength() != 5 || box[0].GetString() is not { Length: > 0 } id) return;
                var contact = id.StartsWith("contact:", StringComparison.Ordinal);
                if (contact ? !(app.Prefs.FillsContacts || app.Prefs.FillsSavedAddresses) : !app.Prefs.FillsPasswords) return;
                var scale = control.ZoomFactor;
                var left = box[1].GetDouble() * scale;
                var top = box[2].GetDouble() * scale;
                var bottom = box[3].GetDouble() * scale;
                var width = box[4].GetDouble() * scale;
                if (!(bottom > 0 && top < container.ActualHeight && left < container.ActualWidth && left + width > 0))
                    return;
                if (context != await PasswordFillContext(core).WaitAsync(TimeSpan.FromSeconds(2))) return;
                if (revision != loginOfferRevision || PasswordDocument() != target) return;
                if (contact)
                {
                    if (contactRevision != app.Prefs.ContactFillRevision) return;
                    await OfferContact(target, context, id, revision, left, top, bottom, width);
                    return;
                }
                if (id == "generate")
                {
                    var use = await RequestStrongPasswordCommand(core, strongPasswordMenu, mainFrame: true, inline: true);
                    if (use == null || revision != loginOfferRevision || PasswordDocument() != target || !owner.IsActive)
                        return;
                    ShowLoginOffer(target, left, top, bottom, width, [(StrongPasswords.MenuLabel, StrongPasswords.MenuLabel, async () =>
                    {
                        if (PasswordDocument() == target && !await use() && PasswordDocument() == target)
                            owner.Status("Check the password fields and the site's password rules.");
                    })]);
                    return;
                }
                var store = app.IsTest ? TestOfferStore : new WindowsSavedLoginStore(app.DataPath);
                if (store == null || revision != loginOfferRevision || PasswordDocument() != target) return;
                var accounts = await Task.Run(() => store.List(target.Site).OrderBy(entry => entry.UserName,
                    StringComparer.OrdinalIgnoreCase).ToArray());
                if (accounts.Length == 0 || !owner.IsActive || revision != loginOfferRevision ||
                    !app.Prefs.FillsPasswords || fillRevision != app.Prefs.PasswordFillRevision ||
                    PasswordDocument() != target) return;
                ShowLoginOffer(target, left, top, bottom, width, accounts.Select(account =>
                {
                    var label = string.IsNullOrEmpty(account.UserName) ? account.AccountLabel : Address.Clean(account.UserName);
                    Task Choose() => ChooseOfferedLogin(target, store, account, id);
                    return (label, "Fill " + label, (Func<Task>)Choose);
                }));
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { DismissLoginOffer(); }
        };
    }

    private async Task OfferContact(SavedLoginDocument target, string context, string id, int revision,
        double left, double top, double bottom, double width)
    {
        var sources = app.Prefs.ContactFillRevision;
        var cardRevision = MeCard.Revision;
        var addressRevision = SavedAddresses.Revision;
        bool Current() => owner.IsActive && PasswordDocument() == target && sources == app.Prefs.ContactFillRevision &&
            cardRevision == MeCard.Revision && addressRevision == SavedAddresses.Revision;
        using var response = JsonDocument.Parse(await target.Core.CallDevToolsProtocolMethodAsync(
            "Runtime.callFunctionOn", JsonSerializer.Serialize(new
            {
                uniqueContextId = context,
                functionDeclaration = "function(id) { return globalThis.searchSavedLogins?.contactKind(id); }",
                arguments = new[] { new { value = id } }, returnByValue = true, silent = true
            })).WaitAsync(TimeSpan.FromSeconds(2)));
        if (!Current() || revision != loginOfferRevision ||
            !response.RootElement.GetProperty("result").TryGetProperty("value", out var value) ||
            value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } kind) return;

        IEnumerable<MeCard.Offer> contact = app.Prefs.FillsContacts ? MeCard.Offers(MeCard.Read(app.DataPath), kind) : [];
        IEnumerable<MeCard.Offer> saved = app.Prefs.FillsSavedAddresses ? SavedAddresses.Offers(app.DataPath, kind) : [];
        var offers = contact.Concat(saved).Take(6).ToArray();
        if (offers.Length == 0) return;
        ShowLoginOffer(target, left, top, bottom, width, offers.Select(offer =>
        {
            Task Select() => Choose(offer.Values);
            return (Address.Clean(offer.Title), "Fill contact details", (Func<Task>)Select);
        }), offers.Select(offer => Address.Clean(offer.Detail)).ToArray());
        async Task Choose(Dictionary<string, string> values)
        {
            if (!Current()) return;
            var alone = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            try
            {
                if (await PasswordFillContext(target.Core).WaitAsync(TimeSpan.FromSeconds(2)) != context || !Current()) return;
                await PasswordFillCall(target.Core, context,
                    "function(...args) { return globalThis.searchSavedLogins?.contact(...args) === true; }",
                    id, kind, JsonSerializer.Serialize(values), alone ? "1" : "0").WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { }
        }
    }

    private void DismissLoginOffer()
    {
        loginOfferRevision++;
        if (loginOffer == null) return;
        if (loginOfferOwner != null)
        {
            loginOfferOwner.Deactivated -= LoginOfferDeactivated;
            loginOfferOwner.PreviewMouseDown -= LoginOfferOutsideClick;
            loginOfferOwner.PreviewKeyDown -= LoginOfferKey;
        }
        loginOfferOwner = null;
        container.Children.Remove(loginOffer);
        loginOffer = null;
    }

    private void LoginOfferDeactivated(object? sender, EventArgs args) => DismissLoginOffer();

    private void LoginOfferOutsideClick(object sender, MouseButtonEventArgs args)
    {
        if (loginOffer is not { IsMouseOver: true }) DismissLoginOffer();
    }

    private void LoginOfferKey(object sender, KeyEventArgs args)
    {
        // Shift-click fills only the focused contact field.
        if (args.Key is Key.LeftShift or Key.RightShift && loginOffer?.Tag is true) return;
        DismissLoginOffer();
        if (args.Key == Key.Escape) args.Handled = true;
    }

    private void ShowLoginOffer(SavedLoginDocument target, double left, double top, double bottom, double width,
        IEnumerable<(string Label, string Name, Func<Task> Choose)> choices, IReadOnlyList<string>? details = null)
    {
        // Keep the entire picker, including account labels, outside the renderer.
        const double gap = 4;
        var below = container.ActualHeight - bottom - gap;
        var above = top - gap;
        var available = Math.Max(above, below);
        if (available < 64 || container.ActualWidth < 150) return;
        var rows = new StackPanel();
        var header = Design.Text(target.Site.Origin, "Muted", 11);
        header.Margin = new Thickness(8, 4, 8, 5);
        header.TextTrimming = TextTrimming.CharacterEllipsis;
        rows.Children.Add(header);
        var menu = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(4), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Min(container.ActualWidth, Math.Clamp(width, 232, 384)),
            MaxHeight = Math.Min(260, available),
            Child = new ScrollViewer
            {
                Content = rows, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            }
        };
        menu.Tag = details != null;
        AutomationProperties.SetAutomationId(menu, "SavedLoginOffers");
        Design.Use(menu, Border.BackgroundProperty, "Ground");
        Design.Use(menu, Border.BorderBrushProperty, "Hairline");
        var fillRevision = app.Prefs.PasswordFillRevision;
        var index = 0;
        foreach (var (text, name, choose) in choices)
        {
            var label = Design.Text(text, "Ink", 13);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement content = label;
            if (details != null)
            {
                var detail = Design.Text(details[index++], "Muted", 11);
                detail.TextTrimming = TextTrimming.CharacterEllipsis;
                content = new StackPanel { Children = { label, detail } };
            }
            var button = Design.Button(content, name, async () =>
            {
                if (loginOffer != menu) return;
                DismissLoginOffer();
                if (fillRevision == app.Prefs.PasswordFillRevision)
                    await choose();
            });
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Focusable = false;
            rows.Children.Add(button);
        }
        loginOffer = menu;
        loginOfferOwner = owner;
        owner.Deactivated += LoginOfferDeactivated;
        owner.PreviewMouseDown += LoginOfferOutsideClick;
        owner.PreviewKeyDown += LoginOfferKey;
        container.Children.Add(menu);
        Panel.SetZIndex(menu, 10);
        menu.Measure(new Size(menu.Width, menu.MaxHeight));
        var y = below >= menu.DesiredSize.Height ? bottom + gap : above - menu.DesiredSize.Height;
        menu.Margin = new Thickness(Math.Clamp(left, 0, container.ActualWidth - menu.Width), Math.Max(0, y), 0, 0);
    }

    private async Task ChooseOfferedLogin(SavedLoginDocument target, WindowsSavedLoginStore store,
        SavedPasswordEntry account, string id)
    {
        if (fillingSavedLogin || !owner.IsActive || PasswordDocument() != target) return;
        fillingSavedLogin = true;
        try
        {
            var result = await FillSavedLogin(target, PasswordProofWindows.Shared.Proof, store,
                (_, choices) => choices.Contains(account) ? account : null,
                current => app.IsTest ? Task.FromResult(false) :
                    PasswordProofWindows.Verify(target.Window, target.Site.Origin, current), id);
            if (result == SavedLoginFillResult.VerificationFailed && PasswordDocument() == target)
                owner.Status("Windows Hello didn’t verify this fill.");
        }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
        finally { fillingSavedLogin = false; }
    }
}
