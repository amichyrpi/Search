using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    private WebsitePanel? websitePanel;
    private WebsitePanel? keptWebsitePanel;

    private bool CanUseWebPanel => !closed && !Transient && !PrivateWindow && !little && Active is { Private: false };

    internal bool CanShowWebPanel(Tab tab) => CanUseWebPanel && !tab.Private &&
        browser.Space.Tabs.Contains(tab) && WebPanelSites.OpenAddress(tab.Url) != null;

    internal void ShowWebPanel(Tab tab)
    {
        if (CanShowWebPanel(tab) && WebPanelSites.OpenAddress(tab.Url) is { } address)
            ShowWebPanel(address);
    }

    internal bool CloseWebPanel(bool keep = true)
    {
        if (websitePanel is not { } panel) return false;
        websitePanel = null;
        if (panel.View.Parent is Panel parent) parent.Children.Remove(panel.View);
        if (keep && !closed && Prefs.KeepClosedWebPanel && panel.Store == CurrentSignInStore)
        {
            ForgetKeptWebPanel();
            panel.SetPresented(false);
            keptWebsitePanel = panel;
            if (panel.Arrived is { } location)
            {
                Library.LastPanelSite = location.AbsoluteUri;
                app.Dirty();
            }
        }
        else panel.Dispose();
        return true;
    }

    private void ForgetKeptWebPanel()
    {
        keptWebsitePanel?.Dispose();
        keptWebsitePanel = null;
    }

    internal void ReleaseKeptWebPanelForMemoryPressure()
    {
        if (keptWebsitePanel == null) return;
        ForgetKeptWebPanel();
    }

    internal IReadOnlyList<(string, Action?)> WebPanelCommands()
    {
        if (!CanUseWebPanel) return websitePanel == null ? [] : [("Close Side Panel", () => CloseWebPanel())];

        var profile = CurrentProfile;
        var library = Library;
        var own = library.OwnPanelSites ?? [];
        Action InProfile(Action run) => () => { if (CanUseWebPanel && profile == CurrentProfile) run(); };
        void Open(string? url) { if (WebPanelSites.OpenAddress(url) is { } target) ShowWebPanel(target); }

        var commands = new List<(string, Action?)>
        {
            websitePanel == null
                ? ("Show Side Panel", InProfile(() => Open(WebPanelSites.OpenAddress(library.LastPanelSite)?.AbsoluteUri ??
                    WebPanelSites.Offered[0].Url)))
                : ("Close Side Panel", () => CloseWebPanel()),
            ("", null)
        };
        foreach (var site in WebPanelSites.Offered.Concat(own))
        {
            if (WebPanelSites.OpenAddress(site?.Url) is not { } target) continue;
            // WPF's menu treats underscores as access keys.
            var name = WebPanelSites.Name(site!.Name, target).Replace("_", "__", StringComparison.Ordinal);
            commands.Add((name, InProfile(() => ShowWebPanel(target))));
        }

        if (Active is { } tab && CanShowWebPanel(tab) && WebPanelSites.Keep(tab.Url, tab.Title, own) != null)
        {
            commands.Add(("", null));
            commands.Add(("Keep This Page in Side Panel", InProfile(() =>
            {
                if (Active != tab || !CanShowWebPanel(tab) ||
                    WebPanelSites.Keep(tab.Url, tab.Title, library.OwnPanelSites ?? []) is not { } kept) return;
                (library.OwnPanelSites ??= []).Add(kept);
                app.Dirty();
                Status("Saved in Side Panel");
            })));
        }
        if (websitePanel is { } panel)
        {
            var removal = own.FirstOrDefault(site => WebPanelSites.SameSite(WebPanelSites.OpenAddress(site?.Url), panel.Arrived)) ??
                own.FirstOrDefault(site => WebPanelSites.SameSite(WebPanelSites.OpenAddress(site?.Url), panel.First));
            if (removal != null)
                commands.Add(("Remove This Site from Side Panel", InProfile(() =>
                {
                    if (library.OwnPanelSites?.Remove(removal) == true) app.Dirty();
                })));
        }
        return commands;
    }

    private void ShowWebPanel(Uri address)
    {
        if (!CanUseWebPanel) return;
        if (websitePanel is { } existing && existing.Store == CurrentSignInStore &&
            WebPanelSites.SameSite(existing.Arrived ?? existing.First, address))
        {
            CloseWebPanel();
            return;
        }
        DismissOverlay();
        ClosePeek();
        CloseDownloadsPopup();
        CloseExtensionPanel();
        CloseWebPanel(keep: false);
        libraryPanel = null;
        accessory.Children.Clear();
        accessory.Width = 0;
        var kept = keptWebsitePanel;
        keptWebsitePanel = null;
        var reuse = Prefs.KeepClosedWebPanel && kept != null && kept.Store == CurrentSignInStore &&
            (WebPanelSites.SameSite(kept.Arrived, address) || WebPanelSites.SameSite(kept.First, address));
        if (!reuse) kept?.Dispose();
        var panel = websitePanel = reuse ? kept! : new WebsitePanel(this, address, CurrentProfile);
        Library.LastPanelSite = address.AbsoluteUri;
        app.Dirty();
        DrawChrome();
        if (!reuse) _ = panel.Start();
    }

    internal Task UpdateWebPanelStyle(string? host) => websitePanel?.UpdateSiteStyle(host) ?? Task.CompletedTask;
    internal Task UpdateWebPanelScripts() => websitePanel?.UpdateUserScripts() ?? Task.CompletedTask;

    private void DockWebPanel(bool beforeToolbar)
    {
        if (keptWebsitePanel is { } kept && (!Prefs.KeepClosedWebPanel || kept.Store != CurrentSignInStore))
            ForgetKeptWebPanel();
        if (websitePanel is not { } panel) return;
        if (panel.Store != CurrentSignInStore || Transient || PrivateWindow)
        {
            CloseWebPanel(keep: false);
            return;
        }

        var presented = CanUseWebPanel && fullScreenPage == null;
        if (beforeToolbar) panel.SetPresented(presented);
        var beside = Prefs.PanelBeside && Prefs.Toolbar && !PaneToolbarsShown;
        if (!presented || beside != beforeToolbar) return;
        var onLeft = !top && Prefs.SidebarOnRight;
        var card = PageIsCard;
        panel.Arrange(onLeft, card, beside, beside && Prefs.PanelToolbar);
        DockPanel.SetDock(panel.View, onLeft ? Dock.Left : Dock.Right);
        if (beside) DockBesidePage(panel.View);
        else cardBody.Children.Insert(cardBody.Children.Count - 1, panel.View);
    }

    private void OpenPanelLink(WebsitePanel panel, Uri address, bool promote = false)
    {
        if (panel != websitePanel || !CanUseWebPanel || panel.Store != CurrentSignInStore || fullScreenPage != null) return;
        if (promote) CloseWebPanel(keep: false);
        OpenTab(address.AbsoluteUri);
    }

    private sealed class WebsitePanel : IDisposable
    {
        private readonly BrowserWindow owner;
        private readonly WebView2CompositionControl control = new() { AllowExternalDrop = false };
        private readonly DockPanel content = new();
        private readonly Border card = new();
        private readonly TextBlock notice = Design.Text("", "Ink");
        private readonly TextBlock site = Design.Text("", "Ink", 13);
        private readonly DockPanel heading = new();
        private readonly DockPanel toolbar = new();
        private readonly TextBox input = Design.Entry("Side panel address");
        private readonly Button back;
        private readonly Button forward;
        private readonly Button reload;
        private readonly Thumb grip = new() { Width = 5, Cursor = Cursors.SizeWE, Background = Brushes.Transparent };
        private readonly CrashCount failures = new();
        private bool disposed;
        private bool presented;
        private bool onLeft;
        private double? draggingWidth;
        private Uri? pending;
        private ulong navigation;
        private readonly PrivacyNavigation privacyNavigation;
        private readonly PrivacySignal privacySignal = new();
        private string? documentScript;
        private string? scriptSource;
        private Task documentScriptUpdate = Task.CompletedTask;
        private long scriptRevision;
        private readonly SemaphoreSlim updatingScripts = new(1, 1);
        private readonly List<string> contentScripts = [];
        private readonly List<string> pageScripts = [];
        private FilterRules? appliedRules;
        private Uri? filteredPage;

        internal DockPanel View { get; } = new();
        internal Uri First { get; }
        internal Uri? Arrived { get; private set; }
        internal string Profile { get; }
        internal string Store { get; }
        private CoreWebView2? Core => disposed ? null : control.CoreWebView2;

        internal WebsitePanel(BrowserWindow owner, Uri first, string profile)
        {
            this.owner = owner;
            privacyNavigation = new(panelStripTracking: owner.Prefs.StripTracking);
            First = first;
            Profile = profile;
            Store = owner.CurrentSignInStore;
            AutomationProperties.SetAutomationId(View, "WebsiteSidePanel");
            AutomationProperties.SetName(control, "Side panel website");
            AutomationProperties.SetAutomationId(heading, "WebsiteSidePanelHeading");
            AutomationProperties.SetAutomationId(toolbar, "WebsiteSidePanelToolbar");
            AutomationProperties.SetAutomationId(input, "WebsiteSidePanelAddress");
            AutomationProperties.SetName(grip, "Resize website side panel");

            site.FontWeight = FontWeights.SemiBold;
            site.TextTrimming = TextTrimming.CharacterEllipsis;
            site.VerticalAlignment = VerticalAlignment.Center;
            site.Margin = new Thickness(5, 0, 0, 0);
            Add(heading, Command("\uE8BB", "Close side panel", () => owner.CloseWebPanel()), Dock.Right);
            Add(heading, Command("\uE8A7", "Open side panel page in a tab", Promote), Dock.Right);
            heading.Children.Add(site);

            back = Command("\uE72B", "Side panel back", () => RunNavigation(core => { if (core.CanGoBack) core.GoBack(); }));
            forward = Command("\uE72A", "Side panel forward", () => RunNavigation(core => { if (core.CanGoForward) core.GoForward(); }));
            reload = Command("\uE72C", "Reload side panel", () => RunNavigation(core => core.Reload()));
            Add(toolbar, back, Dock.Left);
            Add(toolbar, forward, Dock.Left);
            Add(toolbar, reload, Dock.Left);
            Add(toolbar, Command("\uE8BB", "Close side panel", () => owner.CloseWebPanel()), Dock.Right);
            Add(toolbar, Command("\uE8A7", "Open side panel page in a tab", Promote), Dock.Right);
            input.Margin = new Thickness(3, 0, 3, 0);
            input.VerticalAlignment = VerticalAlignment.Center;
            input.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
            input.GotKeyboardFocus += (_, _) => { input.Text = WebPanelSites.Editable(Arrived); input.SelectAll(); };
            input.LostKeyboardFocus += (_, _) => RefreshAddress();
            input.SizeChanged += (_, _) => ShowAddressEnd();
            input.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != Key.Enter) return;
                args.Handled = true;
                if (WebPanelSites.Target(input.Text) is not { } target)
                {
                    owner.Status("Enter a website address for the Side Panel.");
                    return;
                }
                Navigate(target);
                control.Focus();
            };
            toolbar.Children.Add(input);

            var header = new Grid();
            header.Children.Add(heading);
            header.Children.Add(toolbar);
            var line = new Border { Child = header, BorderThickness = new Thickness(0, 0, 0, 1) };
            Design.Use(line, Border.BorderBrushProperty, "Hairline");
            Add(content, line, Dock.Top);
            var surface = new Grid();
            surface.Children.Add(control);
            notice.TextWrapping = TextWrapping.Wrap;
            notice.Margin = new Thickness(16);
            notice.VerticalAlignment = VerticalAlignment.Center;
            notice.HorizontalAlignment = HorizontalAlignment.Center;
            notice.Visibility = Visibility.Collapsed;
            Design.Use(notice, TextBlock.BackgroundProperty, "Ground");
            surface.Children.Add(notice);
            content.Children.Add(surface);
            card.Child = content;
            Design.Use(card, Border.BackgroundProperty, "Ground");
            Design.Use(card, Border.BorderBrushProperty, "Hairline");

            (double Width, double X)? start = null;
            double GripX() => grip.TranslatePoint(new Point(), owner.page).X;
            grip.DragStarted += (_, _) => start = (View.Width, GripX());
            grip.DragDelta += (_, args) =>
            {
                if (start is not { } from) return;
                // The thumb moves with the panel. Several deltas can arrive before
                // the next arrange, and a narrow window can cap the starting width.
                var offset = GripX() + args.HorizontalChange - from.X;
                draggingWidth = WebPanelSites.KeptWidth(from.Width + (onLeft ? offset : -offset));
                SizeToRoom();
            };
            grip.DragCompleted += (_, args) =>
            {
                if (!args.Canceled && start is { } from && draggingWidth is { } width && Math.Abs(View.Width - from.Width) >= 1)
                    HoldWidth(width);
                start = null;
                draggingWidth = null;
                SizeToRoom();
            };
            grip.PreviewMouseDoubleClick += (_, args) =>
            {
                if (args.ChangedButton != MouseButton.Left) return;
                args.Handled = true;
                start = null;
                draggingWidth = null;
                HoldWidth(WebPanelSites.DefaultWidth);
            };
            View.Children.Add(grip);
            View.Children.Add(card);
            owner.page.SizeChanged += PageSizeChanged;
            RefreshAddress();
        }

        internal void Arrange(bool left, bool asCard, bool beside, bool withToolbar)
        {
            onLeft = left;
            DockPanel.SetDock(grip, left ? Dock.Right : Dock.Left);
            // Inside the page, the outer card already supplies the inset and clip.
            // A separate panel beside the toolbar needs its own matching edge.
            var separate = asCard && beside;
            var gutter = separate ? Design.CardGap : 0;
            card.Margin = new Thickness(left ? gutter : 0, gutter, left ? 0 : gutter, gutter);
            card.BorderThickness = separate ? new Thickness(1) : left ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
            card.CornerRadius = new CornerRadius(separate ? Design.CardRadius : 0);
            toolbar.Height = heading.Height = beside ? Toolbar.RowHeight(owner.Prefs, owner.fullScreen, owner.barHidden, asCard) : 34;
            toolbar.Visibility = withToolbar ? Visibility.Visible : Visibility.Collapsed;
            heading.Visibility = withToolbar ? Visibility.Collapsed : Visibility.Visible;
            control.DefaultBackgroundColor = Design.WebBackground(owner.Prefs.Look);
            _ = UpdateDocumentScript();
            _ = ApplyCustomFilters();
            SizeToRoom();
        }

        internal void SetPresented(bool show)
        {
            if (presented == show) return;
            presented = show;
            Run(core => core.IsMuted = !show);
        }

        private static Button Command(string glyph, string label, Action run)
        {
            var button = Design.Button(Design.Icon(glyph), label, run);
            button.Padding = new Thickness(5, 2, 5, 2);
            button.VerticalAlignment = VerticalAlignment.Center;
            return button;
        }

        private static void Add(DockPanel parent, FrameworkElement child, Dock side)
        {
            DockPanel.SetDock(child, side);
            parent.Children.Add(child);
        }

        private void PageSizeChanged(object sender, SizeChangedEventArgs args) => SizeToRoom();

        private void SizeToRoom() => View.Width = WebPanelSites.VisibleWidth(draggingWidth ?? owner.Prefs.SidePanelWidth, owner.page.ActualWidth);

        private void HoldWidth(double width)
        {
            owner.Prefs.SidePanelWidth = WebPanelSites.KeptWidth(width);
            SizeToRoom();
            owner.app.Dirty();
        }

        internal async Task Start()
        {
            try
            {
                var app = owner.app;
                var options = app.Runtime.CreateCoreWebView2ControllerOptions();
                options.ProfileName = Store;
                await control.EnsureCoreWebView2Async(app.Runtime, options);
                if (Core is not { } core) return;

                var settings = core.Settings;
                settings.AreHostObjectsAllowed = false;
                settings.IsWebMessageEnabled = false;
                settings.AreBrowserAcceleratorKeysEnabled = false;
                settings.AreDevToolsEnabled = false;
                await Task.WhenAll(app.AttachScrollbars(core), app.AttachWebTyping(core), WebMIDIWindows.HideNative(core));
                if (disposed) return;
                core.IsMuted = !presented;
                var profile = core.Profile;
                Tracking.Apply(profile, app.Prefs);
                app.ApplyPasswordSaving(profile);
                profile.IsGeneralAutofillEnabled = app.Prefs.NativeAutofill;
                core.PermissionRequested += (_, args) =>
                {
                    args.SavesInProfile = false;
                    args.State = CoreWebView2PermissionState.Deny;
                };
                core.ScreenCaptureStarting += (_, args) => args.Cancel = true;
                core.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
                core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
                core.BasicAuthenticationRequested += (_, args) =>
                {
                    if (ProxyWindows.IsProxyAuthentication(args.Uri)) { args.Cancel = true; return; }
                    if (!presented || pending?.IdnHost != WebPanelSites.OpenAddress(args.Uri)?.IdnHost)
                        args.Cancel = true;
                };
                core.NewWindowRequested += (_, args) =>
                {
                    args.Handled = true;
                    if (args.IsUserInitiated && WebPanelSites.OpenAddress(args.Uri) is { } address)
                        _ = owner.Dispatcher.BeginInvoke(() => owner.OpenPanelLink(this, address));
                };
                core.WindowCloseRequested += (_, _) =>
                {
                    _ = owner.Dispatcher.BeginInvoke(() =>
                    {
                        if (owner.websitePanel == this) owner.CloseWebPanel(keep: false);
                        else if (owner.keptWebsitePanel == this) owner.ForgetKeptWebPanel();
                    });
                };
                core.NavigationStarting += NavigationStarting;
                core.ServerCertificateErrorDetected += (_, args) =>
                {
                    if (Uri.TryCreate(args.RequestUri, UriKind.Absolute, out var address))
                        privacyNavigation.CertificateError(address);
                };
                core.ContentLoading += (_, args) =>
                {
                    privacyNavigation.DocumentLoaded(args.NavigationId);
                    if (args.NavigationId == navigation && !args.IsErrorPage) CommitAddress(core);
                };
                core.SourceChanged += (_, args) =>
                {
                    if (args.IsNewDocument || Arrived == null) return;
                    CommitAddress(core);
                    _ = ApplyCustomFilters();
                };
                core.HistoryChanged += (_, _) => RefreshAddress();
                core.DOMContentLoaded += (_, args) =>
                {
                    if (args.NavigationId != navigation) return;
                    appliedRules = null;
                    _ = ApplyCustomFilters();
                };
                core.NavigationCompleted += (_, args) =>
                {
                    if (disposed || args.NavigationId != navigation) return;
                    var failure = args.IsSuccess ? NavigationFailure.Other : WindowsCaptivePortal.WebFailure(args.WebErrorStatus);
                    if (privacyNavigation.Complete(args.NavigationId, pending, args.HttpStatusCode, failure) is { } fallback)
                    {
                        Run(current => current.Navigate(Address.ForCopy(fallback)));
                        return;
                    }
                    if (args.IsSuccess)
                    {
                        // History may bring back a document created before the last style edit.
                        _ = ApplySiteStyle(core, null);
                        return;
                    }
                    if (args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                    Fail("Search couldn't load this website.");
                };
                core.ProcessFailed += (_, args) =>
                {
                    if (disposed || args.ProcessFailedKind != CoreWebView2ProcessFailedKind.RenderProcessExited) return;
                    if (failures.Another(DateTimeOffset.UtcNow)) Run(current => current.Reload());
                    else Fail("This website stopped responding.");
                };
                privacySignal.Attach(core, SendsPrivacySignal, ResourceRequested);
#if SEARCH_SMOKE_TESTS
                if (owner.app.IsTest) SmokeTest.AttachMediaShieldFixture(core, owner.app.Runtime);
#endif
                await privacyNavigation.ObserveTLS(core);
                if (disposed) return;
                await UpdateDocumentScript();
                await UpdateUserScripts();
                if (!disposed) Navigate(First);
            }
            catch (Exception error) when (Unavailable(error))
            {
                if (!disposed) Fail("Search couldn't open this website in the Side Panel.");
            }
        }

        internal void RefreshPasswordSaving() => Run(core => owner.app.ApplyPasswordSaving(core.Profile));

        private bool SendsPrivacySignal() => owner.Prefs.GlobalPrivacyControl;

        private void Navigate(Uri target) => RunNavigation(core =>
            core.Navigate(Address.ForCopy(privacyNavigation.Prepare(Address.Reachable(target), owner.Prefs))));

        private async void RunNavigation(Action<CoreWebView2> navigate)
        {
            if (Core is not { } core) return;
            await privacySignal.Update(core, SendsPrivacySignal, preparingNavigation: true);
            await UpdateDocumentScript();
            Run(navigate);
        }

        // Keep the panel's registrations separate from its styles and browser
        // scripts. The wrapper matches the destination after redirects, on
        // each new document, without exposing the panel's host to user code.
        internal async Task UpdateUserScripts()
        {
            await updatingScripts.WaitAsync();
            try
            {
                if (Core is not { } core) return;
                foreach (var id in pageScripts) core.RemoveScriptToExecuteOnDocumentCreated(id);
                pageScripts.Clear();
                await TabPage.Unregister(core, contentScripts);
                var scripts = owner.app.PageScriptsFolder;
                if (disposed || owner.PrivateWindow || !owner.Prefs.UserScripts || !scripts.On || scripts.Loaded.Count == 0) return;
                await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
                foreach (var script in scripts.Loaded)
                {
                    if (disposed || !owner.Prefs.UserScripts) return;
                    var source = "if (window === top) {\n" + script.Wrapped + "\n}";
                    if (script.Metadata.World == UserScriptWorld.Page)
                        pageScripts.Add(await core.AddScriptToExecuteOnDocumentCreatedAsync(source));
                    else await TabPage.RegisterIsolated(core, contentScripts, source, "Search User Scripts");
                }
            }
            catch (Exception error) when (Unavailable(error) || error is JsonException or TaskCanceledException)
            {
                if (!disposed) owner.Status("Search couldn't update the Side Panel's page scripts.");
            }
            finally { updatingScripts.Release(); }
        }

        private Task UpdateDocumentScript()
        {
            if (Core is not { } core) return Task.CompletedTask;
            _ = privacySignal.Update(core, SendsPrivacySignal);
            var library = owner.app.Library(Profile);
            var source = PageScripts.DocumentStart(owner.Prefs, library, "", null, "", peekWindow: true) +
                "\n;\n" + owner.app.Styles.DocumentStart(library);
            if (scriptSource == source) return documentScriptUpdate;
            scriptSource = source;
            var revision = ++scriptRevision;
            return documentScriptUpdate = ReplaceDocumentScript(core, source, revision);
        }

        internal async Task UpdateSiteStyle(string? host)
        {
            if (Core is not { } core) return;
            await UpdateDocumentScript();
            await ApplySiteStyle(core, host);
        }

        // Browser maintenance must not give a page transient user activation.
        // ExecuteScriptAsync would let a timer open a tab just after navigation.
        private static Task ApplyPanelScript(CoreWebView2 core, string expression) =>
            core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, userGesture = false, silent = true, returnByValue = true }));

        private async Task ApplySiteStyle(CoreWebView2 core, string? host)
        {
            try
            {
                if (!disposed && Uri.TryCreate(core.Source, UriKind.Absolute, out var address) &&
                    SiteStyles.Host(address) is { } current && (host == null || current == host))
                    await ApplyPanelScript(core, owner.app.Styles.Live(current, owner.app.Library(Profile)));
            }
            catch (Exception error) when (Unavailable(error)) { }
        }

        private async Task ReplaceDocumentScript(CoreWebView2 core, string source, long revision)
        {
            try
            {
                var next = await core.AddScriptToExecuteOnDocumentCreatedAsync(source);
                if (disposed) return;
                if (revision != scriptRevision)
                {
                    core.RemoveScriptToExecuteOnDocumentCreated(next);
                    return;
                }
                if (documentScript != null) core.RemoveScriptToExecuteOnDocumentCreated(documentScript);
                documentScript = next;
            }
            catch (Exception error) when (Unavailable(error))
            {
                if (revision == scriptRevision) scriptSource = null;
            }
        }

        private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (disposed || !Uri.TryCreate(args.Uri, UriKind.Absolute, out var address) ||
                !WebPanelSites.Allowed(address) || address.UserInfo.Length != 0)
            {
                args.Cancel = true;
                return;
            }
            privacyNavigation.Starting(address, args.NavigationId, args.IsRedirected,
                args.NavigationKind == CoreWebView2NavigationKind.NewDocument);
            pending = address;
            navigation = args.NavigationId;
            notice.Visibility = Visibility.Collapsed;
        }

        private void ResourceRequested(CoreWebView2WebResourceRequestedEventArgs args, Uri uri, CoreWebView2WebResourceContext context)
        {
            if (disposed || !WebPanelSites.Allowed(uri)) return;
            var url = Address.WithoutCredentials(uri);
            var prefs = owner.Prefs;
            if (context == CoreWebView2WebResourceContext.Document &&
                privacyNavigation.Redirect(args, url, owner.app.Runtime, prefs)) return;
            if ((pending ?? Arrived) is not { } firstParty || context == CoreWebView2WebResourceContext.Document && url == firstParty ||
                !ShieldEnabled(firstParty)) return;
            var blocked = WebShield.Blocks(args, context, url, firstParty);
            if (!blocked && prefs.UsesCustomFilters)
            {
                var resource = context switch
                {
                    CoreWebView2WebResourceContext.Document => "subdocument",
                    CoreWebView2WebResourceContext.XmlHttpRequest or CoreWebView2WebResourceContext.Fetch => "xhr",
                    CoreWebView2WebResourceContext.Script => "script",
                    CoreWebView2WebResourceContext.Image => "image",
                    CoreWebView2WebResourceContext.Stylesheet => "stylesheet",
                    CoreWebView2WebResourceContext.Media => "media",
                    CoreWebView2WebResourceContext.Font => "font",
                    CoreWebView2WebResourceContext.Ping => "ping",
                    CoreWebView2WebResourceContext.Websocket => "websocket",
                    _ => "other"
                };
                var decision = owner.app.Filters.Rules.Evaluate(url, firstParty, resource);
                if (decision.Response is { } response)
                {
                    var bytes = Encoding.UTF8.GetBytes(args.Request.Method == "HEAD" ? "" : response.Body);
                    args.Response = owner.app.Runtime.CreateWebResourceResponse(new MemoryStream(bytes, writable: false),
                        200, "OK", $"Content-Type: {response.Mime}\r\nCache-Control: no-store");
                    return;
                }
                blocked = decision.Blocked;
            }
            if (blocked)
                args.Response = owner.app.Runtime.CreateWebResourceResponse(null, 403, "Blocked by Search", "Cache-Control: no-store");
        }

        private bool ShieldEnabled(Uri firstParty) => !Shield.Paused(owner.Prefs.PausedShieldSites, firstParty.IdnHost) &&
            (owner.app.Library(Profile).Sites.GetValueOrDefault(firstParty.IdnHost)?.BlockAds ?? owner.Prefs.Shield);

        internal async Task ApplyCustomFilters()
        {
            if (Core is not { IsSuspended: false } core || Arrived is not { } address) return;
            var rules = owner.Prefs.UsesCustomFilters && ShieldEnabled(address) ? owner.app.Filters.Rules : null;
            if (rules == appliedRules && (rules == null || filteredPage == address)) return;
            filteredPage = address;
            appliedRules = rules;
            try
            {
                await ApplyPanelScript(core, PageScripts.CustomFilterStyles(address, rules?.Selectors(address) ?? []));
            }
            catch (Exception error) when (Unavailable(error)) { }
        }

        private void CommitAddress(CoreWebView2 core)
        {
            if (disposed || WebPanelSites.OpenAddress(core.Source) is not { } address) return;
            Arrived = address;
            RefreshAddress();
        }

        private void RefreshAddress()
        {
            if (disposed) return;
            back.IsEnabled = Core?.CanGoBack == true;
            forward.IsEnabled = Core?.CanGoForward == true;
            reload.IsEnabled = Core != null;
            site.Text = WebPanelSites.Label(Arrived);
            site.ToolTip = WebPanelSites.Editable(Arrived);
            if (input.IsKeyboardFocusWithin) return;
            input.Text = site.Text;
            input.ToolTip = site.ToolTip;
            ShowAddressEnd();
        }

        private void ShowAddressEnd()
        {
            if (!input.IsKeyboardFocusWithin) input.ScrollToHorizontalOffset(double.MaxValue);
        }

        private void Promote() => owner.OpenPanelLink(this, Arrived ?? First, promote: true);

        private void Run(Action<CoreWebView2> run)
        {
            if (Core is not { } core) return;
            try { run(core); }
            catch (Exception error) when (Unavailable(error)) { if (!disposed) Fail("This website is unavailable."); }
        }

        private void Fail(string message)
        {
            notice.Text = message;
            notice.Visibility = Visibility.Visible;
        }

        private static bool Unavailable(Exception error) => error is InvalidOperationException or ArgumentException or
            COMException or NotImplementedException;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            owner.page.SizeChanged -= PageSizeChanged;
            control.Dispose();
        }
    }
}
