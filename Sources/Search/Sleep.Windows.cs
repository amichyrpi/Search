using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class SleepResources
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Power
    {
        public byte Ac, Flags, Percent, Saver;
        public uint Remaining, Lifetime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public uint Length, Load;
        public ulong Physical, Free, Swap, FreeSwap, Virtual, FreeVirtual, Extended;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out Power power);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref Memory memory);

    internal static bool Saving => GetSystemPowerStatus(out var power) && power.Saver == 1;
    internal static ulong PhysicalMemory()
    {
        var memory = new Memory { Length = (uint)Marshal.SizeOf<Memory>() };
        return GlobalMemoryStatusEx(ref memory) ? memory.Physical : 0;
    }

    internal static MemoryPressure Pressure()
    {
        var memory = new Memory { Length = (uint)Marshal.SizeOf<Memory>() };
        if (!GlobalMemoryStatusEx(ref memory)) return MemoryPressure.Normal;
        // Windows reports memory load in whole percents. Reserve the immediate
        // pass for a critically low physical-memory margin.
        return memory.Load switch { >= 97 => MemoryPressure.Critical, >= 90 => MemoryPressure.Warning, _ => MemoryPressure.Normal };
    }
}

internal readonly record struct SleepCheck(bool Typed, string? Busy, bool MayNotify, double X, double Y, ulong Revision);

internal sealed partial class TabPage
{
    private Uri? initialGet;
    private Image? wakeCover;

    // WebView2 has no interactionState import. Only an explicit sleep of a
    // read-only document can relinquish its controller. Never extract storage,
    // form values or history to emulate a suspended browser session.
    internal async Task<bool> CanReleaseDocument()
    {
        if (popup || IsPeek || Tab.IsPin || Tab.Private || Tab.Draft.Length != 0 ||
            Tab.LinkOpener != null || Tab.OpenedFrom != null || Tab.Capture != CaptureDevices.None ||
            initialGet is not { Scheme: "https" or "http", UserInfo: "", Query: "", Fragment: "" } address ||
            address.AbsoluteUri != Tab.Url || Source != address || committedDocument != currentNavigationId ||
            Core is not { CanGoBack: false, CanGoForward: false, IsSuspended: false } core) return false;
        try
        {
            return await core.ExecuteScriptAsync("""
                (() => {
                    if (document.contentType !== 'text/html' || document.readyState !== 'complete' ||
                        history.length !== 1 || history.state || opener || window.name || window.frames.length ||
                        document.designMode !== 'off' || sessionStorage.length || document.scripts.length ||
                        document.querySelector('input,select,textarea,button,form,[contenteditable],iframe,frame,canvas,video,audio,object,embed,details,dialog')) return false;
                    const elements = document.getElementsByTagName('*');
                    if (elements.length > 5000) return false;
                    for (const el of elements) {
                        if (el.shadowRoot || el !== document.scrollingElement && (el.scrollTop || el.scrollLeft) ||
                            el.getAttributeNames().some(key => key.startsWith('on'))) return false;
                    }
                    return true;
                })()
                """).WaitAsync(TimeSpan.FromSeconds(1)) == "true";
        }
        catch (Exception error) when (IsSleepRuntimeError(error) || error is TimeoutException) { return false; }
    }

    internal async Task RestoreReleasedDocument(BitmapSource? picture)
    {
        Tab.Suspended = false;
        if (picture != null)
        {
            wakeCover = new Image { Source = picture, Stretch = Stretch.Fill, IsHitTestVisible = false };
            // Inside this pane, below notices and dialogs. A replacement pane
            // never inherits the outgoing page's picture, even for one frame.
            container.Children.Insert(1, wakeCover);
            container.PreviewMouseDown += UncoverOnInput;
            container.PreviewKeyDown += UncoverOnInput;
            container.PreviewMouseWheel += UncoverOnInput;
        }
        // Loaded starts immediately upon mounting. A duplicate or other
        // offstage caller can request a controller without ever showing it.
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (!disposed && initialization == null && CanStartBackground) _ = StartAsync();
        if (wakeCover == null) return;
        await Task.Delay(TimeSpan.FromSeconds(3));
        Uncover();
    }

    private async Task UncoverAfterPaint(CoreWebView2 core, ulong navigation)
    {
        try
        {
            while (wakeCover != null && !disposed && navigation == currentNavigationId && core == Core)
            {
                var painted = await core.ExecuteScriptAsync(
                    "performance.getEntriesByName('first-contentful-paint','paint').length > 0").WaitAsync(TimeSpan.FromSeconds(1));
                if (painted == "true")
                {
                    if (navigation == currentNavigationId && core == Core) Uncover();
                    return;
                }
                await Task.Delay(45);
            }
        }
        catch (Exception error) when (IsSleepRuntimeError(error) || error is TimeoutException) { }
    }

    private void UncoverOnInput(object sender, RoutedEventArgs args) => Uncover();

    private void Uncover()
    {
        if (wakeCover == null) return;
        container.Children.Remove(wakeCover);
        container.PreviewMouseDown -= UncoverOnInput;
        container.PreviewKeyDown -= UncoverOnInput;
        container.PreviewMouseWheel -= UncoverOnInput;
        wakeCover = null;
    }

    private bool sleepHeldDraft;
    private bool suspending;
    private bool sleepNeedsRefresh;
    private bool retryingWake;
    private bool wakeForActivity;
    private bool reducedMemory;
    private HashSet<object>? busyFrames;
    private ulong sleepRevision;
    private readonly Dictionary<object, CaptureDevices> captureSources = [];
    private readonly string sleepProbe = "__searchCanRest" + Guid.NewGuid().ToString("N");
    private const string WakeFailure = "Search couldn't wake this tab. Try selecting it again or reload the page.";

    // Only the draft flag crosses the browser boundary. Never ask for text,
    // a file name, or the contents of the user's session storage.
    private async Task InstallSleepGuard(CoreWebView2 core)
    {
        Tab.Suspended = false;
        var drafts = PageDrafts.Script.Replace("window.webkit.messageHandlers.officeDrafts.postMessage(true);", "void 0;",
            StringComparison.Ordinal);
        core.ContentLoading += (_, _) => ResetCapture();
        // The native event is an immediate invalidation when a picker opens.
        // The probe tracks the resulting request and stream through their end.
        try { core.ScreenCaptureStarting += (_, _) => sleepRevision++; }
        catch (Exception error) when (IsSleepRuntimeError(error)) { }
        await core.AddScriptToExecuteOnDocumentCreatedAsync(drafts + "\n" + SleepProbeScript(sleepProbe) +
            "\n" + TabUndoScript(sleepProbe));
    }

