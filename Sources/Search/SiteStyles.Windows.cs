using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    private SiteStyles? styles;
    internal SiteStyles Styles => styles ??= new SiteStyles(store) { On = Prefs.SitesStyles };

    private void SaveSiteStyles() => styles?.Write(store);

    internal Task SetSiteStyle(string host, string css, string profile)
    {
        if (!Styles.Set(host, css, Library(profile))) return Task.CompletedTask;
        Dirty();
        return Restyle(host);
    }

    internal Task Restyle(string? host = null)
    {
        Styles.On = Prefs.SitesStyles;
        if (!Styles.On)
            foreach (var window in windows.ToArray()) window.CloseSiteStyleEditor();
        // Update the currently displayed host without reloading. Rearm every
        // live view for the next navigation, including peeks and parked tabs.
        return Task.WhenAll(windows.SelectMany(window => window.CustomizablePages()
            .Select(page => page.UpdateSiteStyle(host, live: true)).Append(window.UpdateWebPanelStyle(host))));
    }
}

internal sealed partial class TabPage
{
    internal async Task UpdateSiteStyle(string? host, bool live)
    {
        await customizationLock.WaitAsync();
        try
        {
            if (Core is not { } core) return;
            var library = app.Library(Profile);
            await Unregister(core, siteStyleIds);
            if (disposed) return;
            await Register(core, siteStyleIds, app.Styles.DocumentStart(library), StyleWorld);
            if (live && !disposed && SiteStyles.Host(Source) is { } current && (host == null || current == host))
                await PageScripts.EvaluatePassive(core, app.Styles.Live(current, library));
        }
        catch (Exception error) when (IsRegistrationError(error))
        {
            if (!disposed) owner.Status("Search couldn't update this tab's style.");
        }
        finally { customizationLock.Release(); }
    }
}

internal sealed partial class BrowserWindow
{
    private static readonly Lazy<ControlTemplate> SiteStyleTextTemplate = new(() =>
        (ControlTemplate)XamlReader.Parse("""
        <ControlTemplate TargetType="TextBox"
          xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Border CornerRadius="10" Background="{TemplateBinding Background}">
            <ScrollViewer x:Name="PART_ContentHost" Focusable="False" Padding="{TemplateBinding Padding}"
              HorizontalScrollBarVisibility="{TemplateBinding HorizontalScrollBarVisibility}"
              VerticalScrollBarVisibility="{TemplateBinding VerticalScrollBarVisibility}" />
          </Border>
        </ControlTemplate>
        """));

    private TextBox? styleEditor;

    private void AddSiteStyleButton(Panel panel, TabPage target, Action<Action> run)
    {
        if (!Prefs.SitesStyles) return;
        var button = SiteCardMenu.Command("Edit Site Style…", () => run(EditSiteStyle));
        button.IsEnabled = !target.Tab.Private && !PrivateWindow && SiteStyles.Host(target.Source) != null;
        if (!button.IsEnabled)
        {
            button.ToolTip = "Not in a private tab";
            ToolTipService.SetShowOnDisabled(button, true);
        }
        panel.Children.Add(button);
    }

    internal void CloseSiteStyleEditor()
    {
        if (styleEditor?.IsDescendantOf(overlay) == true) DismissOverlay();
    }

    private bool CanEditTabStyle(Tab tab) =>
        Prefs.SitesStyles && !PrivateWindow && !tab.Private && Address.IsBookmark(tab.Url);

    private void EditTabStyle(Tab tab)
    {
        if (closed || !browser.Space.Tabs.Contains(tab) || !CanEditTabStyle(tab)) return;
        if (tab != Active) Select(tab, focus: false);
        if (ActivePage is not { } target || target.Tab != tab) return;
        // A sleeping tab may still be starting its WebView. Use its saved
        // address until the live page has a source, never the active peek.
        var host = SiteStyles.Host(target.Source) ?? SiteStyles.Host(ReloadAddress(tab));
        if (host != null) ShowSiteStyleEditor(target, host);
    }

    private void EditSiteStyle()
    {
        if (styleEditor?.IsDescendantOf(overlay) == true)
        {
            CloseSiteStyleEditor();
            (peek ?? ActivePage)?.FocusPage();
            return;
        }
        if (!Prefs.SitesStyles || (peek ?? ActivePage) is not { } target ||
            SiteStyles.Host(target.Source) is not { } host) return;
        if (target.Tab.Private || PrivateWindow) { Status("Not in a private tab"); return; }
        ShowSiteStyleEditor(target, host);
    }

