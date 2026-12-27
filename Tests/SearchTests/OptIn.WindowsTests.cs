using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Automation;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task CheckOptInSettings(CancellationToken token)
    {
        var path = Path.Combine(Path.GetTempPath(), "search-opt-in-wpf-" + Guid.NewGuid().ToString("N"));
        var store = new Store(path);
        var site = new OptInSite();
        using var client = new OptIn.Client(site);
        var privacyPages = new List<Uri>();

        try
        {
            var news = new OptInSettingsField(store, client, privacyPages.Add);
            var newsEmail = Controls<TextBox>(news).Single();
            var consent = Controls<CheckBox>(news).Single();
            var join = Button(news, "Join");
            Check(HasLine(news, "searchbrowser.app") && HasLine(news, "Resend"),
                "The news row discloses where the email goes before submission.");
            Check(consent.IsChecked == false && !join.IsEnabled && !join.IsDefault && site.Seen.Count == 0,
                "The news form opens with consent unchecked and sends nothing.");
            var disabled = new OptInSettingsField(store, client: null, openPrivacy: null);
            Controls<TextBox>(disabled).Single().Text = "guard@example.com";
            Controls<CheckBox>(disabled).Single().IsChecked = true;
            Check(!Button(disabled, "Join").IsEnabled, "The opt-in form stays disabled without an installed transport.");
            Click(Button(news, "Privacy at searchbrowser.app"));
            Check(privacyPages.SequenceEqual([OptIn.Privacy]) && site.Seen.Count == 0, "Privacy opens only its own destination.");

            newsEmail.Text = "news@example.com";
            Click(join);
            Check(!join.IsEnabled && site.Seen.Count == 0, "An address alone cannot submit the form.");
            consent.IsChecked = true;
            Check(join.IsEnabled && site.Seen.Count == 0, "Giving consent enables Join and sends nothing.");
            consent.IsChecked = false;
            Click(join);
            Check(!join.IsEnabled && site.Seen.Count == 0, "Withdrawing consent disables Join again.");
            consent.IsChecked = true;
            newsEmail.Text = "nope";
            Click(join);
            Check(HasLine(news, OptIn.FailureLine(OptIn.Failure.NotAnEmail)) && site.Seen.Count == 0,
                "An invalid address fails locally without a request.");
            newsEmail.Text = "  News@gnail.com ";
            Check(site.Seen.Count == 0, "Typing an address sends nothing.");
            Click(join);
            var suggestion = Button(news, "Use suggested email address");
            Check(Equals(suggestion.Content, "News@gmail.com") && site.Seen.Count == 0,
                "The first click on a likely typo offers a local correction.");
            Click(suggestion);
            Check(newsEmail.Text == "News@gmail.com" && site.Seen.Count == 0, "Choosing the correction only fills the field.");
            Click(join);
            Click(join);
            Check(!join.IsEnabled && !newsEmail.IsEnabled && !consent.IsEnabled && site.Seen.Count == 1,
                "An in-flight Join disables the form and ignores a second click.");
            site.Reply(HttpStatusCode.TooManyRequests);
            await Until(() => join.IsEnabled && HasLine(news, OptIn.FailureLine(OptIn.Failure.TooMany)), token);
            Check(consent.IsEnabled && site.Seen.Count == 1 && !Directory.Exists(path),
                "A failed Join leaves the disk untouched and waits for another click.");

            Click(join);
            site.Reply(HttpStatusCode.OK);
            await Until(() => HasLine(news, "Thanks, you're on the list."), token);
            Check(site.Seen.Count == 2 && OptIn.Joined(store) && newsEmail.Text.Length == 0,
                "Successful Join clears the address and remembers the news flag only.");

            var newsRequest = site.Seen[0];
            Check(newsRequest.Url == "https://searchbrowser.app/api/mac-list" && newsRequest.Email == "news@gmail.com" &&
                  newsRequest.Keys.SequenceEqual(["arch", "email", "source"]), "The news row sends only the address, source and architecture.");
            Check(site.Seen.All(request => request.Source == "app-settings" && !request.Cookie), "Settings sends the fixed source with no cookies.");

            using var flags = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "optin.json")));
            var flag = flags.RootElement.EnumerateObject().Single();
            Check(flag.Name == OptIn.JoinedKey && flag.Value.ValueKind == JsonValueKind.True && Directory.GetFiles(path).Length == 1,
                "Successful signup leaves only the news boolean on disk.");

            var reopenedNews = new OptInSettingsField(new Store(path), client, privacyPages.Add);
            Check(HasLine(reopenedNews, "You're on the list.") && !Controls<TextBox>(reopenedNews).Any(),
                "Reopening Settings shows the saved news status.");
            Click(Button(reopenedNews, "Add another address"));
            Check(Controls<TextBox>(reopenedNews).Single().Text.Length == 0 &&
                Controls<CheckBox>(reopenedNews).Single().IsChecked == false && site.Seen.Count == 2,
                "Adding another address opens an empty form that requires fresh consent.");
        }
        finally
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }

        static IEnumerable<T> Controls<T>(DependencyObject root) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is T control) yield return control;
                foreach (var nested in Controls<T>(child)) yield return nested;
            }
        }

        static Button Button(DependencyObject root, string name) => Controls<Button>(root)
            .Single(button => AutomationProperties.GetName(button) == name);
        static bool HasLine(DependencyObject root, string text) => Controls<TextBlock>(root)
            .Any(line => line.Visibility == Visibility.Visible && line.Text.Contains(text, StringComparison.Ordinal));
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));

        static async Task Until(Func<bool> done, CancellationToken token)
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                if (done()) return;
                await Task.Delay(10, token);
            }
            throw new InvalidOperationException("The opt-in row did not display the fake response.");
        }
    }

    private sealed class OptInSite : HttpMessageHandler
    {
        internal sealed record Request(string Url, string Email, string Source, string[] Keys, bool Cookie);

        internal List<Request> Seen { get; } = [];
        private TaskCompletionSource<HttpStatusCode>? next;

        internal void Reply(HttpStatusCode status)
        {
            var response = next ?? throw new InvalidOperationException("No opt-in request is waiting for a fake response.");
            next = null;
            response.SetResult(status);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (next is not null) throw new InvalidOperationException("An opt-in request is already in flight.");
            var response = new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
            next = response;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            Seen.Add(new Request(request.RequestUri!.AbsoluteUri, body.GetProperty("email").GetString()!, body.GetProperty("source").GetString()!,
                body.EnumerateObject().Select(property => property.Name).Order().ToArray(), request.Headers.Contains("Cookie")));
            return new HttpResponseMessage(await response.Task.WaitAsync(token));
        }
    }
}