    // A child frame ending its stream must not clear a sibling's indicator.
    private void ResetCapture(CoreWebView2Frame? frame = null)
    {
        if (disposed) return;
        sleepRevision++;
        if (frame == null)
        {
            busyFrames?.Clear();
            captureSources.Clear();
        }
        else
        {
            busyFrames?.Remove(frame);
            if (!captureSources.Remove(frame)) return;
        }
        RefreshCapture();
    }

    private void RefreshCapture()
    {
        var devices = CaptureDevices.None;
        foreach (var value in captureSources.Values) devices |= value;
        Tab.Capture = devices;
        if (devices != CaptureDevices.None) RestoreMemoryTarget();
    }

    private void SleepActivityChanged(CoreWebView2Frame? frame, string message)
    {
        if (message == $"\"{sleepProbe}:close-undo\"" || message == $"\"{sleepProbe}:close-undo-cancel\"")
        {
            owner.CloseUndoFromPage(this, message == $"\"{sleepProbe}:close-undo\"");
            return;
        }
        var suffix = message.AsSpan(1 + sleepProbe.Length);
        const string prefix = ":capture:";
        if (suffix.Length == prefix.Length + 2 && suffix.StartsWith(prefix, StringComparison.Ordinal) &&
            suffix[^2] is >= '0' and <= '7' && suffix[^1] == '"')
        {
            object source = frame is null ? this : frame;
            var devices = (CaptureDevices)(suffix[^2] - '0');
            if (devices == CaptureDevices.None) captureSources.Remove(source);
            else captureSources[source] = devices;
            RefreshCapture();
            return;
        }
        var active = message == $"\"{sleepProbe}:busy\"";
        if (!active && message != $"\"{sleepProbe}:idle\"") return;
        object sourceFrame = frame is null ? this : frame;
        if (active) (busyFrames ??= []).Add(sourceFrame);
        else busyFrames?.Remove(sourceFrame);
        // Revoke an earlier answer while another frame or split pane is answering.
        sleepRevision++;
        if (active && !(Tab.Waiting && Tab.SharedPinUrl != null)) WakeIfNeeded(keepRunning: true);
    }

    // WebView2 supplies live audio state and can decline a suspend request. Its
    // permission and screen-picker events do not describe the lifetime of a stream.
    internal static string SleepProbeScript(string probe) => $$"""
            (() => {
              const draft = globalThis.__officeDrafts;
              const post = globalThis.chrome?.webview?.postMessage?.bind(globalThis.chrome.webview);
              const tracks = new Set(), sources = new WeakMap(), peers = new Set(), extra = new Set();
              let requesting = 0, last = null, lastDevices = 0;

              function activity() {
                let calling = false, sharing = false, devices = 0;
                for (const ref of tracks) {
                  const track = ref.deref();
                  if (!track || track.readyState === "ended") tracks.delete(ref);
                  else if (sources.get(track) === "screen") { sharing = true; devices |= 4; }
                  else {
                    calling = true;
                    if (track.kind === "video") devices |= 1;
                    if (track.kind === "audio") devices |= 2;
                  }
                }
                // Report live stream kinds only, never device names or media.
                if (devices !== lastDevices) {
                  lastDevices = devices;
                  try { post?.("{{probe}}:capture:" + devices); } catch {}
                }
                for (const ref of peers) {
                  const peer = ref.deref();
                  if (!peer || peer.connectionState === "closed") peers.delete(ref);
                  else if (["connecting", "connected", "disconnected"].includes(peer.connectionState)) {
                    calling ||= peer.getTransceivers().some(({currentDirection, sender, receiver}) =>
                      ((currentDirection === "sendrecv" || currentDirection === "sendonly") && sender.track?.readyState === "live") ||
                      ((currentDirection === "sendrecv" || currentDirection === "recvonly") && receiver.track?.readyState === "live"));
                  }
                }
                return calling ? "on a call" : sharing ? "recording the screen" : requesting ? "a question waiting" : null;
              }

              function changed() {
                const now = activity();
                if (now === last) return;
                last = now;
                try { post?.("{{probe}}:" + (now ? "busy" : "idle")); } catch {}
              }

              function observe(track, source) {
                if (sources.has(track)) return;
                sources.set(track, source);
                tracks.add(new WeakRef(track));
                track.addEventListener("ended", changed, { once: true });
              }

              function wrap(prototype, name, after) {
                const method = prototype?.[name];
                if (typeof method !== "function") return;
                prototype[name] = new Proxy(method, { apply(method, target, args) {
                  const result = Reflect.apply(method, target, args);
                  try { after(target, result); } catch {}
                  return result;
                } });
              }

              for (const [name, source] of [["getUserMedia", "device"], ["getDisplayMedia", "screen"]]) {
                wrap(globalThis.MediaDevices?.prototype, name, (_, result) => {
                  requesting++;
                  changed();
                  result.then(stream => {
                    requesting--;
                    for (const track of stream.getTracks()) observe(track, source);
                    changed();
                  }, () => { requesting--; changed(); });
                });
              }
              wrap(globalThis.MediaStreamTrack?.prototype, "stop", changed);
              wrap(globalThis.MediaStreamTrack?.prototype, "clone", (track, copy) => {
                if (sources.has(track)) observe(copy, sources.get(track));
                changed();
              });
              wrap(globalThis.MediaStream?.prototype, "clone", (stream, copy) => {
                const original = stream.getTracks();
                copy.getTracks().forEach((track, i) => {
                  if (sources.has(original[i])) observe(track, sources.get(original[i]));
                });
                changed();
              });

              const Peer = globalThis.RTCPeerConnection;
              if (Peer) {
                wrap(Peer.prototype, "close", changed);
                const observed = new Proxy(Peer, { construct(Peer, args, type) {
                  const peer = Reflect.construct(Peer, args, type);
                  peers.add(new WeakRef(peer));
                  for (const event of ["connectionstatechange", "signalingstatechange", "negotiationneeded", "track"])
                    peer.addEventListener(event, changed);
                  return peer;
                } });
                if (globalThis.webkitRTCPeerConnection === Peer) globalThis.webkitRTCPeerConnection = observed;
                globalThis.RTCPeerConnection = observed;
              }

              document.addEventListener("change", e => {
                if (!e.isTrusted) return;
                const el = e.composedPath()[0];
                if (el instanceof HTMLSelectElement || el instanceof HTMLInputElement &&
                    ["password","file","checkbox","radio"].includes(el.type)) extra.add(new WeakRef(el));
              }, true);
              Object.defineProperty(globalThis, "{{probe}}", { value: (mayPause = false, skipSilent = false) => {
                if (mayPause) return !activity() && !document.pictureInPictureElement &&
                  !globalThis.documentPictureInPicture?.window;
                if (typeof draft !== "function") return null;
                let typed = draft() === true;
                for (const ref of extra) {
                  const el = ref.deref();
                  if (!el || !el.isConnected) { extra.delete(ref); continue; }
                  if (el instanceof HTMLSelectElement) typed ||= [...el.options].some(o => o.selected !== o.defaultSelected);
                  else if (el.type === "checkbox" || el.type === "radio") typed ||= el.checked !== el.defaultChecked;
                  else typed ||= !!el.value && el.value !== el.defaultValue;
                }
                const busy = activity() ?? (document.pictureInPictureElement || globalThis.documentPictureInPicture?.window
                  ? "its video is out" : !skipSilent && [...document.querySelectorAll("audio, video")]
                    .some(m => !m.paused && !m.ended) ? "playing media" : null);
                return [typed, busy, globalThis.Notification?.permission === "granted", scrollX, scrollY];
              } });
            })();
            """;