    private void ShowSiteStyleEditor(TabPage target, string host)
    {
        target.CancelPicker();
        CloseHiddenPanel();
        DismissOverlay();
        var profile = target.Profile;
        var saved = app.Styles.Written(host, app.Library(profile));
        const string scope = "CSS for every page of this site";
        const double inset = 22;
        var size = StylePanelSize.Kept(Prefs);
        var content = new Grid();
        var sections = new StackPanel();
        content.Children.Add(sections);
        var body = new StackPanel { Margin = new Thickness(inset, 18, inset, 18) };
        sections.Children.Add(body);

        var heading = Design.Text(host, size: 17);
        heading.FontWeight = FontWeights.SemiBold;
        body.Children.Add(heading);
        var caption = Design.Text(scope, "Muted", 12);
        caption.Margin = new Thickness(0, 14, 0, 6);
        body.Children.Add(caption);
        var editor = styleEditor = Design.Entry("CSS for " + host, saved);
        editor.AcceptsReturn = true;
        editor.AcceptsTab = true;
        editor.VerticalContentAlignment = VerticalAlignment.Top;
        editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        editor.FontFamily = ChromeFonts.Mono;
        editor.FontSize = 12;
        editor.Padding = new Thickness(12, 10, 12, 10);
        if (!SystemParameters.HighContrast)
        {
            editor.Template = SiteStyleTextTemplate.Value;
            Design.Use(editor, Control.BackgroundProperty, "Wash");
        }
        body.Children.Add(editor);

        var rule = new Border { Height = 1 };
        Design.Use(rule, Border.BackgroundProperty, "Hairline");
        sections.Children.Add(rule);
        var foot = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(inset, 14, inset, 14) };
        sections.Children.Add(foot);
        var grip = new Thumb
        {
            Width = 22, Height = 22, Cursor = Cursors.SizeNESW, ToolTip = "Drag to resize", Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom
        };
        var hit = new FrameworkElementFactory(typeof(Border));
        hit.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var glyph = new FrameworkElementFactory(typeof(TextBlock));
        glyph.SetValue(TextBlock.TextProperty, "⤢");
        glyph.SetValue(TextBlock.FontSizeProperty, 10d);
        glyph.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
        glyph.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        hit.AppendChild(glyph);
        grip.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = hit };
        AutomationProperties.SetName(grip, "Resize site style editor");
        content.Children.Add(grip);

        Point dragStart = default;
        StylePanelSize shown = default, dragSize = default;
        grip.DragStarted += (_, _) =>
        {
            dragStart = Mouse.GetPosition(overlay);
            dragSize = shown;
        };
        grip.DragDelta += (_, _) =>
        {
            var delta = Mouse.GetPosition(overlay) - dragStart;
            Resize(dragSize.Pulled(delta.X, delta.Y, ActualWidth, ActualHeight));
        };
        grip.MouseDoubleClick += (_, args) =>
        {
            Resize(StylePanelSize.First);
            args.Handled = true;
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var done = Design.ActionPill("Done", "Done editing site style", () =>
        {
            if (Save()) Close();
        }, filled: true);
        foot.Children.Add(done);
        var clear = Design.ActionPill("Clear", "Clear site style", () => { editor.Clear(); Save(); });
        clear.Margin = new Thickness(8, 0, 0, 0);
        foot.Children.Add(clear);
        timer.Tick += (_, _) => Save();
        editor.TextChanged += (_, _) =>
        {
            timer.Stop();
            timer.Start();
            UpdateButtons();
        };
        editor.Unloaded += (_, _) =>
        {
            SizeChanged -= Refit;
            timer.Stop();
            if (ReferenceEquals(styleEditor, editor)) styleEditor = null;
            Save();
        };
        UpdateButtons();
        ShowCard(content, width: size.Width, padding: 0);
        if (content.Parent is not Border card) return;
        card.HorizontalAlignment = HorizontalAlignment.Right;
        card.CornerRadius = new CornerRadius(16);
        AutomationProperties.SetAutomationId(card, "SiteStyleEditor");
        SizeChanged += Refit;
        Fit();
        editor.Focus();

        void Refit(object? sender, SizeChangedEventArgs args) => Fit();

        void Fit()
        {
            if (content.Parent is not Border frame) return;
            var strip = top && Prefs.NarrowStrip ? 36 : 52;
            frame.Margin = new Thickness(0, strip + 8, 14, 0);
            shown = size.Pulled(0, 0, ActualWidth, ActualHeight);
            frame.Width = shown.Width;
            editor.Height = shown.Height;
        }

        void Resize(StylePanelSize proposed)
        {
            size = proposed;
            Fit();
            size.Keep(Prefs);
            app.Dirty();
        }

        void Close()
        {
            DismissOverlay();
            (peek ?? ActivePage)?.FocusPage();
        }

        void UpdateButtons()
        {
            clear.Visibility = editor.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            done.IsEnabled = SiteStyles.Valid(editor.Text);
            caption.Text = done.IsEnabled ? scope : "Site styles can contain up to 256 KB of CSS.";
        }

        bool Save()
        {
            timer.Stop();
            if (!SiteStyles.Valid(editor.Text)) return false;
            if (saved == editor.Text) return true;
            saved = editor.Text;
            _ = app.SetSiteStyle(host, saved, profile);
            return true;
        }
    }
}

internal sealed partial class WpfSettings
{
    private void SiteStyleSettings()
    {
        const string title = "Your own style for a site";
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        var styles = app.Styles.All(browser.Library);
        var toggle = Design.Toggle(title, Prefs.SitesStyles);
        toggle.Click += async (_, _) =>
        {
            Prefs.SitesStyles = toggle.IsChecked == true;
            app.Dirty();
            await app.Restyle();
            if (IsLoaded) Render();
        };
        controls.Children.Add(toggle);
        if (styles.Count > 0)
        {
            var sites = Picker("Sites with a style", styles.Count == 1 ? "1 site" : $"{styles.Count} sites",
                styles.Keys.Order(StringComparer.OrdinalIgnoreCase).Select<string, (string, Action?)>(host =>
                    ($"Remove Style · {host}", () =>
                    {
                        _ = app.SetSiteStyle(host, "", browser.CurrentProfile);
                        Render();
                    })));
            sites.Margin = new Thickness(10, 0, 0, 0);
            controls.Children.Add(sites);
        }
        Row(title, controls);
    }
}
