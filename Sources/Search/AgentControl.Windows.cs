using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace Search.Windows;

internal sealed partial class App
{
    // Only the Settings gesture creates this listener. Neither a changed preferences
    // file, a folder sync, nor an MCP launch can turn on access in a later session.
    private const int MaxAgents = 16;
    private readonly HashSet<NamedPipeServerStream> agentListeners = [];
    // The dispatcher owns this map. A new connection always gets a new identity,
    // even when a pipe is reused or two launchers report the same name.
    private readonly Dictionary<CancellationTokenSource, AgentBanner?> agents = [];
    private long nextAgentNumber;
    internal bool AgentsEnabled => agentListeners.Count != 0;
    internal bool HasAgent => agents.Values.Any(banner => banner != null);
    internal event Action? AgentChanged;
    internal IEnumerable<AgentBanner> AgentsFor(BrowserWindow owner) =>
        agents.Values.OfType<AgentBanner>().Where(banner => banner.Owner == owner);
    internal AgentBanner? AgentFor(BrowserWindow owner) => AgentsFor(owner).FirstOrDefault();

    private void CloseAgent(CancellationTokenSource connection, bool disconnect)
    {
        if (!agents.TryGetValue(connection, out var banner)) return;
        if (disconnect)
        {
            agents.Remove(connection);
            connection.Cancel();
        }
        else agents[connection] = null;
        if (banner == null) return;
        banner.Close();
        AgentChanged?.Invoke();
    }

    internal static bool IsStopAgentKey(Key key, ModifierKeys mods) =>
        key == Key.OemPeriod && mods == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

