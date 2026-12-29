using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal readonly record struct PlaybackPosition(double Position, double Duration, double? Volume = null);

internal static class YouTubeAmbientCookie
{
    // Only signal that a readable preference exists. Cookie contents stay in the
    // current WebView2 profile, outside the page-to-host message channel.
    internal const string Script = """
        (() => {
          if (window !== window.top || location.protocol !== 'https:' ||
              !['youtube.com','www.youtube.com','m.youtube.com','music.youtube.com'].includes(location.hostname)) return;
          const post = globalThis.chrome?.webview?.postMessage?.bind(globalThis.chrome.webview);
          if (!post) return;
          function syncChoice() {
            try { if (/(?:^|;\s*)PREF=/.test(document.cookie)) post('__SEARCH_PLAYER_KEY__:ambient'); } catch {}
          }
          syncChoice();
          document.addEventListener('yt-navigate-start', syncChoice, true);
        })();
        """;

    internal static async Task Apply(CoreWebView2CookieManager manager, Uri address, Func<bool> current)
    {
        try
        {
            var cookies = await manager.GetCookiesAsync(address.AbsoluteUri);
            if (!current()) return;
            // Prefer a shared domain choice over a host-only copy, and never
            // modify a preference hidden from this page or scoped to another path.
            var preference = cookies.Where(cookie => cookie.Name == "PREF" && !cookie.IsHttpOnly &&
                    YouTubeAmbient.VisibleTo(address, cookie.Domain, cookie.Path))
                .OrderByDescending(cookie => cookie.Domain.StartsWith('.')).FirstOrDefault();
            if (preference == null || YouTubeAmbient.WithShortsChoice(preference.Value) is not { } updated) return;
            preference.Value = updated;
            manager.AddOrUpdateCookie(preference);
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or
            NotSupportedException or OperationCanceledException) { }
    }
}

internal static class LiveRate
{
    // Keep a player that nudges its speed near 1x on the same playback path
    // when it catches up. YouTube also returns to 1x after a hold for 2x.
    // Allocate state only after the first such change, and only for that element.
    internal const string Script = """
        (() => {
          const media = HTMLMediaElement.prototype;
          const native = Object.getOwnPropertyDescriptor(media, 'playbackRate');
          if (!native?.configurable || !native.get || !native.set) return;
          const youtube = /(^|\.)youtube(-nocookie)?\.com$/.test(location.hostname);
          const beside = 1.0001;
          let nudged;
          const speed = {
            get playbackRate() {
              const actual = native.get.call(this);
              return nudged?.get(this) && Math.abs(actual - beside) < 1e-9 ? 1 : actual;
            },
            set playbackRate(value) {
              const rate = +value;
              const adjusted = rate === 1 && nudged?.has(this);
              native.set.call(this, adjusted ? beside : rate);
              if (nudged?.has(this) || (rate !== 1 && (youtube || Math.abs(rate - 1) <= 0.1)))
                (nudged ??= new WeakMap()).set(this, adjusted);
            }
          };
          Object.defineProperty(media, 'playbackRate', {
            ...Object.getOwnPropertyDescriptor(speed, 'playbackRate'), enumerable: native.enumerable
          });
        })();
        """;
}

internal sealed partial class TabPage
{
    private sealed class MediaDocument(Func<string, Task<string>> Execute)
    {
        internal readonly Func<string, Task<string>> Run = Execute;
        internal MediaSnapshot? Snapshot;
        internal int Revision;
        internal int Started;
        internal bool Held;
        internal bool LoadedBlank;

        internal bool Reset()
        {
            var changed = Snapshot != null || Held;
            Revision++;
            Snapshot = null;
            Held = false;
            Started = 0;
            return changed;
        }
    }

    private sealed record MediaSnapshot(string DocumentId, bool Playing, bool Ready, string Title, string Artist,
        bool Previous, bool Next);
    internal readonly record struct PlayerTrack(string Title, string Artist, bool Previous, bool Next);

