using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Windows.Interop;
using System.Windows.Threading;
using global::Windows.ApplicationModel;
using global::Windows.Services.Store;

namespace Search.Windows;

internal sealed partial class App
{
    private WindowsUpdater? updates;
    private DesktopUpdate.Activation? pendingActivation;
    private const string StartupSignal = "SEARCH_UPDATE_STARTUP";
    private static Guid startupTicket;

    private static void ReadStartupTicket()
    {
        var value = Environment.GetEnvironmentVariable(StartupSignal);
        if (value == null) return;
        Environment.SetEnvironmentVariable(StartupSignal, null);
        Guid.TryParseExact(value, "N", out startupTicket);
    }

    private static string StartupEvent(Guid ticket) => @"Local\Search-Update-" + ticket.ToString("N");

    private static void ConfirmStartup()
    {
        if (startupTicket == Guid.Empty) return;
        try
        {
            if (EventWaitHandle.TryOpenExisting(StartupEvent(startupTicket), out var ready))
                using (ready) ready.Set();
        }
        catch (Exception error) when (error is UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { }
        startupTicket = Guid.Empty;
    }
    private string? restartTarget;
    internal const string DesktopAppId = "amichyrpi.Search.Windows";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private static bool DesktopBrowser => WindowsUpdateSources.IsDesktop &&
        string.Equals(Path.GetFileName(Environment.ProcessPath), "Search.exe", StringComparison.OrdinalIgnoreCase);

    internal static ProcessStartInfo DesktopRestart(string? dataDirectory)
    {
        // Re-enter through the original launcher. It validates the active
        // build again and will still work after an old beta is retired.
        var start = new ProcessStartInfo(DesktopEntry) { UseShellExecute = false };
        if (dataDirectory != null)
        {
            start.ArgumentList.Add("--data-dir");
            start.ArgumentList.Add(dataDirectory);
        }
        return start;
    }

    private bool RestartAfterShutdown(Action releaseInstance, bool explicitData)
    {
        if (restartTarget == null) return true;
        if (restartTarget != DesktopEntry)
            return RestartPackage(restartTarget, releaseInstance, info => Process.Start(info)?.Dispose(), Thread.Sleep);
        try
        {
            var start = DesktopRestart(explicitData ? DataPath : null);
            releaseInstance();
            if (pendingActivation is { } activation && activation.LaunchTarget(WindowsUpdater.RunningVersion) is { } target)
            {
                var trial = new ProcessStartInfo(target) { UseShellExecute = false };
                foreach (var argument in start.ArgumentList) trial.ArgumentList.Add(argument);
                if (TryUpdatedStart(trial)) return true;
                // Never replay an external URL, or start a second copy while
                // a slow first launch is still working.
                if (!activation.Rollback()) return false;
            }
            using var child = Process.Start(start);
            return child != null;
        }
        catch (Exception error) when (WindowsUpdateSources.IsProviderError(error) || error is System.ComponentModel.Win32Exception)
        { return false; }
    }

    internal static bool TryUpdatedStart(ProcessStartInfo trial)
    {
        var ticket = Guid.NewGuid();
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, StartupEvent(ticket));
        trial.Environment[StartupSignal] = ticket.ToString("N");
        Process? child;
        try { child = Process.Start(trial); }
        catch (System.ComponentModel.Win32Exception) { return false; }
        if (child == null) return false;
        using (child)
        {
            // Only a definitive failure before the first window (or tray)
            // is grounds for rollback. A slow launch or normal exit is fine.
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (ready.WaitOne(0)) return true;
                if (child.WaitForExit(100)) return child.ExitCode == 0 || ready.WaitOne(0);
            }
            return true;
        }
    }

    internal static string DesktopEntry => string.Equals(Path.GetFileName(Environment.ProcessPath), "Search.exe",
        StringComparison.OrdinalIgnoreCase) ? Path.Combine(DesktopUpdate.InstallRoot(AppContext.BaseDirectory), "Search.exe")
        : Environment.ProcessPath ?? throw new InvalidOperationException("Search couldn't locate its executable.");

    private static int? StartUpdatedCopy(string[] args)
    {
        try
        {
            if (!DesktopBrowser || args.Contains("--smoke-test")) return null;
            // A taskbar pin can point directly at an earlier versioned build.
            var path = DesktopUpdate.NextExecutable(DesktopUpdate.InstallRoot(AppContext.BaseDirectory), WindowsUpdater.RunningVersion);
            if (path == null) return null;
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start);
            if (child == null) return null;
            if (args.FirstOrDefault() != "--mcp") return 0;
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (Exception error) when (WindowsUpdateSources.IsProviderError(error) || error is System.ComponentModel.Win32Exception)
        {
            // An unreadable or damaged update must never prevent the installed copy from starting.
            return null;
        }
    }

    private async Task<WindowsUpdateCheck> CheckGitHub(CancellationToken token)
    {
        var release = await GitHubUpdates.CheckAsync(WindowsUpdater.RunningVersion, token);
        if (release == null) return new(UpdateStage.UpToDate, "No newer Windows beta on GitHub.");
        var root = DesktopUpdate.InstallRoot(AppContext.BaseDirectory);
        var failed = DesktopUpdate.FailedStartup(root, release.Tag[1..]);
        var message = failed ? $"Search {release.Name} couldn't start. Choose Update Search to retry."
            : $"Search {release.Name} is available on GitHub.";
        return new(UpdateStage.Available, message, release.Name,
            async (_, _, cancellation) =>
            {
                var bytes = await GitHubUpdates.DownloadAsync(release, cancellation).ConfigureAwait(false);
                pendingActivation = await Task.Run(() => DesktopUpdate.Install(root,
                    release, bytes, cancellation), cancellation).ConfigureAwait(false);
                return WindowsUpdateInstall.Completed;
            }, ManualRetry: failed);
    }

    internal void ActOnUpdate()
    {
        if (Updates.State.CanInstall) { _ = Updates.InstallAsync(); return; }
        if (Updates.State.Stage != UpdateStage.Ready || IsTest) return;
        if (PrepareUpdate() is { } problem) { front?.Status(problem); return; }
        if (Updates.UsesGitHub)
        {
            ExitSearch(DesktopEntry);
            return;
        }
        // The old package path may disappear at shutdown. Activate the registered
        // application identity, never an executable or a URL supplied by an update.
        try { ExitSearch(@"shell:AppsFolder\" + AppInfo.Current.AppUserModelId); }
        catch (Exception error) when (WindowsUpdateSources.IsProviderError(error))
        {
            front?.Status("The update is ready. Reopen Search from Start to use it.");
        }
    }

    private DispatcherTimer? updateTimer;

    private async Task RestartInstalledDesktop()
    {
        // A staged update remains available through Restart if a safe
        // automatic handoff isn't possible. Never save a private session.
        bool Blocked() => !Prefs.RestoreSession || Fetches.ActiveCount != 0 || windows.Any(w => w.BlocksAutomaticRestart);
        if (!DesktopBrowser || IsTest || exiting || quitting || Blocked()) return;
        var pages = windows.SelectMany(w => w.RestartPages()).Select(p => (Page: p, State: p.SleepState)).ToArray();
        var checks = await Task.WhenAll(pages.Select(p => p.Page.CheckSleep(manualPin: p.Page.Tab.IsPin)));
        // The first page may change while a slower frame answers or while
        // session cookies are being saved. Check again just before shutdown.
        bool Unchanged() => !Blocked() && pages.SequenceEqual(windows.SelectMany(w => w.RestartPages())
            .Select(p => (p, p.SleepState)));
        if (!exiting && !quitting && checks.All(check => check is { Typed: false, Busy: null }) && Unchanged())
            ExitSearch(DesktopEntry, Unchanged);
    }

    internal WindowsUpdater Updates => updates ??= new WindowsUpdater(() => Prefs,
        IsTest || WindowsUpdateSources.IsDesktop && !DesktopBrowser ? null : WindowsUpdateSources.ForCurrentInstallation(CheckGitHub),
        PrepareUpdate, () => front is { IsVisible: true } owner ? new WindowInteropHelper(owner).Handle : IntPtr.Zero,
        RestartInstalledDesktop);

    private void StartUpdates()
    {
        if (IsTest || updateTimer is not null || !Updates.HasProvider) return;
        updateTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromHours(1) };
        updateTimer.Tick += (_, _) => _ = Updates.CheckAsync(manual: false);
        updateTimer.Start();
        _ = Updates.CheckAsync(manual: false);
    }

    private void StopUpdates()
    {
        updateTimer?.Stop();
        updates?.Stop();
    }

    internal void DismissUpdateNotice()
    {
        Updates.DismissNotice();
        Dirty();
    }

    private string? PrepareUpdate()
    {
        if (Fetches.ActiveCount > 0) return "Finish your downloads before installing the update.";
        if (windows.Any(window => window.HasUnsavedUpdateDocuments)) return "Save your open Markdown documents before installing the update.";
        Save();
        return dataFailure is null ? null : "Search couldn't save its data before installing the update.";
    }
}