    internal string? BusyReason()
    {
        if (disposed || Core == null) return "no page";
        if (suspending) return "still going to sleep";
        if (wakeForActivity) return "still waking up";
        if (WebInspectorOpen) return "a developer tool is open";
        if (PermissionPending) return "a question waiting";
        if (Loading) return "still loading";
        if (InPicture || owner.PageFillsScreen(this)) return "its video is out";
        if (Tab.PlayingAudio || Core.IsDocumentPlayingAudio) return "playing sound";
        return null;
    }

    internal bool LeftLongEnough(DateTimeOffset now, TimeSpan wait, bool pressure) =>
        Player.LeftLongEnough(Tab.LastLook, lastHeard, now, wait, pressure);

    internal bool HiddenLivePage => !visible && !disposed && !Tab.Suspended && Core != null;

    // Let WebView2 reclaim memory while a hidden document is still live. The
    // normal sleep interval, script execution and navigation history are unchanged.
    internal void UpdateMemoryTarget(DateTimeOffset now, bool enabled, bool cold = false)
    {
        if (disposed || suspending || Tab.Suspended) return;
        if (!enabled || visible || IsPeek || Loading || wakeForActivity || retryingWake ||
            Tab.PlayingAudio || Tab.Capture != CaptureDevices.None || busyFrames is { Count: > 0 } ||
            !LeftLongEnough(now, cold || reducedMemory ? TimeSpan.Zero : TimeSpan.FromSeconds(45), pressure: false) || WebInspectorOpen ||
            PermissionPending || InPicture || owner.IsFloating(this) || owner.PageFillsScreen(this) ||
            app.Prefs.KeepsAwake(Tab) || KeepPlayer)
        {
            RestoreMemoryTarget();
            return;
        }
        if (reducedMemory) return;
        try
        {
            if (Core is not { IsSuspended: false, IsDocumentPlayingAudio: false } core) return;
            core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            reducedMemory = true;
        }
        catch (Exception error) when (IsSleepRuntimeError(error)) { }
    }

    private void RestoreMemoryTarget()
    {
        if (!reducedMemory || disposed || Core is not { } core) return;
        try
        {
            // While suspended the runtime owns the target and restores it on Resume.
            if (!core.IsSuspended) core.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            reducedMemory = false;
        }
        catch (Exception error) when (IsSleepRuntimeError(error)) { }
    }

    internal ulong SleepDocument => currentNavigationId;
    internal (ulong Navigation, ulong Activity) SleepState => (SleepDocument, sleepRevision);

    internal async Task<SleepCheck?> CheckSleep(bool manualPin = false)
    {
        if (Core is not { } core || disposed) return null;
        var document = SleepState;
        try
        {
            if (core.IsSuspended)
                return wakeForActivity ? null : new SleepCheck(sleepHeldDraft, null, false, Tab.ScrollX, Tab.ScrollY, document.Activity);
            PruneMediaFrames();
            var script = $"globalThis.{sleepProbe}?.({(manualPin ? "false,true" : "")})";
            var frames = mediaFrames.Keys.ToArray();
            var timeout = TimeSpan.FromSeconds(2);
            string[] answers = frames.Length == 0
                ? [await core.ExecuteScriptAsync(script).WaitAsync(timeout)]
                : await Task.WhenAll(frames.Select(frame => frame.ExecuteScriptAsync(script))
                    .Prepend(core.ExecuteScriptAsync(script))).WaitAsync(timeout);
            bool Changed() => disposed || SleepState != document || frames.Length != mediaFrames.Count ||
                frames.Any(frame => !mediaFrames.ContainsKey(frame));
            if (Changed()) return null;
            var unanswered = 0;
            var typed = false;
            string? busy = null;
            bool notify = false;
            double x = 0, y = 0;
            for (var index = 0; index < answers.Length; index++)
            {
                if (index > 0 && manualPin && answers[index] == "null" && mediaFrames[frames[index - 1]].LoadedBlank)
                {
                    unanswered++;
                    continue;
                }
                using var result = JsonDocument.Parse(answers[index]);
                var fields = result.RootElement;
                if (fields.ValueKind != JsonValueKind.Array || fields.GetArrayLength() != 5) return null;
                typed |= fields[0].GetBoolean();
                busy ??= fields[1].GetString();
                if (index != 0) continue;
                notify = fields[2].GetBoolean();
                x = fields[3].GetDouble();
                y = fields[4].GetDouble();
            }
            if (unanswered > 0)
            {
                // Spotify mixes ordinary about:blank children with an empty
                // sandbox that cannot run the probe. Match the parent's view
                // of both sets before exempting only the unresponsive ones.
                var answered = frames.Where((frame, i) => mediaFrames[frame].LoadedBlank && answers[i + 1] != "null");
                var siblings = answered.Select(frame => frame.ExecuteScriptAsync("""
                    location.href === 'about:blank' && !!window.frameElement &&
                      (!frameElement.hasAttribute('sandbox') || frameElement.sandbox.contains('allow-scripts'))
                    """)).ToArray();
                var parent = core.ExecuteScriptAsync($$"""
                    (() => {
                      const blank = [...document.querySelectorAll('iframe')].filter(frame =>
                        frame.contentDocument?.URL === 'about:blank');
                      if (blank.length !== {{siblings.Length + unanswered}}) return false;
                      const missing = blank.filter(frame => frame.hasAttribute('sandbox') && !frame.sandbox.contains('allow-scripts'));
                      return missing.length === {{unanswered}} && missing.every(frame => {
                        const body = frame.contentDocument.body;
                        return body && !body.hasChildNodes() && !body.isContentEditable &&
                          !frame.offsetWidth && !frame.offsetHeight;
                      });
                    })()
                    """);
                var checks = await Task.WhenAll(siblings.Append(parent)).WaitAsync(timeout);
                if (Changed() || checks.Any(answer => answer != "true")) return null;
            }
            return new SleepCheck(typed, busy, notify, x, y, document.Activity);
        }
        catch (Exception error) when (IsSleepRuntimeError(error) || error is JsonException or TimeoutException or ArgumentException)
        { return null; }
    }

