using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class TabPage
{
    private Border? loginOffer;
    private Window? loginOfferOwner;
    private int loginOfferRevision;
    private Action<string, string>? filterLogins;
    private Func<Key, bool>? navigateOffer;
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
                if (message.GetProperty("name").GetString() != binding) return;
                var numericId = message.GetProperty("executionContextId").GetInt32();
                var payload = message.GetProperty("payload").GetString();
                PaymentWorld? provider = null;
                string? context;
                if (args.SessionId.Length != 0)
                {
                    if (!paymentSessions.TryGetValue(args.SessionId, out var session) || !session.Ready ||
                        (provider = session.WorldFor(numericId)) is not { Ready: true, Context: not null } || payload == null ||
                        (payload.Length != 0 && !payload.StartsWith("[\"contact:", StringComparison.Ordinal))) return;
                    context = provider.Context;
                }
                else if (!passwordFillContexts.TryGetValue(numericId, out context)) return;
                if (payload is { Length: < 2048 } && payload.StartsWith("filter:", StringComparison.Ordinal))
                {
                    using var change = JsonDocument.Parse(payload[7..]);
                    var fields = change.RootElement;
                    if (fields.GetArrayLength() == 2 && fields[0].GetString() is { } offerId &&
                        fields[1].GetString() is { Length: <= 256 } query)
                        filterLogins?.Invoke(offerId, query);
                    return;
                }
                DismissLoginOffer();
                if (payload is not { Length: > 0 and < 256 } ||
                    fillingSavedLogin || !owner.IsActive ||
                    PasswordDocument() is not { } target) return;
                var revision = loginOfferRevision;
                var fillRevision = app.Prefs.PasswordFillRevision;
                var contactRevision = app.Prefs.AddressFillRevision;
                using var json = JsonDocument.Parse(payload);
                var box = json.RootElement;
                if (box.GetArrayLength() != 5 || box[0].GetString() is not { Length: > 0 } id) return;
                var contact = id.StartsWith("contact:", StringComparison.Ordinal);
                if (contact ? !app.Prefs.FillsSavedAddresses : !app.Prefs.FillsPasswords) return;
                var scale = control.ZoomFactor;
                var left = box[1].GetDouble() * scale;
                var top = box[2].GetDouble() * scale;
                var bottom = box[3].GetDouble() * scale;
                var width = box[4].GetDouble() * scale;
                if (!(bottom > 0 && top < container.ActualHeight && left < container.ActualWidth && left + width > 0))
                    return;
                // Keep typed text local to this picker, including input arriving while
                // account metadata loads. Neither labels nor matches enter the page.
                var typed = "";
                Action<string>? narrow = null;
                if (!contact && id != "generate")
                    filterLogins = (forId, text) =>
                    {
                        if (id != forId || revision != loginOfferRevision) return;
                        if (!owner.IsActive || PasswordDocument() != target || fillRevision != app.Prefs.PasswordFillRevision)
                        {
                            DismissLoginOffer();
                            return;
                        }
                        typed = text;
                        narrow?.Invoke(text);
                    };
                if (!contact && context != await PasswordFillContext(core).WaitAsync(TimeSpan.FromSeconds(2))) return;
                if (revision != loginOfferRevision || PasswordDocument() != target) return;
                if (contact)
                {
                    if (contactRevision != app.Prefs.AddressFillRevision) return;
                    if (provider != null)
                        await OfferPaymentCard(target, context, id, revision, left, top, bottom, width, provider);
                    else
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
                    Task Choose() => ChooseOfferedLogin(target, store, account, id, typed);
                    return (label, "Fill " + label, (Func<Task>)Choose);
                }), enableFilter: filter => { narrow = filter; filter(typed); },
                    accountNames: accounts.Select(account => account.UserName ?? "").ToArray());
            }
            catch (Exception error) when (SavedLoginUnavailable(error)) { DismissLoginOffer(); }
        };
    }

    private async Task OfferContact(SavedLoginDocument target, string context, string id, int revision,
        double left, double top, double bottom, double width)
    {
        var sources = app.Prefs.AddressFillRevision;
        var addressRevision = SavedAddresses.Revision;
        bool Current() => owner.IsActive && PasswordDocument() == target && sources == app.Prefs.AddressFillRevision &&
            addressRevision == SavedAddresses.Revision;
        if (await OfferPaymentCard(target, context, id, revision, left, top, bottom, width)) return;
        if (context != await PasswordFillContext(target.Core).WaitAsync(TimeSpan.FromSeconds(2))) return;
        if (!Current() || revision != loginOfferRevision) return;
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

        var offers = SavedAddresses.Offers(app.DataPath, kind).ToArray();
        if (offers.Length == 0) return;
        ShowLoginOffer(target, left, top, bottom, width, offers.Select(offer =>
        {
            Task Select() => Choose(offer.Values);
            return (Address.Clean(offer.Title), "Fill saved address", (Func<Task>)Select);
        }), offers);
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
        navigateOffer = null;
        filterLogins = null;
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
        if (Keyboard.Modifiers == ModifierKeys.None && navigateOffer?.Invoke(args.Key) == true)
        {
            args.Handled = true;
            return;
        }
        // The isolated field observer closes the list on focus loss or an
        // unrelated edit. Let normal text input and IME composition reach it.
        if (filterLogins != null && args.Key is not (Key.Escape or Key.Enter or Key.Tab)) return;
        var visible = loginOffer?.Visibility == Visibility.Visible;
        DismissLoginOffer();
        if (visible && args.Key == Key.Escape) args.Handled = true;
    }

    // Field coordinates are local to the WebView, which already excludes
    // the toolbar of a Little window and the other half of a split.
    internal static (bool Up, double Room) AccountListRoom(double top, double bottom, double height)
    {
        const double least = 140, edge = 8, gap = 6;
        var below = height - bottom - gap - edge;
        var above = top - gap - edge;
        var up = below < least && above > below;
        return (up, Math.Max(least, up ? above : below));
    }

    private void ShowLoginOffer(SavedLoginDocument target, double left, double top, double bottom, double width,
        IEnumerable<(string Label, string Name, Func<Task> Choose)> choices, IReadOnlyList<AddressOffer>? addresses = null,
        Action<Action<string>>? enableFilter = null, IReadOnlyList<string>? accountNames = null)
    {
        // Keep the entire picker, including account labels, outside the renderer.
        const double gap = 6, margin = 8;
        var (up, available) = AccountListRoom(top, bottom, container.ActualHeight);
        if (enableFilter == null) available = (up ? top : container.ActualHeight - bottom) - gap - margin;
        if (available < 64 || container.ActualWidth < 150) return;
        var rows = new StackPanel();
        var header = Design.Text(target.Site.Origin, "Muted", 11);
        header.Margin = new Thickness(8, 4, 8, 5);
        header.TextTrimming = TextTrimming.CharacterEllipsis;
        // The origin must stay visible even when the last account is highlighted.
        var body = new DockPanel();
        DockPanel.SetDock(header, Dock.Bottom);
        body.Children.Add(header);
        var scroll = new ScrollViewer
        {
            Content = rows, Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        body.Children.Add(scroll);
        var menu = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(4), BorderThickness = new Thickness(1),
            VerticalAlignment = up ? VerticalAlignment.Bottom : VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Min(container.ActualWidth - 2 * margin, Math.Clamp(width, 240, 360)),
            MaxHeight = available,
            Child = body
        };
        menu.Tag = addresses != null;
        AutomationProperties.SetAutomationId(menu, "SavedLoginOffers");
        Design.Use(menu, Border.BackgroundProperty, "Ground");
        Design.Use(menu, Border.BorderBrushProperty, "Hairline");
        if (enableFilter != null && !popup) owner.PanelGround(menu, control);
        var fillRevision = app.Prefs.PasswordFillRevision;
        var all = new List<(string Label, Button Row)>();
        foreach (var (text, name, choose) in choices)
        {
            var label = Design.Text(text, "Ink", 13);
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            FrameworkElement content = label;
            var address = addresses?[all.Count];
            if (address != null)
            {
                var detail = Design.Text(Address.Clean(address.Detail), "Muted", 11);
                detail.TextTrimming = TextTrimming.CharacterEllipsis;
                content = new StackPanel { Children = { label, detail } };
            }
            var button = Design.Button(content, name, async () =>
            {
                if (loginOffer != menu || !menu.IsVisible || PasswordDocument() != target) return;
                DismissLoginOffer();
                if (fillRevision == app.Prefs.PasswordFillRevision)
                    await choose();
            });
            if (address != null) AutomationProperties.SetAutomationId(button, address.Id);
            if (enableFilter != null) button.MinHeight = 32;
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Focusable = false;
            all.Add((accountNames?[all.Count] ?? text, button));
            rows.Children.Add(button);
        }
        loginOffer = menu;
        loginOfferOwner = owner;
        owner.Deactivated += LoginOfferDeactivated;
        owner.PreviewMouseDown += LoginOfferOutsideClick;
        owner.PreviewKeyDown += LoginOfferKey;
        container.Children.Add(menu);
        Panel.SetZIndex(menu, 10);
        Button? lit = null;
        var visible = all.Select(item => item.Row).ToList();
        void Highlight(Button? next)
        {
            if (lit != null) lit.Background = Brushes.Transparent;
            lit = next;
            if (lit == null) return;
            Design.Use(lit, Control.BackgroundProperty, "Hover");
            lit.BringIntoView();
        }
        navigateOffer = key =>
        {
            if (visible.Count == 0 || !owner.IsActive || PasswordDocument() != target) return false;
            var current = lit == null ? -1 : visible.IndexOf(lit);
            switch (key)
            {
                case Key.Down: Highlight(visible[Math.Min(current + 1, visible.Count - 1)]); return true;
                case Key.Up when current >= 0: Highlight(current == 0 ? null : visible[current - 1]); return true;
                case Key.Enter when lit != null:
                    lit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    return true;
                default: return false;
            }
        };
        // Anchor the near edge. The ScrollViewer can remeasure after filtering
        // or when its scrollbar disappears, so a first-pass height is unreliable.
        menu.Margin = new Thickness(Math.Clamp(left, margin, container.ActualWidth - menu.Width - margin),
            up ? 0 : bottom + gap, 0, up ? container.ActualHeight - top + gap : 0);
        enableFilter?.Invoke(text =>
        {
            var query = text.Trim();
            var collator = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            const System.Globalization.CompareOptions compare = System.Globalization.CompareOptions.IgnoreCase |
                System.Globalization.CompareOptions.IgnoreNonSpace;
            visible = all.Where(item => query.Length == 0 || collator.IsPrefix(item.Label, query, compare))
                .Select(item => item.Row).ToList();
            rows.Children.Clear();
            foreach (var row in visible) rows.Children.Add(row);
            menu.Visibility = visible.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (lit != null && !visible.Contains(lit)) Highlight(null);
            if (lit != null) lit.BringIntoView();
            else scroll.ScrollToTop();
        });
    }

    private async Task ChooseOfferedLogin(SavedLoginDocument target, WindowsSavedLoginStore store,
        SavedPasswordEntry account, string id, string typed)
    {
        if (fillingSavedLogin || !owner.IsActive || PasswordDocument() != target) return;
        fillingSavedLogin = true;
        try
        {
            var result = await FillSavedLogin(target, PasswordProofWindows.Shared.Proof, store,
                (_, choices) => choices.Contains(account) ? account : null,
                current => app.IsTest ? Task.FromResult(false) :
                    PasswordProofWindows.Verify(target.Window, target.Site.Origin, current), id, typed);
            if (result == SavedLoginFillResult.VerificationFailed && PasswordDocument() == target)
                owner.Status("Windows Hello didn’t verify this fill.");
        }
        catch (Exception error) when (SavedLoginUnavailable(error)) { }
        finally { fillingSavedLogin = false; }
    }
}
