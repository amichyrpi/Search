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
            for (var pass = 0; pass < 3; pass++)
            {
                using var process = Process.Start(start)!;
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(TimeSpan.FromSeconds(30));
                    async Task Send(string line)
                    {
                        await process.StandardInput.WriteLineAsync(line.AsMemory(), limit.Token);
                        await process.StandardInput.FlushAsync(limit.Token);
                    }
                    async Task<JsonElement> Response()
                    {
                        var reply = await process.StandardOutput.ReadLineAsync(limit.Token);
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
                    Check((await Response()).GetProperty("tools").GetArrayLength() == 8 && !app.HasAgent,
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
                    if (pass == 0)
                    {
                        await ExerciseAgentCard(window, app, clientName, limit.Token);
                        Check(window.RunShortcut(Key.OemPeriod, ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift),
                            "The Stop Agent shortcut cancels a pending decision.");
                    }
                    else if (pass == 1)
                    {
                        var stop = VisualChildren(window).OfType<Button>().Single(button => button.Name == "AgentCardStop");
                        stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, stop));
                    }
                    else app.SetAgentsEnabled(false);
                    await process.WaitForExitAsync(limit.Token);
                    await Idle(window, limit.Token);
                    Check(!app.HasAgent && app.AgentsEnabled == (pass != 2) &&
                        !VisualChildren(window).OfType<Button>().Any(b => b.Name == "AgentCardStop" && b.IsVisible),
                        "Stop disconnects the bridge and removes the notice. Disabling also removes the listener.");
                    Check(App.AgentLauncherName(process) == null, "A departed client has no launcher identity.");
                }
                finally
                {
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