    internal async Task<bool> HushHiddenPage(Func<bool> stillHidden)
    {
        try
        {
            if (disposed || Core is not { IsSuspended: false } core || InPicture ||
                owner.IsFloating(this) || !(Tab.PlayingAudio || core.IsDocumentPlayingAudio)) return false;
            var document = SleepState;
            var check = await CheckSleep();
            if (!stillHidden() || disposed || SleepState != document || InPicture || owner.IsFloating(this) ||
                check is not { Busy: null or "playing media" }) return false;
            var primary = CurrentPlayer();
            var results = await Task.WhenAll(MediaDocuments().Select(media => RunMediaScript(media.Run,
                $"globalThis.{sleepProbe}?.(true) ? ({PlayerCommand("hush", media, media == primary)}) : 0")));
            return results.Any(result => int.TryParse(result, out var count) && count > 0);
        }
        catch (Exception error) when (IsSleepRuntimeError(error)) { return false; }
    }

    // A native suspension preserves history, arbitrary inner scroll positions,
    // document state and session storage without copying them out of WebView2.
    internal Task Suspend() => owner.PutToSleep(Tab, manual: true);

    internal async Task<bool> SuspendChecked(SleepCheck check, Func<bool> stillEligible)
    {
        var document = SleepState;
        if (visible || check.Revision != document.Activity || BusyReason() != null || Core is not { } core) return false;
        return await SuspendPage(core, document, check, stillEligible);
    }

    private async Task<bool> SuspendPage(CoreWebView2 core, (ulong Navigation, ulong Activity) document, SleepCheck? check,
        Func<bool>? stillEligible = null)
    {
        if (suspending) return false;
        suspending = true;
        try
        {
            if (core.IsSuspended) return false;
            if (check is { } state)
            {
                Tab.ScrollX = state.X;
                Tab.ScrollY = state.Y;
                if (!Tab.Private) app.Dirty();
                sleepHeldDraft = state.Typed;
            }
            // Hand memory management back to the suspend/resume pair first.
            RestoreMemoryTarget();
            var success = await core.TrySuspendAsync();
            if (disposed || !success || !core.IsSuspended) return false;
            Tab.Suspended = true;
            sleepNeedsRefresh = true;
            if (visible || stillEligible?.Invoke() == false || (check.HasValue ? SleepState != document : !Tab.Waiting))
            {
                WakeIfNeeded(keepRunning: true);
                return false;
            }
            // A displaced pin can be parked in the middle of navigation.
            // Its loading indicators must not wait for a suspended renderer.
            if (Tab.Waiting && Loading)
            {
                Loading = false;
                SetDocumentLoad(null);
            }
            if (!IsPeek)
            {
                PutAwayPlayer();
                app.ForgetMediaKeys(this);
                _ = ParkPreview();
            }
            owner.PageChanged(this);
            return true;
        }
        catch (Exception error) when (IsSleepRuntimeError(error)) { return false; }
        finally { suspending = false; }
    }

    private static bool IsSleepRuntimeError(Exception error) =>
        error is COMException or InvalidOperationException or NotSupportedException or NotImplementedException;

    private void WakeIfNeeded(bool keepRunning = false)
    {
        if (Core is not { } core) return;
        RestoreMemoryTarget();
        wakeForActivity |= keepRunning;
        if (!TryWake(core) && !retryingWake) _ = RetryWake(core, currentNavigationId);
    }

    private bool TryWake(CoreWebView2 core)
    {
        try
        {
            if (core.IsSuspended)
            {
                sleepNeedsRefresh = true;
                core.Resume();
                if (core.IsSuspended) return false;
            }
        }
        catch (Exception error) when (IsSleepRuntimeError(error)) { return false; }

        Tab.Suspended = false;
        ReleaseSleepingPreview();
        wakeForActivity = false;
        // Showing the controller can resume it before this handler runs.
        if (notice.Text == WakeFailure) notice.Clear();
        if (sleepNeedsRefresh)
        {
            sleepNeedsRefresh = false;
            try { RefreshAfterWake(); }
            catch (Exception error) when (IsSleepRuntimeError(error)) { }
        }
        return true;
    }

    private async Task RetryWake(CoreWebView2 core, ulong navigation)
    {
        retryingWake = true;
        try
        {
            await Task.Delay(350);
            if (disposed || (!visible && !wakeForActivity) || currentNavigationId != navigation || core != Core) return;
            if (!TryWake(core) && visible)
            {
                ShowTrouble(WakeFailure);
                owner.PageChanged(this);
            }
        }
        finally { retryingWake = false; }
    }