internal sealed partial class BrowserWindow
{
    internal bool HasUnsavedUpdateDocuments => documents.Values.Any(document => document.HasChanges);
    internal bool BlocksAutomaticRestart => PrivateWindow || HasUnsavedUpdateDocuments ||
        SpaceRows.Any(space => space.Tabs.Any(t => t.Private || t.PlayingAudio)) ||
        web.Values.Any(p => p.PermissionPending || p.InPicture);
    internal IEnumerable<TabPage> RestartPages() => web.Values.Where(p => !p.IsDisposed && p.Core != null);
}

internal sealed record WindowsUpdateProvider(string Description, bool SupportsInstall,
    Func<CancellationToken, Task<WindowsUpdateCheck>> Check, bool GitHub = false);

internal sealed record WindowsUpdateCheck(UpdateStage Stage, string Message, string? Version = null,
    Func<bool, IntPtr, CancellationToken, Task<WindowsUpdateInstall>>? Install = null, bool ManualRetry = false);

internal enum WindowsUpdateInstall { Completed, Deferred, Canceled, Failed }

internal sealed class WindowsUpdater(Func<Preferences> preferences, WindowsUpdateProvider? provider,
    Func<string?>? prepareInstall = null, Func<IntPtr>? ownerHandle = null, Func<Task>? restartDesktop = null)
{
    internal const string PortableMessage = "This copy of Search has no built-in update provider. Get a newer Windows release from the same trusted source you used to install it.";
    private readonly CancellationTokenSource stop = new();
    private WindowsUpdateCheck? offer;
    private (string? Version, DateTimeOffset At)? failure;
    private bool noticeDismissed;

    internal static string RunningVersion { get; } = System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(App).Assembly)?
        .InformationalVersion.Split('+')[0].Replace("-beta", " beta", StringComparison.Ordinal)
        ?? typeof(App).Assembly.GetName().Version!.ToString(3);
    internal bool UsesGitHub => provider?.GitHub == true;
    internal string InstallAction => UsesGitHub ? "Update Search" : "Install update";
    internal string ReadyAction => "Restart";
    internal bool HasProvider => provider is not null;
    internal bool SupportsAutomaticInstall => provider?.SupportsInstall == true;
    internal UpdateState State { get; private set; } = provider is null
        ? new(UpdateStage.Unavailable, PortableMessage)
        : new(UpdateStage.Idle, provider.Description);
    internal bool ShouldShowNotice => State.ShowsNotice(preferences(), noticeDismissed);
    internal event Action? Changed;

    internal void Stop() => stop.Cancel();

    internal void DismissNotice()
    {
        if (!ShouldShowNotice) return;
        if (State.Version is { } version) preferences().HiddenUpdateVersion = version;
        else noticeDismissed = true;
        Changed?.Invoke();
    }

    internal async Task CheckAsync(bool manual = true)
    {
        if (stop.IsCancellationRequested || State.IsBusy || State.Stage == UpdateStage.Ready || provider is null) return;
        offer = null;
        Set(new(UpdateStage.Checking, "Checking for updates…", State.LastChecked));
        WindowsUpdateCheck result;
        try { result = await provider.Check(stop.Token); }
        catch (Exception error) when (WindowsUpdateSources.IsProviderError(error))
        {
            result = new(UpdateStage.Failed, "Windows couldn't check for an update. Try again later.");
        }
        if (stop.IsCancellationRequested) return;
        if (result.Stage == UpdateStage.UpToDate)
        {
            noticeDismissed = false;
            failure = null;
        }
        var checkedAt = result.Stage == UpdateStage.Failed ? State.LastChecked : DateTimeOffset.UtcNow;
        offer = result.Install is not null && result.Stage == UpdateStage.Available ? result : null;
        Set(new(result.Stage, result.Message, checkedAt, result.Version, offer is not null));
        if (!result.ManualRetry && preferences().InstallsUpdates && (manual || RetryDue(result.Version, DateTimeOffset.UtcNow)))
            await InstallAsync(silent: true);
    }

    internal Task InstallAsync() => InstallAsync(silent: false);

    private async Task InstallAsync(bool silent)
    {
        if (stop.IsCancellationRequested || State.IsBusy || offer?.Install is not { } install) return;
        var available = State;
        if (!UsesGitHub && prepareInstall?.Invoke() is { } reason)
        {
            if (!silent) Set(available with { Message = reason });
            return;
        }
        Set(available with { Stage = UpdateStage.Installing, Message = UsesGitHub ? "Installing the update from GitHub…" : "Windows is installing the update…", CanInstall = false });
        WindowsUpdateInstall result;
        try { result = await install(silent, silent ? IntPtr.Zero : ownerHandle?.Invoke() ?? IntPtr.Zero, stop.Token); }
        catch (Exception error) when (WindowsUpdateSources.IsProviderError(error)) { result = WindowsUpdateInstall.Failed; }
        if (stop.IsCancellationRequested) return;
        if (result == WindowsUpdateInstall.Completed)
        {
            offer = null;
            failure = null;
            Set(available with { Stage = UpdateStage.Ready,
                Message = UsesGitHub ? $"Search {available.Version} is installed. Restart to finish updating." :
                    "Update ready. Reopen Search to use it.", CanInstall = false });
            if (UsesGitHub && restartDesktop != null) await restartDesktop();
            return;
        }

        if (result == WindowsUpdateInstall.Failed) failure = (available.Version, DateTimeOffset.UtcNow);
        Set(available with
        {
            Message = result switch
            {
                WindowsUpdateInstall.Canceled => "Installation was canceled. The update is still available.",
                WindowsUpdateInstall.Failed when UsesGitHub => "Couldn’t verify or install the update. Try again later.",
                WindowsUpdateInstall.Failed => "Windows couldn't install the update. Try Install Update again later.",
                _ => "An update is available. Choose Install Update to continue in Microsoft Store."
            }
        });
    }

    private bool RetryDue(string? version, DateTimeOffset now) => failure is not { } failed || failed.Version != version ||
        now < failed.At || now - failed.At >= TimeSpan.FromDays(1);

    private void Set(UpdateState state)
    {
        State = state;
        Changed?.Invoke();
    }
}

