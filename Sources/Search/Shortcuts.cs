using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal sealed record Shortcut(string Id, string Title, Key Key, ModifierKeys Modifiers, string Default);

    private const ModifierKeys Ctrl = ModifierKeys.Control;
    private const ModifierKeys Shift = ModifierKeys.Shift;
    private const ModifierKeys Alt = ModifierKeys.Alt;

    private static readonly Shortcut[] Commands =
    [
        new("window", "New window", Key.N, Ctrl, "Ctrl+N"),
        new("spaces.next", "Next space", Key.None, ModifierKeys.None, ""),
        new("spaces.previous", "Previous space", Key.None, ModifierKeys.None, ""),
        new("spaces.new", "New space", Key.None, ModifierKeys.None, ""),
        new("spaces.export", "Export spaces", Key.None, ModifierKeys.None, ""),
        new("profiles.next", "Next profile", Key.None, ModifierKeys.None, ""),
        new("profiles.previous", "Previous profile", Key.None, ModifierKeys.None, ""),
        new("closeWindow", "Close window", Key.W, Ctrl | Shift, "Ctrl+Shift+W"),
        new("quit", "Exit Search", Key.Q, Ctrl, "Ctrl+Q"),
        new("private", "New private tab", Key.N, Ctrl | Shift, "Ctrl+Shift+N"),
        new("address", "Focus address", Key.L, Ctrl, "Ctrl+L"),
        new("switch", "Switch tab", Key.K, Ctrl, "Ctrl+K"),
        new("nextTab", "Next tab", Key.Tab, Ctrl, "Ctrl+Tab"),
        new("previousTab", "Previous tab", Key.Tab, Ctrl | Shift, "Ctrl+Shift+Tab"),
        new("newTab", "New tab", Key.T, Ctrl, "Ctrl+T"),
        new("closeTab", "Close tab", Key.W, Ctrl, "Ctrl+W"),
        new("tabs.closeAbove", "Close tabs above", Key.None, ModifierKeys.None, ""),
        new("tabs.closeBelow", "Close tabs below", Key.None, ModifierKeys.None, ""),
        new("tabs.closeOthers", "Close other tabs", Key.None, ModifierKeys.None, ""),
        new("tabs.pin", "Pin Tab", Key.None, ModifierKeys.None, ""),
        new("tabs.pinRow", "Pin Tab as Row", Key.None, ModifierKeys.None, ""),
        new("tabs.pinHome", "Back to Pinned Page", Key.None, ModifierKeys.None, ""),
        new("tabs.rename", "Rename tab", Key.None, ModifierKeys.None, ""),
        new("tabs.visitedBack", "Previous Visited Tab", Key.None, ModifierKeys.None, ""),
        new("tabs.visitedForward", "Next Visited Tab", Key.None, ModifierKeys.None, ""),
        new("tabs.sleep", "Put Tab to Sleep", Key.None, ModifierKeys.None, ""),
        new("tabs.mute", "Mute Tab", Key.None, ModifierKeys.None, ""),
        new("history.archive", "Archived Tabs…", Key.None, ModifierKeys.None, ""),
        new("bookmarks.bar", "Show Bookmarks Bar", Key.None, ModifierKeys.None, ""),
        new("bookmarks.all", "Bookmark all tabs", Key.None, ModifierKeys.None, ""),
        new("reopen", "Reopen closed tab", Key.T, Ctrl | Shift, "Ctrl+Shift+T"),
        new("back", "Back", Key.OemOpenBrackets, Ctrl, "Ctrl+["),
        new("forward", "Forward", Key.OemCloseBrackets, Ctrl, "Ctrl+]"),
        new(AddressCommands.BackHistory, "Show Back History", Key.None, ModifierKeys.None, ""),
        new(AddressCommands.ForwardHistory, "Show Forward History", Key.None, ModifierKeys.None, ""),
        new("previousTabBracket", "Previous tab by position", Key.OemOpenBrackets, Ctrl | Shift, "Ctrl+Shift+["),
        new("nextTabBracket", "Next tab by position", Key.OemCloseBrackets, Ctrl | Shift, "Ctrl+Shift+]"),
        new("layout", "Move tabs to the side or top", Key.S, Ctrl | Shift, "Ctrl+Shift+S"),
        new("sidebar", "Fold or show tabs", Key.S, Ctrl, "Ctrl+S"),
        new("view.floatingSidebar", "Toggle Floating Sidebar", Key.None, ModifierKeys.None, ""),
        new("bookmark", "Bookmark this page", Key.B, Ctrl | Shift, "Ctrl+Shift+B"),
        new("bookmarks", "Show bookmarks", Key.B, Ctrl | Alt, "Ctrl+Alt+B"),
        new("reader", "Reading mode", Key.R, Ctrl | Shift, "Ctrl+Shift+R"),
        new("view.dusk", "Darken This Site", Key.D, Ctrl | Shift, "Ctrl+Shift+D"),
        new("view.look", "Toggle Dark Mode", Key.None, ModifierKeys.None, ""),
        new("view.duskPause", "Pause Darkening", Key.D, Ctrl | Shift | Alt, "Ctrl+Alt+Shift+D"),
        new("pip", "Float video", Key.P, Ctrl | Shift, "Ctrl+Shift+P"),
        new("hide", "Hide Elements…", Key.H, Ctrl | Shift, "Ctrl+Shift+H"),
        new("hidden", "Show hidden elements", Key.U, Ctrl | Shift, "Ctrl+Shift+U"),
        new("find", "Find on page", Key.F, Ctrl, "Ctrl+F"),
        new("help.feedback", "Send Feedback", Key.F, Ctrl | Shift, "Ctrl+Shift+F"),
        new("view.capture", "Capture…", Key.None, ModifierKeys.None, ""),
        new("view.style", "Edit Site Style…", Key.None, ModifierKeys.None, ""),
        new("view.toolbar", "Show Toolbar", Key.None, ModifierKeys.None, ""),
        new("view.sitePanel", "Show Side Panel", Key.None, ModifierKeys.None, ""),
        new("view.translate", "Translate Page", Key.None, ModifierKeys.None, ""),
        new("spaces.spread", "Every space side by side", Key.None, ModifierKeys.None, ""),
        new("edit.findNext", "Find next", Key.G, Ctrl, "Ctrl+G"),
        new("edit.findPrevious", "Find previous", Key.G, Ctrl | Shift, "Ctrl+Shift+G"),
        new("duplicate", "Duplicate tab", Key.D, Ctrl, "Ctrl+D"),
        new("file.share", "Share…", Key.None, ModifierKeys.None, ""),
        new("copy", "Copy address", Key.C, Ctrl | Shift, "Ctrl+Shift+C"),
        new("tabs.copyMarkdown", "Copy as Markdown Link", Key.None, ModifierKeys.None, ""),
        new("edit.copyCleanLink", "Copy clean link", Key.C, Ctrl | Shift | Alt, "Ctrl+Alt+Shift+C"),
        new("paste", "Paste and go", Key.V, Ctrl | Shift, "Ctrl+Shift+V"),
        new("history", "Show history", Key.Y, Ctrl, "Ctrl+Y"),
        new("history.clearData", "Clear Browsing Data…", Key.Delete, Ctrl | Shift, "Ctrl+Shift+Delete"),
        new("download", "Show downloads", Key.J, Ctrl | Shift, "Ctrl+Shift+J"),
        new("toggleDownloadsPanel", "Toggle downloads side panel", Key.None, ModifierKeys.None, ""),
        new("preferences", "Settings", Key.OemComma, Ctrl, "Ctrl+,"),
        new("passwords", "Passwords", Key.L, Ctrl | Alt, "Ctrl+Alt+L"),
        new("reload", "Reload Page", Key.R, Ctrl, "Ctrl+R"),
        new(SiteDataReload.Command, SiteDataReload.Title, Key.None, ModifierKeys.None, ""),
        new("reloadOrigin", "Reload Page From Origin", Key.R, Ctrl | Alt, "Ctrl+Alt+R"),
        new("split", "Split or separate tabs", Key.N, Ctrl | Alt, "Ctrl+Alt+N"),
        new("tabs.addPane", "Add Page to Split View", Key.None, ModifierKeys.None, ""),
        new("paneLeft", "Focus previous pane", Key.Left, Ctrl | Alt, "Ctrl+Alt+Left"),
        new("paneRight", "Focus next pane", Key.Right, Ctrl | Alt, "Ctrl+Alt+Right"),
        new("tabs.focusOtherPane", "Focus Other Page", Key.None, ModifierKeys.None, ""),
        new("site", "Site card", Key.I, Ctrl, "Ctrl+I"),
        new("fullscreen", "Full screen", Key.F11, ModifierKeys.None, "F11"),
        new("developer", "Toggle Web Inspector", Key.F12, ModifierKeys.None, "F12"),
        new("view.webInspector", "Web Inspector", Key.I, Ctrl | Shift, "Ctrl+Shift+I"),
        new("view.webConsole", "JavaScript Console", Key.J, Ctrl | Alt, "Ctrl+Alt+J"),
        new("view.inspectElement", "Inspect Element", Key.C, Ctrl | Alt, "Ctrl+Alt+C"),
        new("developer.device", "Device Toolbar", Key.M, Ctrl | Shift, "Ctrl+Shift+M"),
        new("view.developerMode", "Developer Mode", Key.I, Ctrl | Alt | Shift, "Ctrl+Alt+Shift+I"),
        new("extensions", "Extensions", Key.E, Ctrl | Alt, "Ctrl+Alt+E"),
        new("openFile", "Open file", Key.O, Ctrl, "Ctrl+O"),
        new("file.savePage", "Save Page As…", Key.None, ModifierKeys.None, ""),
        new("file.exportPDF", "Save as PDF…", Key.None, ModifierKeys.None, ""),
        new("print", "Print", Key.P, Ctrl, "Ctrl+P"),
        new("zoomIn", "Zoom in", Key.OemPlus, Ctrl, "Ctrl+="),
        new("zoomOut", "Zoom out", Key.OemMinus, Ctrl, "Ctrl+-"),
        new("zoomReset", "Actual size", Key.D0, Ctrl, "Ctrl+0")
    ];

    internal IEnumerable<Shortcut> Shortcuts
    {
        get
        {
            foreach (var command in Commands)
                if ((command.Id != "view.capture" || Prefs.CapturesPages) && (command.Id != "view.style" || Prefs.SitesStyles))
                    yield return command;
            for (var n = 1; n <= 9; n++)
            {
                var key = Key.D0 + n;
                yield return new($"spaces.{n}", $"Space {n}", key, Prefs.SpacesOnControl ? Ctrl : Ctrl | Alt,
                    Prefs.SpacesOnControl ? $"Ctrl+{n}" : $"Ctrl+Alt+{n}");
                yield return new($"profiles.{n}", $"Profile {n}", Key.None, ModifierKeys.None, "");
            }
        }
    }

    internal static bool ParseShortcut(string text, out Key key, out ModifierKeys mods)
    {
        key = Key.None;
        mods = ModifierKeys.None;
        try
        {
            if (new KeyGestureConverter().ConvertFromInvariantString(text) is not KeyGesture gesture)
                return false;
            key = gesture.Key;
            mods = gesture.Modifiers;
            return true;
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException or FormatException) { return false; }
    }

    private bool MatchesShortcut(Shortcut shortcut, Key key, ModifierKeys mods)
    {
        if (key == Key.None) return false;
        if (Prefs.Shortcuts.TryGetValue(shortcut.Id, out var custom))
        {
            if (custom.Length == 0) return false;
            if (ParseShortcut(custom, out var alternateKey, out var alternateMods))
                return key == alternateKey && mods == alternateMods;
        }
        return key == shortcut.Key && mods == shortcut.Modifiers;
    }

    internal bool IsSwitcherGesture(Key key, ModifierKeys mods) =>
        Shortcuts.Any(s => s.Id is "nextTab" or "previousTab" && MatchesShortcut(s, key, mods));

    internal Shortcut? ShortcutOwner(Key key, ModifierKeys mods, string except) => Shortcuts.FirstOrDefault(
        shortcut => shortcut.Id != except && MatchesShortcut(shortcut, key, mods));

    // Keep an ordinary menu invocation distinct from repeated presses of the
    // Switch tab shortcut while the same Ctrl key is still held.
    private TextBox? heldSwitcher;
    private bool walkedSwitcher;
    private bool waitingForSwitch;

    private void SwitchByShortcut(bool control)
    {
        if (control && switchMode && heldSwitcher != null && address == heldSwitcher &&
            addressOffers is { Items.Count: > 0 })
        {
            walkedSwitcher = true;
            MoveOffer(1);
            return;
        }
        ReleaseSwitch();
        if (control && !switchMode)
        {
            waitingForSwitch = true;
            PreviewKeyUp += SwitchKeyReleased;
            Deactivated += EndSwitchHold;
        }
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (closed) return;
            OpenSwitcher();
            if (waitingForSwitch && switchMode) heldSwitcher = address;
        });
    }

    private void SwitchKeyReleased(object sender, KeyEventArgs args)
    {
        var key = args.Key == Key.System ? args.SystemKey : args.Key;
        if (key is not (Key.LeftCtrl or Key.RightCtrl)) return;
        var choice = walkedSwitcher && switchMode && heldSwitcher == address &&
            addressOffers?.SelectedItem is ListBoxItem { Tag: Offer item } ? item : null;
        ReleaseSwitch();
        choice?.Choose();
    }

    private void EndSwitchHold(object? sender, EventArgs args) => ReleaseSwitch();

    private void ReleaseSwitch()
    {
        PreviewKeyUp -= SwitchKeyReleased;
        Deactivated -= EndSwitchHold;
        waitingForSwitch = walkedSwitcher = false;
        heldSwitcher = null;
    }

    private bool EditorKeepsShortcut(Key key, ModifierKeys mods) =>
        mods is Ctrl or (Ctrl | Shift) &&
        key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.V or Key.Y &&
        !(key == Key.Y && KeepsHomeKeys && address?.IsKeyboardFocusWithin == true &&
            Shortcuts.Any(shortcut => shortcut.Id == "history" && MatchesShortcut(shortcut, key, mods))) &&
        (Keyboard.FocusedElement is TextBoxBase or PasswordBox || (peek ?? ActivePage)?.PageEditorFocused == true);

    internal bool RunShortcut(Key key, ModifierKeys mods)
    {
        if (Welcoming) return false;
        if (TakeHomePreviewKey(key, mods)) return true;
        var spaceCardFocused = spaceCreationCard?.IsKeyboardFocusWithin == true;
        if (key == Key.Escape && mods == ModifierKeys.None && spaceCreation != null &&
            (spaceCardFocused || overlay.Visibility != Visibility.Visible))
        {
            CancelSpaceCreation();
            return true;
        }
        if (spaceCardFocused && key == Key.Enter) return false;
        if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or
            Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) && (key != Key.Z || mods != Ctrl))
            browser.ForgetCloseUndo();
        if (app.HasAgent && App.IsStopAgentKey(key, mods)) { app.StopAgent(); return true; }
        if (key == Key.F && mods == ModifierKeys.Alt) { ShowMainMenu(chrome); return true; }
        if (EditorKeepsShortcut(key, mods)) return false;
        if (overlay.Visibility != Visibility.Visible && (spreadSettings ?? settings)?.KeepsKey(key, mods) == true) return false;
        if (TakePeekKey(key, mods)) return true;
        if (TakeHistoryPickKey(key, mods)) return true;
        if (key == Key.Escape && mods == ModifierKeys.None && CancelWebInspectorPick()) return true;
        if (TryWebInspectorKey(key, mods)) return true;
        if (TakeLittleMenuKey(key, mods)) return true;
        if (SwitcherKey(key, mods)) return true;
        if (HandlePageFullScreenKey(key, mods)) return true;
        if (key == Key.Escape && CancelPageCapture()) return true;
        if (key == Key.Z && mods == Ctrl && (peek ?? ActivePage)?.UndoPicking() == true) return true;
        if (key == Key.Z && mods == Ctrl && TakeCloseUndo()) return true;
        if (key == Key.Escape && mods == ModifierKeys.None && CancelSplitResize()) return true;
        if (bookmarkRowEditor?.IsKeyboardFocusWithin == true && key is Key.Escape or Key.Enter) return false;
        if (nameEditor?.IsKeyboardFocusWithin == true && key is Key.Escape or Key.Enter) return false;
        if (key == Key.Escape && EscapeHomeSite()) return true;
        if (key == Key.S && mods == (Ctrl | Shift) && CurrentMarkdown is { } preview)
        {
            preview.SaveAs();
            return true;
        }
        if (key == Key.S && mods == Ctrl && CurrentMarkdown is { } document)
        {
            document.Save();
            return true;
        }
        if (key == Key.Escape)
        {
            if ((peek ?? ActivePage)?.ReleasePointer() == true) return true;
            if ((peek ?? ActivePage)?.CancelPermission() == true) return true;
            if (siteChip != null) { ClearSiteSearch(); return true; }
            if (HasFloatingDownloads) { CloseDownloadsPopup(); return true; }
            if (mods == ModifierKeys.None && address != null && !addressFloating &&
                Active?.Url == Address.Blank && peek == null)
            {
                DismissOverlay(restorePageFocus: false);
                FocusAddress(true);
                return true;
            }
            if (mods == ModifierKeys.None && !switchMode && !launching && peek == null && findTerm == null &&
                !ExtensionPanelVisible && websitePanel == null && spreadSurface == null &&
                !hiddenRevealed && browser.Selection.Count == 0 && !LittlePreview && !WebsitePopup &&
                nameEditor == null && bookmarkRowEditor == null &&
                (overlay.Visibility != Visibility.Visible || address != null && addressDraft.Length == 0) &&
                Active is { Url: Address.Blank } blank && browser.EscapeDestination() is { } previous)
            {
                DismissOverlay(restorePageFocus: false);
                browser.Select(previous);
                CloseTab(blank, single: true, remember: false);
                if (previous.Url == Address.Blank) FocusAddress(true);
                else ActivePage?.FocusPage();
                return true;
            }
            if (overlay.Visibility == Visibility.Visible) { cancelSpaceLook?.Invoke(); DismissOverlay(); }
            else if ((peek ?? ActivePage)?.CancelPicker() == true) { }
            else if (findTerm is not null) CloseFind();
            else if (peek is not null) DismissPeek();
            else if (ExtensionPanelVisible) CloseExtensionPanel();
            else if (CloseSpacesSpread()) { }
            else if (CloseWebPanel()) { }
            else if (LittlePreview && CloseLittleOnEscape(mods)) CloseRequested();
            else if (hiddenRevealed) { hiddenRevealed = false; DrawChrome(); }
            else if (browser.Selection.Count > 0) { browser.Selection.Clear(); DrawChrome(); }
            else if (Prefs.EscapeStopsLoading && (ActivePage?.Loading == true || MarkdownOpening)) StopLoading();
            else if (fullScreen && Prefs.EscapeTwice) return EscapeWindowFullScreen();
            else return false;
            return true;
        }

        if (switchMode && overlay.Visibility == Visibility.Visible && key == Key.Tab && mods.HasFlag(Ctrl))
        {
            MoveOffer(mods.HasFlag(Shift) ? -1 : 1);
            return true;
        }
        if (key is >= Key.D1 and <= Key.D9)
        {
            var index = key - Key.D1;
            if (mods == (Prefs.UsesSpaces && Prefs.SpacesOnControl ? Ctrl | Alt : Ctrl) &&
                (SelectNumberedSplit(index) || SelectNumberedTab(index))) return true;
        }
        if (key == Key.F3 && findTerm is not null)
        {
            FindAgain(mods.HasFlag(Shift));
            return true;
        }
        if (mods == Alt && key is Key.Left or Key.Right)
        {
            _ = StepPage(key == Key.Left, peek ?? ActivePage);
            return true;
        }
        if (RunZoomVariant(key, mods)) return true;
        foreach (var shortcut in Shortcuts)
        {
            if (!MatchesShortcut(shortcut, key, mods)) continue;
            if (shortcut.Id == "view.floatingSidebar" && !CanFloatSidebar) return false;
            if (shortcut.Id is "view.dusk" or "view.duskPause" && !Prefs.DarkenPages) return false;
            if (shortcut.Id is "developer" or "view.webInspector" or "view.webConsole" or "view.inspectElement" &&
                !HasInspectorTarget) return false;
            if (shortcut.Id == "developer.device" && !CanUseDeveloperLite) return false;
            if (shortcut.Id is "nextTab" or "previousTab")
            {
                CycleRecent(shortcut.Id == "nextTab" ? 1 : -1);
                if (!mods.HasFlag(Ctrl)) AcceptSwitcher();
                return true;
            }
            if (LittlePreview && shortcut.Id is not (AddressCommands.BackHistory or AddressCommands.ForwardHistory) &&
                TakeLittleShortcut(shortcut.Id) is bool taken) return taken;
            if (shortcut.Id.StartsWith("spaces.", StringComparison.Ordinal) &&
                int.TryParse(shortcut.Id.AsSpan(7), out var number))
            {
                if (!Prefs.UsesSpaces || PrivateWindow || app.OneWindowSpaces(this).ElementAtOrDefault(number - 1) is not { } space) return false;
                GoToSpace(space);
                return true;
            }
            if (address?.IsKeyboardFocusWithin == true && shortcut.Id is "back" or "forward" or "zoomIn" or "zoomOut" or "zoomReset")
                return false;
            if (shortcut.Id == "switch")
            {
                SwitchByShortcut(mods.HasFlag(Ctrl));
                return true;
            }
            // WebView2 can forward PreviewKeyDown from its accelerator callback.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () => ExecuteCommand(shortcut.Id));
            return true;
        }
        return false;
    }

    private IEnumerable<IGrouping<string, Workspace>> CommandProfiles() => PrivateWindow || Transient ? [] :
        app.ManagedProfileSpaces().GroupBy(space => App.ProfileName(space.Profile), StringComparer.OrdinalIgnoreCase);

    internal void ExecuteCommand(string id)
    {
        if (closed) return;
        if (LittlePreview && RunLittlePageCommand(id)) return;
        var target = peek ?? ActivePage;
        if (id.StartsWith("profiles.", StringComparison.Ordinal))
        {
            var profiles = CommandProfiles().ToArray();
            if (profiles.Length < 2) return;
            var current = Array.FindIndex(profiles, group => group.Key == CurrentProfile);
            var index = id switch
            {
                "profiles.next" => (current + 1) % profiles.Length,
                "profiles.previous" => (current + profiles.Length - 1) % profiles.Length,
                _ => int.TryParse(id.AsSpan(9), out var n) ? n - 1 : -1,
            };
            if (index != current && profiles.ElementAtOrDefault(index) is { } profile)
                app.ActivateProfile(profile.Key);
            return;
        }
        if (id.StartsWith("spaces.", StringComparison.Ordinal) && int.TryParse(id.AsSpan(7), out var number))
        {
            if (app.OneWindowSpaces(this).ElementAtOrDefault(number - 1) is { } numbered) GoToSpace(numbered);
            return;
        }
        switch (id)
        {
            case "window": app.OpenWindow(); break;
            case "closeWindow": CloseRequested(); break;
            case "quit": app.ExitSearch(); break;
            case "newTab": LaunchNewTab(); break;
            case "blankTab": OpenTab(isPrivate: Active?.Private == true, focus: true); break;
            case "newSpace": case "spaces.new": CreateSpace(false); break;
            case "spaces.next": case "spaces.previous":
                if (Prefs.UsesSpaces && AdjacentProfileSpace(id == "spaces.next" ? 1 : -1) is { } space) GoToSpace(space);
                break;
            case "spaces.export": ExportSpaces(); break;
            case "private": OpenTab(isPrivate: true, focus: true); break;
            case "address":
                if (address != null && !switchMode && !launching && Active?.Url != Address.Blank) DismissOverlay();
                else FocusAddress(Prefs.FloatingAddressOnCommand);
                break;
            case "switch": OpenSwitcher(); break;
            case "closeTab": CloseFront(); break;
            case "tabs.closeAbove": CloseSet(TabCloseAction.Above, Active); break;
            case "tabs.closeBelow": CloseSet(TabCloseAction.Below, Active); break;
            case "tabs.closeOthers": CloseSet(TabCloseAction.Others, Active); break;
            case "tabs.pin":
            case "tabs.pinRow":
                if (Active is { } tab && !tab.Private && tab.SharedPinUrl == null && (tab.Pinned || Address.IsBookmark(tab.Url)))
                    SetPins([tab], pinned: !tab.Pinned, listed: !tab.Pinned && id == "tabs.pinRow" && Prefs.ShowsPinRows);
                break;
            case "tabs.rename": if (Active != null) RenameFromMenu(Active); break;
            case "tabs.pinHome":
                if (Active is { } pin && PinIconHome.Away(pin)) GoToPinHome(pin);
                break;
            case "tabs.visitedBack": case "tabs.visitedForward":
                if (browser.VisitedTab(id == "tabs.visitedBack") is { } visited) Select(browser.SplitEntry(visited));
                break;
            case "bookmarks.bar": Prefs.ShowBookmarksBar = !Prefs.ShowBookmarksBar; app.PreferencesChanged(); break;
            case "reopen": ReopenPages(); break;
            case "nextTab": CycleRecent(1); break;
            case "previousTab": CycleRecent(-1); break;
            case "nextTabBracket": CycleTab(1); break;
            case "previousTabBracket": CycleTab(-1); break;
            case "back": _ = StepPage(true, target); break;
            case "forward": _ = StepPage(false, target); break;
            case AddressCommands.BackHistory: case AddressCommands.ForwardHistory:
                _ = ShowTabHistory(id == AddressCommands.BackHistory);
                break;
            case "layout": Prefs.Layout = top ? TabLayout.Sidebar : TabLayout.AcrossTop; app.PreferencesChanged(); break;
            case "sidebar": Fold(); break;
            case "view.floatingSidebar": ToggleFloatingSidebar(); break;
            case "bookmark": BookmarkPage(); break;
            case "bookmarks.all": BookmarkAllTabs(); break;
            case "bookmarks": ShowLibrary(LibraryPage.Bookmarks); break;
            case "history": ShowLibrary(LibraryPage.History); break;
            case "history.clearData": ShowClearHistory(); break;
            case "download": ShowDownloads(); break;
            case "toggleDownloadsPanel": ShowDownloadsSidePanel(toggle: true); break;
            case "tabs.sleep": SleepFront(); break;
            case "tabs.mute": if (Active is { } audible) ToggleMute(audible); break;
            case "history.archive": ShowArchive(); break;
            case "view.reader": case "reader": if (target is not null) _ = target.ToggleReader(); break;
            case "view.dusk": target?.ToggleDusk(); break;
            case "view.look":
                Prefs.Look = Design.IsDark(Prefs.Look) ? Look.Light : Look.Dark;
                app.PreferencesChanged();
                break;
            case "view.duskPause":
                if (!Prefs.DarkenPages) break;
                app.PauseDusk();
                Status(app.DuskPaused ? "Pages as their sites made them" : "Light pages darkened again");
                break;
            case "view.float": case "pip": if (target is not null) _ = target.PictureInPicture(); break;
            case "hide": CancelPageCapture(); if (target is not null) _ = target.PickElement(); break;
            case "hidden": ShowHidden(); break;
            case "find":
                if (spreadSettings != null) spreadSettings.FocusSearch();
                else if (Address.InternalRoot(Active?.Url) == Address.Settings) settings?.FocusSearch();
                else OpenFind();
                break;
            case "edit.findNext": if (findTerm != null) FindAgain(false); break;
            case "edit.findPrevious": if (findTerm != null) FindAgain(true); break;
            case "view.capture": if (Prefs.CapturesPages) CaptureScreenshot(); break;
            case "view.style": if (Prefs.SitesStyles) EditSiteStyle(); break;
            case "view.toolbar": Prefs.ToggleToolbar(); app.PreferencesChanged(); break;
            case "view.translate": TranslatePage(); break;
            case "view.sitePanel": WebPanelCommands().FirstOrDefault().Item2?.Invoke(); break;
            case "spaces.spread": if (Prefs.ShowsSpacesSpread && !PrivateWindow && !top) ShowSpacesSpread(); break;
            case "duplicate": if (Active is { } original) _ = DuplicateTab(original); break;
            case "file.share":
                if ((target?.Tab ?? Active) is { } shareTab) ShareTabs([shareTab]);
                break;
            case "copy": CopyTabAddresses(); break;
            case "tabs.copyMarkdown": CopyMarkdownLink(target?.Tab); break;
            case "edit.copyCleanLink": CopyTabAddresses(target?.Tab, true); break;
            case "paste": PasteAddressOrText(); break;
            case "preferences": OpenSettings(); break;
            case "help.feedback": WriteFeedback(); break;
            case "passwords": OpenPasswordsTab(); break;
            case "reload": ReloadPages(); break;
            case SiteDataReload.Command: _ = ClearSiteAndReload(); break;
            case "reloadOrigin": ReloadPages(fromOrigin: true); break;
            case "split": ToggleSplit(); break;
            case "tabs.addPane": AddSplitPage(); break;
            case "paneLeft": MovePane(-1); break;
            case "paneRight": MovePane(1); break;
            case "tabs.focusOtherPane": MovePane(1, wrap: true); break;
            case "site": ShowSiteCard(); break;
            case "fullscreen": ToggleFullScreen(); break;
            case "developer" or "view.webInspector": ToggleWebInspector(); break;
            case "view.webConsole": ShowWebConsole(); break;
            case "view.inspectElement": InspectWebElement(); break;
            case "developer.device": ToggleDeviceToolbar(); break;
            case "view.developerMode": ToggleDeveloperMode(); break;
            case "extensions": ShowExtensions(null); break;
            case "openFile":
                if (LittlePreview) KeepLittlePage();
                else if (FrontPeek != null) KeepPeek(false);
                else OpenFile();
                break;
            case "file.savePage": SavePage(); break;
            case "file.exportPDF": SavePdf(); break;
            case "print": (target?.Core ?? CurrentMarkdown?.PreviewCore)?.ShowPrintUI(CoreWebView2PrintDialogKind.System); break;
            case "zoomIn": case "zoomOut": case "zoomReset": ZoomCommand(id); break;
        }
    }

    private void PasteAddressOrText()
    {
        if (Keyboard.FocusedElement is UIElement editor &&
            editor is System.Windows.Controls.Primitives.TextBoxBase or PasswordBox)
        {
            ApplicationCommands.Paste.Execute(null, editor);
            return;
        }
        var text = AddressFieldMenu.Read(Clipboard.GetDataObject, preferLink: false);
        if (string.IsNullOrWhiteSpace(text)) return;
        var destination = Address.Destination(text, Prefs.Engine, Library.SiteSearches);
        CommitAddress(Address.ForCopy(destination), guess: HTTPSGuess.WasGuessed(text, destination) ? destination : null);
    }

    private readonly record struct NavigationState(bool Back, bool Forward, bool Loading, bool ReloadEnabled, bool FromOrigin);

    private NavigationState NavigationFor(Tab? pane = null)
    {
        // A kept Peek can stay in front when a different split pane takes focus.
        var preview = peek;
        if (pane != null && pane != Active)
            preview = Prefs.KeepPeeksOpen ? PeeksFor(pane).LastOrDefault() ?? peek : null;
        var tab = preview?.Tab ?? pane ?? Active;
        if (tab == null) return default;
        var page = preview ?? web.GetValueOrDefault(tab.Id);
        var history = preview == null && markdownStates.TryGetValue(tab, out var saved) ? saved : null;
        var hasPage = tab.Url != Address.Blank;
        var loading = hasPage && (page?.Loading == true || history is { Document: not null, Error: null } &&
            !documents.ContainsKey(tab.Id));
        var isWeb = IsWebForReload(tab);
        var reload = loading || preview != null ? isWeb : browser.ReloadTargets(front: pane).Any(IsWebForReload);
        return new(hasPage && (page?.Core?.CanGoBack == true || history?.Back.Count > 0),
            hasPage && (page?.Core?.CanGoForward == true || history?.Forward.Count > 0), loading, reload, isWeb);
    }

    private static Uri? ReloadAddress(Tab tab) => tab.Url != Address.Blank &&
        Uri.TryCreate(tab.Url, UriKind.Absolute, out var address) && Address.IsWebContent(address) ? address : null;

    private bool IsWebForReload(Tab tab) => ReloadAddress(tab) is { } address &&
        !(markdownStates.TryGetValue(tab, out var state) && state.Document != null) &&
        (web.ContainsKey(tab.Id) || !AcceptsMarkdown(address));

    private static void SetNavigationEnabled(Button button, bool enabled)
    {
        // TabBar.swift's Helm.dimmed is a single 50% fade. Stacking it with
        // the general button template makes the small chevrons disappear.
        if (button.Template != Design.NavigationButton.Value) button.Template = Design.NavigationButton.Value;
        if (button.ReadLocalValue(UIElement.IsEnabledProperty) is not bool old || old != enabled)
            button.IsEnabled = enabled;
        var opacity = enabled || SystemParameters.HighContrast ? 1 : .5;
        if (button.Opacity != opacity) button.Opacity = opacity;
    }

    private ContextMenu? MakeReloadMenu(NavigationState nav, Tab? pane = null)
    {
        if (nav.Loading || !nav.ReloadEnabled && !nav.FromOrigin) return null;
        return Design.Menu(ReloadMenuCommands(nav.ReloadEnabled, nav.FromOrigin, pane));
    }

    private IEnumerable<(string Name, Action? Run)> ReloadMenuCommands(bool reload, bool origin, Tab? pane = null)
    {
        if (reload) yield return ("Reload Page", () => ReloadPages(pane: pane));
        if (origin)
        {
            yield return ("Reload Page From Origin", () => ReloadPages(fromOrigin: true, pane: pane));
            var page = pane == null ? peek ?? ActivePage : web.GetValueOrDefault(pane.Id);
            yield return (SiteDataReload.Title, page?.ResetAddress != null ? () =>
            {
                if (pane != null && !FocusReloadPane(pane)) return;
                if ((peek ?? ActivePage) == page) _ = ClearSiteAndReload();
            } : null);
        }
    }

    private bool CanReloadPages(bool fromOrigin = false) => peek is { } preview ? ReloadAddress(preview.Tab) != null :
        browser.ReloadTargets(fromOrigin).Any(tab => ReloadAddress(tab) != null);

    private void PressReload(Tab? pane = null)
    {
        var nav = NavigationFor(pane);
        if (!nav.ReloadEnabled) return;
        if (!nav.Loading) ReloadPages(pane: pane);
        else if (pane == null || FocusReloadPane(pane)) StopLoading();
    }

    private bool FocusReloadPane(Tab pane)
    {
        if (!browser.Space.Panes.Contains(pane.Id)) return false;
        if (Active == pane) return true;
        // Focusing a split pane normally clears the picks. Keep them for Reload Page.
        var selection = browser.Selection.ToArray();
        FocusPane(pane);
        if (selection.Length > 0)
        {
            browser.Selection.UnionWith(selection);
            DrawChrome();
        }
        return true;
    }

    private void ReloadPages(bool fromOrigin = false, Tab? pane = null)
    {
        if (pane != null && !FocusReloadPane(pane)) return;
        if (peek is { } preview)
        {
            if (ReloadAddress(preview.Tab) != null) _ = preview.ReloadForNavigation(fromOrigin);
            return;
        }
        foreach (var tab in browser.ReloadTargets(fromOrigin, pane))
        {
            if (ReloadAddress(tab) == null) continue;
            if (tab == Active && ReloadMarkdown()) continue;
            if (tab != Active && markdownStates.TryGetValue(tab, out var state) && state.Document != null)
            {
                if (!CanCloseDocument(tab)) continue;
                LeaveMarkdown(tab, state);
                _ = MarkdownSurface(tab);
                if (browser.Space.Panes.Contains(tab.Id)) Draw();
            }
            else if (web.GetValueOrDefault(tab.Id) is { } page) _ = page.ReloadForNavigation(fromOrigin);
            else if (MarkdownSurface(tab) == null) _ = GetPage(tab).StartAsync();
        }
    }

    internal static double? WheelFactor(int delta, ModifierKeys modifiers, bool phased, bool enabled)
    {
        const int WindowsWheelNotch = 120;
        var notch = new WheelZoom.Notch(modifiers.HasFlag(Ctrl), (modifiers & ~Ctrl) != ModifierKeys.None,
            delta % WindowsWheelNotch != 0, phased, delta);
        return WheelZoom.Factor(notch, enabled);
    }

    private void CycleTab(int step)
    {
        var shared = PrivateWindow || browser.HidesPins ? [] : SharedPinEntries.Select(pin =>
            SharedPage(pin) ?? new Tab { SharedPinUrl = pin.Url, SharedPinId = pin.Id }).ToArray();
        if (browser.StepTab(step, shared) is not { } tab) return;
        if (!browser.Space.Tabs.Contains(tab) && Library.SharedPins.Find(pin => pin.Key == tab.SharedPinKey) is { } pin)
            OpenSharedPin(pin);
        else Select(browser.SplitEntry(tab));
    }

    private bool SelectNumberedSplit(int index)
    {
        if (browser.Space.Splits.Count == 0) return false;
        var targets = TabTargets();
        var shared = CountSharedTargets;
        var slot = Browser.NumberIndex(index + 1, shared + targets.Count) - shared;
        if (slot < 0) return false;
        var target = targets[slot];
        var pane = browser.SplitEntry(target.Page);
        if (pane == target.Page) return false;
        if (browser.PreviousForNumber(pane) is { } previous) Select(previous);
        else Select(pane, keepFolded: target.Folded);
        return true;
    }

    private void Fold() => Fold(false);
    private void FoldFromButton() => Fold(true);

    private void Fold(bool fromButton)
    {
        ButtonFold = null;
        if (!top && Prefs.HideSidebarUntilHover && Prefs.Sidebar != SidebarState.Hidden)
        {
            hiddenRevealed = false;
            DockedOverride = !DockedOverride;
            app.Dirty();
            DrawChrome();
            return;
        }
        hiddenRevealed = false;
        if (Prefs.NarrowStrip && Prefs.Sidebar != SidebarState.Hidden)
        {
            Prefs.Narrowed = false;
            app.PreferencesChanged();
            return;
        }
        if (!top && Prefs.FoldToIcons && Prefs.Sidebar != SidebarState.Hidden)
            Prefs.TurnSidebarIcons();
        else
        {
            Prefs.Sidebar = Prefs.Sidebar == SidebarState.Hidden ? SidebarState.Full : SidebarState.Hidden;
            Prefs.IconsTurnedByFold = false;
        }
        if (fromButton && !top && !Prefs.HideSidebarUntilHover && Prefs.Sidebar != SidebarState.Full)
            ButtonFold = Prefs.Sidebar;
        app.PreferencesChanged();
    }

    private void ToggleSplit()
    {
        if (browser.SplitSelection())
        {
            Draw();
            app.Dirty();
            return;
        }
        if (Active is not { } target) return;
        if (browser.Space.Panes.Count > 1)
        {
            ChangeSplit(() => browser.SeparateSplit(target));
            return;
        }
        SplitWithNewPage(target);
    }

    private bool CanRunAddSplitPage => Active is { } tab &&
        (browser.CanAddSplitPane(tab) || browser.SplitSelectionCount(tab) > 1);

    private void AddSplitPage()
    {
        if (Active is not { } tab) return;
        if (browser.SplitSelection()) { Draw(); app.Dirty(); }
        else SplitWithNewPage(tab);
    }

    private void SplitWithNewPage(Tab target)
    {
        if (!browser.SplitWithNewTab(target)) return;
        DismissOverlay();
        Draw();
        app.Dirty();
        FocusAddress(false);
    }

    private void MovePane(int step, bool wrap = false)
    {
        if (browser.PaneToFocus(step, wrap) is not { } pane || FrontFullScreenPage(pane)) return;
        DismissOverlay();
        FocusPane(pane);
        if ((peek ?? ActivePage) is { } page) page.FocusPage();
        else if (CurrentMarkdown is { IsEditing: true } document) document.FocusEditor();
        else if (pane.Url == Address.Blank) FocusAddress(true);
    }

    // Toggling an existing browser is distinct from opening a transient link preview.
    // Keep its normal placement intact even if Search exits in Little mode.
    private sealed record RegularFrame(Rect Bounds, WindowState State, double MinWidth, double MinHeight, bool Topmost);
    private RegularFrame? beforeLittle;

    internal void ToggleLittle()
    {
        if (LittlePreview) { KeepLittlePage(); return; }
        if (WebsitePopup) return;
        EndFullScreen();
        if (beforeLittle is { } frame)
        {
            WindowState = WindowState.Normal;
            MinWidth = frame.MinWidth;
            MinHeight = frame.MinHeight;
            SetProfileWindowBounds(frame.Bounds);
            Topmost = frame.Topmost;
            WindowState = frame.State;
            little = false;
            beforeLittle = null;
        }
        else
        {
            beforeLittle = new(ProfileWindowBounds(), WindowState, MinWidth, MinHeight, Topmost);
            little = true;
            WindowState = WindowState.Normal;
            MinWidth = Math.Min(420, MinWidth);
            MinHeight = Math.Min(320, MinHeight);
            Width = Math.Min(520, SystemParameters.WorkArea.Width);
            Height = Math.Min(400, SystemParameters.WorkArea.Height);
            Topmost = true;
        }
        DrawChrome();
        app.Dirty();
    }

    private void CaptureRegularFrame(WindowSession session)
    {
        if (beforeLittle is not { } frame) return;
        session.Width = frame.Bounds.Width;
        session.Height = frame.Bounds.Height;
        session.Left = frame.Bounds.Left;
        session.Top = frame.Bounds.Top;
        session.Maximized = frame.State == WindowState.Maximized;
    }

    private void CopyAddress(string url, bool clean = false)
    {
        if (url == Address.Blank) return;
        try
        {
            Clipboard.SetText(AddressForCopy(url, clean));
            Status("Address copied.");
        }
        catch (COMException) { Status("The clipboard is busy."); }
    }

    private void OpenFile()
    {
        var dialog = new OpenFileDialog { Filter = "Web pages and documents|*.htm;*.html;*.pdf;*.txt;*.md;*.markdown;*.svg|All files|*.*" };
        if (dialog.ShowDialog(this) == true)
            OpenTab(new Uri(dialog.FileName).AbsoluteUri, Active?.Private == true);
    }

    private void BookmarkPage()
    {
        BookmarkTab(peek?.Tab ?? Active, launching ? address?.Text : null);
    }

    private ContextMenu TabMenu(Tab tab)
    {
        var picked = browser.PickedPinTargets(tab);
        var menu = Design.Menu([
            ("Rename tab", () => RenameFromMenu(tab)),
            ("Duplicate tab", () => _ = DuplicateTab(tab)),
            ("Group tab…", () => GroupTab(tab)),
            (tab.Muted ? "Unmute tab" : "Mute tab", () => ToggleMute(tab)),
            ("Put Tab to Sleep", () => SleepByHand(tab)),
            (tab.Awake || Prefs.KeepsAwake(tab) ? "Let this site sleep" : "Keep this site awake", () =>
            {
                Prefs.KeepAwake(tab, !(tab.Awake || Prefs.KeepsAwake(tab)));
                app.PreferencesChanged();
            }),
            .. (CanEditTabStyle(tab) ? new (string, Action?)[] { ("Edit Site Style…", () => EditTabStyle(tab)) } : []),
            ("Add page to Split View", browser.CanAddSplitPane(tab) ? () => SplitWithNewPage(tab) : null),
            ("Site Information…", Address.IsBookmark(tab.Url) ? () => ShowSiteInformation(tab) : null),
            ("Copy address", () => CopyTabAddresses(tab)),
            ("Share…", ShareAddress(tab) != null || browser.Selection.Contains(tab.Id) &&
                browser.TabsToShare(tab).Any(item => ShareAddress(item) != null)
                ? () => ShareTabs(browser.TabsToShare(tab)) : null),
            ("Copy as Markdown Link", () => CopyMarkdownLink(tab)),
            ("Copy clean address", () => CopyTabAddresses(tab, true))
        ]);
        if (WindowMoveMenu(tab, picked) is { } windows) menu.Items.Insert(2, windows);
        AddTabPinCommands(menu, tab, picked);
        AddHomeTileMenu(menu, tab);
        AddSplitTabMenu(menu, tab);
        var move = new SpreadDrag(browser.Space, tab);
        if (SpaceMoveMenu("Move to Space", move, wholeSplit: false) is { } spaces)
            menu.Items.Insert(3, spaces);
        if (browser.Space.Splits.Any(split => split.Contains(tab.Id)) &&
            SpaceMoveMenu("Move Split View to Space", move) is { } splitSpaces)
            menu.Items.Insert(3, splitSpaces);
        AddSpaceRouteCommand(menu, browser.Space, tab);
        if (CanOpenInLittleWindow(tab))
        {
            var small = new MenuItem { Header = "Open in Small Window" };
            small.Click += (_, _) => OpenInLittleWindow(tab);
            menu.Items.Add(small);
        }
        AddGroundCommand(menu, tab);
        if (CanShowWebPanel(tab))
        {
            var inPanel = new MenuItem { Header = "Open in Side Panel" };
            inPanel.Click += (_, _) => ShowWebPanel(tab);
            menu.Items.Add(inPanel);
        }
        AddBrowserMenu(menu, tab, () => tab.Url, 1);
        if (Prefs.BookmarksFromMenu && Address.IsBookmark(tab.Url))
        {
            var bookmark = new MenuItem { Header = BookmarkCommand(tab) };
            bookmark.Click += (_, _) => BookmarkTab(tab);
            menu.Items.Insert(1, bookmark);
        }
        AddTabCloseCommands(menu, tab, picked);
        if (tab.Pinned && picked.Length < 2)
        {
            void Add(string name, Action run)
            {
                var item = new MenuItem { Header = name };
                item.Click += (_, _) => run();
                menu.Items.Insert(0, item);
            }
            Add("Delete pin", () => CloseTab(tab, single: true, deletePin: true));
            if (!Prefs.ShowsPinRows || !tab.PinnedAsRow) Add("Change letter…", () => EditPinLetter(tab));
            if (PinIconHome.Away(tab))
            {
                Add("Replace pinned page with current URL", () =>
                {
                    tab.PinHome = tab.Url;
                    tab.PinTitle = tab.Title;
                    DrawChrome();
                    app.Dirty();
                });
                Add("Back to pinned page", () => GoToPinHome(tab));
            }
        }
        return menu;
    }

    private void GroupTab(Tab tab)
    {
        if (tab.Private || Address.IsInternal(tab.Url)) return;
        var name = AskText("Tab group", browser.Space.Groups.Find(group => group.Id == tab.GroupId)?.Name ?? "");
        if (name is not null) ApplyTabGroup(tab, name);
    }

    private void ShowMainMenu(FrameworkElement anchor) => Design.ShowMenu(anchor, BuildMainMenu(anchor));

    private IEnumerable<(string, Action?)> LoginCommands()
    {
        if (Prefs.FillsPasswords) yield return ("Fill saved login", FillSavedLoginForCurrentTab);
        yield return ("Manage saved logins for this site…", ManageSavedLoginForCurrentTab);
    }

    internal ContextMenu BuildMainMenu(FrameworkElement anchor)
    {
        var menu = Design.Menu([
            ("New tab", () => ExecuteCommand("newTab")),
            ("New private tab", () => ExecuteCommand("private")),
            ("New window", () => ExecuteCommand("window")),
            (browser.RecentlyClosed.FirstOrDefault() is { Count: > 1 } group &&
                (app.OneWindowClosedEntries(CurrentProfile).FirstOrDefault()?.At ?? DateTimeOffset.MinValue) < group.At
                ? "Reopen " + group.Title : "Reopen closed tab", () => ExecuteCommand("reopen")),
            ("Switch tab…", OpenSwitcher),
            ("Previous Visited Tab", () => ExecuteCommand("tabs.visitedBack")),
            ("Next Visited Tab", () => ExecuteCommand("tabs.visitedForward")),
            ("Back to Pinned Page", Active is { } pin && PinIconHome.Away(pin) ? () => ExecuteCommand("tabs.pinHome") : null),
            .. HistoryMenuCommands(),
            .. (Prefs.CloseAfterHours != 0 ? new (string, Action?)[] { ("Archived Tabs…", ShowArchive) } : []),
            ("Spaces and profiles", () => ShowSpaces(anchor)),
            ("", null),
            ("Site card", ShowSiteCard),
            ("Share…", ShareAddress(peek?.Tab ?? Active) != null ? () => ExecuteCommand("file.share") : null),
            .. (!PrivateWindow && !Transient && ActivePage is { Tab.Private: false, Source.Scheme: "https" }
                ? LoginCommands() : []),
            ("Find on page", OpenFind),
            .. ReloadMenuCommands(CanReloadPages(), CanReloadPages(fromOrigin: true)),
            ("Reading mode", () => ExecuteCommand("reader")),
            ("Toggle Dark Mode", () => ExecuteCommand("view.look")),
            .. (Prefs.DarkenPages ? new (string, Action?)[] {
                (((peek ?? ActivePage)?.DuskShown == true ? "✓  " : "") + "Darken This Site",
                    (peek ?? ActivePage)?.CanDusk == true ? () => ExecuteCommand("view.dusk") : null),
                ((app.DuskPaused ? "✓  " : "") + "Pause Darkening", () => ExecuteCommand("view.duskPause"))
            } : []),
            ("Translate Page", TranslatePage),
            ("Float video", () => ExecuteCommand("pip")),
            ("Hide an element", () => ExecuteCommand("hide")),
            ("Show hidden elements", ShowHidden),
            .. (Prefs.SitesStyles ? new (string, Action?)[] { ("Edit Site Style…", () => EditSiteStyle()) } : []),
            .. (Prefs.CapturesPages ? new (string, Action?)[] { ("Capture…", CaptureScreenshot) } : []),
            ("Save Page As…", (peek ?? ActivePage)?.CanSaveArchive == true ? SavePage : null),
            ("Save as PDF…", SavePdf),
            ("", null),
            ("Split View", ToggleSplit),
            ("Add Page to Split View", CanRunAddSplitPage ? AddSplitPage : null),
            ("Focus Other Page", browser.Space.Panes.Count > 1 ? () => MovePane(1, wrap: true) : null),
            ("Little window", ToggleLittle),
            .. (OffersPinless ? new (string, Action?)[] { (browser.PinlessTitle, TogglePinless) } : []),
            ("Full screen", ToggleFullScreen),
            ("Tabs down the side / across the top", () => ExecuteCommand("layout")),
            (Prefs.Toolbar ? "Hide Toolbar" : "Show Toolbar", () => ExecuteCommand("view.toolbar")),
            (FoldCommands.foldTitle(!top, RestingFolded,
                !top && (Prefs.FoldToIcons || Prefs.NarrowStrip) && !Prefs.HideSidebarUntilHover, icons), Fold),
            ("", null),
            ("Bookmark this page", BookmarkPage),
            ("Bookmark all tabs…", BookmarkAllTabs),
            (Prefs.ShowBookmarksBar ? "Hide bookmarks bar" : "Show bookmarks bar", () => ExecuteCommand("bookmarks.bar")),
            ("Bookmarks", () => ShowLibrary(LibraryPage.Bookmarks)),
            ("History", () => ShowLibrary(LibraryPage.History)),
            ("Bring Things Over…", BringThingsOver),
            ("Import History…", ImportHistory),
            ("Export History…", ExportHistory),
            ("Clear Browsing Data…", ShowClearHistory),
            ("Clear History…", ShowClearHistory),
            ("Downloads", ShowDownloads),
            ("Extensions", () => ExecuteCommand("extensions")),
            .. (app.HasAgent ? new (string, Action?)[] { ("Stop Agent", app.StopAgent) } : []),
            .. (CanStartLocalAutomation ? new (string, Action?)[] {
                ("Run local test plan…", ChooseLocalAutomationPlan) } : []),
            .. (IsLocalAutomationRunning ? new (string, Action?)[] {
                ("Stop local test plan", CancelLocalAutomation) } : []),
            .. (HasInspectorTarget ? new (string, Action?)[] {
                ("Web Inspector", ToggleWebInspector), ("JavaScript Console", ShowWebConsole),
                ("Inspect Element", InspectWebElement) } : []),
            .. (CanUseDeveloperLite ? new (string, Action?)[] {
                ("Device Toolbar", ToggleDeviceToolbar), ("Lighthouse", ShowLighthouse), ("Recorder", ShowRecorder) } : []),
            .. (app.Updates.State.Stage == UpdateStage.Ready || app.Updates.State.CanInstall ? new (string, Action?)[] {
                (app.Updates.State.CanInstall ? app.Updates.InstallAction : app.Updates.ReadyAction, app.ActOnUpdate) } : []),
            ("Settings", OpenSettings),
            ("What's New…", OpenWhatsNew),
            ("Welcome…", ShowWelcome),
            ("Search Website", OpenSearchWebsite),
            ("Send Feedback", WriteFeedback),
            ("Exit Search", app.ExitSearch)
        ]);
        var find = menu.Items.OfType<MenuItem>().First(item => item.Header as string == "Find on page");
        menu.Items.Insert(menu.Items.IndexOf(find) + 1, SpellingMenu());
        menu.Items.Insert(menu.Items.IndexOf(find) + 2, SubstitutionsMenu());
        if (!PrivateWindow && !Transient && Active is not { Private: true })
        {
            var side = new MenuItem { Header = "Side Panel" };
            foreach (var (name, action) in WebPanelCommands())
            {
                if (action == null) { side.Items.Add(new Separator()); continue; }
                var item = new MenuItem { Header = name };
                item.Click += (_, _) => action();
                side.Items.Add(item);
            }
            if (side.Items.Count > 0) menu.Items.Insert(3, side);
        }
        return menu;
    }

    private void ShowProfiles(FrameworkElement anchor)
    {
        if (PrivateWindow) return;
        Design.ShowMenu(anchor, MakeProfilesMenu());
    }

    internal ContextMenu MakeProfilesMenu()
    {
        var choices = new List<(string, Action?)>();
        foreach (var group in app.ManagedProfileSpaces().GroupBy(space => App.ProfileName(space.Profile)))
        {
            var profile = group.Key;
            var name = app.Library(profile).ProfileLabel ?? (profile == "Default" ? "Personal" : group.First().Name);
            var local = ProfileDestination(profile);
            choices.Add(((profile == CurrentProfile ? "✓  " : "") + name, () =>
            {
                if (profile == CurrentProfile || app.TryJoinProfile(this, profile)) return;
                if (local != null) ChangeSpace(local);
                else app.ActivateProfile(profile);
            }));
        }
        choices.Add(("", null));
        choices.Add(("Download folder for this profile…", () => app.Fetches.SetDestination(this, false)));
        if (Prefs.ProfileDownloadFolders?.ContainsKey(CurrentProfile) == true)
            choices.Add(("Use the default download folder", () => app.Fetches.SetDestination(this, false, reset: true)));
        choices.Add(("", null));
        choices.Add(("New Profile…", () => CreateSpace(true)));
        choices.Add(("Manage Profiles…", () =>
        {
            const string page = "Spaces & Pins";
            if (TakeBySpacesSpread(SpreadPlace.Settings)) spreadSettings?.SwitchTo(page);
            else OpenSettingsTab(Address.Settings + Uri.EscapeDataString(page));
        }));
        return Design.Menu(choices);
    }

    private void ShowSpaces(FrameworkElement anchor)
    {
        if (PrivateWindow) { ShowSettingsCategory("Spaces & Pins"); return; }
        Design.ShowMenu(anchor, MakeSpacesMenu());
    }

    internal ContextMenu MakeSpacesMenu()
    {
        var spaces = app.OneWindowSpaces(this);
        var choices = spaces.Select<Workspace, (string, Action?)>(space =>
            (space.Name, () => GoToSpace(space))).ToList();
        choices.Add(("", null));
        choices.Add(("New space…", () => CreateSpace(false)));
        choices.Add(("New space with separate sign-ins…", () => CreateSpace(false, separateSignIns: true)));
        choices.Add(("New space with separate profile…", () => CreateSpace(true)));
        choices.Add(("Rename this space…", RenameSpace));
        choices.Add(("Change space color…", ColorSpace));
        choices.Add(("Change space icon…", PickSpaceIcon));
        if (Prefs.UsesSpaces)
        {
            choices.Add(("Download folder for this space…", () => app.Fetches.SetDestination(this, true)));
            if (Prefs.SpaceDownloadFolders?.ContainsKey(browser.Space.Id) == true)
                choices.Add(("Use the profile download folder", () => app.Fetches.SetDestination(this, true, reset: true)));
        }
        choices.Add(("Send links to this space…", EditSpaceRoutes));
        choices.Add(("Import Search spaces…", ImportSearchSpaces));
        choices.Add(("Export spaces…", ExportSpaces));
        if (OffersSpaceFolder) choices.Add(($"Convert “{browser.Space.Name}” to Folder…", AskFolderFromSpace));
        if (SpaceRows.Count > 1)
            choices.Add(("Delete this space…", DeleteSpace));
        else if (ProfileMergeId != null && ProfileRemoval.CanRemove(CurrentProfile))
            choices.Add(("Delete this profile…", DeleteSpace));
        var menu = Design.Menu(choices);
        for (var index = 0; index < spaces.Count; index++)
        {
            var item = (MenuItem)menu.Items[index];
            item.Icon = SpaceSymbol(spaces[index], false);
            item.IsChecked = browser.Space.Id == spaces[index].Id;
        }
        return menu;
    }

    internal void ChangeSpace(Workspace space, bool precise = false, Tab? taking = null)
    {
        if (app.TryJoinProfileSpace(this, space, precise)) return;
        ChangeLocalSpace(space, precise, taking);
    }

    private void ChangeLocalSpace(Workspace space, bool precise = false, Tab? taking = null)
    {
        var spaces = browser.Session.Spaces;
        var gap = spaces.IndexOf(space) - spaces.IndexOf(browser.Space);
        var wraps = Prefs.WrapSpaces && spaceCreation == null &&
            (!Prefs.ProfilesInOneWindow || app.OneWindowSpaces(this).Count == spaces.Count);
        var direction = Math.Sign(Browser.RingGap(gap, spaces.Count, wraps));
        var leaving = direction == 0 ? null : spacePaint;
        ClearSpaceCreation();
        DismissOverlay();
        CloseAllPeeks();
        ReleaseFind();
        if (space != browser.Space) switcherPreviews.Clear();
        browser.SwitchSpace(space);
        if (taking != null && space.Tabs.Contains(taking))
        {
            TakeLiveTwin(taking);
            browser.Select(taking);
        }
        Draw();
        SlideToSpace(direction, precise, leaving: leaving);
        if (libraryPanel == LibraryPage.Downloads) { CloseDownloadSidePanel(); ShowDownloadsSidePanel(toggle: false); }
        else if (libraryPanel is { } panel) ShowLibrary(panel);
        else if (IsActive && !EditingChrome && spreadSurface == null && app.GlobalField == null)
            FocusSelectedContent();
        app.Dirty();
    }

    private void RenameSpace()
    {
        if (AskText("Rename space", browser.Space.Name) is not { Length: > 0 } name) return;
        browser.Space.Name = name;
        DrawChrome();
        app.Dirty();
    }

    private async void DeleteSpace()
    {
        var space = browser.Space;
        if (SpaceRows.Count == 1)
        {
            if (ProfileMergeId != null && ProfileRemoval.CanRemove(CurrentProfile))
                await RequestProfileRemoval(CurrentProfile, Library.ProfileLabel ?? space.Name);
            return;
        }
        if (MessageBox.Show(this, $"Close the tabs in {space.Name} and delete the space?" + SeparateStoreNotice(space), "Delete space",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes ||
            closed || browser.Space != space) return;
        if (!space.Tabs.ToArray().All(CanCloseDocument) || closed || browser.Space != space ||
            browser.Session.Spaces.FirstOrDefault(row => row != space) is not { } next) return;
        if (!await RemoveSpaceFromWindow(space, next) && !closed)
            Status("The space was removed. Its separate sign-in store could not be removed.");
    }

    private static string SeparateStoreNotice(Workspace space) => space.SeparateSignIns
        ? "\n\nSearch will remove the space's cookies and sign-ins if no other window uses them."
        : "";

    private async Task<bool> RemoveSpaceFromWindow(Workspace space, Workspace next)
    {
        browser.HandOffSharedPinsBeforeRemoving(space);
        foreach (var tab in space.Tabs) ReleasePage(tab);
        if (browser.Space == space) ChangeSpace(next);
        browser.Session.Spaces.Remove(space);
        browser.Session.EnsureProfileHomes();
        app.Fetches.ForgetFolder(space.Id);
        app.SpacesChanged();
        if (!space.SeparateSignIns) return true;
        var profile = App.ProfileName(space.Profile);
        var store = space.SignInStore(profile);
        if (app.RetainsSignInStore(profile, store)) return true;
        app.Library(profile).ForgetSpaceHistory(space.Id);
        app.SaveHistoryRemoval(profile, forgetSessionBackup: true);
        return await DeleteSeparateSignInStore(profile, store);
    }

    private async void SavePage()
    {
        if ((peek ?? ActivePage) is not { CanSaveArchive: true } target) return;
        var archive = target.ArchiveWriter();
        var profile = target.Profile;
        var isPrivate = target.Tab.Private || PrivateWindow;
        var address = target.Source?.AbsoluteUri;
        var dialog = new SaveFileDialog
        {
            Title = "Save Page As", FileName = "Page.mhtml", Filter = "Web archive|*.mhtml",
            DefaultExt = ".mhtml", AddExtension = true, OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (await archive(dialog.FileName))
                app.Fetches.Saved(this, profile, isPrivate, dialog.FileName, address);
            else if (!closed) MessageBox.Show(this, "Choose an .mhtml file and keep the original page open until it finishes saving.",
                "Couldn’t save the page", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or
            InvalidOperationException or ArgumentException or InvalidDataException or System.Text.Json.JsonException or TimeoutException or OperationCanceledException)
        {
            if (!closed) MessageBox.Show(this, error.Message, "Couldn’t save the page", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SavePdf()
    {
        var target = peek ?? ActivePage;
        if ((target?.Core ?? CurrentMarkdown?.PreviewCore) is not { } core) return;
        var profile = target?.Profile ?? CurrentProfile;
        var isPrivate = target?.Tab.Private ?? Active?.Private == true;
        var address = target?.Source?.AbsoluteUri;
        var dialog = new SaveFileDialog { FileName = "Search.pdf", Filter = "PDF document|*.pdf", DefaultExt = ".pdf" };
        if (dialog.ShowDialog(this) != true) return;
        if ((target?.Core ?? CurrentMarkdown?.PreviewCore) != core || target?.Source?.AbsoluteUri != address)
        {
            Status("The page changed. Choose Save as PDF again.");
            return;
        }
        try
        {
            if (await PdfExport.Save(core, dialog.FileName))
            {
                DownloadMark.Apply(dialog.FileName);
                app.Fetches.Saved(this, profile, isPrivate, dialog.FileName, address);
            }
            else Status("The page couldn't be saved as PDF.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or InvalidOperationException or OperationCanceledException or ArgumentException) { Status(error.Message); }
    }

    // WebView2 can share a process between tabs. Replace the unresponsive
    // controller alone, keeping the tab's profile, split position and URL.
    internal bool ReplaceHungPage(TabPage stale)
    {
        var tab = stale.Tab;
        if (closed || app.IsExiting || web.GetValueOrDefault(tab.Id) != stale ||
            !browser.Session.Spaces.Any(space => space.Tabs.Contains(tab))) return false;
        if (movie?.Page == stale) LandVideo();
        web.Remove(tab.Id);
        stale.Dispose();
        tab.Suspended = false;
        var replacement = new TabPage(this, app, tab, stale.Profile, inheritedProfile: stale.RuntimeProfile);
        web.Add(tab.Id, replacement);
        Draw();
        _ = replacement.StartAsync();
        return true;
    }
}

internal sealed partial class TabPage
{
    internal bool CanSaveArchive => !disposed && Core != null && !Loading && committedDocument == currentNavigationId &&
        Source?.Scheme is "http" or "https" or "file";

    // Capture the document identity before the picker opens. Selecting another
    // tab is fine, but a reload of this same URL must not replace the request.
    internal Func<string, Task<bool>> ArchiveWriter()
    {
        var navigation = committedDocument;
        var core = Core;
        var url = Source;
        bool Current() => CanSaveArchive && navigation == committedDocument && Core == core && Source == url;
        return async path =>
        {
            if (!Current() || core == null || !Path.GetExtension(path).Equals(".mhtml", StringComparison.OrdinalIgnoreCase))
                return false;
            var raw = await core.CallDevToolsProtocolMethodAsync("Page.captureSnapshot", """{"format":"mhtml"}""")
                .WaitAsync(TimeSpan.FromSeconds(60));
            if (!Current()) return false;
            var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".search-{Guid.NewGuid():N}.tmp");
            var owned = false;
            try
            {
                // Both the MIME payload and its JSON wrapper can be large.
                await Task.Run(() =>
                {
                    using var response = System.Text.Json.JsonDocument.Parse(raw);
                    if (!response.RootElement.TryGetProperty("data", out var data) || data.GetString() is not { Length: > 0 } text)
                        throw new InvalidDataException("The page did not return a web archive.");
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        owned = true;
                        using var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false));
                        writer.Write(text);
                    }
                    DownloadMark.Apply(temporary);
                });
                if (!Current()) return false;
                File.Move(temporary, path, overwrite: true);
                owned = false;
                return true;
            }
            finally
            {
                if (owned) File.Delete(temporary);
            }
        };
    }

    internal async Task ReloadForNavigation(bool fromOrigin)
    {
        if (Core is not { } core) await StartAsync();
        else if (!Tab.Suspended || TryWake(core)) await ReloadWithDeveloperMode(fromOrigin);
    }
}
