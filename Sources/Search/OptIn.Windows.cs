using System.Windows.Automation;

namespace Search.Windows;

internal sealed partial class WpfSettings
{
    private static readonly Lazy<OptIn.Client> OptInClient = new(() => new OptIn.Client(OptIn.CreateReleaseTransport()));
    private OptInSettingsField? newsOptIn;

    private void AddOptInSettings(Func<string, bool> found)
    {
        if (!found(ReleaseWords("News by email"))) return;
        // Keep drafts and in-flight requests alive when a setting rebuilds the group.
        newsOptIn ??= new OptInSettingsField(new Store(app.DataPath),
            app.IsTest ? null : OptInClient.Value,
            app.IsTest ? null : uri => App.OpenSystem(uri.AbsoluteUri));
        if (newsOptIn.Parent is Panel oldGroup) oldGroup.Children.Remove(newsOptIn);
        rows.Children.Add(newsOptIn);
    }
}

internal sealed class OptInSettingsField : Border
{
    private readonly Store store;
    private readonly OptIn.Client? client;
    private readonly Action<Uri>? openPrivacy;
    private readonly StackPanel form = new() { Margin = new Thickness(0, 7, 0, 0) };

    internal OptInSettingsField(Store store, OptIn.Client? client, Action<Uri>? openPrivacy)
    {
        this.store = store;
        this.client = client;
        this.openPrivacy = openPrivacy;

        Margin = new Thickness(7, 4, 7, 4);
        Padding = new Thickness(12, 9, 12, 9);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        Design.Use(this, BackgroundProperty, "Frame");
        Design.Use(this, BorderBrushProperty, "Hairline");

        var title = Line("News by email", "Ink", 13);
        title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var detail = Line("Rare emails about useful new features and big updates.");
        Child = new StackPanel { Children = { title, detail, form } };

        if (Remembered())
        {
            form.Children.Add(Line("You're on the list.", "Ink"));
            const string another = "Add another address";
            var button = Design.Button(another, another, () => ShowForm(focus: true), "Tile");
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Margin = new Thickness(0, 5, 0, 0);
            form.Children.Add(button);
        }
        else ShowForm();
    }

    private bool Remembered()
    {
        try { return OptIn.Joined(store); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void ShowForm(bool focus = false)
    {
        form.Children.Clear();
        const string action = "Join";
        var disclosure = Line("Join sends your email, the app-settings source, and your Windows architecture to searchbrowser.app. News is delivered through Resend.");
        form.Children.Add(disclosure);
        var consent = Design.Tick("I want to receive Search news by email", false);
        consent.Margin = new Thickness(0, 7, 0, 0);
        consent.IsEnabled = client is not null;
        form.Children.Add(consent);

        var email = Design.Entry("Email address for news");
        AutomationProperties.SetHelpText(email, disclosure.Text);
        email.IsUndoEnabled = false;
        email.IsEnabled = client is not null;
        var placeholder = Line("you@example.com");
        placeholder.IsHitTestVisible = false;
        placeholder.Margin = new Thickness(8, 0, 0, 0);
        var field = new Grid { Children = { email, placeholder } };
        var entry = new DockPanel { MaxWidth = 340, Margin = new Thickness(0, 7, 0, 0) };

        var suggestionLine = new WrapPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 0) };
        var suggestion = "";
        string? suggestedFor = null;
        var suggestionButton = Design.Button("", "Use suggested email address", () => { email.Text = suggestion; email.Focus(); });
        suggestionLine.Children.Add(Line("Did you mean"));
        suggestionLine.Children.Add(suggestionButton);

        var status = Line("", "Ink");
        status.Margin = new Thickness(0, 4, 0, 0);
        status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        var sending = false;
        var complete = false;
        Button? submit = null;
        submit = Design.Button(action, action, () => _ = Submit(), "Tile");
        Design.StyleActionPill(submit, filled: true);
        submit.VerticalAlignment = VerticalAlignment.Center;
        submit.IsEnabled = false;
        submit.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(submit, Dock.Right);
        entry.Children.Add(submit);
        entry.Children.Add(field);
        form.Children.Add(entry);
        form.Children.Add(suggestionLine);
        form.Children.Add(status);

        var finePrint = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        finePrint.Children.Add(Line("Unsubscribe anytime. This device remembers only that you joined."));
        var privacy = Design.Button("Privacy", "Privacy at searchbrowser.app", () => openPrivacy?.Invoke(OptIn.Privacy));
        privacy.IsEnabled = openPrivacy is not null;
        privacy.ToolTip = OptIn.Privacy.AbsoluteUri;
        finePrint.Children.Add(privacy);
        form.Children.Add(finePrint);

        email.TextChanged += (_, _) =>
        {
            placeholder.Visibility = email.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshSubmit(submit);
            if (email.Text.Trim() == suggestedFor) return;
            suggestedFor = null;
            suggestion = "";
            suggestionButton.Content = "";
            suggestionLine.Visibility = Visibility.Collapsed;
        };
        consent.Checked += (_, _) => RefreshSubmit(submit);
        consent.Unchecked += (_, _) => RefreshSubmit(submit);
        if (focus) email.Focus();

        void RefreshSubmit(Button button) => button.IsEnabled = client is not null && !sending && !complete &&
            consent.IsChecked == true && !string.IsNullOrWhiteSpace(email.Text);

        async Task Submit()
        {
            if (client is null || submit is not { IsEnabled: true } button) return;
            status.Visibility = Visibility.Collapsed;
            if (OptIn.SuggestEmail(email.Text, suggestedFor) is { } better)
            {
                suggestion = better;
                suggestedFor = email.Text.Trim();
                suggestionButton.Content = better;
                suggestionLine.Visibility = Visibility.Visible;
                return;
            }
            suggestionLine.Visibility = Visibility.Collapsed;
            sending = true;
            button.Content = "Joining…";
            RefreshSubmit(button);
            email.IsEnabled = false;
            consent.IsEnabled = false;

            var failure = await client.Send(email.Text);
            sending = false;
            if (failure is { } problem)
            {
                button.Content = action;
                consent.IsEnabled = true;
                email.IsEnabled = true;
                RefreshSubmit(button);
                status.Text = OptIn.FailureLine(problem);
                status.Visibility = Visibility.Visible;
                return;
            }

            complete = true;
            email.Clear();
            var thanks = "Thanks, you're on the list.";
            try { OptIn.Remember(store); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                thanks += " This device couldn't save your signup status.";
            }
            form.Children.Clear();
            status.Text = thanks;
            status.Visibility = Visibility.Visible;
            form.Children.Add(status);
        }
    }

    private static TextBlock Line(string value, string brush = "Muted", double size = 12)
    {
        var line = Design.Text(value, brush, size);
        line.TextWrapping = TextWrapping.Wrap;
        line.TextTrimming = TextTrimming.None;
        return line;
    }
}
