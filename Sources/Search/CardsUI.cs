using System.Globalization;

namespace Search.Windows;

internal static partial class SavedAddresses
{
    internal static void Edit(BrowserWindow owner, string directory)
    {
        const string protection = "Search protects cards and addresses with your Windows account on this device. Windows Hello verifies each card fill or edit. Security codes are never saved.";
        var (dialog, body, actions) = AddressDialog(owner, owner.Prefs.Look, "Saved Cards and Addresses", 560, 460);
        var cards = new SavedCards(directory);
        var rows = new StackPanel();
        var message = AddressMessage(protection);
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        actions.Children.Add(Design.Button("Add Card…", "Add Card…", () => ChangeCard(null), "Tile"));
        var add = Design.Button("Add Address…", "Add Address…", () => Change(new SavedAddress(), adding: true), "Tile");
        actions.Children.Add(add);
        var done = Design.Button("Done", "Done", dialog.Close, "Wash");
        done.IsCancel = true;
        actions.Children.Add(done);
        Refresh();
        dialog.ShowDialog();

        void Refresh()
        {
            rows.Children.Clear();
            message.Text = protection;
            try
            {
                var saved = cards.List();
                if (saved.Length == 0) rows.Children.Add(Design.Text("No saved cards", "Muted"));
                foreach (var card in saved)
                    Row(card.Title, card.Detail, "card", () => ChangeCard(card),
                        () => ConfirmRemoval("card", card.Title, () => cards.Remove(card.Id)));
            }
            catch (Exception error) when (Unavailable(error)) { message.Text = "Search couldn’t read your saved cards."; }

            SavedAddress[] addresses;
            try { addresses = Read(directory); }
            catch (Exception error) when (Unavailable(error))
            {
                message.Text = "Search couldn’t read your saved addresses.";
                return;
            }
            if (addresses.Length == 0) rows.Children.Add(Design.Text("No saved addresses", "Muted"));
            foreach (var address in addresses)
            {
                var title = address.Name.Length > 0 ? address.Name : address.OneLine;
                var detail = address.Name.Length > 0 ? address.OneLine : "Saved address";
                Row(title.Length > 0 ? title : "Saved address", title.Length > 0 ? detail : "", "address",
                    () => Change(address, adding: false), () => ConfirmRemoval("address",
                        address.OneLine.Length > 0 ? address.OneLine : address.Name, () => Remove(directory, address.Id)));
            }
        }

        void Row(string title, string detail, string kind, Action edit, Action remove)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right);
            buttons.Children.Add(Design.Button("Edit…", "Edit " + kind, edit, "Wash"));
            var delete = Design.Button("Remove", "Remove " + kind, remove);
            delete.Margin = new Thickness(4, 0, 0, 0);
            buttons.Children.Add(delete);
            row.Children.Add(buttons);
            var summary = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            summary.Children.Add(Design.Text(title));
            if (detail.Length > 0) summary.Children.Add(Design.Text(detail, "Muted", 12));
            row.Children.Add(summary);
            rows.Children.Add(row);
        }

        async void ChangeCard(SavedCard? card)
        {
            if (Application.Current is not App { IsTest: false } || owner.PrivateWindow) return;
            bool Current() => dialog.IsVisible && dialog.IsActive && owner.Prefs.FillsSavedAddresses;
            try
            {
                CardSecret? initial = null;
                var proof = PasswordProofWindows.Shared.Proof;
                if (card != null)
                {
                    initial = await cards.Open(card, proof, Current, () =>
                        PasswordProofWindows.VerifyAction(dialog, "edit " + card.Title, Current));
                    if (initial == null) { message.Text = "Search couldn’t verify and open this card."; return; }
                }
                else if (!await proof.ManageAsync(Current, () =>
                    PasswordProofWindows.VerifyAction(dialog, "add a payment card", Current), () => { }))
                {
                    message.Text = "Verify with Windows Hello to add a card.";
                    return;
                }
                if (Current() && EditCard(dialog, owner.Prefs.Look, cards, card, initial)) Refresh();
            }
            catch (Exception error) when (Unavailable(error)) { message.Text = "Search couldn’t open this card."; }
        }

        void Change(SavedAddress address, bool adding)
        {
            if (EditAddress(dialog, owner.Prefs.Look, directory, address, adding)) Refresh();
        }

        void ConfirmRemoval(string kind, string summary, Action remove)
        {
            var (prompt, content, buttons) = AddressDialog(dialog, owner.Prefs.Look, $"Remove this {kind}?", 390, 168);
            var detail = AddressMessage(summary);
            content.Children.Add(detail);
            var cancel = Design.Button("Cancel", "Cancel", prompt.Close, "Wash");
            cancel.IsCancel = cancel.IsDefault = true;
            buttons.Children.Add(cancel);
            buttons.Children.Add(Design.Button("Remove", "Remove", () =>
            {
                try
                {
                    remove();
                    prompt.DialogResult = true;
                }
                catch (Exception error) when (Unavailable(error)) { detail.Text = $"Search couldn’t remove this {kind}."; }
            }, "Tile"));
            if (prompt.ShowDialog() == true) Refresh();
        }
    }

    private static TextBox Field(StackPanel rows, string label, string value)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 8, 6) };
        var caption = Design.Text(label);
        caption.Width = 126;
        row.Children.Add(caption);
        var field = Design.Entry(label, value);
        row.Children.Add(field);
        rows.Children.Add(row);
        return field;
    }

    private static bool EditCard(Window owner, Look look, SavedCards cards, SavedCard? card, CardSecret? initial)
    {
        var (editor, body, actions) = AddressDialog(owner, look, card == null ? "Add a Card" : "Edit " + card.Title, 480, 330);
        var message = AddressMessage("Enter the expiry as MM/YY. You’ll type the security code at checkout.");
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        var rows = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var number = Field(rows, "Card number", initial?.Number ?? "");
        number.IsUndoEnabled = false;
        number.MaxLength = 32;
        var expiry = Field(rows, "Expires", initial?.Expiry.Short ?? "");
        expiry.MaxLength = 12;
        var holder = Field(rows, "Name on card", initial?.Holder ?? "");
        holder.MaxLength = 80;
        var nickname = Field(rows, "Nickname", card?.Nickname ?? "");
        nickname.MaxLength = 40;
        editor.Loaded += (_, _) => number.Focus();
        var cancel = Design.Button("Cancel", "Cancel", editor.Close, "Wash");
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var confirm = card == null ? "Add" : "Save";
        var save = Design.Button(confirm, confirm, Save, "Tile");
        save.IsDefault = true;
        actions.Children.Add(save);
        void Conceal() => editor.Dispatcher.InvokeAsync(() => { if (editor.IsVisible) editor.Close(); });
        var proof = PasswordProofWindows.Shared.Proof;
        proof.SessionUnavailable += Conceal;
        try { return editor.ShowDialog() == true; }
        finally
        {
            proof.SessionUnavailable -= Conceal;
            number.Clear();
        }

        void Save()
        {
            if (CardNumber.Clean(number.Text) is not { } digits)
            {
                message.Text = "Check the digits of the card number.";
                return;
            }
            if (CardExpiry.Parse(expiry.Text) is not { } date)
            {
                message.Text = "Enter the expiry as MM/YY, such as 08/29.";
                return;
            }
            try
            {
                var secret = new CardSecret(digits, holder.Text.Trim(), date);
                if (cards.Keep(secret, nickname.Text.Trim(), card?.Id) != null) editor.DialogResult = true;
                else message.Text = "This card has changed. Reopen it and try again.";
            }
            catch (Exception error) when (Unavailable(error)) { message.Text = "Search couldn’t save this card."; }
        }
    }

    private static bool EditAddress(Window owner, Look look, string directory, SavedAddress address, bool adding)
    {
        var (editor, body, actions) = AddressDialog(owner, look, adding ? "Add an Address" : "Edit Address", 470, 560);
        var message = AddressMessage("Choose a saved address to fill empty fields on a secure page.");
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        var rows = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var lines = address.StreetLines;
        var name = Field(rows, "Name", address.Name);
        var company = Field(rows, "Company", address.Organization);
        var firstLine = Field(rows, "Address", lines[0]);
        var secondLine = Field(rows, "Apartment or suite", string.Join(", ", lines.Skip(1)));
        var city = Field(rows, "City", address.City);
        var region = Field(rows, "Region", address.Region);
        var postalCode = Field(rows, "Postal code", address.PostalCode);
        var country = Field(rows, "Country code", address.Country);
        country.ToolTip = "Two-letter country code, such as FR, US or GB";
        var email = Field(rows, "Email", address.Email);
        var phone = Field(rows, "Phone", address.Phone);
        editor.Loaded += (_, _) => name.Focus();

        var cancel = Design.Button("Cancel", "Cancel", editor.Close, "Wash");
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var confirm = adding ? "Add" : "Save";
        var save = Design.Button(confirm, confirm, Save, "Tile");
        save.IsDefault = true;
        actions.Children.Add(save);
        return editor.ShowDialog() == true;

        void Save()
        {
            var code = Limit(Clean(country).ToUpperInvariant(), 2);
            var updated = address with
            {
                Name = Clean(name), Organization = Clean(company),
                Street = string.Join("\n", new[] { Clean(firstLine), Clean(secondLine) }.Where(line => line.Length > 0)),
                City = Clean(city), Region = Clean(region), PostalCode = Clean(postalCode),
                Country = code, CountryName = SavedAddress.NameOfCountry(code), Email = Clean(email), Phone = Clean(phone)
            };
            try
            {
                if (Keep(directory, updated)) editor.DialogResult = true;
                else message.Text = "Enter at least one address detail.";
            }
            catch (Exception error) when (Unavailable(error)) { message.Text = "Search couldn’t save this address."; }
        }

        static string Clean(TextBox input) => Limit(input.Text.Trim(), 200);
        static string Limit(string text, int length)
        {
            var elements = new StringInfo(text);
            return elements.LengthInTextElements <= length ? text : elements.SubstringByTextElements(0, length);
        }
    }

    private static (Window Window, DockPanel Body, StackPanel Actions) AddressDialog(
        Window owner, Look look, string title, double width, double height)
    {
        var body = new DockPanel { Margin = new Thickness(18) };
        var window = new Window
        {
            Owner = owner, Title = title, Width = width, Height = height,
            MaxHeight = SystemParameters.WorkArea.Height, MinWidth = 340, MinHeight = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body, ShowInTaskbar = false
        };
        Design.Apply(window, look);
        Design.Use(window, Window.BackgroundProperty, "Ground");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        return (window, body, actions);
    }

    private static TextBlock AddressMessage(string text)
    {
        var message = Design.Text(text, "Muted", 12);
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 0, 0, 12);
        return message;
    }
}
