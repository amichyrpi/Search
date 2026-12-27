namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal void FiltersChanged()
    {
        foreach (var page in web.Values) _ = page.ApplyCustomFilters();
        foreach (var page in peekStacks.Values.SelectMany(stack => stack)) _ = page.ApplyCustomFilters();
        if (peek != null) _ = peek.ApplyCustomFilters();
        if (websitePanel != null) _ = websitePanel.ApplyCustomFilters();
        settings?.UpdateFilterStatus();
    }
}

internal sealed partial class WpfSettings
{
    private TextBlock? filterStatus;
    private Button? updateFilters;
    private readonly Dictionary<string, TextBlock> subscriptionStatus = [];
    private string? filterDraft;
    private string? siteDraft;
    private string? subscriptionDraft;

    private void ShieldSites(Func<string, bool> found)
    {
        subscriptionStatus.Clear();
        filterStatus = null;
        updateFilters = null;
        if (found("Sites it's off for Shield exceptions pause ad blocking"))
            Row("Sites it's off for", ShieldEntry("Site", "Add site", siteDraft, value => siteDraft = value, text =>
                Shield.NormalizedHost(text) is { } host && !Prefs.PausedShieldSites.Contains(host, StringComparer.OrdinalIgnoreCase)
                    ? host : null, host => Prefs.PausedShieldSites.Add(host)),
                help: "Includes subdomains. Reload open pages to apply cosmetic changes.");
        foreach (var host in Prefs.PausedShieldSites.Order(StringComparer.OrdinalIgnoreCase))
            if (found(host + " Shield paused sites"))
                Row(host, Design.Button("Remove", "Remove " + host + " from sites Shield is off for", () =>
                {
                    Prefs.PausedShieldSites.Remove(host);
                    Changed();
                    Render();
                }, "Tile"));
    }

    private void ShieldFilters(Func<string, bool> found)
    {
        if (found("My filters Shield uBlock Origin Adblock Plus custom rules"))
        {
            var editor = Design.Entry("My filters", filterDraft ?? Prefs.CustomFilters);
            editor.Height = 100;
            editor.AcceptsReturn = true;
            editor.VerticalContentAlignment = VerticalAlignment.Top;
            editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            editor.FontFamily = ChromeFonts.Mono;
            editor.Margin = new Thickness(12, 4, 12, 5);
            var save = Design.Button("Save", "Save my filters", () =>
            {
                Prefs.CustomFilters = editor.Text;
                filterDraft = null;
                Changed();
                Render();
            }, "Tile");
            save.IsEnabled = editor.Text != Prefs.CustomFilters;
            editor.TextChanged += (_, _) =>
            {
                filterDraft = editor.Text;
                save.IsEnabled = editor.Text != Prefs.CustomFilters;
            };
            Row("My filters", save);
            rows.Children.Add(editor);
            var help = Design.Text("Enter one filter per line. Exceptions apply to custom filters only. Use Sites it's off for to turn off all Shield blocking for a site.", "Muted", 12);
            help.TextWrapping = TextWrapping.Wrap;
            help.Margin = new Thickness(12, 2, 12, 8);
            rows.Children.Add(help);
        }
        if (found("Filter subscriptions HTTPS uBlock Origin Adblock Plus custom rules"))
            Row("Filter subscriptions", ShieldEntry("Filter list URL", "Add list", subscriptionDraft,
                value => subscriptionDraft = value, text => CustomFilters.NewSubscriptions([text], Prefs.FilterSubscriptions).FirstOrDefault(),
                list => Prefs.FilterSubscriptions.Add(list)), help: "Add an HTTPS filter list URL.");
        foreach (var list in Prefs.FilterSubscriptions)
        {
            if (!found(list + " filter subscription")) continue;
            var status = Design.Text("", "Muted", 12);
            status.TextWrapping = TextWrapping.Wrap;
            subscriptionStatus[list] = status;
            Row(list, Design.Button("Remove", "Remove " + list, () =>
            {
                Prefs.FilterSubscriptions.Remove(list);
                Changed();
                Render();
            }, "Tile"), below: status);
        }
        if (found("My filters subscriptions Shield update status"))
        {
            updateFilters = Design.Button("Update now", "Update filter subscriptions", () =>
                _ = app.Filters.Update(Prefs, force: true), "Tile");
            filterStatus = Design.Text("", "Muted", 12);
            filterStatus.TextWrapping = TextWrapping.Wrap;
            Row("Filter status", updateFilters, below: filterStatus);
        }
        UpdateFilterStatus();
    }

    private FrameworkElement ShieldEntry(string label, string action, string? draft, Action<string?> keep,
        Func<string, string?> validate, Action<string> add)
    {
        var entry = Design.Entry(label, draft ?? "");
        entry.Width = 150;
        var button = Design.Button(action, action, Submit, "Tile");
        button.Margin = new Thickness(6, 0, 0, 0);
        button.IsEnabled = validate(entry.Text) != null;
        entry.TextChanged += (_, _) =>
        {
            keep(entry.Text);
            button.IsEnabled = validate(entry.Text) != null;
        };
        entry.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Enter) return;
            args.Handled = true;
            Submit();
        };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { entry, button } };

        void Submit()
        {
            if (validate(entry.Text) is not { } value) return;
            add(value);
            keep(null);
            Changed();
            Render();
        }
    }

    internal void UpdateFilterStatus()
    {
        var service = app.Filters;
        if (updateFilters != null) updateFilters.IsEnabled = Prefs.FilterSubscriptions.Count > 0 && !service.Busy;
        if (filterStatus != null)
        {
            var status = $"{service.Rules.Count:N0} rules active, {service.Rules.Skipped:N0} skipped";
            if (service.Busy) status += service.Preparing ? ". Preparing filters…" : ". Updating subscriptions…";
            filterStatus.Text = status;
        }
        foreach (var (list, status) in subscriptionStatus)
        {
            var canonical = CustomFilters.SubscriptionUrl(list)?.AbsoluteUri ?? list;
            var updated = service.LastUpdated.TryGetValue(canonical, out var date) ? $"Last updated {date.ToLocalTime():g}" : "";
            var error = service.Errors.GetValueOrDefault(canonical);
            status.Text = error == null ? updated : updated.Length == 0 ? error : error + ". " + updated;
            status.Visibility = status.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
