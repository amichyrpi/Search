using System.Globalization;

namespace Search.Windows;

internal static partial class SavedAddresses
{
    internal static void Edit(BrowserWindow owner, string directory)
    {
        const string protection = "Search protects saved addresses with your Windows account on this device.";
        var (dialog, body, actions) = AddressDialog(owner, owner.Prefs.Look, "Saved Addresses", 520, 430);
        var rows = new StackPanel();
        var message = AddressMessage(protection);
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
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
            SavedAddress[] addresses;
            try { addresses = Read(directory); }
            catch (Exception error) when (Unavailable(error))
            {
                message.Text = "Search couldn’t read your saved addresses.";
                return;
            }
            message.Text = protection;
            if (addresses.Length == 0) rows.Children.Add(Design.Text("No saved addresses", "Muted"));
            foreach (var address in addresses)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(buttons, Dock.Right);
                buttons.Children.Add(Design.Button("Edit…", "Edit address", () => Change(address, adding: false), "Wash"));
                var remove = Design.Button("Remove", "Remove address", () => ConfirmRemoval(address));
                remove.Margin = new Thickness(4, 0, 0, 0);
                buttons.Children.Add(remove);
                row.Children.Add(buttons);

                var summary = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                var title = address.Name.Length > 0 ? address.Name : address.OneLine;
                summary.Children.Add(Design.Text(title.Length > 0 ? title : "Saved address"));
                var detail = address.Name.Length > 0 ? address.OneLine : "Saved address";
                if (title.Length > 0 && detail.Length > 0) summary.Children.Add(Design.Text(detail, "Muted", 12));
                row.Children.Add(summary);
                rows.Children.Add(row);
            }
        }

        void Change(SavedAddress address, bool adding)
        {
            if (EditAddress(dialog, owner.Prefs.Look, directory, address, adding)) Refresh();
        }

        void ConfirmRemoval(SavedAddress address)
        {
            var (prompt, content, buttons) = AddressDialog(dialog, owner.Prefs.Look, "Remove this address?", 390, 168);
            var detail = AddressMessage(address.OneLine.Length > 0 ? address.OneLine : address.Name);
            content.Children.Add(detail);
            var cancel = Design.Button("Cancel", "Cancel", prompt.Close, "Wash");
            cancel.IsCancel = cancel.IsDefault = true;
            buttons.Children.Add(cancel);
            buttons.Children.Add(Design.Button("Remove", "Remove", () =>
            {
                try
                {
                    Remove(directory, address.Id);
                    prompt.DialogResult = true;
                }
                catch (Exception error) when (Unavailable(error)) { detail.Text = "Search couldn’t remove this address."; }
            }, "Tile"));
            if (prompt.ShowDialog() == true) Refresh();
        }
    }

    private static bool EditAddress(Window owner, Look look, string directory, SavedAddress address, bool adding)
    {
        var (editor, body, actions) = AddressDialog(owner, look, adding ? "Add an Address" : "Edit Address", 470, 560);
        var message = AddressMessage("Saved addresses appear beside your contact details when you fill a form.");
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        var rows = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var lines = address.StreetLines;
        var name = Field("Name", address.Name);
        var company = Field("Company", address.Organization);
        var firstLine = Field("Address", lines[0]);
        var secondLine = Field("Apartment or suite", string.Join(", ", lines.Skip(1)));
        var city = Field("City", address.City);
        var region = Field("Region", address.Region);
        var postalCode = Field("Postal code", address.PostalCode);
        var country = Field("Country code", address.Country);
        country.ToolTip = "Two-letter country code, such as FR, US or GB";
        var email = Field("Email", address.Email);
        var phone = Field("Phone", address.Phone);
        editor.Loaded += (_, _) => name.Focus();

        var cancel = Design.Button("Cancel", "Cancel", editor.Close, "Wash");
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        var confirm = adding ? "Add" : "Save";
        var save = Design.Button(confirm, confirm, Save, "Tile");
        save.IsDefault = true;
        actions.Children.Add(save);
        return editor.ShowDialog() == true;

        TextBox Field(string label, string value)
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