    private void RefreshAfterWake()
    {
        sleepHeldDraft = false;
        RefreshPullRequestStatus();
        RefreshMediaSettings();
        RefreshInputSettings();
        if (Core is { } core) _ = RefreshScrolledVideo(core);
        _ = ApplyCustomFilters();
    }
}

internal sealed partial class App
{
    internal bool LastRegularWindowHidden(BrowserWindow owner) =>
        !windows.Any(window => window != owner && window.IsVisible && !window.IsClosed &&
            !window.PrivateWindow && !window.Transient && !window.IsTucked);

    internal BrowserWindow[] HiddenRegularWindows() => windows.Where(window =>
        !window.IsVisible && !window.IsClosed && !window.PrivateWindow && !window.Transient && !window.IsTucked).ToArray();
}

internal sealed partial class BrowserWindow
{
    private sealed record ReleasedPage(string Address, string Profile, BitmapSource? Picture);
    private readonly ConditionalWeakTable<Tab, ReleasedPage> releasedPages = new();

    private void RestoreReleasedPage(TabPage page)
    {
        var tab = page.Tab;
        if (!releasedPages.TryGetValue(tab, out var saved)) return;
        releasedPages.Remove(tab);
        if (saved.Address == tab.Url && saved.Profile == page.RuntimeProfile && !tab.Private)
            _ = page.RestoreReleasedDocument(saved.Picture);
        else tab.Suspended = false;
    }

    private bool MayReleasePage(Tab tab) =>
        !PrivateWindow && !Transient && !MirrorsTabs && !IsVisiblePane(tab) &&
        !peekStacks.ContainsKey(tab.Id) && !SavedSteps(tab, true).Any() && !SavedSteps(tab, false).Any() &&
        !browser.Session.Spaces.Any(space => space.Splits.Any(split => split.Contains(tab.Id)) ||
            space.Tabs.Any(child => child.OpenedFrom == tab.Id || child.LinkOpener == tab.Id));

    private bool IsVisiblePane(Tab tab) => browser.Space.Panes.Contains(tab.Id);

    private Task? inactiveCheck;
    private int visibilityVersion;
    internal Func<bool>? ConfirmDraftSleepForTest { get; set; }
    internal Action<Tab>? HiddenSleepStartedForTest { get; set; }
    internal TimeSpan? SleepAfterForTest { get; set; }

    // Keep recent pages warm during a burst of switches. A shared renderer
    // may retain every page's working set while even one hidden view is
    // still at Normal, so revisit the warm set once switching settles.
    private const int WarmBackgroundPages = 3;
    private bool trimRecent;
    private int trimDeferrals;
    private readonly DispatcherTimer settlePages = new(DispatcherPriority.ContextIdle)
        { Interval = TimeSpan.FromMilliseconds(650) };

    internal void ScheduleMemoryBudget()
    {
        if (closed || !Prefs.SleepTabs) return;
        settlePages.Stop();
        trimRecent = false;
        trimDeferrals = 0;
        settlePages.Start();
    }

    private void ReduceColdPages()
    {
        settlePages.Stop();
        if (closed || app.IsExiting || !Prefs.SleepTabs) return;
        // A shared renderer can be compositing the visible page while we
        // trim a hidden one. Give the gesture time to finish, but keep the
        // budget bounded even during a continuous scroll.
        if (app.WheelActive && trimDeferrals < 2)
        {
            trimDeferrals++;
            settlePages.Start();
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (!trimRecent)
        {
            trimRecent = true;
            settlePages.Start();
            if (web.Count <= WarmBackgroundPages) return;
            foreach (var page in web.Values.Where(page => page.HiddenLivePage)
                .OrderByDescending(page => page.Tab.LastLook).Skip(WarmBackgroundPages))
                page.UpdateMemoryTarget(now, enabled: true, cold: true);
            return;
        }
        foreach (var page in web.Values)
            if (page.HiddenLivePage) page.UpdateMemoryTarget(now, enabled: true, cold: true);
    }

    private void SetupSleep()
    {
        settlePages.Tick += (_, _) => ReduceColdPages();
        WatchCloseUndo();
        foreach (var tab in browser.Session.Spaces.SelectMany(space => space.Tabs).Where(tab => tab.Awake))
            Prefs.KeepAwake(tab, true);
        Loaded += (_, _) =>
        {
            if (!app.IsTest) _ = Dispatcher.BeginInvoke(() => _ = SleepOldTabs());
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsLoaded || closed || app.IsExiting) return;
            var version = ++visibilityVersion;
            if (IsVisible)
            {
                foreach (var id in browser.Space.Panes) web.GetValueOrDefault(id)?.SetVisible(SplitPaneIsVisible(id));
                return;
            }
            if (PrivateWindow || Transient || IsTucked) return;
            foreach (var id in browser.Space.Panes) web.GetValueOrDefault(id)?.SetVisible(false);
            _ = SleepHidden(version);
        };
    }

    private Task<bool>[] HushHiddenTabs(Func<bool> lastWindow)
    {
        var version = visibilityVersion;
        bool StillHidden() => version == visibilityVersion && !closed && !IsVisible && !IsTucked && lastWindow();
        return web.Values.Select(page => page.HushHiddenPage(StillHidden)).ToArray();
    }

    private async Task SleepHidden(int version)
    {
        bool StillHidden() => !closed && !app.IsExiting && !IsVisible && !IsTucked && visibilityVersion == version;
        bool LastWindow() => StillHidden() && app.LastRegularWindowHidden(this);
        // An earlier window may still be playing because a sibling remained visible.
        var hushed = LastWindow() && (await Task.WhenAll(app.HiddenRegularWindows()
            .SelectMany(window => window.HushHiddenTabs(LastWindow)))).Any(result => result);
        if (!StillHidden() || !Prefs.SleepTabs) return;
        await CheckWhenHidden();
        if (hushed && StillHidden())
        {
            // WebView2 can still report audio for a moment after pausing.
            await Task.Delay(TimeSpan.FromSeconds(2));
            await CheckWhenHidden();
        }
        if (StillHidden() && web.Values.Any(page => page.Loading))
        {
            await Task.Delay(TimeSpan.FromSeconds(15));
            await CheckWhenHidden();
        }

        async Task CheckWhenHidden()
        {
            if (inactiveCheck is { IsCompleted: false } current) await current;
            if (StillHidden()) await SleepOldTabs();
        }
    }

