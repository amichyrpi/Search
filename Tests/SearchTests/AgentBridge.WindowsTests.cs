using System.Diagnostics;
using System.Windows.Automation;
using System.Text;
using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseAgentBridge(App app, CancellationToken token)
    {
        Check(app.IsTest && !app.AgentsEnabled && !app.HasAgent, "A new run cannot inherit agent permission.");
        var prefs = app.Prefs;
        var before = (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.Narrowed,
            prefs.HideSidebarUntilHover, prefs.RoomyTabs, prefs.Look);
        prefs.Layout = TabLayout.Sidebar;
        prefs.Sidebar = SidebarState.Full;
        prefs.Narrowed = prefs.HideSidebarUntilHover = false;
        var window = app.OpenWindow(new WindowSession(), show: false);
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -30000;
        window.Show();
        await Idle(window, token);
        var exe = Environment.ProcessPath!;
        var start = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(App).Assembly.Location);
        start.ArgumentList.Add("--mcp");
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(app.DataPath);
        try
        {
            Check(!WpfSettings.PageNames.Contains("AI", StringComparer.OrdinalIgnoreCase) &&
                !WpfSettings.SearchEntries.Any(row => row.Page == "AI" || row.Id.StartsWith("ai.", StringComparison.Ordinal)) &&
                !window.Shortcuts.Any(command => command.Id is "view.summarize" or "view.ask"),
                "The 1.0.30 AI add-on stays out of settings, search and shortcuts.");
            CheckWindowTabsJson(window);
            Check(app.SetAgentsEnabled(true), "Enabling agents starts the local listener.");
            for (var pass = 0; pass < 4; pass++)
            {
                using var process = Process.Start(start)!;
                using var peer = new Process { StartInfo = start };
                var started = false;
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    async Task Send(string line, Process? target = null)
                    {
                        var input = (target ?? process).StandardInput;
                        await input.WriteLineAsync(line.AsMemory(), limit.Token);
                        await input.FlushAsync(limit.Token);
                    }
                    async Task<JsonElement> Response(Process? target = null)
                    {
                        var reply = await (target ?? process).StandardOutput.ReadLineAsync(limit.Token);
                        if (reply == null) throw new InvalidOperationException("The Search agent bridge disconnected during discovery.");
                        using var json = JsonDocument.Parse(reply);
                        return json.RootElement.GetProperty("result").Clone();
                    }

                    var greeting = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"fix\u202Eture\n","version":"1"},"capabilities":{}}}""";
                    if (pass == 0) greeting = greeting.Replace(@"fix\u202Eture\n", "Claude Code").Replace(
                        "\"version\":\"1\"", "\"version\":\"1\",\"space\":\"Work\"");
                    await Send(greeting);
                    Check((await Response()).GetProperty("protocolVersion").GetString() == "2025-03-26", "MCP handshake over Windows stdio.");
                    await Send("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
                    var tools = (await Response()).GetProperty("tools").EnumerateArray()
                        .Select(item => item.GetProperty("name").GetString()).ToArray();
                    Check(tools.Contains("run") && tools.Contains("read_section") && tools.Contains("wait_for") && !app.HasAgent,
                        "Tool discovery does not open a window or share browser data.");
                    await Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"open","arguments":{"url":"https://agent.example/approval"}}}""");
                    while (!app.HasAgent && !process.HasExited) await Task.Delay(20, limit.Token);
                    Check(app.HasAgent, "An open request starts a separate confirmation.");
                    var banner = app.Windows.OfType<AgentBanner>().Single();
                    var label = VisualChildren(banner).OfType<TextBlock>().Single(block => block.Name == "AgentClientName");
                    var clientName = pass == 0 ? "Claude Code" : "fixture";
                    Check(label.Text == $"Unverified client name “{clientName}”",
                        "A self-reported name is sanitized and visibly unverified on every connection.");
                    var detail = VisualChildren(banner).OfType<TextBlock>().Single(block => block.Name == "AgentQuestionPlace");
                    Check(detail.Text.Contains(pass == 0 ? "It asked to work in the space “Work”." : "It didn't say where to work.") &&
                        detail.Text.Contains("separate, temporary InPrivate profile") &&
                        detail.Text.Contains(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase),
                        "The prompt identifies the local launcher and distinguishes requested and actual work locations.");
                    var approve = VisualChildren(banner).OfType<Button>().Single(button => button.Name == "AgentApprove");
                    approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, approve));
                    await Idle(window, limit.Token);
                    Check(approve.IsVisible && !approve.Focusable && app.HasAgent && banner.Owner == window,
                        "A synthetic click, even in a test app, cannot approve requests on the real bridge.");
                    if (pass == 0) await ExerciseAgentCard(window, app, clientName, limit.Token);

                    // Same self-reported name and request IDs on independent pipes.
                    // The first decision must remain pending throughout discovery and
                    // the second client's decline, protocol stop and new open.
                    started = peer.Start();
                    await Send(greeting, peer);
                    Check((await Response(peer)).GetProperty("protocolVersion").GetString() == "2025-03-26",
                        "A pending decision does not block another handshake.");
                    async Task<AgentBanner> OpenPeer()
                    {
                        await Send("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"run","arguments":{"steps":[{"open":"https://agent.example/other"},{"read":"page"}]}}}""", peer);
                        while (app.AgentsFor(window).Count() < 2 && !peer.HasExited) await Task.Delay(20, limit.Token);
                        await Idle(window, limit.Token);
                        var other = app.AgentsFor(window).Single(item => item != banner);
                        Check(other.ClientName == banner.ClientName && other.Number != banner.Number &&
                            other.Title != banner.Title && approve.IsVisible &&
                            VisualChildren(other).OfType<TextBlock>().Single(t => t.Name == "AgentApprovalPreview").Text ==
                                "https://agent.example/other" &&
                            VisualChildren(banner).OfType<TextBlock>().Single(t => t.Name == "AgentApprovalPreview").Text ==
                                "https://agent.example/approval", "Same-name clients have distinct prompts and stable identities.");
                        return other;
                    }
                    var second = await OpenPeer();
                    if (pass == 0)
                    {
                        var decline = VisualChildren(second).OfType<Button>().Single(b => b.Name == "AgentDecline");
                        decline.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, decline));
                        var denied = await Response(peer);
                        Check(denied.GetProperty("isError").GetBoolean() && approve.IsVisible &&
                            denied.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("Step 1 failed"),
                            "Decline stops the second client's run at its first step and leaves the first client waiting.");
                        await Send("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"stop"}}""", peer);
                        Check(!(await Response(peer)).GetProperty("isError").GetBoolean() &&
                            !second.IsVisible && app.AgentsFor(window).Single() == banner && approve.IsVisible,
                            "Protocol stop replies and leaves the other decision intact.");
                        Check((await OpenPeer()).Number != second.Number, "Reopening requires a separate new decision.");
                        Check(window.RunShortcut(Key.OemPeriod, ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift),
                            "The Stop Agent shortcut cancels both pending decisions.");
                    }
                    else if (pass is 1 or 2)
                    {
                        if (pass == 1)
                        {
                            var menu = VisualChildren(window).OfType<Button>().Single(b => b.Name == "AgentSessionMenu").ContextMenu!;
                            var stopSecond = menu.Items.OfType<MenuItem>().Single(item =>
                                item.Header is string title && title.StartsWith($"Stop #{second.Number} ", StringComparison.Ordinal));
                            stopSecond.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, stopSecond));
                        }
                        else peer.StandardInput.Close();
                        await peer.WaitForExitAsync(limit.Token);
                        while (second.IsVisible) await Task.Delay(20, limit.Token);
                        await Idle(window, limit.Token);
                        Check(!process.HasExited && app.AgentsFor(window).Single() == banner && approve.IsVisible,
                            "Stop or EOF leaves the other client pending and restores its individual card.");
                        var stop = VisualChildren(window).OfType<Button>().Single(button => button.Name == "AgentCardStop");
                        stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, stop));
                    }
                    else app.SetAgentsEnabled(false);
                    await peer.WaitForExitAsync(limit.Token);
                    await process.WaitForExitAsync(limit.Token);
                    await Idle(window, limit.Token);
                    Check(!app.HasAgent && app.AgentsEnabled == (pass != 3) &&
                        !VisualChildren(window).OfType<Button>().Any(b => b.Name == "AgentCardStop" && b.IsVisible),
                        "Stop disconnects the bridge and removes the notice. Disabling also removes the listener.");
                    Check(App.AgentLauncherName(process) == null, "A departed client has no launcher identity.");
                }
                finally
                {
                    if (started && !peer.HasExited) peer.Kill();
                    if (!process.HasExited) process.Kill();
                }
            }
        }
        finally
        {
            app.SetAgentsEnabled(false);
            if (!window.IsClosed) window.CloseRequested();
            (prefs.Layout, prefs.Sidebar, prefs.SidebarWidth, prefs.Narrowed,
                prefs.HideSidebarUntilHover, prefs.RoomyTabs, prefs.Look) = before;
        }
    }

    private static void CheckWindowTabsJson(BrowserWindow window)
    {
        var original = window.WriteAddressClipboard;
        string? copied = null;
        try
        {
            window.WriteAddressClipboard = data => copied = data.GetData(DataFormats.UnicodeText) as string;
            window.CopyWindowTabsJson();
        }
        finally { window.WriteAddressClipboard = original; }
        using var live = JsonDocument.Parse(copied ?? "{}");
        Check(live.RootElement.GetProperty("tabs").GetArrayLength() == window.CurrentTabs.Count(tab => !tab.Private) &&
            live.RootElement.GetProperty("currentTab").ValueKind == JsonValueKind.Object,
            "The copy command produces a PowerShell-readable snapshot without writing the real clipboard.");

        var first = new Tab { Title = "First", Draft = "Unsubmitted draft" };
        var hidden = new Tab { Private = true, Title = "Private title" };
        var current = new Tab { Title = "Second" };
        string Snapshot(Tab front) => BrowserWindow.WindowTabsJson([first, hidden, current], front, "Research", "Work",
            tab =>
            {
                Check(!tab.Private, "A script snapshot never queries a private page.");
                return tab == first
                    ? (new Uri("https://person:secret@example.test/path"), "person:secret")
                    : (new Uri("https://example.test/second"), tab.Title);
            });

        var json = Snapshot(current);
        using var snapshot = JsonDocument.Parse(json);
        var root = snapshot.RootElement;
        var rows = root.GetProperty("tabs");
        Check(rows.GetArrayLength() == 2 && rows[0].GetProperty("url").GetString() == "https://example.test/path" &&
            !json.Contains("secret") && !json.Contains("draft") && !json.Contains("Private title") &&
            root.GetProperty("currentTab").GetProperty("name").GetString() == "Second" &&
            root.GetProperty("space").GetString() == "Research" && root.GetProperty("profile").GetString() == "Work",
            "Window JSON preserves tab order and current context without credentials, private rows or drafts.");
        using var suppressed = JsonDocument.Parse(Snapshot(hidden));
        foreach (var key in new[] { "currentTab", "space", "profile" })
            Check(suppressed.RootElement.GetProperty(key).ValueKind == JsonValueKind.Null,
                "A private front tab suppresses the current tab, space and profile.");
    }

    private static async Task ExerciseAgentCard(BrowserWindow window, App app, string client, CancellationToken token)
    {
        var prefs = app.Prefs;
        foreach (var roomy in new[] { false, true })
        {
            prefs.RoomyTabs = roomy;
            prefs.Look = roomy ? Look.Dark : Look.Light;
            foreach (var width in new[] { Metrics.sideMin, 176, Metrics.side })
            {
                prefs.SidebarWidth = width;
                var card = await Notice("AgentCard");
                var name = VisualChildren(card).OfType<TextBlock>().Single(t => t.Name == "AgentCardName");
                Check(name.Text == client && (width == Metrics.sideMin ? !name.IsVisible :
                    name.IsVisible && name.ActualWidth <= ((FrameworkElement)name.Parent).ActualWidth),
                    $"Agent name fits whole or yields to the icon at {width} with roomy tabs {roomy}.");
            }
        }
        prefs.Sidebar = SidebarState.Icons;
        await Notice("AgentTile");
        prefs.Sidebar = SidebarState.Full;
        prefs.Layout = TabLayout.AcrossTop;
        await Notice("AgentPill");

        async Task<Border> Notice(string id)
        {
            window.RefreshPreferences();
            await Idle(window, token);
            window.UpdateLayout();
            var card = VisualChildren(window).OfType<Border>().SingleOrDefault(b =>
                b.IsVisible && AutomationProperties.GetAutomationId(b) == id)
                ?? throw new InvalidOperationException($"Missing {id} for active agent.");
            var stop = VisualChildren(card).OfType<Button>().Single(b => b.Name == "AgentCardStop");
            Check(AutomationProperties.GetName(card).Contains(client) && stop.IsVisible && stop.ActualWidth >= 20 &&
                stop.TranslatePoint(new Point(stop.ActualWidth, 0), card).X <= card.ActualWidth + 1,
                $"The {id} identifies the unverified agent and keeps Stop inside its bounds.");
            return card;
        }
    }
}