internal static class WindowsUpdateSources
{
    internal static bool IsDesktop
    {
        get
        {
            uint length = 0;
            return GetCurrentPackageFullName(ref length, IntPtr.Zero) == 15700; // APPMODEL_ERROR_NO_PACKAGE
        }
    }

    internal static WindowsUpdateProvider? ForCurrentInstallation(Func<CancellationToken, Task<WindowsUpdateCheck>> checkGitHub)
    {
        const int insufficientBuffer = 122;
        uint length = 0;
        const int noPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
        var status = GetCurrentPackageFullName(ref length, IntPtr.Zero);
        if (status == noPackage) return new("Windows betas from GitHub.", true, checkGitHub, GitHub: true);
        if (status != insufficientBuffer) return null;

        try
        {
            var package = Package.Current;
            if (package.IsDevelopmentMode || !package.Status.VerifyIsOK()) return null;
            if (package.SignatureKind == PackageSignatureKind.Store)
                return new("Search gets signed updates from Microsoft Store.", true, token => CheckStore(package.Id, token));
            if (package.SignatureKind == PackageSignatureKind.Enterprise && IsAppInstallerSource(package.GetAppInstallerInfo()?.Uri))
                return new("Windows App Installer manages updates for this copy of Search.", false, token => CheckAppInstaller(package, token));
        }
        catch (Exception error) when (IsProviderError(error)) { }
        return null;
    }

