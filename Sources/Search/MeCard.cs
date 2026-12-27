using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Interop;
using Windows.ApplicationModel.Contacts;

namespace Search.Windows;

// Store only the fields explicitly saved in the editor. The system picker
// hands us a single selection. Search never enumerates the address book.
internal static class MeCard
{
    internal static readonly (string Key, string Label)[] Fields =
    [
        ("given-name", "First name"), ("additional-name", "Middle name"), ("family-name", "Last name"),
        ("organization", "Company"), ("email", "Email"), ("tel", "Phone"),
        ("address-line1", "Street"), ("address-line2", "Apartment or suite"),
        ("address-level2", "City"), ("address-level1", "State or region"),
        ("postal-code", "Postal code"), ("country-name", "Country"), ("country", "Country code")
    ];
    private static readonly byte[] Scope = "Search contact details"u8.ToArray();
    internal static long Revision { get; private set; }

    internal static Dictionary<string, string> Read(string directory)
    {
        var path = Path.Combine(directory, "Contact.dat");
        if (!File.Exists(path)) return [];
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), Scope, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(bytes) ?? []; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Save(string directory, Dictionary<string, string> values)
    {
        var path = Path.Combine(directory, "Contact.dat");
        var data = Fields.Where(field => !string.IsNullOrWhiteSpace(values.GetValueOrDefault(field.Key)))
            .ToDictionary(field => field.Key, field => values[field.Key].Trim());
        if (data.Count == 0) File.Delete(path);
        else
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
            var temp = path + ".tmp";
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(bytes, Scope, DataProtectionScope.CurrentUser));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
                File.Delete(temp);
            }
        }
        Revision++;
    }

    internal static Dictionary<string, string> FormValues(Dictionary<string, string> details)
    {
        var values = new Dictionary<string, string>(details);
        string Combine(string separator, params string[] keys) => string.Join(separator,
            keys.Select(key => details.GetValueOrDefault(key)).Where(value => !string.IsNullOrWhiteSpace(value)));
        values["name"] = Combine(" ", "given-name", "additional-name", "family-name");
        values["street-address"] = Combine("\n", "address-line1", "address-line2");
        values["country"] = Combine("", "country").ToUpperInvariant();
        values["tel-national"] = Regex.Replace(Combine("", "tel"), @"^\s*\+\d{1,3}[\s.\-]+", "");
        return values;
    }

    internal static void Edit(BrowserWindow owner, string directory)
    {
        Dictionary<string, string> existing;
        try { existing = Read(directory); }
        catch (Exception e) when (Unavailable(e))
        {
            owner.Status("Search couldn't read your contact card.");
            return;
        }
        var body = new DockPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Owner = owner, Title = "Your contact details", Width = 480, Height = 598,
            MaxHeight = SystemParameters.WorkArea.Height, MinWidth = 340, MinHeight = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body, ShowInTaskbar = false
        };
        Design.Apply(dialog, owner.Prefs.Look);
        Design.Use(dialog, Window.BackgroundProperty, "Ground");
        var message = Design.Text("Choose your own card or enter your details. Search protects them with your Windows account on this device. Shift-click a suggestion to fill just one box.", "Muted", 12);
        message.TextWrapping = TextWrapping.Wrap;
        message.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(message, Dock.Top);
        body.Children.Add(message);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(actions, Dock.Bottom);
        body.Children.Add(actions);
        var rows = new StackPanel();
        body.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var inputs = new Dictionary<string, TextBox>();
        foreach (var (key, title) in Fields)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 10, 3) };
            var label = Design.Text(title);
            label.Width = 136;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            var input = inputs[key] = Design.Entry(title, existing.GetValueOrDefault(key, ""));
            input.MaxLength = key == "country" ? 2 : 256;
            row.Children.Add(input);
            rows.Children.Add(row);
        }
        var pick = Design.Button(Design.Text("From Contacts…"), "Choose your card from Windows Contacts", Pick, "Tile");
        actions.Children.Add(pick);
        async void Pick()
        {
            body.IsEnabled = false;
            try
            {
                if (!await ContactPicker.IsSupportedAsync()) { Manual(); return; }
                if (!dialog.IsVisible) return;
                var picker = new ContactPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, new WindowInteropHelper(dialog).Handle);
                foreach (var field in new[] { ContactFieldType.Email, ContactFieldType.PhoneNumber, ContactFieldType.Address })
                    picker.DesiredFieldsWithContactFieldType.Add(field);
                if (await picker.PickContactAsync() is not { } contact || !dialog.IsVisible) return;
                var address = contact.Addresses.FirstOrDefault();
                var street = address?.StreetAddress.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries) ?? [];
                inputs["given-name"].Text = contact.FirstName;
                inputs["additional-name"].Text = contact.MiddleName;
                inputs["family-name"].Text = contact.LastName;
                inputs["organization"].Text = contact.JobInfo.FirstOrDefault()?.CompanyName ?? "";
                inputs["email"].Text = contact.Emails.FirstOrDefault()?.Address ?? "";
                inputs["tel"].Text = contact.Phones.FirstOrDefault()?.Number ?? "";
                inputs["address-line1"].Text = street.FirstOrDefault() ?? "";
                inputs["address-line2"].Text = string.Join(", ", street.Skip(1));
                inputs["address-level2"].Text = address?.Locality ?? "";
                inputs["address-level1"].Text = address?.Region ?? "";
                inputs["postal-code"].Text = address?.PostalCode ?? "";
                inputs["country-name"].Text = address?.Country ?? "";
                inputs["country"].Text = "";
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException
                or ArgumentException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException) { Manual(); }
            finally { body.IsEnabled = true; }
            void Manual() => message.Text = "Windows Contacts isn't available. Enter your details below.";
        }
        actions.Children.Add(Design.Button(Design.Text("Clear"), "Clear fields", () =>
        {
            foreach (var input in inputs.Values) input.Clear();
        }));
        var cancel = Design.Button(Design.Text("Cancel"), "Cancel", dialog.Close);
        cancel.IsCancel = true;
        actions.Children.Add(cancel);
        actions.Children.Add(Design.Button(Design.Text("Save"), "Save contact details", () =>
        {
            try
            {
                Save(directory, inputs.ToDictionary(pair => pair.Key, pair => pair.Value.Text));
                dialog.DialogResult = true;
            }
            catch (Exception e) when (Unavailable(e)) { message.Text = "Search couldn't save your contact details."; }
        }, "Tile"));
        dialog.ShowDialog();
    }

    private static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or CryptographicException or JsonException;
}