    private async Task SleepOldTabs()
    {
        var now = DateTimeOffset.UtcNow;
        var pressure = SleepResources.Pressure();
        app.ReleaseKeptPanelsForMemoryPressure(pressure);
        await CheckInactive(now, SleepResources.Saving, pressure);
        await app.CheckPageMemoryBudget(now);
    }

    internal IEnumerable<(TabPage Page, uint Frame)> ResidentMainFrames()
    {
        foreach (var target in web.Values)
        {
            uint id;
            try { id = target.Core is { IsSuspended: false } core ? core.FrameId : 0; }
            catch (Exception error) when (error is InvalidOperationException or COMException or NotSupportedException) { continue; }
            if (id > 0) yield return (target, id);
        }
    }

    internal bool CanSleepForBudget(Tab tab, DateTimeOffset now) =>
        !tab.Private && now - tab.LastLook >= TimeSpan.FromMinutes(5) && AwakeReason(tab, manual: false, onScreen: true) == null;

    internal Task CheckInactive(DateTimeOffset now, bool energySaver, MemoryPressure pressure)
    {
        if (closed || Transient || app.IsExiting) return Task.CompletedTask;
        if (inactiveCheck is { IsCompleted: false } current) return current;
        return inactiveCheck = CheckInactiveCore(now, energySaver, pressure);
    }

    private async Task CheckInactiveCore(DateTimeOffset now, bool energySaver, MemoryPressure pressure)
    {
        try
        {
            if (Prefs.SleepTabs)
            {
                var delay = app.IsTest && pressure == MemoryPressure.Normal && SleepAfterForTest is { } interval
                    ? interval : Sleep.Wait(Prefs, energySaver, pressure);
                var urgent = pressure != MemoryPressure.Normal;
                var hidden = !IsVisible && !IsTucked;
                var version = visibilityVersion;
                bool Continue() => !closed && !app.IsExiting && Prefs.SleepTabs &&
                    (!hidden || !IsVisible && !IsTucked && visibilityVersion == version);
                // Skip sleeping controllers before sorting and checking workspace
                // membership. A runtime-initiated wake can precede our own flag.
                var pending = web.Values.Where(page => (hidden || page.LeftLongEnough(now, delay, urgent)) &&
                    (!page.Tab.Suspended || page.Core?.IsSuspended == false))
                    .OrderBy(page => page.Tab.LastLook).ToArray();
                foreach (var page in pending)
                {
                    if (!Continue()) break;
                    if (!hidden && !page.LeftLongEnough(now, delay, urgent)) continue;
                    if (hidden && app.IsTest) HiddenSleepStartedForTest?.Invoke(page.Tab);
                    var timedOut = false;
                    try
                    {
                        await PutToSleep(page.Tab, mayContinue: () => !timedOut && Continue())
                            .WaitAsync(TimeSpan.FromSeconds(3));
                    }
                    catch (TimeoutException) { timedOut = true; }
                }
            }
            if (closed || app.IsExiting) return;
            foreach (var page in web.Values) page.UpdateMemoryTarget(now, Prefs.SleepTabs);
            if (Prefs.CloseAfterHours > 0) await CloseLeftAlone(now);
        }
        catch (Exception error) when (error is InvalidOperationException or COMException) { }
    }

    private Workspace? SpaceHolding(Tab tab) => browser.Session.Spaces.Find(space => space.Tabs.Contains(tab));

    private string? BusyTab(Workspace space, Tab tab)
    {
        if (app.Fetches.Running(space.Profile).Any(item => item.SourceTab == tab.Id)) return "downloading";
        if (documents.TryGetValue(tab.Id, out var document) && document.HasChanges) return "holding something typed";
        var current = browser.Space;
        if (current.Tabs.Any(child => child.LinkOpener == tab.Id && current.Panes.Contains(child.Id)))
            return "the page on screen came from it";
        return web.GetValueOrDefault(tab.Id)?.BusyReason();
    }

    private string? AwakeReason(Tab tab, bool manual, bool onScreen, bool notify = false)
    {
        if (closed || app.IsExiting || SpaceHolding(tab) is not { } space) return "gone";
        if (!manual && !Prefs.SleepTabs) return "sleep disabled";
        var here = space == browser.Space && IsVisible;
        if (Sleep.Reason(tab, Prefs, onScreen && here && space.Panes.Contains(tab.Id), here, manual, notify)
            is { } why) return why;
        if (!web.TryGetValue(tab.Id, out var page)) return "no page";
        if (page.Core?.IsSuspended == true) return "already asleep";
        return BusyTab(space, tab);
    }

    internal void SleepFront()
    {
        if (Active is { } tab) SleepByHand(tab);
    }

    internal async void SleepByHand(Tab tab)
    {
        var reason = await PutToSleep(tab, manual: true, leaveFront: browser.Space.Panes.Contains(tab.Id), releaseReadOnly: true);
        if (!closed && reason != null && reason != "cancelled") Status("Stays awake — " + reason);
    }

    private Guid? leavingForSleep;

