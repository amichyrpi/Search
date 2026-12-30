using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // WPF resolves Keyboard.Modifiers from the thread's input state even for
    // synthetic routed events. Scope it to the synchronous test dispatch only.
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetKeyboardState([Out] byte[] keys);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetKeyboardState(byte[] keys);

    private static void PlainInput(Action dispatch)
    {
        if (Keyboard.Modifiers == ModifierKeys.None) { dispatch(); return; }
        var state = new byte[256];
        if (!GetKeyboardState(state)) throw new System.ComponentModel.Win32Exception();
        var plain = (byte[])state.Clone();
        foreach (var key in new[] { Key.LeftShift, Key.RightShift, Key.LeftCtrl, Key.RightCtrl,
            Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin })
            plain[KeyInterop.VirtualKeyFromKey(key)] = 0;
        plain[0x10] = plain[0x11] = plain[0x12] = 0; // VK_SHIFT, VK_CONTROL, VK_MENU
        if (!SetKeyboardState(plain)) throw new System.ComponentModel.Win32Exception();
        try { dispatch(); }
        finally
        {
            if (!SetKeyboardState(state)) throw new System.ComponentModel.Win32Exception();
        }
    }

    internal static async Task Run(App app)
    {
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_HISTORY_QUIT") == "1")
        {
            var folder = new DirectoryInfo(app.DataPath);
            Check(app.IsTest && folder.Root.Name.Length == 3 && !folder.Root.Name.Equals(@"C:\", StringComparison.OrdinalIgnoreCase) &&
                !folder.EnumerateFiles("*.json").Any(), "History quit requires a fresh disposable profile off C:.");
            for (DirectoryInfo? directory = folder; directory != null; directory = directory.Parent)
                Check(!directory.Attributes.HasFlag(FileAttributes.ReparsePoint), "History quit requires a nonredirected profile.");

            await CheckStartupLibrary(Path.Combine(folder.FullName, "startup-fixture"));
            const string address = "https://history-quit.example/";
            const string title = "Last page";
            app.Prefs.Welcomed = true;
            app.Library("Default").Record(new Tab { Url = address, Title = title });
            app.Exit += (_, args) =>
            {
                var store = new Store(app.DataPath);
                var reopened = store.Read("library-Default", () => new Library());
                reopened.LoadHistory();
                var visits = History.Everything(reopened.History).ToArray();
                var saved = visits is [{ Url: address, Title: title }];
                args.ApplicationExitCode = saved ? 0 : 1;
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), saved
                    ? "PASS graceful Search exit writes the immediately preceding history visit."
                    : "FAIL the history visit was missing or incorrect after Search exited.");
            };
            app.SaveInSmokeTest = true;
            app.ExitSearch();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_GLASS_SHADER") == "1")
        {
            await CheckGlassRefraction();
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS panel materials and liquid tab refraction.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_BOOKMARK_DRAG") is { Length: > 0 } desktop)
        {
            using var bookmarks = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await ExerciseNativeBookmarkDrag(app, desktop, bookmarks.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                "PASS native Win32 bookmark drag reorder, move into a folder, and Escape cancellation.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_BOOKMARKS") == "1")
        {
            using var bookmarks = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await ExerciseBookmarkTransfer(app, bookmarks.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                "PASS native certificate viewer, bookmark file dialogs, profile export, replacement and recovery, and routed bookmark drags.");
            app.Shutdown();
            return;
        }
        if (ShieldOnly)
        {
            using var shieldTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            app.Prefs.Welcomed = true;
            await ExerciseShieldSettings(app, shieldTimeout.Token);
            await ExerciseMediaShield(app, shieldTimeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                $"PASS Shield settings, media rules and player handling in WebView2 {app.Runtime.BrowserVersionString}.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_AGENTS") == "1")
        {
            app.Prefs.Welcomed = true;
            using var agentTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            app.OpenWindow(show: false);
            await ExerciseAgentBanner(app, agentTimeout.Token);
            await ExerciseAgentBridge(app, agentTimeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                "PASS agent approval banner and local bridge.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DNS_RETRY") == "1")
        {
            app.Prefs.Welcomed = true;
            using var dnsTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await ExerciseDNSRetry(app, dnsTimeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS WebView2 DNS retry, visibility and cancellation.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DATA_PAGES") == "1")
        {
            app.Prefs.Welcomed = true;
            using var dataTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await ExerciseDataPages(app, dataTimeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                $"PASS data pages in WebView2 {app.Runtime.BrowserVersionString}.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_CONSUMER_PRIVACY") == "1")
        {
            app.Prefs.Welcomed = true;
            await ExerciseConsumerPrivacy(app, CancellationToken.None);
            using var providerTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await SearchRequestsFixture.Run(app.OpenWindow(new WindowSession(), show: false),
                Path.Combine(app.DataPath, "search-request-fixture"), providerTimeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                $"PASS consumer privacy and isolated provider requests in WebView2 {app.Runtime.BrowserVersionString}.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_EXTENSION_STORE") == "1")
        {
            using var store = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            app.Prefs.Welcomed = true;
            await ExerciseExtensionStore(app, store.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                $"PASS offline Chrome Web Store search focus and listing actions in WebView2 {app.Runtime.BrowserVersionString}.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DOWNLOADS") == "1")
        {
            using var downloads = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            app.Prefs.Welcomed = true;
            app.Prefs.DownloadFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "downloads")).FullName;
            await ExerciseScreenshotWatcher(app, downloads.Token);
            await ExerciseDownloadParity(app, downloads.Token);
            await ExerciseDownloadLifecycle(app, downloads.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                "PASS screenshot Settings and watcher, download marking and replacement, native file drops, and WebView2 transfer lifecycle.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DESKTOP_UPDATE") == "1")
        {
            await ExerciseUpdater();
            await ExerciseDesktopUpdate(app);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                "PASS desktop update activation, interrupted switch, startup rollback, manual retry and changed payload rejection.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PASSWORD_PROOF") == "1")
        {
            using var proof = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            app.Prefs.Welcomed = true;
            await ExercisePasswordProof(app, proof.Token);
            var mode = Environment.GetEnvironmentVariable("SEARCH_SMOKE_LIVE_HELLO") == "1" ? "Windows Hello" : "fixture proof";
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), $"PASS saved login checks with {mode}.");
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_NATIVE_PASSWORD_SAVE") == "1")
        {
            using var timeoutSave = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            app.Prefs.Welcomed = true;
            try
            {
                await ExerciseNativePasswordSave(app, timeoutSave.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS WebView2 native save and autofill of the synthetic login on a fresh page.");
            }
            finally { timeoutSave.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_STRONG_PASSWORDS") == "1")
        {
            using var strongPasswords = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            app.Prefs.Welcomed = true;
            try
            {
                await ExerciseStrongPasswords(app, strongPasswords.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS generated-password signup submission and disposable saved-login fixture round trip.");
            }
            finally { strongPasswords.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_CONTACT_FILL") == "1")
        {
            using var cardFill = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseContactFill(app, cardFill.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS controlled secure checkout address and saved-card chooser/fill coverage.");
            }
            finally { cardFill.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_CARD_SAVE") == "1")
        {
            using var cardSave = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseCardSave(app, cardSave.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS secure checkout card offer, explicit consent, proof, and disabled setting.");
            }
            finally { cardSave.Cancel(); app.Shutdown(); }
            return;
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // Whole-suite budget, independent of per-scenario timeouts. Cold WebView2
        // launches for the isolated profile and extension tests can take several minutes.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var baseUrl = $"http://127.0.0.1:{port}";
        var recovery = Environment.GetEnvironmentVariable("SEARCH_SMOKE_BROWSER_RECOVERY") == "1"
            ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var addressHistoryAndCard = Environment.GetEnvironmentVariable("SEARCH_SMOKE_ADDRESS_HISTORY_AND_CARD") == "1";
        var authenticationOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_AUTHENTICATION") == "1";
        var checkSiteCard = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SITE_CARD") == "1";
        if (checkSiteCard || addressHistoryAndCard || authenticationOnly) app.Prefs.Welcomed = true;
        var server = Serve(listener, timeout.Token, recovery, addressHistoryAndCard);
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_POPUP_POLICY") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseUserScripts(app, baseUrl, timeout.Token);
                await ExerciseWebsitePopups(app, baseUrl, timeout.Token);
                await ExercisePopupGestures(app, baseUrl, timeout.Token);
                var graphics = app.OpenWindow(new WindowSession());
                var page = graphics.GetPage(graphics.OpenTab(baseUrl + "/graphics"));
                await WaitFor(page, "/graphics", timeout.Token);
                var renderer = await page.Execute("""
                    (() => {
                      const gl = document.createElement('canvas').getContext('webgl');
                      const info = gl?.getExtension('WEBGL_debug_renderer_info');
                      return info ? gl.getParameter(info.UNMASKED_RENDERER_WEBGL) : 'unavailable';
                    })()
                    """).WaitAsync(timeout.Token);
                var gpu = app.Runtime.GetProcessInfos().Any(info => info.Kind == CoreWebView2ProcessKind.Gpu);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    $"PASS user script isolation, popup policy and click handling. WebView2 GPU process: {gpu}. WebGL renderer: {renderer}.");
                graphics.CloseRequested();
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_LIBRARY") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                app.Prefs.DownloadFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "downloads")).FullName;
                app.OpenWindow(show: false);
                await ExerciseHistoryVisuals(app, baseUrl, timeout.Token);
                await ExerciseDownloadsVisuals(app, timeout.Token);
                await ExerciseBookmarksVisuals(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS History, Downloads and Bookmarks layouts.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_BOOKMARK_REUSE") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseBookmarkRedirect(app, baseUrl, timeout.Token);
                await ExerciseSideBookmarks(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS sidebar bookmark reuse after redirect, suspension and session restore.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_TRANSLATE") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                await ExerciseTranslate(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS page translation, restoration and automatic language settings.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SWIPE") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                await ExerciseGestureSettings(app, timeout.Token);
                await ExerciseSwipe(app, baseUrl, timeout.Token);
                var hardware = SwipeHaptics.HasDevice() ? "present" : "unavailable";
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    $"PASS swipe Settings and gesture feedback requests. Windows haptic device: {hardware}.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }

        var checkTransition = Environment.GetEnvironmentVariable("SEARCH_SMOKE_FULLSCREEN_TRANSITION") == "1";
        var checkReload = Environment.GetEnvironmentVariable("SEARCH_SMOKE_HUNG_RELOAD") == "1";
        var checkApps = Environment.GetEnvironmentVariable("SEARCH_SMOKE_APP_SITES") == "1";
        var checkTyping = Environment.GetEnvironmentVariable("SEARCH_SMOKE_TYPING") == "1";
        var checkExtensions = Environment.GetEnvironmentVariable("SEARCH_SMOKE_EXTENSION_UPDATE") == "1";
        var checkOwnMouse = Environment.GetEnvironmentVariable("SEARCH_SMOKE_OWN_PAGE_MOUSE") == "1";
        var checkCorpus = Environment.GetEnvironmentVariable("SEARCH_SMOKE_FIELD_CORPUS") == "1";
        var checkPicture = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PICTURE_MENU") == "1";
        var checkArchive = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PAGE_SAVE") == "1";
        var checkRemoval = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PROFILE_REMOVAL") == "1";
        var checkHomeFocus = Environment.GetEnvironmentVariable("SEARCH_SMOKE_HOME_FOCUS") == "1";
        var checkContact = Environment.GetEnvironmentVariable("SEARCH_SMOKE_CONTACT_ADDRESS") == "1";
        var checkCards = Environment.GetEnvironmentVariable("SEARCH_SMOKE_CARDS_FILL") == "1";
        var checkQuestions = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PAGE_QUESTIONS") == "1";
        var checkLocalPlan = Environment.GetEnvironmentVariable("SEARCH_SMOKE_LOCAL_AUTOMATION") == "1";
        var checkSettings = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SETTINGS") == "1";
        var checkTrouble = Environment.GetEnvironmentVariable("SEARCH_SMOKE_TROUBLE") == "1";
        var checkWash = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SPACE_WASH") == "1";
        var checkData = Environment.GetEnvironmentVariable("SEARCH_SMOKE_DATA_FILES") == "1";
        var checkPrinting = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PRINT") == "1";
        var checkZoom = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SMART_ZOOM") == "1";
        var checkHints = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SHORTCUT_HINTS") == "1";
        if (checkZoom || checkHints || checkPrinting || checkData || checkWash || checkTrouble || checkSettings || checkLocalPlan || checkQuestions || checkContact || checkRemoval || checkHomeFocus || checkTransition || checkReload || checkApps || checkTyping || checkExtensions || checkCards || checkOwnMouse || checkCorpus || checkPicture || checkArchive)
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                app.OpenWindow(show: false);
                var checks = new List<string>();
                if (checkWash)
                {
                    await ExerciseSpaceLookPreview(app, timeout.Token);
                    checks.Add("space colour preview and glide");
                }
                if (checkZoom)
                {
                    await ExerciseSmartZoom(app, baseUrl, timeout.Token);
                    checks.Add("smart zoom");
                }
                if (checkHints)
                {
                    await ExerciseShortcutHints(app, timeout.Token);
                    await ExerciseSpaceButtonDrag(app, timeout.Token);
                    checks.Add("space and tab shortcut hints and dragging on both sides");
                }
                if (checkPrinting)
                {
                    await ExercisePrinting(app, baseUrl, timeout.Token);
                    checks.Add("print origin, cancellation, and PDF output");
                }
                if (checkData)
                {
                    await ExerciseDataFiles(app, timeout.Token);
                    checks.Add("clearing browsing data, file chooser and local file loading");
                }
                if (checkTrouble)
                {
                    await ExerciseCutShort(app, baseUrl, timeout.Token);
                    checks.Add("interrupted pages, refused connections, retry and back");
                }
                if (checkSettings)
                {
                    timeout.CancelAfter(TimeSpan.FromMinutes(4));
                    await ExerciseSettingsSwitcher(app, timeout.Token);
                    await ExerciseSettingsScroll(app, timeout.Token);
                    ExerciseSettingsFindTiming();
                    ExerciseSymbols();
                    await ExerciseSettingsIndex(app, timeout.Token);
                    await ExerciseSettingsParity(app, timeout.Token);
                    await ExerciseWindowsDefaultStatus(app, timeout.Token);
                    await ExerciseLiveWebmail(app, timeout.Token);
                    await ExerciseDeveloperToolsSetting(app, baseUrl, timeout.Token);
                    await ExerciseFrameRate(app, baseUrl, timeout.Token);
                    await ExerciseThemesPage(app, timeout.Token);
                    await ExerciseHomeTiles(app, baseUrl, timeout.Token);
                    await ExerciseUpdater();
                    await ExerciseUpdateNotice(app, timeout.Token);
                    await ExerciseWhatsNew(app, baseUrl, timeout.Token);
                    checks.Add("settings search, layout, controls, themes, Home, updates and About");
                }
                if (checkLocalPlan)
                {
                    await ExerciseLocalAutomation(app, timeout.Token);
                    checks.Add("local automation");
                }
                if (checkQuestions)
                {
                    await ExercisePageQuestions(app, baseUrl, timeout.Token);
                    checks.Add("page permissions");
                }
                if (checkContact)
                {
                    await ExerciseSavedAddressRows(app, timeout.Token);
                    checks.Add("saved address rows");
                }
                if (checkRemoval)
                {
                    await ExerciseProfileRemoval(app, baseUrl, timeout.Token);
                    checks.Add("profile deletion and recovery cleanup");
                }
                if (checkHomeFocus)
                {
                    await ExerciseHomeFocus(app, baseUrl, timeout.Token);
                    checks.Add("New Tab and address field focus");
                }
                if (checkTransition)
                {
                    await ExerciseFullScreenTransition(app, baseUrl, timeout.Token);
                    checks.Add("fullscreen transitions");
                }
                if (checkReload)
                {
                    await ExerciseHungPageReload(app, baseUrl, timeout.Token);
                    checks.Add("responsive and stuck page reloads");
                }
                if (checkOwnMouse)
                {
                    await ExerciseOwnPageMouseButtons(app, timeout.Token);
                    checks.Add("internal page mouse navigation");
                }
                if (checkCorpus)
                {
                    await ExerciseFormFieldCorpus(app, timeout.Token);
                    await ExercisePasswordProof(app, timeout.Token);
                    checks.Add("form field corpus");
                }
                if (checkPicture)
                {
                    await ExercisePictureMenu(app, baseUrl, timeout.Token);
                    await ExerciseImageBackdrop(app, baseUrl, timeout.Token);
                    await ExercisePageRoom(app, baseUrl, timeout.Token);
                    checks.Add("link and image menu actions and image backgrounds");
                }
                if (checkArchive)
                {
                    await ExercisePageSave(app, baseUrl, timeout.Token);
                    await ExercisePdfExport(app, baseUrl, timeout.Token);
                    checks.Add("save and reopen a web archive");
                }
                if (checkCards)
                {
                    await ExerciseSignInSettings(app, timeout.Token);
                    await ExerciseSavedAddresses(app, timeout.Token);
                    await ExerciseContactFill(app, timeout.Token);
                    checks.Add("checkout and contact fields");
                }
                if (checkTyping)
                {
                    await ExerciseWebTyping(app, baseUrl, timeout.Token);
                    checks.Add("typing preferences");
                }
                if (checkExtensions)
                {
                    await ExerciseExtensionUpdates(app, timeout.Token);
                    await ExerciseExtensionSiteAccess(app, baseUrl, timeout.Token);
                    checks.Add("extension updates and site access");
                }
                if (checkApps)
                {
                    await ExerciseAppSites(app, timeout.Token);
                    checks.Add("app site permissions");
                }
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS " + string.Join(", ", checks) + ".");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SESSION_COOKIES") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseTracking(app, app.OpenWindow(), baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS profile isolation and session cookie saves.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_NAVIGATION_SCROLL") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                var probe = app.OpenWindow(new WindowSession { Width = 1040, Height = 730 });
                Check(app.Portal == null, "A fresh window does not initialize disabled Wi-Fi sign-in detection.");
                CaptivePortalWindowsTests.Run();
                var page = probe.GetPage(probe.OpenTab(baseUrl + "/nav-probe"));
                await WaitFor(page, "/nav-probe", timeout.Token);
                await ExercisePlainNavigation(page, baseUrl, timeout.Token);
                await ExerciseScrollbars(app, baseUrl, timeout.Token);
                await ExercisePageInput(probe, baseUrl, timeout.Token);
                await ExerciseChromeScrollbars(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS loopback navigation, scrollbars and mouse input.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SHORTCUT_NAVIGATION") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                await ExerciseShortcutNavigation(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS shortcut navigation.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PASSKEYS") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                await ExercisePasskeyBehavior(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS passkey behavior.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_HIDDEN_LIFECYCLE") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                await ExerciseHiddenLifecycle(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS hidden window lifecycle.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_WINDOW_CARRY") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseWindowCarry(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS saved window carry through quiet startup.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PIN_DOUBLE") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExercisePinDoubleRouting(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS routed pin double-click.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SIDE_PANEL_TOOLBAR") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseWebPanel(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS website side panel and its address toolbar.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_EXTENSION_DOWNLOAD_PRIVACY") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseExtensionDownloadPrivacy(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS native extension download profile isolation.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PANEL_LIFECYCLE") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                await ExercisePanelLifecycle(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS side panel lifecycle.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_COMMANDS") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                // Closing the last window creates a session instead of a recently closed window.
                app.OpenWindow(show: false);
                await ExerciseTabCommands(app, baseUrl, timeout.Token);
                await ExerciseTabCloseParity(app, baseUrl, timeout.Token);
                await ExerciseNavigationReload(app, baseUrl, timeout.Token);
                await ExerciseColumnMenu(app, baseUrl, timeout.Token);
                await ExerciseBookmarkNativeMenu(app, baseUrl, timeout.Token);
                await ExerciseOpenedBehind(app, baseUrl, timeout.Token);
                await ExerciseTabWheel(app, timeout.Token);
                await ExerciseHistoryRefresh(app, baseUrl, timeout.Token);
                await ExerciseHomeTiles(app, baseUrl, timeout.Token);
                await ExercisePullRequestStatus(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS pin shortcuts, grouped close and undo, selected reloads, column and native page menus, Home tiles and pull request badges.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        var passwordSaving = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PASSWORD_SAVING");
        if (passwordSaving is "fresh" or "disabled")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                await ExercisePasswordSaving(app, baseUrl, enabledAtStartup: passwordSaving == "fresh", timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    $"PASS password saving ({passwordSaving}) at startup and after Settings changes, across regular and private WebView2 profiles.");
            }
            finally { timeout.Cancel(); }
            app.Shutdown();
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_GLASS") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                ExerciseCardEdge();
                await ExerciseTabBar(app, timeout.Token);
                await ExerciseGlassSettings(app, timeout.Token);
                await ExerciseOpenedIconPills(app, baseUrl, timeout.Token);
                await ExerciseGlass(app, baseUrl, timeout.Token);
                await ExerciseWindowCorners(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS glass, theme changes, WebView2 transparency, custom caption hit testing and window frame restoration.");
            }
            finally
            {
                await timeout.CancelAsync();
                try { await server; }
                catch (OperationCanceledException) { }
            }
            app.Shutdown();
            return;
        }
        var findCaptureOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_FIND_CAPTURE") == "1";
        var pageFindOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PAGE_FIND") == "1";
        var captureOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_CAPTURE") == "1";
        if (findCaptureOnly || pageFindOnly || captureOnly)
        {
            app.Prefs.Welcomed = true;
            if (findCaptureOnly || captureOnly)
                app.Prefs.DownloadFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "downloads")).FullName;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DEVTOOLS_EXTENSIONS") == "1")
        {
            try
            {
                await ExerciseInspectorExtensions(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS extension DevTools panels.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DEVTOOLS_NETWORK") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseDeveloperNetwork(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS Developer Tools Network.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DEVTOOLS_UI") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseInspectorAppearance(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS inspector theme, element details, narrow layout, filters and settings.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DEVTOOLS") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseDeveloperSources(app, baseUrl, timeout.Token);
                await ExerciseInspectorExtensions(app, baseUrl, timeout.Token);
                await ExerciseDeveloperMode(app, baseUrl, timeout.Token);
                await ExerciseWebInspector(app, baseUrl, timeout.Token);
                await ExerciseDeveloperLite(app, baseUrl, timeout.Token);
                await ExerciseDeveloperNetwork(app, timeout.Token);
                await ExerciseRecorder(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS Developer Tools Settings, menus, dock shortcuts, Developer Mode, Elements, Console, Sources, Network, device emulation, Lighthouse and Recorder.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_FOLDER_SYNC") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                app.OpenWindow(show: false);
                await ExerciseFolderSync(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS profile folder sync.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_IMPORT") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                app.OpenWindow(show: false);
                ExerciseWelcomeImportFixtures();
                ExerciseBrowserImportFixtures();
                ExerciseChromiumSessionImport();
                await ExerciseBrowserImportSettings(app, timeout.Token);
                await ExerciseSavedPasswords(app, timeout.Token);
                await ExerciseArcImport(app, timeout.Token);
                await ExerciseZenImport(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS Welcome and Settings imports.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_LAYOUT_PARITY") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                await ExerciseMotionSettings(app, timeout.Token);
                await ExerciseBlankReturn(app, baseUrl, timeout.Token);
                await ExerciseTabRename(app, baseUrl, timeout.Token);
                await ExerciseSpaceButtons(app, timeout.Token);
                await ExerciseSidebarVisuals(app, timeout.Token);
                await ExerciseColumnDrag(app, timeout.Token);
                await ExerciseTabBarCross(app, timeout.Token);
                await ExerciseFolderHeadings(app, timeout.Token);
                await ExerciseSideDividers(app, timeout.Token);
                await ExerciseBookmarksVisuals(app, baseUrl, timeout.Token);
                await ExerciseFoldedColumn(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS Home Escape, space creation, sidebar, drag, close buttons, folders and folded column.");
            }
            finally { timeout.Cancel(); app.Shutdown(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SPACE_MOVES") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                await ExerciseSpaceMoves(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS tab and split moves, live WebView reuse, separate sign-ins, session restore data, and site routing across profiles.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_SCROLL_MEDIA") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseScrollMediaSettings(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS page-edge bounce, scroll-to-picture-in-picture and expandable sidebar playback controls.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PLAYER") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseTrayAbout(app, timeout.Token);
                await ExercisePlayerRows(app, baseUrl, timeout.Token);
                await ExerciseOneWindow(app, baseUrl, timeout.Token);
                await ExerciseVideoKeys(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS tray About Search, Spotify web and desktop rows, single window and media keys.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_FLOAT") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                await ExerciseFloatingVideo(app, baseUrl, timeout.Token);
                await ExerciseFloatControls(app, baseUrl, timeout.Token);
                await ExerciseNativePiP(app, baseUrl, timeout.Token);
                await ExerciseMeetMiniWindow(app, baseUrl, timeout.Token);
                await ExerciseYouTubeFloatingSetting(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS floating video, controls, the Meet mini window and the Skip Ad setting.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_PROXY") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                app.OpenWindow(show: false);
                await ExerciseProxy(timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS proxy settings and routing.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_LITTLE") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                var host = app.OpenWindow(new WindowSession());
                await ExerciseLittleWindows(host, app, baseUrl, timeout.Token);
                await ExerciseLittleWindowInteractions(host, app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS Little windows and interactions.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_DUSK") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                var host = app.OpenWindow(new WindowSession());
                await ExercisePageDialogs(app, baseUrl, timeout.Token);
                await ExerciseDusk(app, baseUrl, timeout.Token);
                await ExerciseTabEditAside(host, app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS Dusk, peek, editor overrides and tab address edits.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_READING") == "1")
        {
            try
            {
                app.Prefs.Welcomed = true;
                var host = app.OpenWindow(new WindowSession());
                await ExerciseFaviconMemory(app, baseUrl, timeout.Token);
                await ExerciseTabReadingProgress(app, baseUrl, timeout.Token);
                await ExerciseSwitcherVisuals(host, app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS live and private favicons, reading preference, document length, tab switcher and little windows.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_SLEEP") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                app.Prefs.Welcomed = true;
                app.Prefs.DownloadFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "downloads")).FullName;
                await ExerciseTabSleep(app, baseUrl, timeout.Token);
                await ExerciseSleepActivity(app, baseUrl, timeout.Token);
                await ExercisePinSleepAppearance(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS WebView2 tab suspension, wake, parked pins, tray hide and inactive-tab closure.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        var profileExtensionsPhase = Environment.GetEnvironmentVariable("SEARCH_SMOKE_PROFILE_EXTENSIONS");
        if (profileExtensionsPhase is "shared" or "separate" or "restored")
        {
            try
            {
                await ExerciseProfileExtensions(app, baseUrl, timeout.Token, profileExtensionsPhase);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), $"PASS profile extensions ({profileExtensionsPhase}).\n");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_ADDRESS_COMMANDS") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                ExerciseAddressPasteMenu();
                await ExerciseStartTabPaste(app, baseUrl, timeout.Token);
                await ExerciseAddressCommands(app, baseUrl, timeout.Token);
                await ExerciseTabHistory(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS address aliases, live menu gates, tab history commands and routed Back/Forward holds.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        if (Environment.GetEnvironmentVariable("SEARCH_SMOKE_EXTENSION_UI") == "1")
        {
            try
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                app.Prefs.Welcomed = true;
                var extensionWindow = app.OpenWindow();
                var tab = extensionWindow.OpenTab(baseUrl + "/extensions");
                await WaitFor(extensionWindow.GetPage(tab), "/extensions", timeout.Token);
                var profile = await extensionWindow.BrowserProfile().WaitAsync(timeout.Token);
                Check(profile != null, "The extension window has a regular WebView2 profile.");
                await ExerciseExtensionPopup(app, extensionWindow, profile!, timeout.Token);
                await ExerciseFullScreenHelm(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS native WebView2 extension controls, address pins, popup sizing, and header and footer placement.");
                app.Shutdown();
            }
            finally { timeout.Cancel(); }
            return;
        }
        var tabDragOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG") == "1";
        var splitOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SPLIT_VIEW") == "1";
        var tabDragCompleted = false;
        var findSmokeCompleted = false;
        var window = app.OpenWindow(show: !tabDragOnly && !splitOnly);
        var hoverOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_HOVER_POINTER") == "1";
        var styleOnly = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SITE_STYLES") == "1";
        try
        {
            if (authenticationOnly)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                await ExerciseAuthentication(app, window, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS authentication.");
                return;
            }
            if (checkSiteCard)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                await ExerciseSiteCardPlacement(window, app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS live site card placement and tab menus.");
                return;
            }
            if (addressHistoryAndCard)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                ExerciseArcAddressPillLabel();
                await ExerciseTypedAddressHistory(window, baseUrl, timeout.Token);
                await ExerciseSiteCardPlacement(window, app, baseUrl, timeout.Token);
                await ExerciseSearchMenus(window, timeout.Token);
                await ExerciseCaptureChoices(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS site permissions, connection details, Arc address truncation, live WebView2 typed history, and site card placement in the top strip, page toolbar and sidebar.");
                return;
            }
            if (pageFindOnly)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                await ExercisePageFindHarness(window, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    $"PASS HTML Find in WPF with WebView2 {app.Runtime.BrowserVersionString}.");
                findSmokeCompleted = true;
                return;
            }
            if (findCaptureOnly || captureOnly)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                if (!captureOnly)
                {
                    await ExerciseFind(window, baseUrl, timeout.Token);
                    await ExerciseFindBar(window, baseUrl, timeout.Token);
                    await ExerciseFindFallback(window, baseUrl, timeout.Token);
                    await ExercisePageFindHarness(window, baseUrl, timeout.Token);
                }
                // Opt in from a desktop with an empty system clipboard.
                var clipboard = Environment.GetEnvironmentVariable("SEARCH_SMOKE_SYSTEM_CLIPBOARD") == "1";
                await ExercisePageCapture(app, baseUrl, timeout.Token, checkSystemClipboard: clipboard);
                if (clipboard) await ExerciseStartTabPaste(app, baseUrl, timeout.Token, systemClipboard: true);
                await ExercisePdfExport(app, baseUrl, timeout.Token);
                await ExerciseScreenshotWatcher(app, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    (captureOnly ? "PASS capture selection, PNG output, PDF export and screenshot watching." :
                        "PASS page Find, native fallback, capture selection, PNG output, PDF export and screenshot watching.") +
                    (clipboard ? "\nPASS Windows clipboard bitmap round-trip and native URL Paste and Go." : ""));
                findSmokeCompleted = true;
                return;
            }
            if (tabDragOnly)
            {
                await ExerciseRoutedTabDrag(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    Environment.GetEnvironmentVariable("SEARCH_SMOKE_TAB_DRAG_NATIVE") == "1"
                        ? "PASS native mouse drag transfers a live split pane across windows in both tab layouts and leaves the other panes together."
                        : "PASS routed tab split and reorder, cross-window split pane transfer, pinless tear-off, and live reattachment in both layouts.");
                tabDragCompleted = true;
                return;
            }
            if (splitOnly)
            {
                app.Prefs.Welcomed = true;
                await ExerciseSplitZones(app, baseUrl, timeout.Token);
                await ExerciseSplitStageFrame(app, timeout.Token);
                await ExerciseSplitResize(app, baseUrl, timeout.Token);
                await ExerciseSplitControls(app, baseUrl, timeout.Token);
                await ExercisePinSplit(app, baseUrl, timeout.Token);
                await ExerciseListedPinSplit(app, baseUrl, timeout.Token);
                await ExerciseSplitPinMenu(app, baseUrl, timeout.Token);
                await ExerciseGlass(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS Split View commands, live caret, divider resize and accessibility, pane settings, pinned Settings and glass gutter.");
                return;
            }
            if (recovery != null)
            {
                await ExerciseAbruptBrowserExit(app, baseUrl, recovery, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS WebView2 process replacement, first request sign-in and deferred background recovery.");
                app.Shutdown();
                return;
            }
            if (hoverOnly)
            {
                await ExercisePreviewCards(window, app, baseUrl, timeout.Token);
                await ExerciseHoverPreviewSettings(app, timeout.Token);
                await ExerciseHoverPointer(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS native hover dwell, handoff, dismissal, folded-list interaction, and Settings.\n");
                return;
            }
            if (styleOnly)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                await ExerciseHideElements(app, baseUrl, timeout.Token);
                await ExerciseSiteStyles(app, baseUrl, timeout.Token);
                await ExerciseSitePanelStyles(app, baseUrl, timeout.Token);
                File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"),
                    "PASS picker, private review, restrictive style policies, restoration, and site styles in tabs and the website side panel.");
                return;
            }
            await ExerciseWelcome(app, window, timeout.Token);
            app.Prefs.DownloadFolder = Directory.CreateDirectory(Path.Combine(app.DataPath, "downloads")).FullName;
            using (var trayMenu = app.CreateTrayMenu())
            {
                var settings = trayMenu.Items.Cast<System.Windows.Forms.ToolStripItem>().Single(item => item.Text == "Settings");
                settings.PerformClick();
            }
            Check(window.Active?.Url == Address.Settings, "Tray Settings opens an internal tab.");
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
            Check(VisualChildren(window).OfType<WpfSettings>().Single().IsVisible, "Settings is hosted in the browser page.");
            Check((await window.BrowserProfile().WaitAsync(timeout.Token))?.ProfileName == "Default",
                "The Settings tab can access its WebView2 profile before a website has been opened.");
            Check(window.Capture().Spaces.SelectMany(space => space.Tabs).All(tab => tab.Url != Address.Settings),
                "Settings is excluded from session capture.");
            app.Prefs.Look = Look.Dark;
            window.RefreshPreferences();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
            SaveSettingsFrame(window, Path.Combine(app.DataPath, "settings.png"));
            app.Prefs.Look = Look.System;
            window.RefreshPreferences();
            await ExerciseFold(window, app, timeout.Token);
            await ExerciseQuitConfirmation(app, window, timeout.Token);
            await ExerciseNarrowStrip(app, timeout.Token);
            await ExerciseSettingsSwitcher(app, timeout.Token);
            await ExercisePlayerRows(app, baseUrl, timeout.Token);
            await ExerciseHistory(app, baseUrl, timeout.Token);
            CheckTypography();
            CheckCapsuleRendering();
            await ExercisePicker(timeout.Token);
            await ExerciseHistoryVisuals(app, baseUrl, timeout.Token);
            await ExerciseHistoryRefresh(app, baseUrl, timeout.Token);
            await ExerciseBookmarkNativeMenu(app, baseUrl, timeout.Token);
            await ExerciseHistoryCache(app, baseUrl, timeout.Token);
            await ExerciseSleepActivity(app, baseUrl, timeout.Token);
            await ExerciseTabCommands(app, baseUrl, timeout.Token);
            await ExerciseTabRename(app, baseUrl, timeout.Token);
            await ExerciseTabReadingProgress(app, baseUrl, timeout.Token);
            await ExerciseTabHistory(app, baseUrl, timeout.Token);
            await ExerciseAddressCommands(app, baseUrl, timeout.Token);
            await ExerciseDuplicateTabHistory(app, baseUrl, timeout.Token);
            await ExerciseTabShare(app, baseUrl, timeout.Token);
            await ExerciseShortcutHints(app, timeout.Token);
            await ExerciseBookmarkBar(app, baseUrl, timeout.Token);
            await ExerciseBookmarksVisuals(app, baseUrl, timeout.Token);
            await ExerciseBookmarkIconArrival(app, timeout.Token);
            await ExerciseBookmarksBarUnderStrip(app, timeout.Token);
            await ExerciseSideBookmarks(app, timeout.Token);
            await ExerciseBookmarkRedirect(app, baseUrl, timeout.Token);
            await ExerciseHomeTiles(app, baseUrl, timeout.Token);
            await ExerciseFaviconMemory(app, baseUrl, timeout.Token);
            await ExerciseSidebarVisuals(app, timeout.Token);
            await ExerciseColumnMenu(app, baseUrl, timeout.Token);
            await ExerciseSpacesToggle(app, baseUrl, timeout.Token);
            await ExerciseArcImport(app, timeout.Token);
            await ExerciseZenImport(app, timeout.Token);
            await ExerciseColumnDrag(app, timeout.Token);
            await ExerciseTabBar(app, timeout.Token);
            await ExerciseTabBarCross(app, timeout.Token);
            await ExerciseArcSidebar(app, timeout.Token);
            await ExerciseNavigationReload(app, baseUrl, timeout.Token);
            await ExerciseSiteDataReload(app, baseUrl, timeout.Token);
            await ExerciseAppSites(app, timeout.Token);
            await ExerciseExtensionUpdates(app, timeout.Token);
            await ExerciseBrowserProcess(app, baseUrl, timeout.Token);
            await ExerciseHungPageReload(app, baseUrl, timeout.Token);
            await ExerciseLoadingLine(app, baseUrl, timeout.Token);
            await ExercisePinSleepAppearance(app, baseUrl, timeout.Token);
            await ExerciseTabCloseParity(app, baseUrl, timeout.Token);
            await ExerciseWindowCorners(app, timeout.Token);
            await ExerciseBlankReturn(app, baseUrl, timeout.Token);
            await ExerciseFolderHeadings(app, timeout.Token);
            await ExerciseSideDividers(app, timeout.Token);
            ExerciseCardEdge();
            ExerciseSymbols();
            ExerciseSiteCardControls();
            ExerciseWelcomeImportFixtures();
            ExerciseBrowserImportFixtures();
            ExerciseChromiumSessionImport();
            await ExerciseBrowserImportSettings(app, timeout.Token);
            await ExerciseProfileExtensions(app, baseUrl, timeout.Token);
            ExerciseCaptionButtons();
            await ExerciseSettingsScroll(app, timeout.Token);
            ExerciseSettingsFindTiming();
            await ExerciseSettingsIndex(app, timeout.Token);
            await ExerciseSettingsParity(app, timeout.Token);
            await ExerciseWindowsDefaultStatus(app, timeout.Token);
            await ExerciseExtensionStore(app, timeout.Token);
            await ExerciseSearchMenus(window, timeout.Token);
            await ExerciseMotionSettings(app, timeout.Token);
            await ExerciseGlassSettings(app, timeout.Token);
            await ExerciseGlass(app, baseUrl, timeout.Token);
            await ExerciseTabsSettings(app, timeout.Token);
            await ExerciseAtRest(app, baseUrl, timeout.Token);
            await ExerciseConsumerPrivacy(app, timeout.Token);
            await ExerciseDataPages(app, timeout.Token);
            await ExerciseThemesPage(app, timeout.Token);
            await ExerciseAltClick(app, baseUrl, timeout.Token);
            await ExerciseOpenedBehind(app, baseUrl, timeout.Token);
            await ExerciseFoldedColumn(app, baseUrl, timeout.Token);
            await ExercisePeekStacks(app, baseUrl, timeout.Token);
            await ExercisePeekCards(app, baseUrl, timeout.Token);
            await ExerciseWebmail(app, window, timeout.Token);
            await ExerciseFind(window, baseUrl, timeout.Token);
            await ExerciseFindBar(window, baseUrl, timeout.Token);
            await ExerciseFindFallback(window, baseUrl, timeout.Token);
            await ExercisePageFindHarness(window, baseUrl, timeout.Token);
            await ExercisePageCapture(app, baseUrl, timeout.Token);
            await ExercisePageSave(app, baseUrl, timeout.Token);
            await ExercisePdfExport(app, baseUrl, timeout.Token);
            await ExercisePictureMenu(app, baseUrl, timeout.Token);
            await ExerciseOwnPageMouseButtons(app, timeout.Token);
            await ExerciseFormFieldCorpus(app, timeout.Token);
            await ExerciseFullScreen(app, baseUrl, timeout.Token);
            await ExerciseFullScreenTransition(app, baseUrl, timeout.Token);
            await ExerciseFullScreenHelm(app, timeout.Token);
            await ExerciseMenuBarOverPage(app, baseUrl, timeout.Token);
            await ExerciseSplitControls(app, baseUrl, timeout.Token);
            await ExerciseSharedPinSplit(app, baseUrl, timeout.Token);
            await ExercisePinSplit(app, baseUrl, timeout.Token);
            await ExerciseListedPinSplit(app, baseUrl, timeout.Token);
            await ExerciseSplitZones(app, baseUrl, timeout.Token);
            await ExerciseSplitStageFrame(app, timeout.Token);
            await ExerciseSplitResize(app, baseUrl, timeout.Token);
            await ExerciseTabSleep(app, baseUrl, timeout.Token);
            await ExercisePageDialogs(app, baseUrl, timeout.Token);
            await ExerciseDusk(app, baseUrl, timeout.Token);
            await ExerciseImageBackdrop(app, baseUrl, timeout.Token);
            await ExercisePageRoom(app, baseUrl, timeout.Token);
            await ExerciseReader(app, baseUrl, timeout.Token);
            await ExerciseReaderMarkdownNetwork(app, timeout.Token);
            await ExerciseReaderControls(app, baseUrl, timeout.Token);
            await ExerciseHideElements(app, baseUrl, timeout.Token);
            await ExerciseFloatingVideo(app, baseUrl, timeout.Token);
            await ExerciseFloatControls(app, baseUrl, timeout.Token);
            await ExerciseNativePiP(app, baseUrl, timeout.Token);
            await ExerciseToolbarColours(app, baseUrl, timeout.Token);
            await ExerciseSpacesSpread(app, baseUrl, timeout.Token);
            await ExerciseSpaceMoves(app, baseUrl, timeout.Token);
            await ExerciseWebPanel(app, baseUrl, timeout.Token);
            await ExerciseTranslate(app, baseUrl, timeout.Token);
            await ExerciseChromeScrollbars(app, timeout.Token);
            await ExerciseScrollbars(app, baseUrl, timeout.Token);
            await ExerciseTidyTitles(app, baseUrl, timeout.Token);
            await ExerciseWindowTitle(app, baseUrl, timeout.Token);
            await ExerciseSearchWebsite(app, timeout.Token);
            await ExercisePullRequestStatus(app, timeout.Token);
            await ExerciseGestureSettings(app, timeout.Token);
            await ExerciseSwipe(app, baseUrl, timeout.Token);
            await ExerciseOpenedIconPills(app, baseUrl, timeout.Token);
            await ExerciseDeveloperMode(app, baseUrl, timeout.Token);
            await ExerciseOneWindow(app, baseUrl, timeout.Token);
            await ExercisePinlessWindow(app, baseUrl, timeout.Token);
            await ExerciseTabDrag(app, baseUrl, timeout.Token);
            await ExerciseRoutedTabDrag(app, baseUrl, timeout.Token);
            await ExerciseTwins(app, baseUrl, timeout.Token);
            await ExerciseProxy(timeout.Token);
            await SearchRequestsFixture.Run(window, Path.Combine(app.DataPath, "search-request-fixture"), timeout.Token);
            await ExerciseFolderSync(app, baseUrl, timeout.Token);
            CaptivePortalWindowsTests.Run();
            await ExerciseFrameRate(app, baseUrl, timeout.Token);
            await ExerciseSitePanelFrameRate(app, baseUrl, timeout.Token);
            await ExerciseDeveloperSources(app, baseUrl, timeout.Token);
            await ExerciseWebInspector(app, baseUrl, timeout.Token);
            await ExerciseDeveloperNetwork(app, timeout.Token);
            await ExerciseRecorder(app, timeout.Token);
            await ExerciseDeveloperLite(app, baseUrl, timeout.Token);
            await ExerciseExtensionSiteAccess(app, baseUrl, timeout.Token);
            await ExerciseUpdater();
            await ExerciseUpdateNotice(app, timeout.Token);
            await ExerciseWebTyping(app, baseUrl, timeout.Token);
            await ExerciseCompositionReturn(app, baseUrl, timeout.Token);
            await ExerciseCutShort(app, baseUrl, timeout.Token);
            await ExerciseStrongPasswords(app, timeout.Token);
            await ExerciseSignInSettings(app, timeout.Token);
            await ExercisePasswordProof(app, timeout.Token);
            await ExerciseSavedAddresses(app, timeout.Token);
            await ExerciseContactFill(app, timeout.Token);
            await ExerciseSavedPasswords(app, timeout.Token);
            await ExerciseMessageCodes(app, baseUrl, timeout.Token);
            await ExerciseSharedSignIns(app, baseUrl, timeout.Token);
            await ExerciseSharedSignInsSettings(app, timeout.Token);
            await ExerciseAgentBanner(app, timeout.Token);
            await ExerciseAgentBridge(app, timeout.Token);
            await ExerciseLocalAutomation(app, timeout.Token);
            await ExerciseDataFiles(app, timeout.Token);
            await ExercisePrinting(app, baseUrl, timeout.Token);
            await ExerciseWebMIDI(app, baseUrl, timeout.Token);
            await ExerciseWhatsNew(app, baseUrl, timeout.Token);
            await ExerciseSiteStyles(app, baseUrl, timeout.Token);
            await ExerciseSitePanelStyles(app, baseUrl, timeout.Token);
            await ExerciseUserScripts(app, baseUrl, timeout.Token);
            await ExerciseTabWheel(app, timeout.Token);
            await ExerciseWebsitePopups(app, baseUrl, timeout.Token);
            await ExercisePopupGestures(app, baseUrl, timeout.Token);
            await ExerciseCaptureChoices(app, baseUrl, timeout.Token);
            await ExercisePermissionList(window, app, timeout.Token);

            var normal = window.OpenTab(baseUrl + "/regular");
            var normalPage = window.GetPage(normal);
            await WaitFor(normalPage, "/regular", timeout.Token);
            Check(await normalPage.Execute("document.title") == "\"Search Windows test\"", "WebView2 returns the loaded page title.");
            await ExerciseRendererRecovery(normalPage, timeout.Token);
            await normalPage.Execute("document.cookie='regular=1; Path=/'");
            Check((await normalPage.Execute("document.cookie"))?.Contains("regular=1") == true, "The regular profile stores its cookie.");
            Check(await normalPage.Execute("getComputedStyle(document.querySelector('.adsbygoogle')).display") == "\"none\"",
                "The shipped cosmetic blocker applies at document start.");
            await ExerciseWheelZoom(window, normalPage, app, timeout.Token);
            await ExercisePageZoom(window, normalPage, app, baseUrl, timeout.Token);
            await CheckManualScrollRestoration(normalPage);
            await ExerciseTracking(app, window, baseUrl, timeout.Token);
            await ExerciseProfileRemoval(app, baseUrl, timeout.Token);
            await ExerciseClosedProfiles(app, timeout.Token);
            await ExercisePageInput(window, baseUrl, timeout.Token);

            var profile = await window.BrowserProfile().WaitAsync(timeout.Token);
            Check(profile?.ProfileName == "Default", "Profile settings reuse the regular page's WebView2 profile.");
            await ExerciseExtensionPopup(app, window, profile!, timeout.Token);

            await ExerciseDownloads(window, normalPage, app, baseUrl, timeout.Token);
            await ExerciseDownloadsVisuals(app, timeout.Token);
            await ExerciseDownloadParity(app, timeout.Token);

            var privateTab = window.OpenTab(baseUrl + "/private", isPrivate: true);
            var privatePage = window.GetPage(privateTab);
            await WaitFor(privatePage, "/private", timeout.Token);
            Check(privatePage.Core?.Profile.IsInPrivateModeEnabled == true, "The private tab uses an InPrivate WebView2 profile.");
            await privatePage.CaptureBrowserPreview().WaitAsync(timeout.Token);
            Check(privatePage.PreviewImage is null &&
                !VisualChildren(window.PreviewCard(privateTab)).OfType<Image>().Any(),
                "A private page is never pictured in a hover card.");
            Check(await privatePage.Execute("document.cookie") == "\"\"", "The InPrivate tab cannot see the regular cookie.");
            await privatePage.Execute("document.cookie='private=1; Path=/'");
            await CheckPrivateDownload(window, privatePage, app, baseUrl, timeout.Token);
            Check(window.Capture().Spaces.SelectMany(space => space.Tabs).All(tab => tab.Id != privateTab.Id),
                "Session capture excludes the private tab.");

            var nextPrivate = window.OpenTab(baseUrl + "/another-private", isPrivate: true);
            var nextPrivatePage = window.GetPage(nextPrivate);
            await WaitFor(nextPrivatePage, "/another-private", timeout.Token);
            Check(await nextPrivatePage.Execute("document.cookie") == "\"\"", "Private tabs have separate cookie jars.");

            window.Select(normal);
            Check(await normalPage.Execute("document.cookie") == "\"regular=1\"", "Returning to the first tab preserves its session.");
            app.Prefs.Sidebar = SidebarState.Icons;
            window.RefreshPreferences();
            Check(CaptionOrientation(window) == Orientation.Vertical, "Caption buttons stack in the icons-only sidebar.");
            app.Prefs.Layout = TabLayout.AcrossTop;
            window.RefreshPreferences();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
            Check(CaptionOrientation(window) == Orientation.Horizontal, "Caption buttons are horizontal across the top.");
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var button = VisualChildren(window).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "Maximize");
                var point = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                var encoded = unchecked((int)((ushort)(short)point.X | (uint)(ushort)(short)point.Y << 16));
                var hwnd = new WindowInteropHelper(window).Handle;
                Check(SendMessage(hwnd, 0x0084, IntPtr.Zero, new IntPtr(encoded)).ToInt64() == 9,
                    "Windows sees the maximize glyph as a native caption button for Snap Layouts.");
            }
            app.Prefs.Layout = TabLayout.Sidebar;
            app.Prefs.Sidebar = SidebarState.Full;
            window.RefreshPreferences();
            Check(await normalPage.Execute("document.querySelector('h1').textContent") == "\"Local test page\"",
                "The page remains available after changing tab placement and folding.");

            await normalPage.Screenshot(Path.Combine(app.DataPath, "page.png"));
            Check(new FileInfo(Path.Combine(app.DataPath, "page.png")).Length > 0, "WebView2 captured a PNG.");
            await normalPage.ToggleReader();
            Check(await normalPage.Execute("Boolean(document.getElementById('office-reader'))") == "true",
                "The v1.0.30 reading script renders the article in the native page.");
            await CheckMarkdown(window, app, timeout.Token);
            var remote = window.OpenTab(baseUrl + "/remote.md");
            var remotePage = window.GetPage(remote);
            await WaitFor(remotePage, "/remote.md", timeout.Token);
            while (await remotePage.Execute("document.querySelector('main > h1')?.textContent") != "\"Remote note\"")
                await Task.Delay(60, timeout.Token);
            Check(remote.Url == baseUrl + "/remote.md", "Remote Markdown remains at its original web address.");
            await ExerciseMarkdownRouting(window, baseUrl, timeout.Token);
            await ExerciseVideoKeys(app, baseUrl, timeout.Token);
            window.SubmitAddress("preferences", forceSearch: false);
            Check(window.Active?.Url == Address.Settings, "A complete address alias opens Search settings.");
            Check(!window.SubmitAlternateSearch("settings"), "Shift+Enter falls through when its alternate engine is disabled.");
            app.Prefs.AlternateSearchEngine = new SearchEngine("Fixture", baseUrl + "/alternate?q=%s");
            Check(window.SubmitAlternateSearch("settings & example.test"), "Shift+Enter sends the literal query to its configured engine.");
            Check(window.Active?.Url == baseUrl + "/alternate?q=settings%20%26%20example.test",
                "The alternate engine receives a correctly encoded query instead of an address alias.");
            await WaitFor(window.GetPage(window.Active!), "/alternate?q=settings%20%26%20example.test", timeout.Token);
            await ExerciseSpaces(window, app, baseUrl, timeout.Token);
            await ExercisePins(window, app, baseUrl, timeout.Token);
            await ExerciseListedPinRows(app, baseUrl, timeout.Token);
            await ExercisePreviewCards(window, app, baseUrl, timeout.Token);
            await ExerciseHoverPreviewSettings(app, timeout.Token);
            await ExerciseFeed(window, baseUrl, timeout.Token);
            await ExerciseTabPlacement(window, app, baseUrl, timeout.Token);
            await ExerciseSwitcherVisuals(window, app, baseUrl, timeout.Token);
            await ExerciseFilters(window, app, baseUrl, timeout.Token);
            await ExerciseShieldSettings(app, timeout.Token);
            await ExercisePrivateWindow(window, app, baseUrl, timeout.Token);
            await ExerciseSpaceRoutes(window, app, baseUrl, timeout.Token);
            await ExerciseLinkChooser(window, app, baseUrl, timeout.Token);
            await ExerciseRoutingVisuals(window, app, baseUrl, timeout.Token);
            await ExerciseFloatingAddress(window, app, timeout.Token);
            await ExerciseAddressLineLaunch(window, app, baseUrl, timeout.Token);
            await ExerciseTabEditAside(window, app, baseUrl, timeout.Token);
            ExerciseAddressPasteMenu();
            ExerciseAddressDragOut();
            await ExerciseStartTabPaste(app, baseUrl, timeout.Token);
            await ExerciseAddressFieldVisuals(window, app, baseUrl, timeout.Token);
            await ExerciseSuggestedPlaces(window, app, baseUrl, timeout.Token);
            await ExerciseLittleWindows(window, app, baseUrl, timeout.Token);
            await ExerciseLittleWindowInteractions(window, app, baseUrl, timeout.Token);
            await ExerciseLauncher(window, app, baseUrl, timeout.Token);
            await ExerciseLauncherVisuals(window, app, baseUrl, timeout.Token);
            await ExerciseDockMenu(app, timeout.Token);
            File.WriteAllText(Path.Combine(app.DataPath, "smoke-test.txt"), "PASS first-run Welcome, skippable setup, profile import, layout choices and tray replay.\n" +
                "PASS native sidebar, resize grip, fresh footer, site icons, page card, address glow and field geometry.\n" +
                "PASS chrome fonts, rounded controls, dropdown selection, keyboard navigation and native overlay scrollbars.\n" +
                "PASS Settings search, keyboard reassignment, quit confirmation, advanced panels, privacy signals and cache clearing.\n" +
                "PASS space transfer, gradients, space buttons, shared pins and profiles.\n" +
                "PASS website pop-ups, profile isolation, origin exceptions, permission cancellation and sizing.\n" +
                "PASS narrow sidebar, icon close buttons, extension pins, action popup sizing and docked panels.\n" +
                "PASS profile history, tab and window recovery, inline rename, media playback and Spotify row layouts.\n" +
                "PASS pin shortcuts, live page retention, trusted link clicks and closing pinned pages.\n" +
                "PASS folded folder choices, unread counts, private and sleeping WebView2 previews.\n" +
                "PASS tab and pin speaker buttons in both layouts.\n" +
                "PASS grouped tab recovery, recent windows, inline renaming and address ownership.\n" +
                "PASS bookmark overflow, folders, sidebar placement, private tabs and split views.\n" +
                "PASS Glass settings, material changes, page backgrounds and frame restoration.\n" +
                "PASS history selection and navigation, local Markdown editing and remote Markdown routing.\n" +
                "PASS Home sites, private icon isolation, themes and background placement.\n" +
                "PASS keyboard navigation, wheel scrolling, link modifiers and live peek stacks.\n" +
                "PASS background link notices, lazy loading, status cards, split pane toolbars, CSS and page scripts.\n" +
                "PASS folded overlays, reader controls, tab sleep, archiving, page drafts and element hiding.\n" +
                "PASS floating video, page-colour toolbars, space overview, website panel and translation controls.\n" +
                "PASS native and page scrollbars, local tab titles and GitHub pull request badges.\n" +
                "PASS history swipe controls, folded tab pills, local developer mode and in-app DevTools.\n" +
                "PASS page Find and mail routing with simulated delivery.\n" +
                "PASS capture selection and PNG output, private tracking settings, clearing cookies and external link choices.\n" +
                "PASS visited tabs, number hints, Ctrl+Tab, browser and video fullscreen, page and frame zoom.\n" +
                "PASS WebView2 media controls, autoplay, keyboard seeking and simulated Spotify playback.\n" +
                "PASS feed discovery, cookie isolation, folding, offline cache and opening posts.\n" +
                "PASS grouped Ctrl-click, Ctrl+T draft retention, blank reuse and Escape loading behavior.\n" +
                  "PASS custom ad filters, local XHR responses, exceptions, Shield pauses and live CSS updates.\n" +
                  "PASS private windows, profile routing, saved session exclusion and Ctrl+L draft transfer.\n" +
                  "PASS Ctrl+S manual folding and floating address field placement beside both sidebar positions.\n" +
                  "PASS space routing across profiles, external defaults, private exclusions and real link clicks.\n" +
                  "PASS independent floating Ctrl+L and click settings, Ctrl+T draft recovery and separate tab submission.\n" +
                  "PASS Unicode address copying, recent places, bookmark order, open tabs, completions and Enter selection.\n" +
                  "PASS external links, little window sizing, tab reuse, Ctrl+O and Escape.\n" +
                  "PASS Win32 hotkey registration, global address field, foreground behavior, Shift+Enter and little window launch.\n" +
                "PASS Dusk automatic and forced colours, native dark pages, nested content, pause and private overrides.\n" +
                "PASS separate space sign-ins, selective cookie sharing and sign-out, saved login proof, verification codes and agent consent over stdio.\n" +
                "PASS tray Settings, native captions, WebView2 navigation, wheel zoom, manual scroll restoration, ad hiding, download presentation, duplicate protection, pause/resume, private transfers, screenshot watching, unpacked extensions, private cookies, session privacy, reading mode, Markdown, and address commands.");
        }
        finally
        {
            await timeout.CancelAsync();
            try { await server; }
            catch (OperationCanceledException) { }
            window.CloseRequested();
            if (hoverOnly || styleOnly || tabDragCompleted || splitOnly || findSmokeCompleted || checkSiteCard || addressHistoryAndCard || authenticationOnly) app.Shutdown();
        }
        app.Shutdown();
    }

    private static async Task ExerciseRendererRecovery(TabPage page, CancellationToken token)
    {
        var start = DateTimeOffset.UtcNow;
        for (var n = 0; n < 3; n++)
        {
            await page.Execute("window.recoverySentinel = 1");
            page.RendererExited(start.AddSeconds(5 * n));
            if (n == 2) break;
            while (await page.Execute("window.recoverySentinel") == "1") await Task.Delay(20, token);
            await WaitFor(page, "/regular", token);
        }
        Check(VisualChildren(page.View).OfType<TextBlock>().Any(label => label.IsVisible &&
            label.Text.Contains("keeps stopping")) && await page.Execute("window.recoverySentinel") == "1",
            "The third renderer failure waits for a manual reload.");
        page.Reload();
        while (await page.Execute("window.recoverySentinel") == "1") await Task.Delay(20, token);
        await WaitFor(page, "/regular", token);
    }

    private static async Task ExerciseTrayAbout(App app, CancellationToken token)
    {
        using var menu = app.CreateTrayMenu();
        var item = menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Single(i => i.Text == "About Search");
        Window? About() => app.Windows.Cast<Window>().SingleOrDefault(w => w.Title == "About Search");
        item.PerformClick();
        var dialog = About()!;
        await Idle(dialog, token);
        item.PerformClick();
        Check(About() == dialog && dialog.IsVisible && VisualChildren(dialog).OfType<Image>().Any(i => i.Width == 72) &&
            VisualChildren(dialog).OfType<TextBox>().Any(t => t.IsReadOnly && t.Text == $"Version {WindowsUpdater.RunningVersion}") &&
            VisualChildren(dialog).OfType<TextBlock>().Any(t => t.Text == "searchbrowser.app"),
            "Tray About reuses a window with the icon, selectable running version and website.");
        dialog.Close();
        item.PerformClick();
        Check(About() is { IsVisible: true } reopened && reopened != dialog, "About reopens after closing.");
        var owner = app.OpenWindow(new WindowSession());
        Invoke(About()!, "What's New");
        await Idle(owner, token);
        var note = app.Windows.Cast<Window>().SingleOrDefault(w => w.Title == "Search has been updated");
        Check(About() == null && note?.IsVisible == true, "What's New replaces About with the release card.");
        note!.Close();
        owner.Close();
    }

    private static async Task WaitFor(TabPage page, string path, CancellationToken token)
    {
        await page.StartAsync().WaitAsync(token);
        if (page.Core is not { } core) throw new InvalidOperationException("WebView2 failed to initialize.");
        while (page.Loading || !core.Source.EndsWith(path, StringComparison.Ordinal) ||
               await page.Execute("document.readyState") != "\"complete\"")
            await Task.Delay(60, token);
    }

    private static void Check(bool success, string behavior)
    {
        if (!success) throw new InvalidOperationException(behavior);
    }

    private static async Task ExerciseWheelZoom(BrowserWindow window, TabPage page, App app, CancellationToken token)
    {
        Check(page.Core is { Settings.IsZoomControlEnabled: false, Settings.IsPinchZoomEnabled: true },
            "Search handles page zoom while leaving WebView2 pinch zoom enabled.");
        Check(!page.TryWheelZoom(120, ModifierKeys.Control, phased: false) && page.Tab.Zoom is null,
            "Wheel zoom is off by default.");

        window.OpenSettings();
        await Idle(window, token);
        VisualChildren(window).OfType<WpfSettings>().Single().SwitchTo("Keyboard & Mouse");
        await Idle(window, token);
        var advanced = VisualChildren(window).OfType<Button>().Single(button =>
            AutomationProperties.GetName(button) == "Advanced Keyboard & Mouse settings");
        if (AutomationProperties.GetItemStatus(advanced) == "Collapsed")
            advanced.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Idle(window, token);
        var zoom = VisualChildren(window).OfType<CheckBox>().Single(box =>
            AutomationProperties.GetName(box) == "Zoom with Ctrl and the mouse wheel");
        zoom.IsChecked = true;
        zoom.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Check(app.Prefs.WheelZoom, "Keyboard & Mouse Settings turns on Ctrl-wheel zoom.");
        window.Select(page.Tab);
        await Idle(window, token);
        Check(!page.TryWheelZoom(120, ModifierKeys.None, phased: false) &&
            !page.TryWheelZoom(120, ModifierKeys.Control | ModifierKeys.Shift, phased: false) &&
            !page.TryWheelZoom(30, ModifierKeys.Control, phased: false) &&
            !page.TryWheelZoom(120, ModifierKeys.Control, phased: true),
            "Plain scrolling, other modifiers, smooth deltas, and gestures remain available to the page.");
        Check(page.TryWheelZoom(120, ModifierKeys.Control, phased: false) && page.Tab.Zoom == 1.1,
            "A Ctrl-wheel notch changes the tab's actual WebView2 zoom.");
        Check(page.TryWheelZoom(-120, ModifierKeys.Control, phased: false) && Math.Abs(page.Tab.Zoom!.Value - 1) < 0.0001,
            "Turning the wheel back restores the original scale.");
    }

    private static async Task CheckManualScrollRestoration(TabPage page)
    {
        var result = await page.Execute("""
            (() => {
              const height = document.body.style.minHeight;
              const mode = history.scrollRestoration;
              const transition = (name, persisted) => dispatchEvent(new PageTransitionEvent(name, { persisted }));
              const returnTo = (scrollMode, persisted, position) => {
                history.scrollRestoration = scrollMode;
                window.scrollTo(0, 500);
                transition('pagehide', true);
                window.scrollTo(0, position);
                transition('pageshow', persisted);
                return window.scrollY;
              };
              try {
                document.body.style.minHeight = '2400px';
                return [
                  returnTo('manual', true, 0),
                  returnTo('manual', true, 160),
                  returnTo('manual', false, 0),
                  returnTo('auto', true, 0)
                ];
              } finally {
                document.body.style.minHeight = height;
                history.scrollRestoration = mode;
                window.scrollTo(0, 0);
              }
            })()
            """);
        Check(result == "[500,160,0,0]", "Only a cached page in manual mode at the top gets the saved scroll position.");
    }

    private static async Task CheckMarkdown(BrowserWindow window, App app, CancellationToken token)
    {
        var path = Path.Combine(app.DataPath, "note résumé #1 100%.md");
        File.WriteAllText(path, "# Test note\n\n**Emphasis**");
        window.OpenTab();
        window.FocusAddress(true);
        await Idle(window, token);
        AddressEditor(window).Text = path;
        window.AddressKey(Key.Enter);
        Check(new Uri(window.Active!.Url).LocalPath == path, "The committed address opens the literal file name.");
        while (window.CurrentMarkdown == null) await Task.Delay(20, token);
        var view = window.CurrentMarkdown;
        await view.ShowPreview().WaitAsync(token);
        var core = view.PreviewCore ?? throw new InvalidOperationException("The Markdown preview couldn't start.");
        while (await core.ExecuteScriptAsync("document.querySelector('h1')?.textContent") != "\"Test note\"")
            await Task.Delay(60, token);
        Check(!core.Settings.IsScriptEnabled && !core.Settings.IsWebMessageEnabled,
            "The rendered Markdown cannot run scripts or send WebView2 messages.");

        var edit = VisualChildren(view).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "Edit Markdown");
        var peer = new ButtonAutomationPeer(edit);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, token);
        var input = VisualChildren(view).OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Markdown source");
        Check(input.IsVisible, "Edit switches the native Markdown view to its editor.");
        input.Text = "# Edited note";
        Check(view.HasChanges && view.Save(), "An edited Markdown document can be saved.");
        Check(await File.ReadAllTextAsync(path, token) == "# Edited note", "Saving writes the edited Markdown to its original file.");
    }

    private static Orientation CaptionOrientation(BrowserWindow window)
    {
        var minimize = VisualChildren(window).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "Minimize");
        return ((StackPanel)minimize.Parent).Orientation;
    }

    private static void SaveSettingsFrame(BrowserWindow window, string file)
    {
        if (window.Content is not FrameworkElement frame || frame.ActualWidth <= 0 || frame.ActualHeight <= 0) return;
        var bitmap = new RenderTargetBitmap((int)frame.ActualWidth, (int)frame.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        using var output = File.Create(file);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        png.Save(output);
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr value, IntPtr coordinates);

    private static async Task ExerciseDataFiles(App app, CancellationToken token)
    {
        await ExerciseClearBrowsingData(app, token);
        await ExerciseFileChoice(app, token);
        await ExerciseFileReadRoot(app, token);
    }

    private static IEnumerable<DependencyObject> VisualChildren(DependencyObject current)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++)
        {
            var item = VisualTreeHelper.GetChild(current, index);
            yield return item;
            foreach (var child in VisualChildren(item)) yield return child;
        }
    }

    internal static async Task Serve(TcpListener listener, CancellationToken token, TaskCompletionSource<bool>? recovery = null,
        bool addressHistoryAndCard = false)
    {
        var clients = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                clients.RemoveAll(task => task.IsCompletedSuccessfully);
                clients.Add(ServeClient(client, token, recovery, addressHistoryAndCard));
            }
        }
        finally { await Task.WhenAll(clients).ConfigureAwait(false); }
    }

    private static async Task ServeClient(TcpClient client, CancellationToken token, TaskCompletionSource<bool>? recovery = null,
        bool addressHistoryAndCard = false)
    {
        const string html = """
            <!doctype html><meta charset="utf-8"><title>Search Windows test</title>
            <main><h1>Local test page</h1><div class="adsbygoogle">Test ad placeholder</div>
            <article><p>Search loaded this page in WebView2. This loopback page exercises navigation and page features in a regular browser profile. It is generated by the test and contains no remote dependencies or real browsing data.</p>
            <p>The reader looks for several paragraphs with substantial text and favors prose over links. This article contains enough separate paragraphs to qualify, so the test can verify that the original Search script recognizes the article and presents it again.</p>
            <p>The same fixture intentionally keeps only one title and an ordinary top-level article. The tests can verify the title, cookie settings, and reader layout without asking an external page to change.</p></article></main>
            """;
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (request?.StartsWith("GET ", StringComparison.Ordinal) != true) return;
                var offset = 0;
                var hasCookie = false;
                var hasRecoveryCookie = false;
                while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: > 0 } line)
                    if (line.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                    {
                        hasCookie = true;
                        hasRecoveryCookie = line["Cookie:".Length..].Split(';', StringSplitOptions.TrimEntries)
                            .Contains("processFixture=ready");
                    }
                    else if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["Range: bytes=".Length..].Split('-', 2)[0], out var rangeOffset) &&
                        rangeOffset >= 0 && rangeOffset < SlowDownload.Length)
                        offset = rangeOffset;
                var route = request.Split(' ', 3)[1];
                if (route == "/fixture-empty-response")
                {
                    await stream.WriteAsync("HTTP/1.1 204 No Content\r\nX-Content-Type-Options: nosniff\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token)
                        .ConfigureAwait(false);
                    return;
                }
                if (route == "/bookmark-start")
                {
                    await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: /bookmark-end\r\nCache-Control: no-store\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token).ConfigureAwait(false);
                    return;
                }
                if (addressHistoryAndCard && route == "/typed-failure") return;
                if (route == "/side-panel-redirect" || addressHistoryAndCard && route is "/" or "/typed-redirect")
                {
                    var port = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
                    var redirect = $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{port}/typed-final\r\n" +
                        "Cache-Control: no-store\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(redirect), token).ConfigureAwait(false);
                    return;
                }
                if (route == "/after-process-loss") recovery?.TrySetResult(hasRecoveryCookie);
                if (route == "/tab-icon.png")
                {
                    var icon = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAACAAAAAgCAIAAAD8GO2jAAAAKklEQVR4nGNQcumgKWIYtWDUglELRi0YtWDUglELRi0YtWDUglELhooFAEZFuC6b1M4GAAAAAElFTkSuQmCC");
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {icon.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, token).ConfigureAwait(false);
                    await stream.WriteAsync(icon, token).ConfigureAwait(false);
                    return;
                }
                if (route == "/menu-picture.svg")
                {
                    const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='80' height='80'><circle cx='40' cy='40' r='30'/></svg>";
                    var response = $"HTTP/1.1 200 OK\r\nContent-Type: image/svg+xml\r\nContent-Length: {svg.Length}\r\nConnection: close\r\n\r\n{svg}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
                    return;
                }
                if (route == "/find-pdf")
                {
                    var pdf = FindPdfFixture();
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/pdf\r\nContent-Length: {pdf.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, token).ConfigureAwait(false);
                    await stream.WriteAsync(pdf, token).ConfigureAwait(false);
                    return;
                }
                if (route is "/cut-text" or "/cut-blank" or "/cut-media")
                {
                    var partial = route switch
                    {
                        "/cut-text" => "<html><body><h1>Here already</h1>" + string.Concat(Enumerable.Repeat("<p>more</p>", 2000)),
                        "/cut-media" => "<html><body><canvas></canvas>" + new string(' ', 24000),
                        _ => "<html><head><style>" + string.Concat(Enumerable.Repeat("p{}", 8000))
                    };
                    var reply = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {partial.Length * 4}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + partial), token).ConfigureAwait(false);
                    await Task.Delay(500, token).ConfigureAwait(false);
                    return;
                }
                if (route == "/image-backdrop.gif")
                {
                    var image = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
                    var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/gif\r\nContent-Length: {image.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, token).ConfigureAwait(false);
                    await stream.WriteAsync(image, token).ConfigureAwait(false);
                    return;
                }
                if (route == "/loading") await Task.Delay(10000, token).ConfigureAwait(false);
                if (route == "/slow-download")
                {
                    await ServeSlowDownload(stream, offset, token).ConfigureAwait(false);
                    return;
                }
                var downloadName = route switch
                {
                    "/fixture-download" => "fixture.txt",
                    "/saved-one" => "saved-one.txt",
                    "/saved-two" => "saved-two.txt",
                    "/private-download" => "private-download.txt",
                    _ => null
                };
                var downloading = downloadName is not null;
                var markdown = request.StartsWith("GET /remote.md ", StringComparison.Ordinal);
                var path = route.Split('?', 2)[0];
                var policy = path switch
                {
                    "/hide-policy/self" => "style-src 'self'",
                    "/hide-policy/nonce" => "style-src 'nonce-fixture'",
                    _ => null
                };
                var content = Encoding.UTF8.GetBytes(route == "/suggest?q=coffeebean" && !hasCookie ?
                    """["coffeebean",["coffeebean roastery","CoffeeBean","coffeebean roastery"]]""" :
                    path.StartsWith("/hide-policy/", StringComparison.Ordinal) ? HidePolicyFixture(path) :
                    path == "/hide-private" ? "<!doctype html><div id=saved>Saved banner</div><div id=other>Other banner</div><div id=card>Private card</div>" :
                    path == "/devtools-script-search" ? "<!doctype html><title>Local Sources search fixture</title><p>Loopback fixture</p>" :
                    path == "/site-panel-style" ? """
                        <!doctype html><script>window.earlySiteStyle = !!document.getElementById('office-style')</script><p>Test</p>
                        """ :
                    route == "/dusk-dark" ? "<!doctype html><style>html{background:#121212;color:white}</style><p>Night</p>" :
                    route == "/dusk-light" ? "<!doctype html><p>Day</p><img alt='Photo' src='data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=='>" :
                    route == "/find-cross-origin" ? "<!doctype html><p>foreignword</p><p>foreignword</p>" :
                    route == "/popup-source" ? "<script>window.open('/blocked','_blank')</script>" + html :
                    route == "/pending-source" ? "<script>window.open('/pending','_blank','width=400,height=500')</script>" + html :
                    route == "/allowed-source" ? "<script>window.open('/popup-live','_blank','width=400,height=500')</script>" + html :
                    route == "/feed-site" ?
                    "<link rel='alternate' type='application/rss+xml' href='/feed.xml'>" :
                    route == "/feed.xml" && !hasCookie ?
                    "<rss><channel><title>Local news</title><item><title>Feed article</title><link>/from-feed</link></item></channel></rss>" :
                    downloading ? "Search download fixture" :
                    markdown ? "# Remote note\n\n**Emphasis**" : html);
                var type = downloading ? $"application/octet-stream\r\nContent-Disposition: attachment; filename={downloadName}" :
                    markdown ? "text/plain; charset=utf-8" : "text/html; charset=utf-8";
                var cookie = route == "/feed-site" ? "Set-Cookie: feed-cookie=1; Path=/\r\n" : "";
                var csp = policy == null ? "" : $"Content-Security-Policy: {policy}\r\n";
                var status = path == "/site-panel-style-redirect"
                    ? $"302 Found\r\nLocation: http://127.0.0.1:{((IPEndPoint)client.Client.LocalEndPoint!).Port}/site-panel-style"
                    : "200 OK";
                var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{cookie}{csp}Content-Type: {type}\r\nContent-Length: {content.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, token).ConfigureAwait(false);
                await stream.WriteAsync(content, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException) { }
        }
    }
}
