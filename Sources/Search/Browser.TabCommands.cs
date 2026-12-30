using System.Runtime.InteropServices;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    internal void ForgetClosedPages(string profile, DateTimeOffset cutoff)
    {
        foreach (var window in windows) window.ForgetClosedPages(profile, cutoff);
        RecentlyClosedWindows.Forget(profile, cutoff);
    }

    internal BrowserWindow? ReopenWindow(Guid id, string profile)
    {
        var owner = OneWindowClosedEntries(profile).FirstOrDefault(entry => entry.Id == id)?.Profile ?? profile;
        if (RecentlyClosedWindows.Take(id, owner) is not { } session) return null;
        Dirty();
        return RestoreOneWindowSessions([session], show: true) is { } restored ? ShowFront(restored) : null;
    }
}

internal sealed partial class TabPage
{
    private static string TabUndoScript(string channel) => $$"""
        (() => {
          const send = globalThis.chrome?.webview?.postMessage?.bind(globalThis.chrome.webview);
          if (!send) return;
          let edits = 0;
          addEventListener("input", e => {
            if (!e.isTrusted) return;
            edits++;
            send("{{channel}}:close-undo-cancel");
          }, true);
          addEventListener("pointerdown", e => {
            if (e.isTrusted) send("{{channel}}:close-undo-cancel");
          }, true);
          addEventListener("keydown", e => {
            if (!e.isTrusted || ["Control", "Shift", "Alt", "Meta"].includes(e.key)) return;
            if (!e.repeat && !e.isComposing && e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey &&
                e.key.toLowerCase() === "z") {
              const before = edits;
              setTimeout(() => send(!e.defaultPrevented && edits === before &&
                !document.fullscreenElement && !document.pointerLockElement && !document.hidden
                ? "{{channel}}:close-undo" : "{{channel}}:close-undo-cancel"), 0);
            } else send("{{channel}}:close-undo-cancel");
          }, true);
        })();
        """;
}

internal sealed partial class BrowserWindow
{
    private int tabClickTicket;
    private TextBox? nameEditor;
    internal TextBox? TabNameEditor => nameEditor;
    internal void ForgetClosedPages(string profile, DateTimeOffset cutoff) => browser.ForgetClosedPages(profile, cutoff);

    private void ReopenPages(Guid? id = null)
    {
        if (PrivateWindow || Transient) return;
        // A merged window can be restored from its surviving sibling even
        // when History only lists entries belonging to the current profile.
        if (!id.HasValue && app.OneWindowClosedEntries(CurrentProfile).FirstOrDefault() is { } recent &&
            recent.At > (browser.RecentlyClosed.FirstOrDefault()?.At ?? DateTimeOffset.MinValue))
        {
            app.ReopenWindow(recent.Id, CurrentProfile);
            return;
        }
        if (browser.Reopen(id) == null) return;
        ClosePeek();
        DismissOverlay();
        Draw();
        if (libraryPanel == LibraryPage.History) ShowLibrary(LibraryPage.History);
        app.Dirty();
    }

    internal string? CopyText(Tab? explicitTab = null, bool clean = false)
    {
        var addresses = browser.AddressesToCopy(peek?.Tab ?? Active, explicitTab);
        if (addresses.Length == 0) return null;
        return string.Join("\n", addresses.Select(url => AddressForCopy(url, clean)));
    }