    internal async Task<string?> PutToSleep(Tab tab, bool manual = false, bool leaveFront = false,
        Func<bool>? mayContinue = null, bool releaseReadOnly = false)
    {
        if (AwakeReason(tab, manual, !leaveFront) is { } initial) return initial;
        var page = web[tab.Id];
        var document = page.SleepState;
        var touched = tab.LastLook;
        bool SamePage() => !closed && !app.IsExiting && mayContinue?.Invoke() != false &&
            !page.IsDisposed && page.SleepDocument == document.Navigation &&
            tab.LastLook == touched && web.GetValueOrDefault(tab.Id) == page;
        bool StillCurrent() => SamePage() && page.SleepState == document;
        // A video-only preview can be unmuted at full volume. For explicit pin
        // sleep, BusyReason checks actual WebView audio before and after each
        // probe. Keep the more conservative media check for automatic sleep.
        var manualPin = manual && tab.IsPin;
        if (await page.CheckSleep(manualPin) is not { } check) return "the page didn't answer";
        if (!StillCurrent()) return "page changed";
        if (check.Busy != null) return check.Busy;
        if (AwakeReason(tab, manual, !leaveFront, check.MayNotify) is { } blocked) return blocked;
        var approved = false;
        if (check.Typed && !Prefs.AllowsTypedSleep(tab))
        {
            if (!manual) return "holding something typed";
            approved = app.IsTest ? ConfirmDraftSleepForTest?.Invoke() == true :
                MessageBox.Show(this, "This page may have text that isn’t saved yet. Put it to sleep anyway?",
                    "Put Tab to Sleep?", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            if (!approved) return "cancelled";
        }
        if (!StillCurrent()) return "page changed";
        if (leaveFront)
        {
            if (!browser.Space.Panes.Contains(tab.Id)) return "page changed";
            var before = browser.TabToLeaveFor(tab, sleeping: true);
            // Draw synchronously probes departing video panes for automatic PiP.
            // A sleep command should never start a competing lift for this pane.
            leavingForSleep = tab.Id;
            try
            {
                if (before == null) OpenTab();
                else Select(before, focus: false);
            }
            finally { leavingForSleep = null; }
            touched = tab.LastLook;
        }
        var release = manual && releaseReadOnly && !check.Typed && !check.MayNotify &&
            MayReleasePage(tab) && await page.CanReleaseDocument();
        // A video page may remove or replace child frames on visibilitychange.
        // Re-probe the entire hidden page after that change. Never carry a
        // successful check across navigation, reselection or changed activity.
        var retries = manualPin && leaveFront ? 3 : 0;
        SleepCheck last;
        for (var attempt = 0; ; attempt++)
        {
            if (attempt > 0) await Task.Delay(40 * attempt);
            if (!SamePage() || leaveFront && IsVisiblePane(tab)) return "page changed";
            if (retries > 0) document = page.SleepState;
            if (await page.CheckSleep(manualPin) is not { } probe || !StillCurrent())
            {
                if (attempt < retries && SamePage()) continue;
                return "page changed";
            }
            last = probe;
            if (last.Busy != null) return last.Busy;
            if (last.Typed && !approved && !Prefs.AllowsTypedSleep(tab)) return "holding something typed";
            if (AwakeReason(tab, manual, true, last.MayNotify) is { } reason) return reason;
            if (await page.SuspendChecked(last, StillCurrent)) break;
            if (attempt >= retries || !SamePage()) return "the page is still busy";
        }
        if (tab.IsPin && tab.Suspended) pinSleepUpdates.GetValueOrDefault(tab.Id)?.Invoke();
        if (release && !last.Typed && !last.MayNotify && StillCurrent() && MayReleasePage(tab) &&
            page.Core is { IsSuspended: true } && !tab.Private && !tab.IsPin)
        {
            releasedPages.AddOrUpdate(tab, new(tab.Url, page.RuntimeProfile, page.PreviewImage));
            web.Remove(tab.Id);
            tab.Waiting = true;
            if (!app.SavesSignInBeforeDisposing(this, page)) page.Dispose();
            DrawChrome();
        }
        return null;
    }

    private void AddKeepAwake(Panel panel, TabPage target)
    {
        if (!Prefs.KeepsSitesAwake || target.Tab.AwakeHost is not { } host) return;
        SiteCardMenu.AddSwitch(panel, "Keep This Site Awake", Prefs.KeepsAwake(target.Tab), toggle =>
        {
            if (target.IsDisposed || target.Tab.AwakeHost != host) return;
            Prefs.KeepAwake(target.Tab, toggle.IsChecked == true);
            app.Dirty();
            DrawChrome();
        }, help: target.Tab.Private ? "Only in this private tab, until it closes. Uses more memory." :
            "Prevents sleep and automatic closure. You can still close the tab.");
    }
}

internal sealed partial class App
{
    private DateTimeOffset nextMemoryBudget;

    internal void ReleaseKeptPanelsForMemoryPressure(MemoryPressure pressure)
    {
        if (!Prefs.SleepTabs || pressure != MemoryPressure.Critical) return;
        foreach (var window in windows.Where(window => !window.IsClosed && !window.Transient))
            window.ReleaseKeptWebPanelForMemoryPressure();
    }

    internal async Task CheckPageMemoryBudget(DateTimeOffset now)
    {
        var choice = Prefs.OpenPageMemoryBudget;
        if (exiting || !Prefs.SleepTabs || choice == PageMemoryBudget.Off || now < nextMemoryBudget) return;
        nextMemoryBudget = now.AddMinutes(1);
        var limit = SleepResources.PhysicalMemory() / (choice == PageMemoryBudget.Quarter ? 4ul : 2ul);
        await EnforcePageMemoryBudget(now, choice, limit);
    }