    private static readonly Lazy<string> PlayerScript = new(() =>
    {
        using var stream = typeof(TabPage).Assembly.GetManifestResourceStream("Search.Windows.Assets.Player.js")!;
        using var reader = new StreamReader(stream);
        return LiveRate.Script + "\n" + YouTubeAmbientCookie.Script + "\n" + reader.ReadToEnd();
    });

    private readonly Dictionary<CoreWebView2Frame, MediaDocument> mediaFrames = [];
    private readonly string playerChannel = "__searchPlayer" + Guid.NewGuid().ToString("N");
    private MediaDocument? mainMedia;
    private bool noisy;
    private DateTimeOffset? lastHeard;
    private int playerRevision;
    private int mediaOrder;
    // Reserve the row immediately when pausing, but keep the previous
    // transport action until every frame has acknowledged the command.
    private bool? pausedBeforeCommand;
    internal bool PausedForDisplay => pausedBeforeCommand ?? owner.Players.IsPaused(Tab.Id);

    private IEnumerable<MediaDocument> MediaDocuments() =>
        mainMedia is { } main ? mediaFrames.Values.Prepend(main) : mediaFrames.Values;

    private async Task InstallPlayer(CoreWebView2 core)
    {
        var main = mainMedia = new(core.ExecuteScriptAsync);
        core.WebMessageReceived += (_, args) => ReadPlayer(main, args);
        core.FrameCreated += MediaFrameCreated;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            PlayerScript.Value.Replace("__SEARCH_PLAYER_KEY__", playerChannel, StringComparison.Ordinal));
    }

    private void MediaFrameCreated(object? sender, CoreWebView2FrameCreatedEventArgs args)
    {
        var frame = args.Frame;
        var media = new MediaDocument(frame.ExecuteScriptAsync);
        if (disposed || !mediaFrames.TryAdd(frame, media)) return;
        if (sender is CoreWebView2)
        {
            // Only the main document can confirm an immediate child's sandbox
            // and contents when WebView2 refuses to execute scripts in it.
            ulong? blankNavigation = null;
            frame.NavigationStarting += (_, navigation) =>
            {
                media.LoadedBlank = false;
                blankNavigation = navigation.Uri == "about:blank" ? navigation.NavigationId : null;
            };
            frame.NavigationCompleted += (_, navigation) =>
                media.LoadedBlank = navigation.IsSuccess && navigation.NavigationId == blankNavigation;
        }
        frame.ContentLoading += (_, _) => ClearMediaDocument(media);
        frame.Destroyed += (_, _) =>
        {
            mediaFrames.Remove(frame);
            ClearMediaDocument(media);
        };
        frame.WebMessageReceived += (_, message) => ReadPlayer(media, message);
        try { frame.FrameCreated += MediaFrameCreated; }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException) { }
    }

    // Some WebView2 builds leave a detached srcdoc frame without sending Destroyed.
    private void PruneMediaFrames()
    {
        foreach (var frame in mediaFrames.Keys.Where(frame => frame.IsDestroyed() != 0).ToArray())
            if (mediaFrames.Remove(frame, out var media)) ClearMediaDocument(media);
    }

    private void ClearMediaDocument(MediaDocument document)
    {
        if (!document.Reset() || disposed || IsPeek) return;
        if (pausedBeforeCommand == null && owner.Players.IsPaused(Tab.Id) && !MediaDocuments().Any(media => media.Held))
        {
            owner.Players.PutAway(Tab.Id);
            owner.Players.Heard(Tab.Id, noisy);
        }
        owner.RefreshPlayers();
    }

    private void ReadPlayer(MediaDocument media, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed) return;
        var message = args.WebMessageAsJson;
        if (message.Length > 8192 || message.Length < playerChannel.Length + 3 || message[0] != '"' ||
            message[playerChannel.Length + 1] != ':' || !message.AsSpan(1).StartsWith(playerChannel, StringComparison.Ordinal)) return;
        try
        {
            var payload = JsonSerializer.Deserialize<string>(message);
            if (payload == null) return;
            if (payload.AsSpan(playerChannel.Length + 1).SequenceEqual("ambient"))
            {
                if (media == mainMedia && Core is { } core && Uri.TryCreate(args.Source, UriKind.Absolute, out var address) &&
                    YouTubeAmbient.Applies(address) && Source == address)
                {
                    var navigation = currentNavigationId;
                    _ = YouTubeAmbientCookie.Apply(core.CookieManager, address,
                        () => Core == core && currentNavigationId == navigation && Source == address);
                }
                return;
            }
            using var json = JsonDocument.Parse(payload[(playerChannel.Length + 1)..]);
            var data = json.RootElement;
            if (data.ValueKind != JsonValueKind.Object || Text("documentId") is not { Length: > 0 } id) return;
            var snapshot = new MediaSnapshot(id, Flag("playing"), Flag("ready"), Text("title"), Text("artist"),
                Flag("previous"), Flag("next"));
            if (media.Snapshot == snapshot) return;
            var visible = !IsPeek && (noisy || owner.Players.IsPaused(Tab.Id));
            var before = visible ? CurrentPlayerTrack : default;
            if (snapshot.Playing && media.Snapshot?.Playing != true) media.Started = ++mediaOrder;
            media.Snapshot = snapshot;
            if (visible && before != CurrentPlayerTrack)
                owner.RefreshPlayers();

            bool Flag(string key) => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
            string Text(string key) => data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? Address.Clean(value.GetString()!).Trim() : "";
        }
        catch (JsonException) { }
    }

    private MediaDocument? CurrentPlayer() => MediaDocuments()
        .Where(media => media.Snapshot is { } snapshot && (snapshot.Playing || media.Held || noisy && snapshot.Ready))
        .MaxBy(media => (media.Snapshot!.Playing || media.Held, media.Started));

    internal PlayerTrack CurrentPlayerTrack =>
        CurrentPlayer()?.Snapshot is { } snapshot
            ? new(snapshot.Title, snapshot.Artist, snapshot.Previous, snapshot.Next)
            : new("", "", false, false);

    private void PlayerSoundChanged()
    {
        if (disposed || Tab.PlayingAudio == noisy) return;
        noisy = Tab.PlayingAudio;
        lastHeard = DateTimeOffset.UtcNow;
        app.MediaSoundChanged(this, noisy);
        owner.Players.Heard(Tab.Id, noisy);
        owner.RefreshPlayers();
    }

    internal bool LeftLongEnough(DateTimeOffset now, TimeSpan wait) =>
        Player.LeftLongEnough(Tab.LastUsed, lastHeard, now, wait);

    private void ForgetPlayer()
    {
        owner.ForgetFloatingVideo(this);
        playerRevision++;
        pausedBeforeCommand = null;
        noisy = false;
        app.ForgetMediaKeys(this);
        Tab.PlayingAudio = false;
        lastHeard = null;
        owner.Players.Forget(Tab.Id);
        foreach (var media in MediaDocuments()) media.Reset();
        owner.RefreshPlayers();
    }

    internal void PutAwayPlayer()
    {
        if (!owner.Players.IsPaused(Tab.Id)) return;
        playerRevision++;
        pausedBeforeCommand = null;
        owner.Players.PutAway(Tab.Id);
        foreach (var media in MediaDocuments().Where(media => media.Held))
        {
            media.Held = false;
            _ = RunMediaScript(media.Run, PlayerCommand("discard", media));
        }
        owner.RefreshPlayers();
    }

    internal async Task TogglePlayer(bool resume)
    {
        if (disposed || pausedBeforeCommand != null || !app.Prefs.ShowsPlayer || Core is not { IsSuspended: false }) return;
        // A detached frame can otherwise stall the whole tab's pause while
        // WebView2 waits for an answer from a document that no longer exists.
        PruneMediaFrames();
        if (resume != owner.Players.IsPaused(Tab.Id)) return;
        var primary = CurrentPlayer();
        // WebView2 can report silence just before a visible Pause click.
        // The frame's Media Session can still be playing and accept Pause.
        if (!resume && !noisy && primary?.Snapshot?.Playing != true) return;
        pausedBeforeCommand = resume;
        var request = ++playerRevision;
        if (!resume) owner.Players.Pause(Tab.Id);
        try
        {
            var results = await Task.WhenAll(MediaDocuments().Where(media => !resume || media.Held).Select(async media =>
            {
                var revision = media.Revision;
                var result = await RunMediaScript(media.Run, PlayerCommand(resume ? "play" : "pause", media, media == primary));
                return (media, revision, accepted: int.TryParse(result, out var count) && count > 0);
            }));
            if (disposed || request != playerRevision) return;
            foreach (var result in results)
                if (result.revision == result.media.Revision) result.media.Held = !resume && result.accepted;
            if (resume || !MediaDocuments().Any(media => media.Held))
            {
                owner.Players.PutAway(Tab.Id);
                owner.Players.Heard(Tab.Id, noisy);
                if (!results.Any(result => result.accepted))
                    owner.Status("Control this audio from its tab.");
            }
            else if (!noisy && !owner.Players.IsPaused(Tab.Id))
            {
                // Audio notifications can clear the pending pause while frames answer.
                owner.Players.Heard(Tab.Id, true);
                owner.Players.Pause(Tab.Id);
            }
        }
        finally
        {
            if (request == playerRevision)
            {
                pausedBeforeCommand = null;
                owner.RefreshPlayers();
            }
        }
    }

    internal async Task StepPlayer(bool next)
    {
        if (disposed || pausedBeforeCommand != null || !app.Prefs.ShowsPlayer || Core is not { IsSuspended: false } ||
            CurrentPlayer() is not { Snapshot: { } state } media || !(next ? state.Next : state.Previous)) return;
        var action = next ? "nexttrack" : "previoustrack";
        await RunMediaScript(media.Run, PlayerCommand(action, media));
    }

    internal async Task<PlaybackPosition?> ReadPlaybackPosition()
    {
        if (disposed || Core is not { IsSuspended: false } || CurrentPlayer() is not { } media) return null;
        var revision = media.Revision;
        var result = await RunMediaScript(media.Run, PlayerCommand("position", media));
        if (disposed || revision != media.Revision || result == null) return null;
        try
        {
            var sample = JsonSerializer.Deserialize<double[]>(result);
            return sample is { Length: 3 } && sample.All(double.IsFinite)
                ? new(sample[0], sample[1], Tab.Muted ? 0 : sample[2]) : null;
        }
        catch (JsonException) { return null; }
    }

    internal async Task SetPlaybackPosition(double value, bool volume = false)
    {
        if (disposed || Core is not { IsSuspended: false } core || !double.IsFinite(value) ||
            CurrentPlayer() is not { } media) return;
        if (volume && value > 0 && Tab.Muted)
        {
            try { core.IsMuted = false; }
            catch (Exception error) when (error is COMException or InvalidOperationException) { return; }
            Tab.Muted = false;
            app.Dirty();
        }
        await RunMediaScript(media.Run, PlayerCommand(volume ? "volume" : "seek", media, value: value));
    }

    private string PlayerCommand(string action, MediaDocument document, bool primary = false, double? value = null)
    {
        var id = JsonSerializer.Serialize(document.Snapshot?.DocumentId);
        var fallback = action switch
        {
            "pause" => Player.Script,
            "play" => Player.Again,
            "discard" => "delete window.__officeStilled",
            _ => "0"
        };
        fallback = fallback.Replace("__officeStilled", playerChannel + "Held", StringComparison.Ordinal);
        var argument = value is { } number ? "," + JsonSerializer.Serialize(number) : "";
        return $"window.{playerChannel} ? window.{playerChannel}(\"{action}\",{id},{(primary ? "true" : "false")}{argument}) : ({fallback})";
    }

    private Task RunOnMediaFrames(string code) => Core is { } core
        ? Task.WhenAll(mediaFrames.Values.Select(media => RunMediaScript(media.Run, code))
            .Prepend(RunMediaScript(core.ExecuteScriptAsync, code)))
        : Task.CompletedTask;

    private static async Task<string?> RunMediaScript(Func<string, Task<string>> script, string code)
    {
        try { return await script(code).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotImplementedException
            or TimeoutException or OperationCanceledException) { return null; }
    }
}
