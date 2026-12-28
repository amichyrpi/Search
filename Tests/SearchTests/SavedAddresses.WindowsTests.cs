using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseSavedAddresses(App app, CancellationToken token)
    {
        Check(app.IsTest, "Saved address checks require a disposable profile.");
        var directory = Path.Combine(app.DataPath, "address-book-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "SavedAddresses.dat");
        var fixture = new SavedAddress
        {
            Name = "Fixture Sample Person", Organization = "Example Company", Street = "10 Example Lane\nSuite 2",
            City = "Sample City", Region = "Sample Region", PostalCode = "AB1 2CD", Country = "GB",
            Email = "fixture@example.test", Phone = "+44.20 0000 0000"
        };
        const string countryName = "Example Country";
        var owner = app.OpenWindow(show: false);
        owner.ShowInTaskbar = false;
        owner.Show();
        try
        {
            await ExerciseCardShelf(directory);
            var revision = SavedAddresses.Revision;
            Check(!SavedAddresses.Offers(directory, "name").Any() && !File.Exists(path), "A fresh address book has no rows.");
            InDialog(owner, "Saved Cards and Addresses", () => SavedAddresses.Edit(owner, directory), manager =>
            {
                Check(HasText(manager, "No saved cards") && HasText(manager, "No saved addresses"), "The manager shows the empty address book.");
                InDialog(manager, "Add an Address", () => Click(manager, "Add Address…"), editor =>
                {
                    Click(editor, "Add");
                    Check(editor.IsVisible && HasText(editor, "Enter at least one address detail."), "An empty draft stays in the editor.");
                    Input(editor, "Name").Text = "Canceled Fixture";
                    Click(editor, "Cancel");
                });
                Check(!File.Exists(path) && SavedAddresses.Revision == revision, "Canceling Add has no effect on persistence or revision.");

                InDialog(manager, "Add an Address", () => Click(manager, "Add Address…"), editor =>
                {
                    Input(editor, "Name").Text = "  " + fixture.Name + "  ";
                    Input(editor, "Company").Text = fixture.Organization;
                    Input(editor, "Address").Text = "  10 Example Lane  ";
                    Input(editor, "Apartment or suite").Text = "Suite 2";
                    Input(editor, "City").Text = fixture.City;
                    Input(editor, "Region").Text = fixture.Region;
                    Input(editor, "Postal code").Text = fixture.PostalCode;
                    Input(editor, "Country code").Text = "  gb ignored  ";
                    Input(editor, "Email").Text = fixture.Email;
                    Input(editor, "Phone").Text = fixture.Phone;
                    Click(editor, "Add");
                });
                Check(HasText(manager, fixture.Name) && HasText(manager, "10 Example Lane, Sample City") &&
                    SavedAddresses.Revision == ++revision, "Add commits the trimmed draft and refreshes the manager row.");

                var nameOffer = SavedAddresses.Offers(directory, "name").Single();
                var localizedCountry = nameOffer.Values["country-name"];
                var expected = new Dictionary<string, string>
                {
                    ["name"] = fixture.Name, ["given-name"] = "Fixture Sample", ["family-name"] = "Person",
                    ["organization"] = fixture.Organization, ["street-address"] = fixture.Street,
                    ["address-line1"] = "10 Example Lane", ["address-line2"] = "Suite 2", ["address-level1"] = fixture.Region,
                    ["address-level2"] = fixture.City, ["postal-code"] = fixture.PostalCode, ["country"] = "GB",
                    ["country-name"] = localizedCountry, ["email"] = fixture.Email, ["tel"] = fixture.Phone,
                    ["tel-national"] = "20 0000 0000"
                };
                Check(localizedCountry.Length > 0 && nameOffer.Values.Count == expected.Count &&
                    expected.All(field => nameOffer.Values.GetValueOrDefault(field.Key) == field.Value),
                    "Add produces the full release field mapping and no extra values.");
                Check(nameOffer.Detail == "10 Example Lane, Sample City · Saved in Search" &&
                    SavedAddresses.Offers(directory, "country").Single().Title == localizedCountry &&
                    SavedAddresses.Offers(directory, "street-address").Single().Title == "10 Example Lane, Suite 2" &&
                    SavedAddresses.Offers(directory, "postal-code").Single().Detail ==
                        "Fixture Sample Person · 10 Example Lane, Sample City · Saved in Search",
                    "Offer titles and summaries follow the focused autocomplete kind.");

                var bytes = File.ReadAllBytes(path);
                Check(!Encoding.UTF8.GetString(bytes).Contains(fixture.Email, StringComparison.Ordinal), "The persisted file has no plaintext address.");
                var clear = ProtectedData.Unprotect(bytes, "Search saved addresses"u8.ToArray(), DataProtectionScope.CurrentUser);
                var row = JsonSerializer.Deserialize<SavedAddress[]>(clear)!.Single();
                CryptographicOperations.ZeroMemory(clear);
                Check(row == fixture with { Id = row.Id, CountryName = localizedCountry }, "The current user's DPAPI data round trips every saved field.");

                InDialog(manager, "Edit Address", () => Click(manager, "Edit address"), editor =>
                {
                    Check(Input(editor, "Name").Text == fixture.Name && Input(editor, "Apartment or suite").Text == "Suite 2" &&
                        Input(editor, "Country code").Text == "GB", "Edit opens with the saved name, second line and country.");
                    Input(editor, "Name").Text = "Canceled Fixture";
                    Click(editor, "Cancel");
                });
                Check(SavedAddresses.Revision == revision && File.ReadAllBytes(path).SequenceEqual(bytes), "Canceling Edit preserves the original ciphertext.");
                InDialog(manager, "Edit Address", () => Click(manager, "Edit address"), editor =>
                {
                    Input(editor, "Name").Text = "SingleName";
                    Input(editor, "Phone").Clear();
                    Click(editor, "Save");
                });
                var edited = SavedAddresses.Offers(directory, "given-name").Single();
                Check(edited.Title == "SingleName" && !edited.Values.ContainsKey("family-name") &&
                    !SavedAddresses.Offers(directory, "tel").Any() && HasText(manager, "SingleName") &&
                    SavedAddresses.Revision == ++revision, "Save replaces the address and omits empty name and phone fields.");

                InDialog(manager, "Remove this address?", () => Click(manager, "Remove address"), prompt =>
                {
                    Check(HasText(prompt, "10 Example Lane, Sample City"), "The confirmation identifies the address.");
                    Click(prompt, "Cancel");
                });
                Check(File.Exists(path) && SavedAddresses.Revision == revision, "Canceling Remove leaves the address in the book.");
                InDialog(manager, "Remove this address?", () => Click(manager, "Remove address"), prompt => Click(prompt, "Remove"));
                Check(!File.Exists(path) && SavedAddresses.Revision == ++revision &&
                    !SavedAddresses.Offers(directory, "name").Any() && HasText(manager, "No saved addresses"),
                    "Removing the last address clears the file, the rows and the fill offers.");
                Click(manager, "Done");
            });

            Check(SavedAddresses.Keep(directory, new SavedAddress { Email = "only@example.test" }), "Addresses can have just one field.");
            Check(SavedAddresses.Keep(directory, fixture with { Street = "  10 Example Lane\r\n\r\n Suite 2 \n Floor 3 ", CountryName = countryName }),
                "A synthetic multiline address can be seeded through the address book.");
            for (var index = 5; index >= 1; index--)
                Check(SavedAddresses.Keep(directory, new SavedAddress { City = $"City {index}", PostalCode = $"CODE{index}" }), "Each distinct address is saved.");
            var multiline = SavedAddresses.Offers(directory, "country").Single();
            Check(multiline.Title == countryName && multiline.Values["street-address"] == "10 Example Lane\nSuite 2\nFloor 3" &&
                multiline.Values["address-line2"] == "Suite 2, Floor 3", "Street lines and the explicit country name use the release formatting.");
            Check(SavedAddresses.Offers(directory, "postal-code").Select(offer => offer.Title).SequenceEqual([fixture.PostalCode, "CODE1", "CODE2", "CODE3"]) &&
                !SavedAddresses.Offers(directory, "cc-number").Any(), "Offers are sorted by address and capped at four matching rows.");

            var invalid = "Unprotected address data"u8.ToArray();
            File.WriteAllBytes(path, invalid);
            revision = SavedAddresses.Revision;
            Check(!SavedAddresses.Offers(directory, "name").Any(), "An unreadable book offers no fields.");
            try
            {
                SavedAddresses.Keep(directory, fixture);
                Check(false, "An unreadable book must not be overwritten.");
            }
            catch (CryptographicException) { }
            Check(SavedAddresses.Revision == revision && File.ReadAllBytes(path).SequenceEqual(invalid), "A failed update preserves the existing file.");
        }
        finally
        {
            owner.CloseRequested();
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }

        void InDialog(Window parent, string title, Action open, Action<Window> interact)
        {
            token.ThrowIfCancellationRequested();
            var visit = parent.Dispatcher.InvokeAsync(() =>
            {
                var dialog = app.Windows.OfType<Window>().FirstOrDefault(candidate => candidate.IsVisible && candidate.Owner == parent);
                try
                {
                    token.ThrowIfCancellationRequested();
                    Check(dialog?.Title == title, $"The owned '{title}' dialog is visible.");
                    interact(dialog!);
                }
                finally { if (dialog?.IsVisible == true) dialog.Close(); }
            }, DispatcherPriority.ApplicationIdle);
            try { open(); }
            finally { visit.Abort(); }
            visit.Task.GetAwaiter().GetResult();
        }

        static TextBox Input(Window dialog, string label) => VisualChildren(dialog).OfType<TextBox>()
            .Single(field => AutomationProperties.GetName(field) == label);

        static void Click(Window dialog, string label) => VisualChildren(dialog).OfType<Button>()
            .Single(button => AutomationProperties.GetName(button) == label)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static bool HasText(Window dialog, string text) => VisualChildren(dialog).OfType<TextBlock>()
            .Any(label => label.IsVisible && label.Text == text);
    }
}