    internal async Task EnforcePageMemoryBudget(DateTimeOffset now, PageMemoryBudget choice, ulong limit)
    {
        if (limit == 0 || choice == PageMemoryBudget.Off) return;
        try
        {
            while (!exiting && Prefs.SleepTabs && Prefs.OpenPageMemoryBudget == choice)
            {
                var processes = await Runtime.GetProcessExtendedInfosAsync().WaitAsync(TimeSpan.FromSeconds(4));
                if (exiting || !Prefs.SleepTabs || Prefs.OpenPageMemoryBudget != choice) return;
                var frames = windows.Where(window => !window.IsClosed && !window.Transient)
                    .SelectMany(window => window.ResidentMainFrames().Select(frame => (Window: window, frame.Page, frame.Frame)))
                    .ToLookup(frame => frame.Frame);
                var groups = new List<(BrowserWindow Window, Tab Tab)[]>();
                ulong used = 0;
                foreach (var renderer in processes.Where(process => process.ProcessInfo.Kind == CoreWebView2ProcessKind.Renderer))
                {
                    var matchingTabs = renderer.AssociatedFrameInfos.SelectMany(info => frames[info.FrameId])
                        .Select(frame => (frame.Window, frame.Page.Tab)).Distinct().ToArray();
                    if (matchingTabs.Length == 0) continue;
                    try
                    {
                        using var process = System.Diagnostics.Process.GetProcessById(renderer.ProcessInfo.ProcessId);
                        used += (ulong)Math.Max(process.WorkingSet64, 0);
                    }
                    catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
                    { continue; }
                    groups.Add(matchingTabs);
                }
                // Most samples are under budget. Defer WebView activity and
                // workspace checks until we actually need to free memory.
                if (used <= limit) return;
                var tabs = groups.OrderBy(group => group.Max(member => member.Tab.LastLook))
                    .FirstOrDefault(group => group.All(member => member.Window.CanSleepForBudget(member.Tab, now)));
                if (tabs == null) return;
                var slept = false;
                foreach (var (window, tab) in tabs)
                {
                    if (exiting || Prefs.OpenPageMemoryBudget != choice || !window.CanSleepForBudget(tab, now)) break;
                    if (await window.PutToSleep(tab) != null) break;
                    slept = true;
                }
                // A renderer can retain its working set after suspension. Re-read
                // frame ownership and keep going only while a new candidate went
                // to sleep, so one pass cannot spin on the same live page.
                if (!slept) return;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException or TimeoutException) { }
    }
}

internal sealed partial class WpfSettings
{
    private void AddSleepSettings(string query, Func<string, bool> found)
    {
        tabSleepFocus = null;
        const string budgetTitle = "Limit memory of open pages";
        const string budgetHelp = "Sleeps older background tabs when open pages exceed this share of physical memory.";
        if ((Prefs.SleepTabs || query.Length != 0) &&
            found(budgetTitle + " tabs.sleep.limit memory saver ram budget background " + budgetHelp))
        {
            var budget = Picker(budgetTitle, BudgetLabel(Prefs.OpenPageMemoryBudget),
                Enum.GetValues<PageMemoryBudget>().Select<PageMemoryBudget, (string, Action?)>(option =>
                    (BudgetLabel(option), () => { Prefs.OpenPageMemoryBudget = option; Changed(); Render(); })));
            budget.IsEnabled = Prefs.SleepTabs;
            Row(budgetTitle, budget, presentation: ("moon.zzz",
                Prefs.SleepTabs ? budgetHelp : "Only when tabs are set to sleep"));
        }
        static string BudgetLabel(PageMemoryBudget option) => option switch
        {
            PageMemoryBudget.Quarter => "A quarter of this PC's memory",
            PageMemoryBudget.Half => "Half of this PC's memory",
            _ => "Off"
        };
        var saving = new TabSettingLine("tabs.sleep.selfSaving", SelfSavingSleepTitle, Prefs.SleepsSelfSaving,
            value => Prefs.SleepsSelfSaving = value, "Google Docs Sheets Slides autosave typed forms",
            Prefs.SleepTabs ? null : "Only when tabs are set to sleep");
        var showPace = query.Length == 0 || found($"{TabSleepTitle} How soon tabs sleep tabs.sleep tabs.sleep.pace " +
            "background idle memory discard suspend ram never later normal sooner");
        if (showPace)
        {
            var active = Prefs.SleepTabs ? Prefs.SleepAfterMinutes : 0;
            var panel = new StackPanel();
            System.Windows.Automation.AutomationProperties.SetAutomationId(panel, "tabs.sleep");
            var segments = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
            foreach (var (minutes, title) in new (int, string)[]
            {
                (0, "Never"), ((int)SleepPace.Later, "Later"), ((int)SleepPace.Normal, "Normal"), ((int)SleepPace.Sooner, "Sooner")
            })
            {
                var button = Design.Button(Design.Text(title, minutes == active ? "Ink" : "Muted", 11.5), title, () =>
                {
                    if (minutes == active) return;
                    Prefs.SleepTabs = minutes != 0;
                    if (minutes > 0) Prefs.SleepAfterMinutes = minutes;
                    Changed();
                    Render();
                    if (tabSleepFocus is { IsVisible: true } selected) selected.Focus();
                }, minutes == active ? "Ground" : "Wash");
                System.Windows.Automation.AutomationProperties.SetItemStatus(button, minutes == active ? "Selected" : "");
                button.MinHeight = 24;
                button.Padding = new Thickness(3, 3, 3, 3);
                button.Tag = new CornerRadius(7);
                segments.Children.Add(button);
                if (minutes == active) tabSleepFocus = button;
            }
            var track = new Border
            {
                Child = segments, CornerRadius = new CornerRadius(9), Padding = new Thickness(2)
            };
            Design.Use(track, Border.BackgroundProperty, "Wash");
            var choices = new Grid();
            choices.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 340 });
            choices.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            choices.Children.Add(track);
            var detail = Design.Text(active switch
            {
                0 => "Every tab keeps its page, however long you leave it.",
                120 => "After two hours away, a tab rests and wakes when you go back to it.",
                30 => "After half an hour away, a tab rests and wakes when you go back to it.",
                10 => "After ten minutes away, a tab rests and wakes when you go back to it.",
                _ => $"After {active} minutes away, a tab rests and wakes when you go back to it."
            }, "Muted", 11);
            detail.Margin = new Thickness(0, 6, 0, 0);
            detail.TextWrapping = TextWrapping.Wrap;
            panel.Children.Add(choices);
            panel.Children.Add(detail);
            if (Prefs.SleepTabs)
            {
                var option = TabLine(saving);
                option.Margin = new Thickness(0, 8, 0, 0);
                panel.Children.Add(option);
            }
            Row(TabSleepTitle, panel, wide: true);
        }
        if (query.Length != 0 && (!showPace || !Prefs.SleepTabs) && found($"{saving.Title} {saving.Key} {saving.Words}"))
        {
            var (symbol, detail) = RowPresentation(saving.Title);
            Row(saving.Title, TabLineToggle(saving), presentation: (symbol, saving.Needs ?? detail));
        }
        if (!found("Close tabs you leave alone tabs.close.after archive inactive tabs auto close clean up")) return;
        string Life(TabLife time) => time switch
        {
            TabLife.Never => "Never", TabLife.HalfDay => "After 12 hours", TabLife.Day => "After a day",
            TabLife.Week => "After a week", TabLife.Month => "After a month", _ => $"After {(int)time} hours"
        };
        Row("Close tabs you leave alone", Picker("Close tabs you leave alone", Life((TabLife)Prefs.CloseAfterHours),
            Enum.GetValues<TabLife>().Select<TabLife, (string, Action?)>(time =>
                (Life(time), () => { Prefs.CloseAfterHours = (int)time; Changed(); Render(); }))));
    }

    private Button? tabSleepFocus;
}
