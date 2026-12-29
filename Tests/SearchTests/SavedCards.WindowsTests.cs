namespace Search.Windows;

internal static partial class SmokeTest
{
    // Published synthetic card numbers from the release's SavedCardsTests.swift.
    // The test vault issues opaque handles so no Windows credentials are accessed.
    internal static async Task ExerciseCardShelf(string directory)
    {
        foreach (var (number, brand) in new[]
        {
            ("4242424242424242", "Visa"), ("4000056655665556", "Visa"), ("5555555555554444", "Mastercard"),
            ("2223003122003222", "Mastercard"), ("378282246310005", "American Express"), ("6011111111111117", "Discover"),
            ("3566002020360505", "JCB"), ("30569309025904", "Diners Club"), ("6200000000000005", "UnionPay")
        })
            Check(CardNumber.Clean(number) == number && CardNumber.Brand(number) == brand, "A release fixture passes the brand and Luhn checks.");
        Check(CardNumber.Clean("4242 4242-4242 4242") == "4242424242424242" &&
            new[] { "4242", "4242424242424241", "424242424242424a", "37828224631000", "42424242424242424242" }
                .All(value => CardNumber.Clean(value) == null), "Only well-formed card numbers can be saved.");
        var date = new CardExpiry(8, 2029);
        Check(new[] { "08/29", "8/2029", "08 / 29", "0829", "082029", "2029-08", "8/29" }.All(text => CardExpiry.Parse(text) == date) &&
            new[] { "13/29", "08/2", "soon" }.All(text => CardExpiry.Parse(text) == null) &&
            date.Short == "08/29" && !date.Expired(new DateTime(2029, 8, 31)) && date.Expired(new DateTime(2029, 9, 1)),
            "Card expiries accept release formats and remain valid through the end of the month.");
        var secret = new CardSecret("5555555555554444", "Fixture Sample Person", date);
        var fields = secret.Fields(["cc-exp", "cc-given-name", "cc-family-name", "cc-csc"]);
        Check(!secret.ToString().Contains("4444", StringComparison.Ordinal) && fields.Count == 4 &&
            fields["cc-given-name"] == "Fixture Sample" && fields["cc-family-name"] == "Person" &&
            fields["cc-exp-month"] == "08" && fields["cc-exp-year"] == "2029" &&
            secret.Fields(["cc-number"]).Single().Value == secret.Number && secret.Fields(["cc-csc"]).Count == 0,
            "The card stays redacted and supplies only requested fields, never a security code.");

        var vault = new Dictionary<Guid, (byte[] Bytes, byte[] Scope)>();
        var reads = 0;
        var store = new SavedCards(directory, (data, scope) =>
        {
            var key = Guid.NewGuid();
            vault.Add(key, (data.ToArray(), scope.ToArray()));
            return key.ToByteArray();
        }, (key, scope) =>
        {
            var entry = vault[new Guid(key)];
            Check(entry.Scope.SequenceEqual(scope), "Payloads stay bound to the selected card.");
            if (scope.Length == 16) reads++;
            return entry.Bytes.ToArray();
        });
        var proof = new PasswordProof();
        static Task<bool> Yes() => Task.FromResult(true);
        var path = Path.Combine(directory, "SavedCards.dat");
        Check(!File.Exists(path), "Card tests require an empty disposable directory.");
        try
        {
            Check(store.Keep(secret with { Number = "5555555555554440" }, "") == null, "Reject an invalid card.");
            var saved = store.Keep(secret, "Work")!;
            Check(store.ForCheckout(new DateTime(2029, 8, 31)).Single() == saved &&
                store.ForCheckout(new DateTime(2029, 9, 1)).Length == 0 && store.List().Single() == saved &&
                store.Known(secret.Number, date) && !store.Known(secret.Number, new CardExpiry(8, 2030)) &&
                !store.Known("4242424242424242", date) && reads == 0,
                "Expired cards remain manageable, and duplicate checks use only masked metadata.");
            Check(store.List().Single() == saved && saved.Title == "Mastercard •••• 4444" &&
                saved.Detail.StartsWith("Work · Expire", StringComparison.Ordinal) && reads == 0, "Listing a card never opens its payload.");
            Check(await store.Open(saved, proof, () => true, () => Task.FromResult(false)) == null && reads == 0,
                "Declining verification leaves the secret sealed.");
            var current = true;
            Check(await store.Open(saved, proof, () => current, () => { current = false; return Yes(); }) == null && reads == 0,
                "Changing the document during verification blocks the read.");
            Check(await store.Open(saved, proof, () => true, () => { proof.Invalidate(); return Yes(); }) == null && reads == 0,
                "Invalidation during verification blocks the read.");
            Check(await store.Open(saved, proof, () => true, Yes) == secret && reads == 1, "Verification opens just the selected card.");
            var checkoutProof = new PasswordProof();
            var checkoutSite = SavedLoginSite.For("fixture-profile", new Uri("https://checkout.example.test/pay"), regular: true)!;
            var checkoutWindow = new object();
            var approvals = 0;
            var fieldChecks = 0;
            Task<bool> Approved()
            {
                approvals++;
                return Yes();
            }
            Task<bool> FieldsReady()
            {
                fieldChecks++;
                return Yes();
            }
            var checkout = (checkoutWindow, checkoutSite, (Func<Task<bool>>)FieldsReady);
            Check(await store.Open(saved, checkoutProof, () => true, Approved, checkout) == secret &&
                approvals == 1 && fieldChecks == 1 && reads == 2,
                "An explicit checkout selection requires approved proof and a fresh field check before opening the chosen card.");
            Check(await store.Open(saved, checkoutProof, () => true, Approved, checkout) == secret &&
                approvals == 1 && fieldChecks == 2 && reads == 3,
                "A fresh explicit selection rechecks checkout fields while reusing only the scoped card proof.");
            Check(await store.Open(saved, checkoutProof, () => true, Yes,
                (checkoutWindow, checkoutSite, (Func<Task<bool>>)(() => Task.FromResult(false)))) == null && reads == 3,
                "A changed checkout form blocks card decryption even after proof approval.");
            var edited = store.Keep(secret with { Holder = "Another Fixture" }, "", saved.Id)!;
            Check(edited.Id != saved.Id && store.List().Single() == edited &&
                await store.Open(saved, proof, () => true, Yes) == null && reads == 3, "An edit retires previous picks.");
            store.Remove(edited.Id);
            Check(!File.Exists(path) && !store.List().Any() && reads == 3, "Removing the last card clears the file without reading its number.");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