    internal static bool IsAppInstallerSource(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 } &&
        !string.IsNullOrEmpty(uri.Host);

    internal static bool IsCurrentStorePackage(string family, Version current, string candidateFamily, Version candidate) =>
        !string.IsNullOrEmpty(family) && string.Equals(family, candidateFamily, StringComparison.OrdinalIgnoreCase) && candidate >= current;

    internal static bool IsProviderError(Exception error) => error is ExternalException or InvalidOperationException or
        UnauthorizedAccessException or NotSupportedException or IOException or ArgumentException or OperationCanceledException or
        System.Net.Http.HttpRequestException or System.Text.Json.JsonException or InvalidDataException or BadImageFormatException;

    private static async Task<WindowsUpdateCheck> CheckStore(PackageId current, CancellationToken token)
    {
        var context = StoreContext.GetDefault();
        var installedVersion = VersionOf(current.Version);
        var updates = await context.GetAppAndOptionalStorePackageUpdatesAsync().AsTask(token);
        var matches = updates.Where(update => IsCurrentStorePackage(current.FamilyName, installedVersion,
            update.Package.Id.FamilyName, VersionOf(update.Package.Id.Version)))
            .OrderByDescending(update => VersionOf(update.Package.Id.Version));
        if (matches.FirstOrDefault() is not { } match) return new(UpdateStage.UpToDate, "Microsoft Store reports no Search update available.");

        // Store can report the installed package as the package with an update. In that case the target version is unknown.
        var version = VersionOf(match.Package.Id.Version);
        return new(UpdateStage.Available, version > installedVersion ? $"Search {version} is available." : "A Search update is available.",
            version > installedVersion ? version.ToString() : null,
            (silent, owner, cancellation) => InstallStore(context, match, silent, owner, cancellation));
    }