    private static string AgentPipe(string data) => "Search-Agent-" + Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(data).ToUpperInvariant())));

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint id);

    private static bool SameSearchProcess(PipeStream pipe, bool server, out string? launcher)
    {
        launcher = null;
        if (!(server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id)
                     : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out id))) return false;
        try
        {
            using var peer = Process.GetProcessById((int)id);
            using var self = Process.GetCurrentProcess();
            if (peer.SessionId != self.SessionId || Environment.ProcessPath is not { } exe ||
                !exe.Equals(peer.MainModule?.FileName, StringComparison.OrdinalIgnoreCase)) return false;
            if (server) launcher = AgentLauncherName(peer);
            return !peer.HasExited;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    // A parent PID is useful context for a human reviewing the question.
    // It can be chosen by the launcher and is never an authentication token.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal nint ExitStatus, Peb, AffinityMask, Priority, ProcessId, ParentId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass,
        out ProcessBasicInformation information, int size, out int returned);

    internal static string? AgentLauncherName(Process bridge)
    {
        try
        {
            var size = Marshal.SizeOf<ProcessBasicInformation>();
            if (bridge.HasExited || NtQueryInformationProcess(bridge.SafeHandle, 0, out var info, size, out var returned) != 0 ||
                returned != size || info.ProcessId != bridge.Id || info.ParentId <= 0 || info.ParentId > int.MaxValue) return null;
            using var launcher = Process.GetProcessById((int)info.ParentId);
            if (launcher.SessionId != bridge.SessionId || launcher.StartTime > bridge.StartTime ||
                launcher.HasExited || bridge.HasExited) return null;
            return Path.GetFileName(launcher.MainModule?.FileName);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
            System.ComponentModel.Win32Exception or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static int RunAgentBridge(string data)
    {
        // A stdio client never starts the browser or displays an error dialog.
        try
        {
            using var client = new NamedPipeClientStream(".", AgentPipe(data), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            client.Connect(2000);
            if (!SameSearchProcess(client, server: false, out _)) return 1;
            AgentControl.RelayAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), client, CancellationToken.None)
                .GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or
            InvalidOperationException or ArgumentException or OperationCanceledException)
        {
            return 1;
        }
    }

    internal bool SetAgentsEnabled(bool enabled)
    {
        Dispatcher.VerifyAccess();
        if (enabled == AgentsEnabled) return true;
        if (!enabled)
        {
            var listeners = agentListeners.ToArray();
            agentListeners.Clear();
            StopAgent();
            foreach (var listener in listeners) listener.Dispose();
            return true;
        }
        if (exiting) return false;
        try
        {
            // Claim the name first, then reserve every slot before serving any
            // client. Keep these instances open across connections.
            var name = AgentPipe(DataPath);
            for (var i = 0; i < MaxAgents; i++)
            {
                var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
                if (i == 0) options |= PipeOptions.FirstPipeInstance;
                agentListeners.Add(new NamedPipeServerStream(name, PipeDirection.InOut, MaxAgents,
                    PipeTransmissionMode.Byte, options));
            }
            foreach (var listener in agentListeners.ToArray()) _ = AcceptAgentsAsync(listener);
            return AgentsEnabled;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetAgentsEnabled(false);
            return false;
        }
    }

    internal void StopAgent()
    {
        foreach (var connection in agents.Keys.ToArray()) CloseAgent(connection, disconnect: true);
    }

    private async Task AcceptAgentsAsync(NamedPipeServerStream listener)
    {
        try
        {
            while (agentListeners.Contains(listener))
            {
                await listener.WaitForConnectionAsync(stop.Token);
                if (!agentListeners.Contains(listener)) break;
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                agents.Add(connection, null);
                try
                {
                    if (SameSearchProcess(listener, server: true, out var launcher))
                    {
                        Task<AgentReply> Handle(AgentRequest request, string client, CancellationToken token) =>
                            Dispatcher.InvokeAsync(() => AgentAction(connection, request, client, launcher, token)).Task.Unwrap();
                        await AgentControl.ServeAsync(listener, Handle, connection.Token);
                    }
                }
                catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
                finally
                {
                    CloseAgent(connection, disconnect: true);
                }
                // A peer that closed its end can leave the pipe in Broken state,
                // which also requires Disconnect before the next accept.
                if (agentListeners.Contains(listener)) listener.Disconnect();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException or
            UnauthorizedAccessException) { }
        finally
        {
            agentListeners.Remove(listener);
            listener.Dispose();
        }
    }

    private Task<AgentReply> AgentAction(CancellationTokenSource connection, AgentRequest request, string client,
        string? launcher, CancellationToken token)
    {
        if (!agents.TryGetValue(connection, out var banner) || connection.IsCancellationRequested ||
            token.IsCancellationRequested || !AgentsEnabled)
            return Task.FromResult(new AgentReply(false, "Search is disconnected."));
        if (request.Action == "stop")
        {
            // A protocol stop should still receive its response. A subsequent
            // open starts from an empty browser with a new approval prompt.
            CloseAgent(connection, disconnect: false);
            return Task.FromResult(new AgentReply(true, "Agent session stopped."));
        }
        if (banner == null)
        {
            if (request.Action != "open")
                return Task.FromResult(new AgentReply(false, "Open an agent tab first."));
            if (front is not { IsVisible: true, PrivateWindow: false, Transient: false, IsClosed: false } owner ||
                owner.Active?.Private == true || owner.WindowState == WindowState.Minimized)
                return Task.FromResult(new AgentReply(false, "A regular Search window must be visible."));
            AgentBanner? created = null;
            created = new AgentBanner(this, owner, () =>
            {
                if (!agents.TryGetValue(connection, out var current) || current != created) return;
                agents.Remove(connection);
                connection.Cancel();
                AgentChanged?.Invoke();
            }, fixture: null, clientName: client, program: launcher, askedFor: request.AskedFor,
                number: ++nextAgentNumber);
            created.PreviewKeyDown += (_, args) =>
            {
                if (!IsStopAgentKey(args.Key == Key.System ? args.SystemKey : args.Key, Keyboard.Modifiers)) return;
                args.Handled = true;
                StopAgent();
            };
            if (IsTest) created.ShowActivated = false;
            agents[connection] = created;
            created.Show();
            AgentChanged?.Invoke();
        }
        return agents.TryGetValue(connection, out var currentBanner) && currentBanner != null
            ? currentBanner.HandleAsync(request, token)
            : Task.FromResult(new AgentReply(false, "The agent session ended."));
    }
}

internal sealed partial class BrowserWindow
{
    // Like the update notice, this lives outside the tab rows. A request
    // appearing or ending must not interrupt a drag or address edit.
    private void AddAgentNotice(DockPanel parent, bool strip)
    {
        if (PrivateWindow || Transient) return;
        var tile = !strip && (icons || OpeningIcons);
        var host = new Border();
        DockPanel.SetDock(host, strip ? Dock.Right : Dock.Bottom);
        parent.Children.Add(host);
        void Refresh()
        {
            host.Child = Active?.Private == true ? null : app.AgentsFor(this).ToArray() switch
            {
                [] => null,
                [var banner] => AgentNotice(banner, strip, tile),
                var banners => AgentMenu(banners, strip, tile)
            };
            host.Visibility = host.Child == null ? Visibility.Collapsed : Visibility.Visible;
        }
        host.Loaded += (_, _) => { app.AgentChanged += Refresh; Refresh(); };
        host.Unloaded += (_, _) => app.AgentChanged -= Refresh;
        Refresh();
    }

    // Keep the tab strip usable even with all 16 clients connected. Session
    // numbers come from Search and remain stable across changes to this list.
    private Button AgentMenu(AgentBanner[] banners, bool strip, bool tile)
    {
        var items = new List<(string, Action?)>();
        foreach (var banner in banners.OrderBy(b => b.Number))
        {
            var label = $"#{banner.Number} “{banner.ClientName}”";
            items.Add(($"Show {label}", () =>
            {
                if (!app.AgentsFor(this).Contains(banner)) return;
                if (banner.WindowState == WindowState.Minimized) banner.WindowState = WindowState.Normal;
                banner.Activate();
            }));
            items.Add(($"Stop {label}", () =>
            {
                if (app.AgentsFor(this).Contains(banner)) banner.Close();
            }));
        }
        items.Add(("", null));
        items.Add(("Stop all agents in Search", app.StopAgent));
        var menu = Design.Menu(items);
        var button = Design.Button(tile ? banners.Length.ToString() : $"{banners.Length} agents ▾",
            "Show or stop unverified coding agents. Ctrl+Alt+Shift+. stops all agents.", () => { }, "Wash");
        button.Name = "AgentSessionMenu";
        button.Click += (_, _) => Design.ShowMenu(button, menu);
        button.ContextMenu = menu;
        button.Margin = strip ? new Thickness(5, 0, 0, 0) : new Thickness(0, 0, 0, 6);
        button.MinHeight = 0;
        button.Height = strip ? 24 : tile ? Metrics.iconTile : SidebarRowHeight;
        button.Padding = tile ? new Thickness(0) : new Thickness(7, 0, 7, 0);
        return button;
    }

    private Border AgentNotice(AgentBanner banner, bool strip, bool tile)
    {
        var name = banner.ClientName;
        var description = $"Unverified coding agent “{name}” in a separate InPrivate profile";
        var frame = new Border
        {
            CornerRadius = new CornerRadius(strip ? 12 : 9), BorderThickness = new Thickness(1),
            Margin = strip ? new Thickness(5, 0, 0, 0) : new Thickness(0, 0, 0, 6),
            Height = strip ? 24 : tile ? Metrics.iconTile : SidebarRowHeight,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = description
        };
        AutomationProperties.SetAutomationId(frame, strip ? "AgentPill" : tile ? "AgentTile" : "AgentCard");
        AutomationProperties.SetName(frame, description);
        Design.Use(frame, Border.BorderBrushProperty, "Hairline");
        Design.Use(frame, Border.BackgroundProperty, "Wash");
        var stop = Design.Button(tile ? Design.Icon("\uE71A", "Ink", 13) : Design.Text("Stop", "Ink", 11),
            $"Stop {description}. Ctrl+Alt+Shift+. stops all agents.", () =>
            {
                if (app.AgentsFor(this).Contains(banner)) banner.Close();
            }, "Ground");
        stop.Name = "AgentCardStop";
        stop.Tag = new CornerRadius(10);
        stop.MinHeight = 0;
        stop.Padding = tile ? new Thickness(0) : new Thickness(7, 0, 7, 0);
        if (tile)
        {
            frame.Width = Metrics.iconTile;
            frame.Child = stop;
            return frame;
        }

        var row = new DockPanel { Margin = new Thickness(8, 0, 3, 0) };
        frame.Child = row;
        stop.Height = strip ? 18 : 21;
        stop.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(stop, Dock.Right);
        row.Children.Add(stop);
        var label = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(label);
        var icon = Design.Icon("\uE943", "Muted", 13);
        var words = Design.Text(name, "Ink", strip ? 11 : Prefs.RoomyTabs ? 14 : 12.5);
        words.Name = "AgentCardName";
        words.TextTrimming = TextTrimming.None;
        label.Children.Add(icon);
        label.Children.Add(words);
        words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var needed = Math.Ceiling(words.DesiredSize.Width);
        void Fit(double width)
        {
            var both = width >= needed + 21;
            words.Visibility = width >= needed ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = both || width < needed ? Visibility.Visible : Visibility.Collapsed;
            words.Margin = new Thickness(both ? 7 : 0, 0, 0, 0);
        }
        if (strip) Fit(120);
        else label.SizeChanged += (_, args) => Fit(args.NewSize.Width);
        return frame;
    }

    internal void CopyAgentCommand()
    {
        if (!app.AgentsEnabled) return;
        try
        {
            Clipboard.SetText($"\"{App.DesktopEntry}\" --mcp --data-dir \"{app.DataPath}\"");
            Status("Local agent command copied.");
        }
        catch (COMException) { Status("The clipboard is busy."); }
    }
}
