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
    private const int Choices = 4;
    private static readonly string[] PlaceKeys = Fields.SkipWhile(field => field.Key != "address-line1")
        .Select(field => field.Key).ToArray();
    private static readonly (string Key, string Label)[] Repeated =
    [
        ("email-label", "Email label"), ("tel-label", "Phone label"), ("place-label", "Address label")
    ];
    // Unsuffixed keys retain cards saved by the original single-address editor.
    private static string Key(string field, int index) => index == 0 ? field : $"{field}:{index}";
    private static IEnumerable<(string Key, string Label)> Slot(int index) =>
        (index == 0 ? Fields : Fields.SkipWhile(field => field.Key != "email")).Concat(Repeated)
            .Select(field => (Key(field.Key, index), index == 0 ? field.Label : $"{field.Label} {index + 1}"));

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
        var data = Enumerable.Range(0, Choices).SelectMany(Slot).Where(field => !string.IsNullOrWhiteSpace(values.GetValueOrDefault(field.Key)))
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

    internal sealed record Offer(string Title, string Detail, Dictionary<string, string> Values);

    internal static IEnumerable<Offer> Offers(Dictionary<string, string> details, string kind)
    {
        var slots = Enumerable.Range(0, Choices).ToArray();
        bool Has(string field, int index) => !string.IsNullOrWhiteSpace(details.GetValueOrDefault(Key(field, index)));
        var emails = slots.Where(i => Has("email", i)).ToArray();
        var phones = slots.Where(i => Has("tel", i)).ToArray();
        var places = slots.Where(i => PlaceKeys.Any(key => Has(key, i))).ToArray();
        var address = PlaceKeys.Contains(kind) || kind == "street-address";
        var phone = kind is "tel" or "tel-national";
        var indices = kind == "email" ? emails : phone ? phones :
            address || places.Length > 0 ? places : [0];
        foreach (var index in indices)
        {
            var fields = new Dictionary<string, string>();
            foreach (var (key, _) in Fields)
            {
                var slot = key switch
                {
                    "email" => kind == "email" ? index : emails.FirstOrDefault(),
                    "tel" => phone ? index : phones.FirstOrDefault(),
                    _ when PlaceKeys.Contains(key) => phone || kind == "email" ? places.FirstOrDefault() : index,
                    _ => 0
                };
                if (Has(key, slot)) fields[key] = details[Key(key, slot)];
            }
            var values = FormValues(fields);
            string Get(string field) => values.GetValueOrDefault(field, "");
            var title = Get(kind == "country" ? "country-name" : kind).Replace("\n", ", ");
            if (title.Length == 0) continue;
            var label = details.GetValueOrDefault(Key(kind == "email" ? "email-label" :
                phone ? "tel-label" : "place-label", index), "");
            var place = string.Join(", ", new[] { Get("address-line1"), Get("address-level2") }.Where(s => s.Length > 0));
            string[] parts = phone || kind == "email" ? [Get("name"), label] :
                address ? [label, kind is "address-line1" or "street-address" ? Get("name") : place] :
                places.Length == 0 ? [Get("email"), Get("tel")] : [place, label];
            var detail = string.Join(" · ", parts.Where(s => s.Length > 0 && s != title));
            yield return new Offer(title, detail.Length == 0 ? "Your card" : detail, values);
        }
    }

    private static Dictionary<string, string> FormValues(Dictionary<string, string> details)
    {
        var values = new Dictionary<string, string>(details);
        string Combine(string separator, params string[] keys) => string.Join(separator,
            keys.Select(key => details.GetValueOrDefault(key)).Where(value => !string.IsNullOrWhiteSpace(value)));
        values["name"] = Combine(" ", "given-name", "additional-name", "family-name");
        values["street-address"] = Combine("\n", "address-line1", "address-line2");
        values["country"] = Combine("", "country").ToUpperInvariant();
        values["tel-national"] = Regex.Replace(Combine("", "tel"), @"^\s*\+\d{1,3}[\s.\-]+", "");
        return values.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)).ToDictionary();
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
        for (var index = 0; index < Choices; index++)
        {
            var group = new StackPanel();
            if (index == 0) rows.Children.Add(group);
            else
            {
                var section = new Expander
                {
                    Header = Design.Text($"Additional email, phone or address {index + 1}"),
                    Content = group, IsExpanded = Slot(index).Any(field => existing.ContainsKey(field.Key)),
                    Margin = new Thickness(0, 6, 0, 0)
                };
                rows.Children.Add(section);
            }
            foreach (var (key, title) in Slot(index)) AddField(group, key, title);
        }
        void AddField(StackPanel group, string key, string title)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 10, 3) };
            var label = Design.Text(title);
            label.Width = 136;
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            var input = inputs[key] = Design.Entry(title, existing.GetValueOrDefault(key, ""));
            input.MaxLength = key.Split(':')[0] == "country" ? 2 : 256;
            row.Children.Add(input);
            group.Children.Add(row);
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
                foreach (var input in inputs.Values) input.Clear();
                inputs["given-name"].Text = contact.FirstName;
                inputs["additional-name"].Text = contact.MiddleName;
                inputs["family-name"].Text = contact.LastName;
                inputs["organization"].Text = contact.JobInfo.FirstOrDefault()?.CompanyName ?? "";
                for (var i = 0; i < Choices; i++)
                {
                    var email = contact.Emails.ElementAtOrDefault(i);
                    var phone = contact.Phones.ElementAtOrDefault(i);
                    var address = contact.Addresses.ElementAtOrDefault(i);
                    var street = address?.StreetAddress.Split(['\r', '\n'],
                        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
                    void Set(string key, string? value) => inputs[Key(key, i)].Text = value ?? "";
                    Set("email", email?.Address);
                    Set("email-label", email?.Kind.ToString());
                    Set("tel", phone?.Number);
                    Set("tel-label", phone?.Kind.ToString());
                    Set("place-label", address?.Kind.ToString());
                    Set("address-line1", street.FirstOrDefault());
                    Set("address-line2", string.Join(", ", street.Skip(1)));
                    Set("address-level2", address?.Locality);
                    Set("address-level1", address?.Region);
                    Set("postal-code", address?.PostalCode);
                    Set("country-name", address?.Country);
                }
                foreach (var section in rows.Children.OfType<Expander>())
                    section.IsExpanded = ((StackPanel)section.Content).Children.OfType<DockPanel>()
                        .Any(row => row.Children.OfType<TextBox>().Any(input => input.Text.Length != 0));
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