    private static async Task<WindowsUpdateInstall> InstallStore(StoreContext context, StorePackageUpdate update,
        bool silent, IntPtr owner, CancellationToken token)
    {
        // Store takes its own update object, scoped to the current signed package family. No package address is passed in.
        StorePackageUpdateResult result;
        if (silent)
        {
            if (!context.CanSilentlyDownloadStorePackageUpdates) return WindowsUpdateInstall.Deferred;
            result = await context.TrySilentDownloadAndInstallStorePackageUpdatesAsync([update]).AsTask(token);
        }
        else
        {
            if (owner == IntPtr.Zero) return WindowsUpdateInstall.Deferred;
            global::WinRT.Interop.InitializeWithWindow.Initialize(context, owner);
            result = await context.RequestDownloadAndInstallStorePackageUpdatesAsync([update]).AsTask(token);
        }

        return result.OverallState switch
        {
            StorePackageUpdateState.Completed => WindowsUpdateInstall.Completed,
            StorePackageUpdateState.Canceled => WindowsUpdateInstall.Canceled,
            _ => WindowsUpdateInstall.Failed
        };
    }

    private static async Task<WindowsUpdateCheck> CheckAppInstaller(Package package, CancellationToken token)
    {
        var result = await package.CheckUpdateAvailabilityAsync().AsTask(token);
        return AppInstallerResult(result.Availability);
    }

    internal static WindowsUpdateCheck AppInstallerResult(PackageUpdateAvailability availability) => availability switch
    {
        PackageUpdateAvailability.Available or PackageUpdateAvailability.Required => new(UpdateStage.Available,
            "An update is available. Windows App Installer manages installation for this copy of Search."),
        PackageUpdateAvailability.NoUpdates => new(UpdateStage.UpToDate, "Windows App Installer reports no Search update available."),
        _ => new(UpdateStage.Failed, "Windows App Installer couldn't check for an update. Try again later.")
    };

    private static Version VersionOf(PackageVersion version) => new(version.Major, version.Minor, version.Build, version.Revision);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);
}
