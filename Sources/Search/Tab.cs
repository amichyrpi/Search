using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class TabPage : IDisposable
{
    private BrowserWindow owner;
    private readonly App app;
    private readonly string channel = Guid.NewGuid().ToString("N");
    private readonly string runtimeProfile;
    private readonly bool popup;
    private readonly Grid container = new();
    private readonly WebView2CompositionControl control = new();
    private int viewportChange;
    private readonly Trouble notice = new();
    private readonly CrashCount rendererFailures = new();
    internal PopupGesture Gesture { get; } = new();
    private bool pointerLocked;
    private Task? initialization;
    private Task? runtimeEvents;
    // Login, link and MIDI bridges share one DevTools Runtime domain
    // for the lifetime of this controller. Register their listeners separately.
    private Task EnableRuntimeEvents(CoreWebView2 core) =>
        runtimeEvents ??= core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
    private CancellationTokenSource? startingPage;
    private string? script;
    private byte[]? currentScriptDigest;
    private readonly SemaphoreSlim documentScriptUpdate = new(1, 1);
    private Uri? pending;
    private string? requestedOptions;
    private TypedAddressNavigation.Submission? pendingTypedAddress;
    private readonly TypedAddressNavigation typedNavigation = new();
    private long issuedNavigation;
    private Uri? navigationSite;
    private Uri? bookmarkNavigationStart;
    private (Uri Source, Uri? Frame, Uri Target)? provisionalPopup;
    private ulong currentNavigationId;
    private ulong readingNavigation;
    private CancellationTokenSource? siteDiscovery;
    private bool disposed;
    private bool visible = true;
    private bool picking;
    private bool navigateWhenReady;
    private bool pendingRestore;
    private (string Mode, bool Reading, bool Peek, bool PeekWindow, string Modifier, bool Split)? pinMode;
    private BitmapSource? lastPreview;
    private Task? browserCapture;
    private FilterRules? appliedRules;
    private Uri? filteredPage;

    internal Tab Tab { get; private set; }
    internal bool IsDisposed => disposed;
    internal bool CanStartBackground => !disposed && !owner.IsClosed && !app.IsExiting;
    internal string RuntimeProfile => runtimeProfile;
    internal string Profile { get; }
    internal bool IsPeek { get; private set; }
    internal FrameworkElement View => container;
    internal uint BrowserProcess { get; private set; }
    internal bool ProcessLost { get; private set; }
    internal bool AwaitingReload { get; private set; }
    internal CoreWebView2? Core => disposed || ProcessLost ? null : control.CoreWebView2;
    internal bool Loading { get; private set; }
    internal (ulong Navigation, double Fraction)? DocumentLoad { get; private set; }
    internal double? PageScreens { get; private set; }
    internal double ReadingProgress { get; private set; }
    internal event Action? ReadingProgressChanged;
    internal ImageSource? Favicon { get; private set; }
    private bool siteIconsEnabled;
    private int iconRevision;
    // In-document badge changes belong to this page, not every tab on the origin.
    private string? liveIconPage;
    private int? liveIconSource;
    internal bool HasLiveIcon => liveIconPage != null;
    private string? IconPage => Source?.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    internal Uri? Source
    {
        get
        {
            try { return Uri.TryCreate(Core?.Source, UriKind.Absolute, out var url) ? url : null; }
            catch (Exception error) when (error is COMException or InvalidOperationException) { return null; }
        }
    }

    internal TabPage(BrowserWindow owner, App app, Tab tab, string profile, bool isPeek = false, bool popup = false,
        string? inheritedProfile = null)
    {
        this.owner = owner;
        this.app = app;
        this.popup = popup;
        Tab = tab;
        AttachPullRequestStatus();
        Profile = App.ProfileName(profile);
        IsPeek = isPeek;
        owner.EnsureSwipeInput();
        if (!IsPeek) Tab.SoundChanged += PlayerSoundChanged;
        runtimeProfile = inheritedProfile ?? (tab.Private ? "Private-" + (tab.PrivateStoreId ?? tab.Id).ToString("N") : Profile);
        navigateWhenReady = !popup;
        pendingRestore = tab.ScrollX != 0 || tab.ScrollY != 0;
        AttachDownloadDrops();
        control.DefaultBackgroundColor = Design.WebBackground(app.Prefs.Look);
        control.PreviewGotKeyboardFocus += (_, args) =>
        {
            // A WebView left attached during a pane change can request focus
            // after Home has opened. A click or keyboard traversal still works.
            if (!IsPeek && this.owner.KeepsHomeKeys) args.Handled = true;
        };
        control.GotKeyboardFocus += (_, _) => this.owner.PageFocused(this);
        control.AddHandler(Mouse.QueryCursorEvent, new QueryCursorEventHandler(QueryVideoCursor), handledEventsToo: true);
        control.PreviewMouseMove += (_, args) =>
        {
            if (videoPacing && !pointerLocked && args.StylusDevice == null)
                VideoPointerMoved(args.GetPosition(control));
            if (!disposed && !IsPeek && control.IsVisible && args.LeftButton == MouseButtonState.Released)
                _ = this.owner.CheckPageTop(this, args.GetPosition(this.owner));
        };
        control.MouseLeave += (_, args) =>
        {
            ResetVideoPointer();
            if (!disposed && !IsPeek && control.IsVisible)
                _ = this.owner.LeavingPage(this, args.GetPosition(this.owner));
        };
        control.MouseDown += (_, _) =>
        {
            this.owner.PageFocused(this);
            if (!Tab.Private && !this.owner.Transient && !IsPeek) app.QueueSessionCookieSave(runtimeProfile);
        };
        control.PreviewMouseDown += (_, args) =>
        {
            if (args.ChangedButton is MouseButton.Left or MouseButton.Middle) downloadInputAt = Environment.TickCount64;
        };
        control.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is Key.Enter or Key.Space) downloadInputAt = Environment.TickCount64;
        };
        control.PreviewMouseWheel += (_, args) =>
        {
            app.NoteWheelInput();
            if (PickingSwipeHistory && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                args.Handled = true;
                return;
            }
            if (!Tab.Private && !IsPeek)
            {
                this.owner.DeferSwitcherPreview();
                if (!this.owner.Transient) app.QueueSessionCookieSave(runtimeProfile, scroll: true);
            }
            if (app.Prefs.WheelZoom && TryWheelZoom(args.Delta, Keyboard.Modifiers, args.StylusDevice is not null))
                args.Handled = true;
            else if (app.Prefs.WheelGlides && TryGlide(args)) args.Handled = true;
        };
        container.Children.Add(control);
        container.Children.Add(notice);
        if (!popup) control.Loaded += async (_, _) =>
        {
            if (!AwaitingReload) await StartAsync();
        };
    }

    // On maximize/restore, the renderer can resize successfully while WPF's
    // captured Direct3D image stays at the old dimensions. Let normal frames
    // settle first. Only request a fresh capture for a persistent mismatch.
    internal async void CheckRestoredViewport()
    {
        var revision = ++viewportChange;
        if (!control.IsVisible || disposed || Core == null) return;
        await Task.Delay(350);
        if (!Stale()) return;
        await Task.Delay(150);
        if (!Stale() || control.ReadLocalValue(FrameworkElement.MaxWidthProperty) != DependencyProperty.UnsetValue ||
            !double.IsPositiveInfinity(control.MaxWidth)) return;

        // Ask the SDK to resize the existing capture pool, without detaching
        // the controller, changing focus, navigating or recreating the page.
        try
        {
            control.MaxWidth = control.ActualWidth - 1;
            control.UpdateLayout();
        }
        finally
        {
            control.ClearValue(FrameworkElement.MaxWidthProperty);
            control.UpdateLayout();
        }

        bool Stale()
        {
            if (disposed || revision != viewportChange || !control.IsVisible || !control.IsArrangeValid ||
                control.ActualWidth < 32 || control.ActualHeight < 32 || owner.WindowState == WindowState.Minimized ||
                Window.GetWindow(control) != owner || Surface(control) is not { } surface) return false;
            var dpi = VisualTreeHelper.GetDpi(control);
            return Math.Abs(surface.PixelWidth - control.ActualWidth * dpi.DpiScaleX) > 2 ||
                Math.Abs(surface.PixelHeight - control.ActualHeight * dpi.DpiScaleY) > 2;
        }

        static System.Windows.Interop.D3DImage? Surface(DependencyObject parent)
        {
            if (parent is Image { Source: System.Windows.Interop.D3DImage image }) return image;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (Surface(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
            return null;
        }
    }

    internal void WaitForReload()
    {
        AwaitingReload = true;
        ShowTrouble("The browser keeps stopping. Reload this page to try again.");
    }

    internal Task StartAsync()
    {
        AwaitingReload = false;
        return initialization ??= StartUntilClosed();
    }

    private async Task StartUntilClosed()
    {
        // Disposing WebView2 can leave controller creation or one of the
        // subsequent script registrations pending. Release all startup
        // callers when the tab closes, whichever step was in flight.
        using var startup = startingPage = new CancellationTokenSource();
        try { await InitializeAsync().WaitAsync(startup.Token); }
        catch (OperationCanceledException) when (disposed) { }
        finally { startingPage = null; }
    }

    internal void MarkProcessLost()
    {
        ProcessLost = true;
        app.BackgroundLoads.Finish(this);
        Loading = false;
        siteDiscovery?.Cancel();
    }

    private async Task InitializeAsync()
    {
        try
        {
            // Show can raise Loaded synchronously, including for a window
            // reopened and closed in the same command. Publish the shared
            // startup task before mounting or requesting a native controller.
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (disposed) return;
            owner.AttachForStartup(View);
            var runtime = await app.RuntimeFor(Tab.Private);
            var options = runtime.CreateCoreWebView2ControllerOptions();
            options.ProfileName = runtimeProfile;
            options.IsInPrivateModeEnabled = Tab.Private;
            await control.EnsureCoreWebView2Async(runtime, options);
            if (disposed || Core is not { } core) return;
            BrowserProcess = core.BrowserProcessId;
            core.ProcessFailed += (_, args) =>
            {
                if (disposed || ProcessLost) return;
                if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    owner.BrowserProcessLost(BrowserProcess);
                else if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
                {
                    if (!IsPeek) ForgetPlayer();
                    RendererExited(DateTimeOffset.UtcNow);
                }
            };
            var settings = core.Settings;
            settings.AreHostObjectsAllowed = false;
            // Search handles inspection through the in-app dock.
            settings.AreDevToolsEnabled = false;
            if (!Tab.Private)
            {
                if (!owner.Transient && !IsPeek) await app.RestoreSessionSignIn(core, runtimeProfile);
                if (disposed) return;
                await owner.PrepareSharedSignInsAsync(Profile, runtimeProfile);
            }
            if (disposed) return;
            settings.IsWebMessageEnabled = true;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            core.IsMuted = heldPeek || Tab.Muted;
            core.ContextMenuRequested += (_, args) => owner.AddBookmarkMenu(this, core, args);
            core.ContextMenuRequested += (_, args) => owner.AddAddressMenu(this, core, args);
            HookWebInspector(core);
            ObserveCaptivePortal(core);
            InstallTranslationMenu(core);
            core.IsDocumentPlayingAudioChanged += (_, _) => { if (!disposed) Tab.PlayingAudio = core.IsDocumentPlayingAudio; };
            // Each bridge owns its own script and events. Keep ordered work
            // inside each bridge and wait for every registration before navigating.
            await Task.WhenAll(
                InstallLinkStatus(core), privacyNavigation.ObserveTLS(core),
                app.AttachScrollbars(core), app.AttachWebTyping(core, this), InstallStrongPasswordMenu(core),
                InstallPasswordProof(core), ObserveConnection(core), InstallMessageCodesAsync(core),
                InstallSwipe(core), InstallPlayer(core), InstallPagePrinting(core),
                IsPeek ? Task.CompletedTask : InstallSleepGuard(core),
                IsPeek ? Task.CompletedTask : InstallFloatObserver(core));
            if (disposed) return;
            core.IsMutedChanged += (_, _) => { if (!disposed) Tab.Muted = core.IsMuted; };
            core.ContextMenuRequested += (_, args) => AddCleanLinkMenu(core, args);
            core.ContextMenuRequested += (_, args) => owner.AddGroundPageMenu(this, core, args);
            RemoteMarkdown.Observe(this, core);
            ObserveZoom(core);
            core.NavigationStarting += NavigationStarting;
            var onFileRequest = FileReadRoot.Observe(core, core.Environment, app.IsTest ? app.DataPath :
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            core.FrameNavigationStarting += (_, args) =>
            {
                if (!MailDraft.IsMailto(args.Uri)) return;
                args.Cancel = true;
                // Only a gesture can ask for a draft from an embedded page.
                if (args.IsUserInitiated) FollowEmailLink(args.Uri, userInitiated: true);
            };
            core.LaunchingExternalUriScheme += LaunchingApp;
            core.NavigationCompleted += NavigationCompleted;
            core.FrameCreated += WatchDuskFrame;
            core.ContentLoading += (_, args) =>
            {
                if (args.NavigationId == currentNavigationId && wakeCover != null)
                    _ = UncoverAfterPaint(core, args.NavigationId);
                if (args.NavigationId == currentNavigationId && args.NavigationId != readingNavigation)
                {
                    // Each new document starts with the registered script. The previous
                    // document may have received a different live site override.
                    currentMedia = installedMedia;
                    committedDocument = args.IsErrorPage ? null : args.NavigationId;
                    readingNavigation = args.NavigationId;
                    PageScreens = null;
                    SetReadingProgress(0);
                }
                if (!IsPeek) ForgetPlayer();
                else if (mainMedia is { } media) ClearMediaDocument(media);
                privacyNavigation.DocumentLoaded(args.NavigationId);
                if (!Tab.Private && !owner.Transient && !IsPeek) app.QueueSessionCookieSave(runtimeProfile);
                StartKnownDusk();
                // WebView2 reports milestones for the main document and has no estimated progress value.
                if (DocumentLoad?.Navigation == args.NavigationId)
                    SetDocumentLoad(args.IsErrorPage ? null : (args.NavigationId, .33));
            };
            core.DOMContentLoaded += (_, args) =>
            {
                // Chromium assembles standalone image documents after document-start scripts.
                if (args.NavigationId == currentNavigationId && Source is { } source &&
                    ImageBackdrop.NeedsCheck(RemoteMarkdown.ContentType(this, source)))
                    _ = PageScripts.EvaluatePassive(core, ImageBackdrop.DocumentStart);
                // Arm the fallback on categories and results too. They can open listings without a new document.
                if (args.NavigationId == currentNavigationId && OffersStoreInstall &&
                    ExtensionStore.IsStoreSource(Source))
                    _ = RefreshStoreListing(installBridge: true);
                if (DocumentLoad?.Navigation == args.NavigationId) SetDocumentLoad(null);
                owner.LittleNavigationCommitted(this);
                if (heldPeek) ApplyPeekHold();
                RefreshMediaSettings();
                RefreshInputSettings();
                appliedRules = null;
                _ = ApplyCustomFilters();
                UpdateWebCanvas();
                RefreshDusk(again: true);
            };
            core.SourceChanged += (_, args) =>
            {
                StoreLocationRevision++;
                RefreshDeveloperMode();
                if (args.IsNewDocument)
                {
                    ResetDusk();
                    iconRevision++;
                    Favicon = null;
                    liveIconPage = null;
                    liveIconSource = null;
                    InvalidatePullRequestDocument();
                    Gesture.Clear();
                    pointerLocked = false;
                    if (Tab.Popups.Requests.Count == 0) return;
                    Tab.Popups.Committed();
                    owner.PageChanged(this);
                }
                else
                {
                    SyncAddress();
                    if (OffersStoreInstall && ExtensionStore.IsStoreSource(Source)) _ = RefreshStoreListing();
                    RefreshDusk(again: true);
                    UpdatePullRequestSource();
                    _ = ApplyCustomFilters();
                }
            };
            core.HistoryChanged += (_, _) => owner.PageChanged(this);
            core.DocumentTitleChanged += (_, _) =>
            {
                var clean = Address.Clean(core.DocumentTitle);
                var title = clean.Length == 0 ? null : clean;
                if (Tab.Title == title) return;
                Tab.Title = title;
                owner.PageChanged(this, titleOnly: true);
            };
            core.FaviconChanged += async (_, _) =>
            {
                // WebView2 can reannounce the previous data URL on pushState.
                // Keep a fingerprint so this cannot move a counter between paths.
                var source = core.FaviconUri ?? "";
                if (source.Length == 0) return;
                var fingerprint = source.GetHashCode(StringComparison.Ordinal);
                if (liveIconSource == fingerprint && (liveIconPage != IconPage || Favicon != null &&
                    source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))) return;
                if (!Loading && (Favicon != null || liveIconPage != null ||
                    source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    source.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)))
                {
                    liveIconPage = IconPage;
                    liveIconSource = fingerprint;
                }
                await UpdateIcon();
            };
            ObservePageTint(core);
            core.NewWindowRequested += NewWindowRequested;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.ScriptDialogOpening += PageDialogOpening;
            core.PermissionRequested += PermissionRequested;
            try { core.ScreenCaptureStarting += ScreenCaptureStarting; }
            catch (Exception error) when (IsSleepRuntimeError(error)) { }
            core.BasicAuthenticationRequested += SignInRequested;
            core.ClientCertificateRequested += CertificateRequested;
            core.DownloadStarting += DownloadStarting;
            core.WindowCloseRequested += (_, _) => owner.PageAskedToClose(this);
            core.ContainsFullScreenElementChanged += (_, _) => owner.OnWebFullscreen(this, core.ContainsFullScreenElement);
            var privacyReady = privacySignal.Attach(core, SendsPrivacySignal, ResourceRequested, onFileRequest);
#if SEARCH_SMOKE_TESTS
            if (app.IsTest) SmokeTest.AttachMediaShieldFixture(core, core.Environment);
#endif
            // Keep document-level bridges installed while preferences update their own script.
            var fixedScript = ImageBackdrop.DocumentStart;
            if (!IsPeek) fixedScript += PictureEvents();
            if (OffersStoreInstall) fixedScript += "\n" + ExtensionStore.DocumentStart(channel);
            await Task.WhenAll(privacyReady, InstallWebMIDI(core), core.AddScriptToExecuteOnDocumentCreatedAsync(fixedScript));
            if (disposed) return;
            await UpdateDocumentScript();
            if (disposed) return;
            await InstallPageCustomizations();
            if (disposed) return;
            await InstallHiddenElements();
            if (disposed) return;
            ApplyPreferences(refreshScript: false);
            if (navigateWhenReady && Uri.TryCreate(Tab.Url, UriKind.Absolute, out var uri))
                Go(pending ?? uri, pending == null ? BrowserWindow.TakeTypedAddress(Tab, uri) : pendingTypedAddress);
            if (!visible) control.Visibility = Visibility.Hidden;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or COMException)
        {
            if (!disposed)
                Fail("Search couldn't start this page. " + error.Message);
        }
        finally { owner.FinishStartup(View); }
    }

    // A site with an unstyled transparent canvas assumes white behind its black text.
    // Keep the frame colour for the initial empty view and internal surfaces.
    private void UpdateWebCanvas() => control.DefaultBackgroundColor =
        !SystemParameters.HighContrast && Source is { Scheme: "http" or "https" }
            ? owner.PagesOnGlass ? System.Drawing.Color.Transparent : System.Drawing.Color.White
            : Design.WebBackground(app.Prefs.Look);

    internal void ApplyPreferences(bool refreshScript = true)
    {
        DismissLoginOffer();
        RefreshCheckoutCardSetting();
        RefreshWebMIDI();
        if (!app.Prefs.SiteNotifications && notificationPrompt) CancelPermission();
        if (Core is not { } core) return;
        RefreshPullRequestStatus();
        RefreshDeveloperMode();
        var prefs = app.Prefs;
        if (reducedMemory && (!prefs.SleepTabs || prefs.KeepsAwake(Tab))) RestoreMemoryTarget();
        if (siteIconsEnabled != prefs.SiteIcons)
        {
            siteIconsEnabled = prefs.SiteIcons;
            iconRevision++;
            if (!siteIconsEnabled) Favicon = null;
            else if (!Loading && Source is { Scheme: "https" or "http" }) _ = UpdateIcon();
        }
        UpdateWebCanvas();
        var profile = core.Profile;
        profile.PreferredColorScheme = prefs.Look switch
        {
            Look.Dark => CoreWebView2PreferredColorScheme.Dark,
            Look.Light => CoreWebView2PreferredColorScheme.Light,
            _ => CoreWebView2PreferredColorScheme.Auto
        };
        Tracking.Apply(profile, prefs);
        RefreshDusk();
        app.ApplyPasswordSaving(profile);
        profile.IsGeneralAutofillEnabled = !Tab.Private && prefs.NativeAutofill;
        core.Settings.IsZoomControlEnabled = false;
        SetZoom();
        if (refreshScript)
        {
            UpdatePinMode();
            RefreshMediaSettings();
            RefreshInputSettings();
            _ = RefreshScrolledVideo(core);
            _ = UpdateDocumentScript();
            _ = ApplyCustomFilters();
        }
        RefreshReader();
    }

    internal async Task UpdateDocumentScript()
    {
        if (disposed || Core is null) return;
        // A caller waiting to navigate needs a fully installed preference script,
        // even when a simultaneous preference refresh requested the same script.
        await documentScriptUpdate.WaitAsync();
        try
        {
            if (disposed || Core is not { } core) return;
            await privacySignal.Update(core, SendsPrivacySignal);
            if (disposed) return;
            var location = pending ?? navigationSite ?? Source;
            var privateHost = Tab.Private ? location?.IdnHost ?? "" : "";
            var privateSite = Tab.Private && location is not null ? owner.Site(this, location) : null;
            var media = DocumentMediaSettings(location);
            // WebView2 owns the installed copy. Build the combined script once
            // and keep only a fingerprint for future preference refreshes.
            var config = string.Concat(
                PageScripts.DocumentStart(app.Prefs, app.Library(Profile), privateHost, privateSite, channel, IsPeek),
                MediaScript(media), InputDocumentStart(), WebMIDIDocumentStart(), IsPeek ? "" : WatchMediaKeys());
            var digest = SHA256.HashData(MemoryMarshal.AsBytes(config.AsSpan()));
            if (digest.AsSpan().SequenceEqual(currentScriptDigest)) return;

            var next = await core.AddScriptToExecuteOnDocumentCreatedAsync(config);
            if (disposed) return;
            if (script is not null) core.RemoveScriptToExecuteOnDocumentCreated(script);
            script = next;
            currentScriptDigest = digest;
            installedMedia = media;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { }
        finally { documentScriptUpdate.Release(); }
    }

    // Let WPF attach the composition surface in its final state. Toggling
    // Hidden to Visible after attachment makes WebView2 update it twice.
    // SetVisible still owns focus, permissions, playback and wake-up.
    internal void PrepareForMount()
    {
        // Showing a suspended controller can resume it before the layout is mounted.
        if (!visible && !disposed && !suspending && !Tab.Suspended &&
            View.Parent == null && control.Visibility == Visibility.Hidden)
            control.Visibility = Visibility.Visible;
    }

    internal void SetVisible(bool show)
    {
        if (owner.PageFillsScreen(this)) show = true;
        if (visible && !show)
        {
            Tab.LeftScreen = DateTimeOffset.UtcNow;
            if (!IsPeek) owner.ScheduleMemoryBudget();
            ClearLinkDestination();
            StopWheelGlide();
            ResetVideoPointer();
        }
        if (!visible && show)
        {
            owner.ForgetSwitcherPreview(this);
            if (OffersStoreInstall && ExtensionStore.IsStoreSource(Source)) _ = RefreshStoreListing();
        }
        visible = show;
        if (!show) Uncover();
        if (show) app.BackgroundLoads.Shown(this);
        // Selecting another tab before the first Loaded event can detach a
        // controller still waiting for its HWND. Keep it mounted, invisibly,
        // until InitializeAsync releases the startup host.
        else if (initialization is { IsCompleted: false } && Core == null && !disposed)
            owner.AttachForStartup(View);
        if (show && !IsPeek) PutAwayPlayer();
        if (!show || owner.Active != Tab) ReleasePointer();
        if (!show || !IsPeek && owner.Active != Tab) CancelPermission();
        if (!show || !IsPeek && owner.Active != Tab) CancelPicker();
        if (show) UpdatePinMode();
        var target = show || owner.IsFloating(this) ? Visibility.Visible : Visibility.Hidden;
        if (control.Visibility != target) control.Visibility = target;
        UpdatePageDialog();
        UpdateAuthenticationVisibility();
        if (show) WakeIfNeeded();
        if (show) RefreshReader();
        if (show && !string.IsNullOrEmpty(app.Prefs.TranslateAlways)) _ = TryAutomaticTranslation();
    }

    internal void UpdatePinMode()
    {
        if (Core is not { } core) return;
        var mode = IsPeek || !Tab.IsPin ? "off" : app.Prefs.PinLinksOpenTabs ? "tab" : app.Prefs.PinsPeek ? "peek" : "off";
        var prefs = app.Prefs;
        var state = (mode, reading: prefs.ShowsReading, peek: prefs.PeekLinks, peekWindow: IsPeek,
            modifier: PageScripts.LinkModifier(prefs.PeekModifier), split: !IsPeek && prefs.AltClickSplits);
        if (state == pinMode) return;
        try
        {
            core.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "searchPinMode", state.mode,
                state.reading, state.peek, state.peekWindow, state.modifier, state.split }));
            pinMode = state;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { }
    }

    internal void FocusPage()
    {
        // The pane can still be detached at selection time. Let Loaded mount
        // it, then wait for the composition controller to accept keyboard input.
        if (disposed) return;
        _ = control.Dispatcher.BeginInvoke(DispatcherPriority.Input, async () =>
        {
            if (!CanTakeKeys()) return;
            if (initialization is { IsCompleted: false } starting) await starting;
            if (CanTakeKeys() && !FocusPageDialog()) control.Focus();
        });

        bool CanTakeKeys() => !disposed && control.IsVisible && owner.IsActive && !owner.AddressEditorOpen &&
            app.GlobalField == null && (IsPeek || owner.Active == Tab) &&
            Keyboard.FocusedElement is not (TextBox { IsVisible: true } or PasswordBox { IsVisible: true });
    }

    internal void Navigate(Uri url, bool typed = false)
    {
        ResetLookup();
        explicitDownloadNavigation = true;
        pending = url;
        pendingTypedAddress = BrowserWindow.TakeTypedAddress(Tab, url, typed);
        navigateWhenReady = true;
        if (AwaitingReload) _ = StartAsync();
        else if (Core is not null && initialization?.IsCompletedSuccessfully == true) Go(url, pendingTypedAddress);
    }

    private bool RegisteredOptions(Uri url) => !IsPeek && !popup && !owner.PrivateWindow &&
        Tab.IsExtensionOptions(url) && ExtensionEntry.OptionsFor(app.ExtensionLibrary(Profile, RuntimeProfile), url) != null;

    private async void Go(Uri url, TypedAddressNavigation.Submission? typedAddress)
    {
        pendingTypedAddress = null;
        if (Core is not { } core) return;
        var navigation = ++issuedNavigation;
        if (url.Scheme == "chrome-extension")
        {
            var available = false;
            try
            {
                if (RegisteredOptions(url) && !core.Profile.IsInPrivateModeEnabled)
                    available = (await core.Profile.GetBrowserExtensionsAsync()).Any(item => item.Id == url.Host && item.IsEnabled);
            }
            catch (Exception error) when (error is InvalidOperationException or COMException) { }
            if (Core != core || navigation != issuedNavigation) return;
            if (!available || !RegisteredOptions(url))
            {
                pending = null;
                Fail("This extension’s options are unavailable in this profile.");
                return;
            }
        }
        await privacySignal.Update(core, SendsPrivacySignal, preparingNavigation: true);
        if (Core != core || navigation != issuedNavigation) return;
        notice.Clear();
        pending = PrepareHTTPSNavigation(Address.Reachable(url));
        if (installedMedia != DocumentMediaSettings(pending))
        {
            await UpdateDocumentScript();
            if (Core != core || navigation != issuedNavigation || pending == null) return;
        }
        typedNavigation.Issue(pending, typedAddress);
        requestedOptions = pending.Scheme == "chrome-extension" ? pending.AbsoluteUri : null;
        try { core.Navigate(Address.ForCopy(pending)); }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
        {
            pending = null;
            explicitDownloadNavigation = false;
            if (!disposed && !owner.IsClosed) Fail("This page couldn't be opened.");
        }
    }

    private void NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        RestoreMemoryTarget();
        ClearLinkDestination();
        var options = requestedOptions;
        requestedOptions = null;
        Uri.TryCreate(args.Uri, UriKind.Absolute, out var url);
        typedNavigation.Starting(url, args.NavigationId, args.IsRedirected,
            args.IsUserInitiated && args.NavigationKind == CoreWebView2NavigationKind.NewDocument);
        if (MailDraft.IsMailto(args.Uri))
        {
            args.Cancel = true;
            FollowEmailLink(args.Uri, args.IsUserInitiated);
            return;
        }
        // A web page cannot initiate or redirect to an extension page. Allow
        // only the explicit options command, its pin, or a reload of that page.
        if (url == null || !Address.IsWebContent(url) &&
            !(RegisteredOptions(url) && !args.IsRedirected && (options == url.AbsoluteUri ||
                args.NavigationKind == CoreWebView2NavigationKind.Reload && Source?.AbsoluteUri == url.AbsoluteUri)))
        {
            // LaunchingExternalUriScheme makes the decision with WebView2's initiating origin.
            if (url?.Scheme == "blob" || AppSites.Target(args.Uri) != null) return;
            args.Cancel = true;
            return;
        }
        if (url.IsFile && pending?.IsFile != true && Source?.IsFile != true)
        {
            args.Cancel = true;
            return;
        }
        // Chromium also reloads its network error document on a timer.
        // Leave DNS recovery to Search so a hidden page or typo stays idle.
        if (args.NavigationKind == CoreWebView2NavigationKind.Reload && !args.IsUserInitiated &&
            pending == null && dnsRetry?.IsFailedAddress(url) == true)
        {
            args.Cancel = true;
            return;
        }
        // Check the original destination before a pin or Peek can move it to a new view.
        if (ShouldBlockNavigation(url, args))
        {
            args.Cancel = true;
            pinLinkClick = null;
            pinLinkNavigation = null;
            downloadNavigation = null;
            owner.RememberPopup(Tab, url);
            return;
        }
        if (RoutePinNavigation(url, args)) return;
        if (pending == null && !args.IsRedirected && !args.IsUserInitiated &&
            args.NavigationKind == CoreWebView2NavigationKind.NewDocument && owner.FollowsPeek(this, url))
        {
            args.Cancel = true;
            return;
        }
        TrackDownloadNavigation(args, url);
        TrackHTTPSNavigation(url, args);
        ResetAuthentication(!args.IsRedirected && (pending != null || args.IsUserInitiated ||
            args.NavigationKind == CoreWebView2NavigationKind.Reload));
        BeginLookup(url, args.IsRedirected);
        initialGet = currentNavigationId == 0 && !args.IsRedirected && pending == url &&
            issuedNavigation == 1 && args.NavigationKind == CoreWebView2NavigationKind.NewDocument ? url : null;
        if (wakeCover != null && initialGet?.AbsoluteUri != Tab.Url) Uncover();
        pending = null;
        inputRevision++;
        StopWheelGlide();
        if (url.IsFile && owner.InterceptMarkdown(this, url))
        {
            args.Cancel = true;
            return;
        }
        // A pending document navigation also invalidates the consent tied to the current address.
        StoreLocationRevision++;
        if (!IsPeek && currentNavigationId != 0 && !args.IsRedirected &&
            args.NavigationKind == CoreWebView2NavigationKind.NewDocument)
            owner.StartedNewPage(Tab);
        if (PopupGesture.LeavesDocument(url, Source, reload: false, method: null)) Gesture.Clear();
        CancelPermission();
        CancelPageDialog();
        ReleaseSleepingPreview();
        owner.ForgetSwitcherPreview(this);
        lastPreview = null;
        browserCapture = null;
        if (args.NavigationId != currentNavigationId)
        {
            bookmarkNavigationStart = url;
            if (Tab.BookmarkRedirectKey != null && (!Uri.TryCreate(Tab.Url, UriKind.Absolute, out var previous) ||
                !BrowserWindow.SameBookmarkAddress(previous, url)))
                Tab.BookmarkRedirectKey = null;
        }
        navigationSite = url;
        siteDiscovery?.Cancel();
        PartialContentCheck = null;
        currentNavigationId = args.NavigationId;
        Loading = true;
        // A redirect belongs to the same load. A new navigation replaces any
        // provisional progress, even if its predecessor reports completion later.
        if (!args.IsRedirected || DocumentLoad?.Navigation != args.NavigationId)
            SetDocumentLoad(url.AbsoluteUri == Address.Blank ? null : (args.NavigationId, .08));
        StartPullRequestNavigation(args.NavigationId);
        CancelPicker();
        ResetReader();
        notice.Clear();
        owner.PageChanged(this);
    }

    private async void NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!disposed && !Tab.Private && args.NavigationId == currentNavigationId && args.IsSuccess &&
            bookmarkNavigationStart is { Scheme: "http" or "https" } start &&
            navigationSite is { Scheme: "http" or "https" } destination &&
            !BrowserWindow.SameBookmarkAddress(start, destination))
            Tab.BookmarkRedirectKey = RedirectedToSignIn(start, destination) ? null :
                BrowserWindow.BookmarkRedirectKey(start, destination);
        if (args.NavigationId == currentNavigationId && args.IsSuccess && navigationSite?.Scheme is "http" or "https")
        {
            provisionalPopup = null;
            downloadNavigation = null;
        }
        if (disposed) return;
        if (args.NavigationId == currentNavigationId) Uncover();
        var typedAddress = typedNavigation.Complete(args.NavigationId, DateTimeOffset.UtcNow);
        if (pinLinkNavigation?.Id == args.NavigationId) pinLinkNavigation = null;
        if (args.NavigationId == currentNavigationId)
        {
            Loading = false;
            owner.NavigationFinished(this);
            app.BackgroundLoads.Finish(this);
            // The first budget sweep skips pages that are still loading.
            if (!visible && !IsPeek) owner.ScheduleMemoryBudget();
        }
        if (DocumentLoad?.Navigation == args.NavigationId) SetDocumentLoad(null);
        if (!args.IsSuccess) CompletePullRequestNavigation(args.NavigationId, false);
        if (args.NavigationId == currentNavigationId && (args.IsSuccess ||
            !IsLookupFailure(args.WebErrorStatus)))
            dnsRetry?.Stop();
        if (CompleteNetworkNavigation(args, typedAddress)) return;
        if (args.IsSuccess)
        {
            owner.LittleNavigationCommitted(this);
            SyncAddress();
            if (Favicon == null && args.NavigationId == currentNavigationId && Core?.FaviconUri is { Length: > 0 })
                _ = UpdateIcon();
            CompletePullRequestNavigation(args.NavigationId, true);
            pinMode = null;
            UpdatePinMode();
            if (app.Prefs.PreviewMarkdown && Source is { } source && args.HttpStatusCode is >= 200 and < 300)
                await RemoteMarkdown.Display(this, source, Design.IsDark(app.Prefs.Look), args.HttpStatusCode);
            if (disposed || args.NavigationId != currentNavigationId) return;
            SetZoom();
            owner.RecordVisit(this, typedAddress?.Address);
            if (!string.IsNullOrEmpty(app.Prefs.TranslateAlways)) _ = TryAutomaticTranslation();
            if (CanLearnSiteSearch() && Source is { Scheme: "https" } home)
                _ = LearnSiteSearch(home, args.NavigationId);
            if (pendingRestore && Core is { } restoring)
            {
                pendingRestore = false;
                await PageScripts.EvaluatePassive(restoring, $"window.scrollTo({JsonSerializer.Serialize(Tab.ScrollX)}, {JsonSerializer.Serialize(Tab.ScrollY)})");
            }
        }
        else if (args.NavigationId == currentNavigationId && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
        {
            if (committedDocument == args.NavigationId && Core is { } view &&
                Source is { Scheme: "https" or "http" } && args.HttpStatusCode is >= 200 and < 300)
            {
                var id = args.NavigationId;
                PartialContentCheck = HasPartialContent(view);
                var keep = await PartialContentCheck;
                if (disposed || id != currentNavigationId || Core != view) return;
                if (!keep) { Fail(InterruptedNotice); return; }
            }
            else if (IsLookupFailure(args.WebErrorStatus) && navigationSite != null)
                LookupFailed(navigationSite);
            else if (navigationSite is { Scheme: "http" or "https" } && args.HttpStatusCode == 0 &&
                (args.WebErrorStatus is CoreWebView2WebErrorStatus.CannotConnect or
                    CoreWebView2WebErrorStatus.Timeout or CoreWebView2WebErrorStatus.Disconnected ||
                    // Some runtimes report a refused HTTP connection as Unknown.
                    // Keep the native security UI for ambiguous HTTPS failures.
                    args.WebErrorStatus == CoreWebView2WebErrorStatus.Unknown && navigationSite.Scheme == "http"))
            {
                // Leave certificate decisions and HTTP responses to WebView2.
                Fail(args.WebErrorStatus switch
                {
                    CoreWebView2WebErrorStatus.Unknown => "The page didn't load.",
                    CoreWebView2WebErrorStatus.CannotConnect => "The site refused the connection.",
                    CoreWebView2WebErrorStatus.Timeout => "The site took too long to answer.",
                    _ => "No connection."
                });
                return;
            }
            else if (args.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted)
                owner.Status("This page couldn't be reached.");
        }
        owner.PageChanged(this);
    }

    private static bool RedirectedToSignIn(Uri origin, Uri destination)
    {
        var route = destination.IdnHost + "/" + destination.AbsolutePath;
        if (System.Text.RegularExpressions.Regex.IsMatch(route,
            @"\b(log[-_]?in|log[-_]?on|sign[-_]?in|sign[-_]?on|sso|auth|oauth2?|authorize|authenticate|saml2?|servicelogin)\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
            return true;
        return origin.AbsolutePath.Length > 1 &&
            Uri.UnescapeDataString(destination.Query).Contains(origin.AbsolutePath, StringComparison.Ordinal);
    }

    private void SetDocumentLoad((ulong Navigation, double Fraction)? progress)
    {
        if (DocumentLoad == progress) return;
        DocumentLoad = progress;
        owner.DocumentLoadingChanged(this);
    }

    private void SyncAddress()
    {
        if (Source is { } url && (Address.IsWebContent(url) || RegisteredOptions(url)))
        {
            if (liveIconPage != null && liveIconPage != IconPage)
            {
                // Invalidate pending decodes as well. A fragment or query change
                // keeps the icon, but history.pushState can switch mail accounts.
                iconRevision++;
                Favicon = null;
            }
            Tab.Url = Address.ForCopy(url);
            owner.PageChanged(this);
        }
    }

    private void SetReadingProgress(double fraction)
    {
        if (ReadingProgress == fraction) return;
        ReadingProgress = fraction;
        ReadingProgressChanged?.Invoke();
    }

    private bool ShieldEnabled(Uri page, bool worker = false) => !Shield.Paused(app.Prefs.PausedShieldSites, page.IdnHost) &&
        (worker && Tab.Private && !FormRelay.SameOrigin(page, Source) ? app.Prefs.Shield :
            owner.Site(this, page)?.BlockAds ?? app.Prefs.Shield);

    internal async Task ApplyCustomFilters()
    {
        if (Core is not { IsSuspended: false } core || Source is not { Scheme: "http" or "https" } url) return;
        var rules = app.Prefs.UsesCustomFilters && ShieldEnabled(url) ? app.Filters.Rules : null;
        if (rules == appliedRules && (rules == null || filteredPage == url)) return;
        filteredPage = url;
        appliedRules = rules;
        await PageScripts.EvaluatePassive(core, PageScripts.CustomFilterStyles(url, rules?.Selectors(url) ?? []));
    }

    private void ResourceRequested(CoreWebView2WebResourceRequestedEventArgs args, Uri uri,
        CoreWebView2WebResourceContext context, Uri? worker)
    {
        if (Core is not { } core) return;
        var firstParty = worker ?? navigationSite ?? Source;
        if (worker == null && context == CoreWebView2WebResourceContext.Document)
        {
            if (privacyNavigation.Redirect(args, uri, core.Environment, app.Prefs, Tab.Private)) return;
            ObserveDownloadRequest(args);
            if (uri == firstParty) return;
        }
        if (firstParty is { Scheme: "http" or "https" } && ShieldEnabled(firstParty, worker != null))
            WebShield.Filter(app, core, args, context, uri, firstParty);
    }

    private void FollowEmailLink(string raw, bool userInitiated) =>
        _ = owner.Dispatcher.BeginInvoke(() => { if (!disposed) owner.FollowEmailLink(raw, Tab, userInitiated); });

    private bool BlocksWebDestination(Uri destination, Uri source, string type) =>
        ShieldEnabled(source) && WebShield.BlocksDestination(app, destination, source, type);

    private bool ShouldBlockNavigation(Uri address, CoreWebView2NavigationStartingEventArgs args)
    {
        if (address.Scheme is not ("http" or "https")) return false;
        if (provisionalPopup is { } opened &&
            (BlocksWebDestination(address, opened.Source, "popup") ||
                app.Prefs.BlockPopups && PopUnders.Refuses(address, opened.Source, opened.Frame, opened.Target, sized: false)))
            return true;
        var initiator = args.IsRedirected ? bookmarkNavigationStart :
            pending == null && args.NavigationKind == CoreWebView2NavigationKind.NewDocument ? Source : null;
        return initiator is { Scheme: "http" or "https" } && !FormRelay.SameOrigin(address, initiator) &&
            BlocksWebDestination(address, initiator, "document");
    }

    private async void NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        try { await OpenRequestedWindow(args); }
        catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException or NotSupportedException)
        {
            if (!disposed && !owner.IsClosed) owner.Status("The pop-up couldn't be opened.");
        }
    }

    private async Task OpenRequestedWindow(CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (disposed || owner.IsClosed || Core is not { } senderCore) return;
        if (MailDraft.IsMailto(args.Uri))
        {
            FollowEmailLink(args.Uri, args.IsUserInitiated);
            return;
        }
        if (AppSites.Target(args.Uri) is { } appLink)
        {
            RequestApp(appLink, PopupSource(args), args.IsUserInitiated, allowGrant: false);
            return;
        }
        if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var link) || link.UserInfo.Length != 0 ||
            link.Scheme is not ("http" or "https") &&
            link.AbsoluteUri != Address.Blank) return;
        var page = Source;
        var sourceRevision = StoreLocationRevision;
        if (page?.Scheme is "http" or "https" && link.Scheme is "http" or "https" &&
            BlocksWebDestination(link, page, "popup"))
        {
            owner.RememberPopup(Tab, link);
            return;
        }
        var frame = PopupSource(args);
        var now = PopupGesture.Now;
        // The script supplies modifiers and deduplication. Windows remains the
        // authority on whether a site actually received user activation.
        var clicked = args.IsUserInitiated && Gesture.Take(PopupGesture.Origin(frame), now,
            mainFrame: frame != null && FormRelay.SameOrigin(frame, Source));
        if (!clicked && Gesture.Spent(now)) return;
        var behind = clicked && Gesture.Behind;
        var allowed = Tab.Popups.Allows(app.Prefs, page, frame);
        if (!allowed && app.Prefs.BlockPopups &&
            (!args.IsUserInitiated || !CanAsk || page?.Scheme is "http" or "https" &&
                PopUnders.Refuses(link, page, frame, clicked ? Gesture.Link : null, sized: false)))
        {
            owner.RememberPopup(Tab, link);
            return;
        }
        // A scripted child from a pin needs the opener's controller and profile.
        var linkClick = clicked && Gesture.Link?.AbsoluteUri == link.AbsoluteUri;
        if (!IsPeek && args.IsUserInitiated && (!Tab.IsPin || linkClick) &&
            !args.WindowFeatures.HasSize && !args.WindowFeatures.HasPosition &&
            app.RouteLink(link, Tab, defer: true)) return;
        var small = !behind && app.Prefs.PopupWindows && args.WindowFeatures.HasSize;
        var pinPeek = !IsPeek && !owner.LittlePreview && Tab.IsPin && Tab == owner.Active && owner.FrontPeek == null &&
            args.IsUserInitiated && !behind && !(clicked && Gesture.Held) &&
            !args.WindowFeatures.HasSize && !args.WindowFeatures.HasPosition &&
            Peek.Route(link, Source, true, app.Prefs.PinsPeek, app.Prefs.PinLinksOpenTabs) == PinWay.Peek;

        // Only a matching link gesture can wait. A scripted child may need
        // its controller immediately for postMessage, form data or an opener.
        if (!IsPeek && !owner.LittlePreview && behind && app.Prefs.LazyTabs && owner.Active == Tab &&
            link.Scheme is "http" or "https" && linkClick &&
            !args.WindowFeatures.HasSize && !args.WindowFeatures.HasPosition)
        {
            Gesture.Opened(owner.OpenPageLink(Tab, link, false, controlClick: false).Id);
            return;
        }
        using var deferral = args.GetDeferral();
        TabPage? target = null;
        var connected = false;
        try
        {
            // Opening a window may start a nested dispatcher. Keep that work
            // outside WebView2's event callback while the deferral is held.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (disposed || owner.IsClosed || Core != senderCore || StoreLocationRevision != sourceRevision) return;
            target = IsPeek || pinPeek ? owner.OpenPeekPopup(this, link, runtimeProfile) : owner.LittlePreview
                ? owner.OpenLittlePopup(this, link, runtimeProfile) : small
                    ? owner.OpenWebsitePopup(this, link, runtimeProfile, args.WindowFeatures.Width, args.WindowFeatures.Height)
                    : owner.OpenPopup(this, link, runtimeProfile, foreground: !behind);
            if (target == null) return;
            if (!allowed && page?.Scheme is "http" or "https") target.provisionalPopup = (page, frame, link);
            if (clicked) Gesture.Opened(target.Tab.Id);
            await target.StartAsync();
            if (!disposed && StoreLocationRevision == sourceRevision && target.Core is { } popupCore)
            {
                args.NewWindow = popupCore;
                connected = true;
            }
        }
        finally
        {
            if (!connected && target is { IsDisposed: false } orphan && !orphan.owner.IsClosed)
                _ = orphan.owner.Dispatcher.BeginInvoke(() => orphan.owner.PageAskedToClose(orphan));
        }
    }

    internal static Uri? PopupSource(CoreWebView2NewWindowRequestedEventArgs args)
    {
        try
        {
            return Uri.TryCreate(args.OriginalSourceFrameInfo?.Source, UriKind.Absolute, out var frame) ? frame : null;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException)
        {
            return null;
        }
    }

    private void DownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs args)
    {
        args.Handled = true;
        try { app.Fetches.Start(owner, this, owner.SpaceFor(Tab), args); }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            try { args.Cancel = true; }
            catch (Exception gone) when (gone is COMException or InvalidOperationException) { }
        }
    }

    internal bool ReleasePointer()
    {
        if (!pointerLocked) return false;
        pointerLocked = false;
        try { Core?.PostWebMessageAsJson("""{"type":"releasePointer"}"""); }
        catch (Exception error) when (error is COMException or InvalidOperationException) { }
        return true;
    }

    // Reading WebMessageAsJson crosses the WebView2 boundary. Read it once,
    // including for frequent scroll updates, and keep frame messages isolated.
    private void ReceiveMessage(MediaDocument document, CoreWebView2Frame? frame, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed) return;
        var message = args.WebMessageAsJson;
        if (message is ['"', ..])
        {
            var value = message.AsSpan(1);
            if (value.StartsWith(playerChannel, StringComparison.Ordinal)) ReadPlayer(document, args, message);
            else if (!IsPeek && value.StartsWith(sleepProbe, StringComparison.Ordinal)) SleepActivityChanged(frame, message);
            else if (!IsPeek && !VideoSeen && value.StartsWith("video-", StringComparison.Ordinal) &&
                message == $"\"video-{channel}\"") VideoSeen = true;
            else if (frame == null) InputMessage(args, message);
            return;
        }
        if (frame != null) return;
        if (message.Length > 8192 || !message.AsSpan().TrimStart().StartsWith("{") ||
            !Uri.TryCreate(args.Source, UriKind.Absolute, out var from)) return;
        // Reading Source crosses into WebView2. Check both origin and exact
        // document against one snapshot for this synchronous notification.
        var source = Source;
        if (!FormRelay.SameOrigin(from, source)) return;
        try
        {
            using var json = JsonDocument.Parse(message);
            var data = json.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("channel", out var check) ||
                check.ValueKind != JsonValueKind.String || check.GetString() != channel ||
                !data.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                !data.TryGetProperty("value", out var body) || body.ValueKind != JsonValueKind.String) return;
            var eventKind = kind.GetString();
            var value = body.GetString()!;
            if (eventKind == "pageHeight")
            {
                if (!IsPeek && from == source &&
                    int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var tenths) && tenths >= 10)
                    PageScreens = tenths / 10d;
                return;
            }
            if (eventKind == "readingRestored" && from == source)
            {
                // A history entry may have missed a preference change while cached.
                pinMode = null;
                UpdatePinMode();
                return;
            }
            if (eventKind == "readingProgress")
            {
                if (!IsPeek && app.Prefs.ShowsReading && from == source &&
                    int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var percent) && percent is >= 0 and <= 100)
                    SetReadingProgress(percent / 100d);
                return;
            }
            if (!IsPeek && eventKind == "picture")
            {
                owner.Players.Picture(Tab.Id, value == "entered");
                app.MediaKeysSettingChanged();
                owner.RefreshPlayers();
                return;
            }
            if (eventKind == "pointer")
            {
                pointerLocked = value == "held";
                if (!pointerLocked) return;
                ResetVideoPointer();
                var front = visible && owner.IsActive && !IsPeek && owner.Active == Tab;
                if (PointerLock.refusal(false, front, Gesture.Recent(PopupGesture.Now)) != null) ReleasePointer();
                else owner.Status("Press Esc to release the pointer.");
                return;
            }
            if (!visible) return;
            if (eventKind is "storeAdd" or "storeRemove" && OffersStoreInstall && ExtensionStore.ListingId(source, from) is { } id)
            {
                var storeOwner = owner;
                var revision = StoreLocationRevision;
                // Leave the WebView2 callback before opening a modal confirmation.
                _ = storeOwner.Dispatcher.BeginInvoke(() => _ = storeOwner.ChangeStoreExtension(this, id, revision, eventKind == "storeRemove"));
            }
            else if (from != source) return;
            else if (eventKind == "press" && PopupGestureRelay.Read(value) is { } press)
                Gesture.Record(PopupGesture.Origin(from), press.Kind, PopupGesture.Now, true,
                    press.Command, press.Shift, press.Mouse, press.Link);
            else if (eventKind is "peek" or "splitLink" or "followLink" or "controlLink" or "frontLink" or "pinLink" &&
                     Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" && link.UserInfo.Length == 0)
            {
                if (eventKind == "pinLink")
                {
                    if (!IsPeek && Tab.IsPin && Tab == owner.Active && Gesture.Recent(PopupGesture.Now) &&
                        Gesture.Link?.AbsoluteUri == link.AbsoluteUri)
                        pinLinkClick = (from, link, PopupGesture.Now);
                    return;
                }
                if ((eventKind == "peek" ? !app.Prefs.PeekLinks : IsPeek) || !Gesture.TakeLink(link, PopupGesture.Now)) return;
                if (BlocksWebDestination(link, from, "popup"))
                {
                    owner.RememberPopup(Tab, link);
                    return;
                }
                if (eventKind == "peek") owner.PeekLink(this, link);
                else if (eventKind is "splitLink" or "followLink") owner.FollowAltLink(Tab, link);
                else owner.FollowControlLink(Tab, link, eventKind == "frontLink");
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or COMException) { }
    }

    private bool CanLearnSiteSearch() => !disposed && !Tab.Private && !IsPeek && !owner.Transient && !app.IsExiting &&
        Profile == "Default" && app.Prefs.SearchesSites && app.Prefs.SaveHistory;

    private async Task LearnSiteSearch(Uri page, ulong navigation)
    {
        var library = app.Library(Profile);
        var learned = library.LearnedSearches;
        if (Core is not { } core || !SiteSearch.CanDiscover(page, learned)) return;
        siteDiscovery?.Cancel();
        using var request = new CancellationTokenSource();
        siteDiscovery = request;
        bool IsCurrent() => !request.IsCancellationRequested && CanLearnSiteSearch() &&
            navigation == currentNavigationId && learned == library.LearnedSearches;
        try
        {
            var json = await PageScripts.EvaluatePassive(core, """
                document.querySelector('link[rel~="search"][type="application/opensearchdescription+xml"][href]')?.href ?? null
                """, readValue: true);
            if (!IsCurrent() || json == null ||
                !Uri.TryCreate(JsonSerializer.Deserialize<string>(json), UriKind.Absolute, out var link)) return;
            var site = await SiteSearch.Discover(page, link, owner.SearchRequests(RuntimeProfile, IsCurrent), request.Token);
            if (site == null || !IsCurrent()) return;
            library.KeepSearch(site);
            app.Dirty();
        }
        catch (Exception error) when (error is JsonException or IOException or HttpRequestException or
            OperationCanceledException or UriFormatException) { }
        finally { if (siteDiscovery == request) siteDiscovery = null; }
    }

    internal async Task<string?> Execute(string code)
    {
        if (Core is not { } core) return null;
        try { return await core.ExecuteScriptAsync(code); }
        catch (Exception error) when (error is InvalidOperationException or COMException) { return null; }
    }

    internal bool TryWheelZoom(int delta, ModifierKeys modifiers, bool phased)
    {
        if (Core is null || BrowserWindow.WheelFactor(delta, modifiers, phased, app.Prefs.WheelZoom) is not { } factor)
            return false;
        ZoomBy(factor);
        return true;
    }

    internal void Back() { if (Core?.CanGoBack == true) Core.GoBack(); }
    internal void Forward() { if (Core?.CanGoForward == true) Core.GoForward(); }

    internal void RendererExited(DateTimeOffset now)
    {
        if (disposed) return;
        ResetPullRequestStatus();
        if (!rendererFailures.Another(now))
        {
            Fail("This page keeps stopping. Reload it to try again.");
            return;
        }
        var navigation = currentNavigationId;
        _ = owner.Dispatcher.BeginInvoke(() =>
        {
            if (disposed || rendererFailures.GaveUp || navigation != currentNavigationId) return;
            try { Core?.Reload(); }
            catch (Exception error) when (error is InvalidOperationException or COMException)
            {
                Fail("Search couldn't reload this page. Reload it to try again.");
            }
        });
    }

    internal async void Reload() => await ReloadForNavigation(false);

    internal async Task ReloadFromOrigin()
    {
        if (Core is not { } core) return;
        ResetLookup();
        await UpdateDocumentScript();
        if (!disposed) await core.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}");
    }

    internal BitmapSource? PreviewImage => disposed || Tab.Private ? null : lastPreview ?? sleepingPreview?.Read();

    // A hidden or suspended composition controller may wait indefinitely for its next frame.
    // Copy the current composition surface while it is still attached to the visible pane.
    internal BitmapSource? RememberPreview(bool overview = false)
    {
        if (!overview && !app.Prefs.Previews(Tab, fromFolder: Tab.GroupId.HasValue)) return null;
        var preview = CaptureVisiblePreview(520);
        if (preview != null && (IsPeek || HasPagePixels(preview)))
        {
            lastPreview = preview;
            // A capture started for the older frame can no longer publish
            // (Capture checks previous). A new request must not join it.
            browserCapture = null;
            return preview;
        }
        // A composition surface can briefly be blank during a tab change. Keep the
        // last frame for this document until the browser has a replacement.
        if (!IsPeek) _ = CaptureBrowserPreview();
        return null;
    }

    private static bool HasPagePixels(BitmapSource frame)
    {
        // The WPF copy is Pbgra32. Sample a few scan lines without copying the entire bitmap.
        var pixels = new int[frame.PixelWidth];
        int? first = null;
        for (var i = 1; i <= 3; i++)
        {
            var line = new Int32Rect(0, frame.PixelHeight * i / 4, frame.PixelWidth, 1);
            frame.CopyPixels(line, pixels, pixels.Length * sizeof(int), 0);
            first ??= pixels[0];
            if (pixels.AsSpan().ContainsAnyExcept(first.Value)) return true;
        }
        return false;
    }

    internal Task CaptureBrowserPreview()
    {
        if (disposed || Tab.Private || !visible || !View.IsVisible || Loading || currentNavigationId == 0 ||
            Core is not { IsSuspended: false } core) return Task.CompletedTask;
        if (browserCapture is { IsCompleted: false }) return browserCapture;
        return browserCapture = Capture(core, currentNavigationId, Source, IsPeek, lastPreview);
    }

    internal async Task<BitmapSource?> PrepareSwitcherPreview(bool refresh = false)
    {
        if (disposed || Tab.Private || !visible || Loading || Core is not { IsSuspended: false } core) return null;
        if (app.Prefs.Previews(Tab, fromFolder: Tab.GroupId.HasValue))
        {
            if (refresh || PreviewImage == null) await CaptureBrowserPreview();
            return PreviewImage;
        }
        try { return await ReadPreview(core, 180); }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or
            NotSupportedException or ArgumentException) { return null; }
    }

    private async Task Capture(CoreWebView2 core, ulong navigation, Uri? source, bool peek, BitmapSource? previous)
    {
        try
        {
            var image = await ReadPreview(core, 520);
            if (disposed || IsPeek != peek || Tab.Private || currentNavigationId != navigation || Source != source ||
                !ReferenceEquals(previous, lastPreview) || image == null) return;
            lastPreview = image;
            if (Tab.Suspended) _ = ParkPreview();
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or IOException or
            NotSupportedException or ArgumentException) { }
    }

    // BitmapImage keeps its StreamSource even with OnLoad. MemoryStream.Dispose
    // alone leaves the full-resolution buffer reachable from each thumbnail.
    private sealed class PreviewStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing && CanWrite)
            {
                SetLength(0);
                Capacity = 0;
            }
            base.Dispose(disposing);
        }
    }

    private static async Task<BitmapImage?> ReadPreview(CoreWebView2 core, int width)
    {
        // These are downscaled switcher and hover thumbnails. Keep lossless
        // captures for user screenshots and avoid full-size PNG encoding here.
        using var buffer = new PreviewStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, buffer);
        if (buffer.Length == 0) return null;
        // The controller needs the UI thread, but decoding does not.
        // OnLoad finishes reading pixels before the buffer is released.
        return await Task.Run(() => DecodePreview(buffer, width));
    }

    private static BitmapImage DecodePreview(Stream buffer, int width)
    {
        buffer.Position = 0;
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = buffer;
        image.DecodePixelWidth = width;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private BitmapSource? CaptureVisiblePreview(int maxSide)
    {
        if (disposed || Tab.Private || !visible || Loading || Core is not { IsSuspended: false } ||
            control.ActualWidth < 1 || control.ActualHeight < 1) return null;
        try
        {
            var width = Math.Min(maxSide, (int)control.ActualWidth);
            var height = Math.Clamp((int)(width * control.ActualHeight / control.ActualWidth), 1, maxSide);
            var brush = new VisualBrush(control) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Top };
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
                context.DrawRectangle(brush, null, new Rect(0, 0, width, height));
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            image.Render(drawing);
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException or ArgumentException) { return null; }
    }

    internal async Task Screenshot(string file)
    {
        if (Core is not { } core) return;
        await using var target = File.Create(file);
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, target);
    }

    private async Task UpdateIcon()
    {
        if (!app.Prefs.SiteIcons || Core is not { } core || liveIconPage != null && liveIconPage != IconPage) return;
        var revision = ++iconRevision;
        var generation = app.TileIcons.Generation(Profile);
        try
        {
            using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
            if (disposed || revision != iconRevision || !app.Prefs.SiteIcons || stream == null) return;
            // WPF exposes a temporary 1×1 image when decoding a non-seekable stream.
            // Publish the full favicon so its contrast and colour field are measured once from real pixels.
            using var png = new MemoryStream();
            await stream.CopyToAsync(png);
            if (disposed || revision != iconRevision || !app.Prefs.SiteIcons || png.Length == 0) return;
            png.Position = 0;
            Favicon = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            if (!Tab.Private && !IsPeek && generation == app.TileIcons.Generation(Profile))
                owner.CacheHomeIcon(this);
            owner.PageChanged(this);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or
            NotSupportedException or FormatException or COMException) { }
    }

    private void ShowTrouble(string message)
    {
        notice.Show(message, navigationSite ?? Source, () =>
        {
            if (disposed) return;
            ResetLookup();
            if (Core == null && initialization?.IsCompleted == true) initialization = null;
            Reload();
        }, Core?.CanGoBack == true ? Back : null);
    }

    private void Fail(string message)
    {
        ResetPullRequestStatus();
        app.BackgroundLoads.Finish(this);
        Loading = false;
        SetDocumentLoad(null);
        ShowTrouble(message);
        owner.PageChanged(this);
    }

    public void Dispose() => Dispose(retainController: false);

    // Tear down the tab immediately. The controller stays alive briefly to
    // finish a bounded cookie read when this was the profile's last page.
    internal void DisposeForSignInCapture() => Dispose(retainController: true);

    internal void CloseRetainedSignInController() => control.Dispose();

    private void Dispose(bool retainController)
    {
        ResetVideoPointer();
        if (disposed) return;
        if (!retainController && !app.IsExiting && Core is { } retiring) ProcessHealth.Watch(retiring);
        app.BackgroundLoads.Finish(this);
        CancelLookupWait();
        Uncover();
        CancelPageDialog();
        DismissLoginOffer();
        CancelCheckoutCapture();
        owner.ForgetFullScreen(this);
        owner.ForgetSwitcherPreview(this);
        ResetReader();
        DiscardTranslation();
        ReleaseWebInspector();
        DetachSwipe();
        ResetWebMIDI();
        DetachPullRequestStatus();
        if (downloadDropTarget != null) AcceptFileDrop(false);
        ResetAuthentication(false);
        disposed = true;
        startingPage?.Cancel();
        // NavigationCompleted is ignored after disposal, even if a pin keeps its row.
        Loading = false;
        SetDocumentLoad(null);
        siteDiscovery?.Cancel();
        ClearLinkDestination();
        StopWheelGlide();
        if (!IsPeek)
        {
            Tab.SoundChanged -= PlayerSoundChanged;
            ForgetPlayer();
            mediaFrames.Clear();
        }
        owner.FinishStartup(View);
        CancelPermission();
        Tab.PlayingAudio = false;
        captureSources.Clear();
        Tab.Capture = CaptureDevices.None;
        ReleaseSleepingPreview();
        owner.ForgetSwitcherPreview(this);
        lastPreview = null;
        if (!retainController) control.Dispose();
    }
}