    private string AddressForCopy(string url, bool clean)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var target))
            url = clean ? Shield.CleanLinkForCopy(target) : Address.ForCopy(target);
        return Address.Clean(url);
    }

    internal Action<DataObject> WriteAddressClipboard { get; set; } = data => Clipboard.SetDataObject(data, true);

    private void CopyTabAddresses(Tab? explicitTab = null, bool clean = false)
    {
        if (CopyText(explicitTab, clean) is not { } text) return;
        try
        {
            WriteAddressClipboard(new DataObject(DataFormats.UnicodeText, text));
            var count = text.Count(c => c == '\n') + 1;
            Status(count == 1 ? "Address copied." : $"{count} addresses copied.");
        }
        catch (COMException) { Status("The clipboard is busy."); }
    }

    private void ReleasePage(Tab item)
    {
        TidyTitleClosed(item);
        CloseStack(item.Id);
        RemoveDocument(item);
        ForgetSwitcherPreview(item.Id);
        if (web.Remove(item.Id, out var target) && !app.SavesSignInBeforeDisposing(this, target))
        {
            target.Dispose();
            if (web.Count == 0 && !closed && !app.IsExiting)
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
                {
                    if (web.Count == 0 && !closed && !app.IsExiting) ProcessHealth.CheckMemory();
                });
        }
        item.Suspended = false;
        privateSites.Remove(item.Id);
        item.Popups.Close();
    }

    private void WatchCloseUndo()
    {
        PreviewMouseDown += (_, _) => browser.ForgetCloseUndo();
        Deactivated += (_, _) => browser.ForgetCloseUndo();
    }

    private bool TakeCloseUndo()
    {
        if (!Prefs.UndoReopensTab || ActivePage?.View.IsKeyboardFocusWithin == true) return false;
        if (Keyboard.FocusedElement is PasswordBox or TextBoxBase { CanUndo: true })
        {
            browser.ForgetCloseUndo();
            return false;
        }
        if (TakeSplitUndo())
        {
            browser.ForgetCloseUndo();
            return true;
        }
        return ReopenLastEdit();
    }

    private bool ReopenLastEdit()
    {
        if (!Prefs.UndoReopensTab || closed || PrivateWindow || Transient || peek != null || ExtensionPanelVisible ||
            spreadSurface != null || findTerm != null || HasFloatingDownloads ||
            overlay.Visibility == Visibility.Visible && !(address is { Text.Length: 0 } && Active?.Url == Address.Blank))
            return false;
        if (browser.UndoTabMove())
        {
            Draw();
            Status("Move undone");
            app.Dirty();
            return true;
        }
        if (browser.LastCloseToUndo is not Guid id) return false;
        ReopenPages(id);
        return true;
    }

    internal void CloseUndoFromPage(TabPage page, bool undo)
    {
        if (closed || !IsActive || !browser.Space.Panes.Contains(page.Tab.Id)) return;
        if (undo && Prefs.UndoReopensTab && AcceptsPageKeys(page))
        {
            if ((browser.CanUndoSplitEdit || browser.CanUndoSplitSize) && UndoSplitChange())
            {
                browser.ForgetCloseUndo();
                return;
            }
            if (ReopenLastEdit()) return;
        }
        browser.ForgetCloseUndo();
    }

    private void CloseSet(TabCloseAction kind, Tab? anchor = null)
    {
        var removed = browser.CloseTabs(kind, anchor, CanCloseDocument);
        if (removed.Length == 0) return;
        DismissOverlay();
        ClosePeek();
        ReleaseFind();
        foreach (var item in removed) ReleasePage(item);
        if (Active == null) { CloseRequested(); return; }
        Draw();
        if (libraryPanel == LibraryPage.History) ShowLibrary(LibraryPage.History);
        app.Dirty();
    }

    private void AddTabCloseCommands(ContextMenu menu, Tab tab, Tab[] picked)
    {
        MenuItem Add(string title, Action run, bool enabled)
        {
            var item = SectionMenuItem(title, () => { menu.IsOpen = false; run(); });
            item.IsEnabled = enabled;
            menu.Items.Add(item);
            return item;
        }
        void Relative(string title, TabCloseAction action) =>
            Add(title, () => CloseSet(action, tab), browser.Closing(action, tab).Length != 0);

        menu.Items.Add(new Separator());
        if (picked.Length > 1)
            Add($"Close {picked.Length} Tabs", () =>
            {
                if (browser.PickedPinTargets(tab).SequenceEqual(picked)) ClosePickedTabs();
            }, picked.Any(CanCloseTab));
        else
        {
            if (browser.ShouldPutAway(tab, force: true)) Add("Put away", () => PutAway(tab, force: true), true);
            Add("Close tab", () => CloseTab(tab), CanCloseTab(tab));
        }
        Relative("Close other tabs", TabCloseAction.Others);
        Relative(top ? "Close tabs to the left" : "Close tabs above", TabCloseAction.Above);
        Relative(top ? "Close tabs to the right" : "Close tabs below", TabCloseAction.Below);
        var title = AddressReopenTitle("Reopen Closed Tab");
        var reopen = Add(title ?? "Reopen Closed Tab", () => ReopenPages(), title != null);
        var shortcut = Shortcuts.First(key => key.Id == "reopen");
        reopen.InputGestureText = Prefs.Shortcuts.GetValueOrDefault(shortcut.Id, shortcut.Default);
    }

    private void ClosePickedTabs()
    {
        if (Active is not { } tab || browser.Selection.Count == 0) return;
        var selected = browser.Space.Tabs.Where(item => browser.Selection.Contains(item.Id)).ToArray();
        if (selected.Any(item => item.IsPin || browser.ShouldPutAway(item)))
        {
            if (!selected.All(CanCloseDocument)) return;
            browser.Selection.Clear();
            browser.CloseTogether(() =>
            {
                foreach (var item in selected.OrderBy(item => item == tab))
                    if (!closed && !PutAway(item)) CloseTab(item, single: true);
            }, TabCloseAction.Selected);
        }
        else CloseSet(TabCloseAction.Selected);
    }

    private void CloseFront()
    {
        if (address != null || overlay.Visibility == Visibility.Visible)
        {
            var keep = address == null || launching ||
                Active?.Url != Address.Blank && !Prefs.CloseUnderField;
            DismissOverlay();
            if (keep) return;
        }
        if (peek != null) { DismissPeek(); return; }
        if (ExtensionPanelVisible) { CloseExtensionPanel(); return; }
        if (Active is not { } tab) return;
        if (browser.Selection.Count != 0)
        {
            ClosePickedTabs();
            return;
        }
        if (PutAway(tab)) return;
        if (browser.ClosesWindowWithPage(tab) && !PrivateWindow && !Transient)
        {
            CloseRequested();
            return;
        }
        if (!PrivateWindow && !Transient && browser.KeepsBlankOnClose(tab))
        {
            browser.ForgetCloseUndo();
            tab.Draft = "";
            FocusAddress(true);
            return;
        }
        CloseTab(tab, single: true);
        if (!closed && tab.Url != Address.Blank && Active?.Url == Address.Blank && Prefs.FloatingNewTab)
            FocusAddress(true);
    }

    private bool PutAway(Tab tab, bool force = false)
    {
        if (!browser.ShouldPutAway(tab, force)) return false;
        if (!CanCloseDocument(tab)) return true;
        ClosePeek();
        ReleaseFind();
        browser.PutAwayGrouped(tab);
        ReleasePage(tab);
        Draw();
        app.Dirty();
        return true;
    }

    private async void ClickCurrentTab(Tab tab)
    {
        var ticket = ++tabClickTicket;
        if (Prefs.ClickKeepsName && Prefs.AlwaysShowAddress && !icons && tab.Url != Address.Blank) return;
        if (Prefs.ClickRenames && !icons)
        {
            await Task.Delay(System.Windows.Forms.SystemInformation.DoubleClickTime);
            if (closed || ticket != tabClickTicket || Active != tab || overlay.Visibility == Visibility.Visible ||
                !IsActive || nameEditor != null) return;
        }
        EditTabAddress(tab);
    }

    private void EditTabAddress(Tab tab)
    {
        if (tab != Active || tab.Url == Address.Blank || Address.IsInternal(tab.Url) ||
            peek != null || RenameRow(tab) is not { IsLoaded: true, ActualWidth: >= 60 } row)
        {
            FocusAddress(true);
            return;
        }
        addressFloating = false;
        OpenAddressBox("Search or enter an address", FieldAddress(), tabRow: row);
    }

    internal Button? VisibleTabButton(Tab tab) =>
        shortcutRows.GetValueOrDefault(tab.Id) is Button { IsVisible: true } row ? row : null;

    internal Button? RenameRow(Tab tab)
    {
        if (VisibleTabButton(tab) is not { } row) return null;
        if (top) return row;
        if (icons || OpeningIcons) return null;
        if (!tab.IsPin) return row;
        if (!Prefs.ShowsPinRows || !tab.PinnedAsRow) return null;
        var folders = Prefs.PinFolders && browser.Space.Groups.Any(group => group.PinFolder);
        return Prefs.ShowsListedPinTiles && !folders ? null : row;
    }

    internal void RenameFromMenu(Tab tab)
    {
        if (RenameRow(tab) is { } row)
        {
            row.BringIntoView();
            RenameInRow(row, tab);
            return;
        }
        var shown = tab.Label;
        if (AskText("Rename tab", shown) is not { } name || name == shown.Trim()) return;
        if (browser.UpdateSharedPin(tab, pin => pin with { Title = name }))
        {
            DrawChrome();
            return;
        }
        tab.Name = name.Length == 0 ? null : name;
        TidyTitleSaw(tab);
        Draw();
        app.Dirty();
    }

    internal bool ApplyTabGroup(Tab tab, string name, bool pinned = false)
    {
        if (!browser.GroupTabs(tab, name, pinned)) return false;
        Draw();
        app.Dirty();
        return true;
    }

    private sealed record AddressMenuEntry(string Id, string Title, Action Run, string Shortcut = "", string Keywords = "");

    private IEnumerable<AddressMenuEntry> AddressMenuEntries()
    {
        var tab = Active;
        var page = peek ?? ActivePage;
        var web = page is { IsDisposed: false, Core: not null, Source.Scheme: "http" or "https" };
        var spaces = !PrivateWindow && !Transient ? app.OneWindowSpaces(this) : [];
        var profiles = CommandProfiles().ToArray();
        var panes = browser.Space.Panes;
        var split = panes.Count > 1;
        var panel = WebPanelCommands();

        foreach (var shortcut in Shortcuts)
        {
            var id = shortcut.Id;
            if (id.StartsWith("spaces.", StringComparison.Ordinal) && (!Prefs.UsesSpaces || spaces.Count == 0)) continue;
            if (id.StartsWith("profiles.", StringComparison.Ordinal) && profiles.Length < 2) continue;
            if (AddressCommands.RequiresPage(id) && !web) continue;

            var title = id switch
            {
                "address" or "switch" or "nextTab" or "previousTab" or "edit.findNext" or "edit.findPrevious" or
                    "toggleDownloadsPanel" or "developer" or "tabs.pin" or "tabs.pinRow" or "tabs.mute" or "file.exportPDF" => null,
                "tabs.closeAbove" => browser.Closing(TabCloseAction.Above).Length == 0 ? null : top ? "Close Tabs to the Left" : shortcut.Title,
                "tabs.closeBelow" => browser.Closing(TabCloseAction.Below).Length == 0 ? null : top ? "Close Tabs to the Right" : shortcut.Title,
                "tabs.closeOthers" => browser.Closing(TabCloseAction.Others).Length == 0 ? null : shortcut.Title,
                "tabs.sleep" => !split ? shortcut.Title : null,
                "tabs.pinHome" => tab != null && PinIconHome.Away(tab) ? shortcut.Title : null,
                "file.savePage" => page?.CanSaveArchive == true ? shortcut.Title : null,
                "view.style" => page?.Tab.Private == false && Prefs.SitesStyles ? shortcut.Title : null,
                "view.sitePanel" => panel.FirstOrDefault().Item1,
                "view.capture" => Prefs.CapturesPages && web ? shortcut.Title : null,
                "view.dusk" => page?.CanDusk == true ? shortcut.Title : null,
                "view.duskPause" => !Prefs.DarkenPages ? null : app.DuskPaused ? "Resume Darkening" : shortcut.Title,
                "view.toolbar" => Prefs.Toolbar ? "Hide Toolbar" : shortcut.Title,
                "spaces.spread" => CanShowSpacesSpread ? shortcut.Title : null,
                "spaces.next" => AdjacentProfileSpace(1) != null ? shortcut.Title : null,
                "spaces.previous" => AdjacentProfileSpace(-1) != null ? shortcut.Title : null,
                "history.archive" => Prefs.CloseAfterHours != 0 ? shortcut.Title : null,
                "view.webInspector" or "view.webConsole" or "view.inspectElement" =>
                    HasInspectorTarget ? shortcut.Title : null,
                "developer.device" => CanUseDeveloperLite ? shortcut.Title : null,
                "view.developerMode" => web ? shortcut.Title : null,
                "back" => CanStep(true) ? shortcut.Title : null,
                "forward" => CanStep(false) ? shortcut.Title : null,
                AddressCommands.BackHistory => HistoryPage()?.HasHistory(back: true) == true ? shortcut.Title : null,
                AddressCommands.ForwardHistory => HistoryPage()?.HasHistory(back: false) == true ? shortcut.Title : null,
                "reload" => CanReloadPages() ? shortcut.Title : null,
                "reloadOrigin" => CanReloadPages(fromOrigin: true) ? shortcut.Title : null,
                SiteDataReload.Command => page?.ResetAddress != null && CanReloadPages(fromOrigin: true) ? shortcut.Title : null,
                "view.translate" => page?.CanTranslate == true ? shortcut.Title : null,
                "pip" => page?.Core != null ? shortcut.Title : null,
                "hide" or "hidden" => Curtain.Host(page?.Source) != null ? shortcut.Title : null,
                "site" => web ? shortcut.Title : null,
                "split" => AddressSplitTitle(tab),
                "paneLeft" => split && tab != null && panes[0] != tab.Id ? shortcut.Title : null,
                "paneRight" => split && tab != null && panes[^1] != tab.Id ? shortcut.Title : null,
                "tabs.focusOtherPane" => split ? shortcut.Title : null,
                "tabs.addPane" => split && CanRunAddSplitPage ? shortcut.Title : null,
                "bookmark" => (peek?.Tab ?? tab) is { Private: false } current ? BookmarkCommand(current) : null,
                "bookmarks.bar" => Prefs.ShowBookmarksBar ? "Hide Bookmarks Bar" : shortcut.Title,
                "bookmarks.all" => Search.Core.Library.BookmarkableTabs(browser.Space.Tabs).Count > 0 ? shortcut.Title : null,
                "view.floatingSidebar" => CanFloatSidebar ? shortcut.Title : null,
                "sidebar" => FoldCommands.foldTitle(!top, RestingFolded,
                    !top && (Prefs.FoldToIcons || Prefs.NarrowStrip) && !Prefs.HideSidebarUntilHover, icons),
                "reopen" => AddressReopenTitle(shortcut.Title),
                _ => shortcut.Title
            };
            if (title == null) continue;

            if (id.StartsWith("spaces.", StringComparison.Ordinal) && int.TryParse(id.AsSpan(7), out var number))
            {
                if (spaces.ElementAtOrDefault(number - 1) is not { } space || space == browser.Space) continue;
                title = space.Name;
            }
            if (id.StartsWith("profiles.", StringComparison.Ordinal) && int.TryParse(id.AsSpan(9), out var index))
            {
                if (profiles.ElementAtOrDefault(index - 1) is not { } profile || profile.Key == CurrentProfile) continue;
                title = AddressProfileName(profile.Key, profile.First().Name);
            }

            yield return new(id, title, () => ExecuteCommand(id), Prefs.Shortcuts.GetValueOrDefault(id, shortcut.Default),
                title == shortcut.Title ? "" : shortcut.Title);
        }

        if (CanUseDeveloperLite)
        {
            yield return new("developer.lighthouse", "Lighthouse", ShowLighthouse);
            yield return new("developer.recorder", "Recorder", ShowRecorder);
        }

        if (Prefs.UsesSpaces)
            foreach (var space in spaces.Skip(9).Where(space => space != browser.Space))
                yield return new("spaces.switch", space.Name, () => ChangeSpace(space), Keywords: "switch space");
        foreach (var profile in profiles.Skip(9).Where(group => group.Key != CurrentProfile))
            yield return new("profiles.switch", AddressProfileName(profile.Key, profile.First().Name),
                () => app.ActivateProfile(profile.Key), Keywords: "switch profile");

        yield return new("app.welcome", "Welcome…", ShowWelcome);
        if (app.HasAgent)
            yield return new("file.stopAgent", "Stop Agent", app.StopAgent);
        if (!PrivateWindow && !Transient)
        {
            yield return new("file.import", "Bring Things Over…", BringThingsOver);
            yield return new("file.exportBookmarks", "Export Bookmarks…", ExportBookmarks);
            if (Active is { Private: false }) yield return new("tabs.copyWindowJson", "Copy Window Tabs as JSON", CopyWindowTabsJson);
            yield return new("file.exportHistory", "Export History…", ExportHistory);
            yield return new("history.clear", "Clear History…", ShowClearHistory);
        }

        foreach (var (name, action) in panel.Skip(1))
            if (action != null)
                yield return new("view.panelSite", name.Replace("__", "_", StringComparison.Ordinal), action);
        if (tab == null) yield break;

        if (CanShowWebPanel(tab))
            yield return new("view.openInPanel", "Open This Page in Side Panel", () => ShowWebPanel(tab));
        if (CanOpenInLittleWindow(tab))
            yield return new("tabs.smallWindow", "Open in Small Window", () => OpenInLittleWindow(tab));
        if (OffersPinless)
            yield return new("view.pinless", browser.PinlessTitle, TogglePinless);
        if (split)
        {
            yield return new("tabs.swapSplit", "Swap Pages", () => ChangeSplit(() => browser.SwapSplit(tab)));
        }
        if (web)
        {
            yield return new("file.exportPDF", "Save as PDF…", SavePdf, Keywords: "export as pdf");
            yield return new("tabs.mute", tab.Muted ? "Unmute Tab" : "Mute Tab", () => ToggleMute(tab));
        }

        var groups = browser.Space.Groups.Where(group => !group.PinFolder).ToArray();
        if (groups.Any(group => !group.Collapsed))
            yield return new("view.foldGroups", "Fold All Groups", () => FoldAddressGroups(groups, true));
        if (groups.Any(group => group.Collapsed))
            yield return new("view.unfoldGroups", "Unfold All Groups", () => FoldAddressGroups(groups, false));

        foreach (var pin in AddressPinEntries(tab)) yield return pin;
    }

    private string AddressProfileName(string profile, string space) =>
        app.Library(profile).ProfileLabel ?? (profile == "Default" ? "Personal" : space);

    private string? AddressSplitTitle(Tab? tab)
    {
        if (tab == null) return null;
        var count = browser.SplitSelectionCount(tab);
        if (count > 1) return $"Open {count} Tabs in Split View";
        if (browser.Space.Panes.Count > 1) return "Separate Split Tabs";
        return browser.CanAddSplitPane(tab) ? "Split Current Page" : null;
    }

    private string? AddressReopenTitle(string title)
    {
        if (PrivateWindow || Transient) return null;
        var tabs = browser.RecentlyClosed.FirstOrDefault();
        var window = app.OneWindowClosedEntries(CurrentProfile).FirstOrDefault();
        if (window != null && (tabs == null || window.At > tabs.At)) return title;
        if (tabs == null) return null;
        return tabs.IsBatch ? "Reopen " + tabs.Title : title;
    }

    private void FoldAddressGroups(TabGroup[] groups, bool fold)
    {
        foreach (var group in groups.Where(browser.Space.Groups.Contains)) group.Collapsed = fold;
        Draw();
        app.Dirty();
    }

    private IEnumerable<AddressMenuEntry> AddressPinEntries(Tab tab)
    {
        if (tab.Private || !Address.IsBookmark(tab.Url)) yield break;
        if (tab.Pinned)
        {
            yield return new("tabs.pin", "Unpin Tab", () => SetPins([tab], pinned: false));
            if (browser.CanChangePinDisplay(tab))
                yield return new("tabs.pinDisplay", tab.PinnedAsRow ? "Show Pin as Square" : "Show Pin as Row", () =>
                {
                    if (browser.ChangePinDisplay(tab, !tab.PinnedAsRow)) FolderChanged();
                });
            yield break;
        }
        if (tab.IsPin) yield break;
        var targets = browser.Selection.Contains(tab.Id)
            ? browser.DrawnTabs.Where(item => browser.Selection.Contains(item.Id) && !item.IsPin && !item.Private &&
                Address.IsBookmark(item.Url)).ToArray()
            : [tab];
        var name = targets.Length > 1 ? $"Pin {targets.Length} Tabs" : "Pin Tab";
        yield return new("tabs.pin", name, () => SetPins(targets, pinned: true));
        if (Prefs.ShowsPinRows)
            yield return new("tabs.pinRow", name + (targets.Length > 1 ? " as Rows" : " as Row"),
                () => SetPins(targets, pinned: true, listed: true));
    }

    // Losing the window's keyboard focus is not a request to save a draft.
    // Wait for activation if the OS takes focus, but commit a move to another
    // control. Restore the caret rather than selecting the edited text again.
    private void KeepRenameFocus(TextBox field, Action? commit)
    {
        field.Loaded += (_, _) =>
        {
            Activated += Reactivated;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (field != nameEditor || !field.IsVisible) return;
                if (field.Focus()) field.SelectAll();
            });
        };
        field.Unloaded += (_, _) => Activated -= Reactivated;
        if (commit != null) field.LostKeyboardFocus += (_, args) =>
        {
            if (field != nameEditor) return;
            if (args.NewFocus != null || Mouse.LeftButton == MouseButtonState.Pressed ||
                Mouse.RightButton == MouseButtonState.Pressed || Mouse.MiddleButton == MouseButtonState.Pressed)
                commit();
            else Restore();
        };

        void Reactivated(object? sender, EventArgs args) => Restore();
        void Restore() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (IsActive && field == nameEditor && field.IsVisible && Keyboard.FocusedElement is not TextBox)
                field.Focus();
        });
    }

    private void RenameInRow(Button button, Tab tab)
    {
        tabClickTicket++;
        if (nameEditor != null) return;
        var shown = tab.Label;
        var field = Design.Entry("Rename tab", shown);
        if (top && tab.IsPin) button.Width = 150;
        nameEditor = field;
        button.Content = field;
        button.Padding = new Thickness(2, 0, 2, 0);
        field.PreviewKeyDown += (_, args) =>
        {
            if (args.Key is not (Key.Enter or Key.Escape)) return;
            args.Handled = true;
            Finish(args.Key == Key.Enter);
        };
        KeepRenameFocus(field, () => Finish(true));
        field.Unloaded += (_, _) => { if (nameEditor == field) nameEditor = null; };

        void Finish(bool commit)
        {
            if (nameEditor != field) return;
            nameEditor = null;
            var value = field.Text.Trim();
            if (commit && value != shown.Trim() && !browser.UpdateSharedPin(tab, pin => pin with { Title = value }))
            {
                tab.Name = value.Length == 0 ? null : value;
                TidyTitleSaw(tab);
                app.Dirty();
            }
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                if (closed) return;
                DrawChrome();
                UpdateTitle();
            });
        }
    }
}
