using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Interop;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBookmarkTransfer(App app, CancellationToken token)
    {
        var dialogs = new NativeDialogs();
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "bookmark fixtures")).FullName;
        app.Prefs.DownloadFolder = folder;
        app.Prefs.Welcomed = true;
        var personal = app.Library("Default");
        personal.AddBookmark("Personal only", "https://personal.example/");
        var main = app.OpenWindow();
        var space = new Workspace { Profile = "Profile-" + Guid.NewGuid().ToString("N"), Name = "Research" };
        var work = app.Library(space.Profile);
        work.ProfileLabel = "Research";
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 670, SpaceId = space.Id, Spaces = [space] });
        await dialogs.VerifyCertificate(window, VerifyConnectionStates(), token);
        window.ShowLibrary(LibraryPage.Bookmarks);
        await Idle(window, token);

        var fixture = Path.Combine(folder, "Browser archive.htm");
        File.WriteAllText(fixture, """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <DL><p>
                <DT><H3 PERSONAL_TOOLBAR_FOLDER="true">Bookmarks Toolbar</H3><DL><p>
                    <DT><A HREF="https://first.example/?a=1&amp;b=2">First &amp; Earlier</A>
                    <DT><H3>Reference</H3><DL><p>
                        <DT><A HREF="https://docs.example/">Docs</A>
                        <DT><H3>Empty</H3><DL><p></DL><p>
                    </DL><p>
                    <DT><A HREF="https://later.example/">Later</A>
                    <DT><A HREF="javascript:void(0)">Skipped</A>
                </DL><p>
            </DL><p>
            """);

        await dialogs.Run("Import bookmarks", () => Click("Import bookmarks"), token);
        Check(work.BookmarkTree().Count == 0, "Cancel in the native open dialog leaves the destination empty.");
        await dialogs.Run("Import bookmarks", () => Click("Import bookmarks"), token, fixture);
        await WaitForBookmarks(() => work.Bookmarks.Count == 3 && work.BookmarkFolders.Count == 2, token);
        await Idle(window, token);
        Check(work.BookmarkTree().Select(node => node.Label).SequenceEqual(["First & Earlier", "Reference", "Later"]) &&
            work.BookmarkTree()[1].Children.Select(node => node.Label).SequenceEqual(["Docs", "Empty"]) &&
            Row("First & Earlier").IsVisible, "Import lifts the toolbar, keeps its tree, skips non-web links and refreshes the manager.");

        await ExerciseBookmarkDrag(window, work, Row, token);
        var original = work.ExportBookmarks();

        var exportName = "Research copy";
        var exported = Path.Combine(folder, exportName + ".html");
        await dialogs.Run("Export Bookmarks", OpenMore, token, expectedName: "Search Bookmarks (Research).html",
            afterOpen: () => ClickMore("Export bookmarks…"));
        Check(!File.Exists(Path.Combine(folder, "Search Bookmarks (Research).html")),
            "Cancel in the native save dialog creates no file.");
        await dialogs.Run("Export Bookmarks", OpenMore, token, Path.Combine(folder, exportName), "Search Bookmarks (Research).html",
            afterOpen: () => ClickMore("Export bookmarks…"));
        Check(File.Exists(exported) && File.ReadAllText(exported, new UTF8Encoding(false, true)) == original &&
            !original.Contains("personal.example", StringComparison.Ordinal), "Save appends .html and exports only the window's profile in tree order.");

        work.AddBookmark("Keep on merge", "https://keep.example/");
        await dialogs.Run("Import bookmarks", () => Click("Import bookmarks"), token, exported);
        await WaitForBookmarks(() => work.BookmarkFolders.Any(item => item.Path == exportName), token);
        var merged = work.ExportBookmarks();
        Check(work.Bookmarks.Any(site => site.Title == "Keep on merge"), "Additive import keeps the existing destination bookmarks.");
        var archive = new BookmarksExport(app.DataPath, space.Profile);
        var zip = Path.Combine(folder, "Browser archive.zip");
        using (var file = ZipFile.Open(zip, ZipArchiveMode.Create))
            file.CreateEntryFromFile(fixture, "Bookmarks.html");
        const string invalidFormat = "Choose an HTML bookmarks file to replace bookmarks.";
        bool rejected = false;
        window.StatusAnnounced += message => rejected |= message == invalidFormat;
        await dialogs.Run("Replace bookmarks from file", window.ReplaceBookmarksFromFile, token, zip);
        await WaitForBookmarks(() =>
        {
            Check(dialogs.NativeWindow("Replace bookmarks") == 0, "A ZIP selected from the replacement picker must never reach confirmation.");
            return rejected;
        }, token);
        Check(!VisualChildren(window).OfType<TextBlock>().Any(text => text.IsVisible && text.Text == invalidFormat),
            "An invalid replacement does not overlay a status banner on the manager.");
        Check(work.ExportBookmarks() == merged && archive.Copies().Count == 0,
            "Typing a ZIP filename into the HTML picker cannot replace bookmarks.");
        await dialogs.Run("Replace bookmarks from file", window.ReplaceBookmarksFromFile, token, fixture,
            confirmation: "Replace bookmarks", expectedMessage: "1 link", approve: false);
        Check(work.ExportBookmarks() == merged && archive.Copies().Count == 0,
            "Declining replacement leaves all bookmarks and backups untouched.");
        await dialogs.Run("Replace bookmarks from file",
            () => window.Dispatcher.BeginInvoke(new Action(window.BringThingsOver)), token, exported,
            confirmation: "Replace bookmarks", expectedMessage: "Research", approve: true, afterOpen: async () =>
            {
                Button? replace = null;
                await WaitForBookmarks(() =>
                {
                    var bring = Application.Current.Windows.OfType<Window>().SingleOrDefault(dialog => dialog.Owner == window &&
                        dialog.IsVisible && dialog.Title == "Bring things over");
                    replace = bring == null ? null : VisualChildren(bring).OfType<Button>().SingleOrDefault(button =>
                        button.IsEnabled && AutomationProperties.GetName(button) == "Replace Bookmarks…");
                    return replace != null;
                }, token);
                InvokeBookmarkButton(replace!);
            });
        await WaitForBookmarks(() => work.ExportBookmarks() == original, token);
        Check(archive.Copies().Count == 1 && personal.Bookmarks.Single().Title == "Personal only",
            "Replacement saves a recovery copy and changes only the destination profile.");

        await Idle(window, token);
        await dialogs.Run("Restore bookmarks", OpenMore, token, expectedMessage: "save a copy", approve: true, afterOpen: async () =>
        {
            await ClickMore("Replace or restore bookmarks…");
            await Idle(window, token);
            var copy = PresentationSource.CurrentSources.OfType<HwndSource>().Where(source => source.RootVisual != null)
                .SelectMany(source => VisualChildren(source.RootVisual)).OfType<MenuItem>().Single(item =>
                item.Header is string header && header.StartsWith("Restore ", StringComparison.Ordinal));
            var peer = new MenuItemAutomationPeer(copy);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        });
        await WaitForBookmarks(() => work.ExportBookmarks() == merged, token);
        Check(archive.Copies().Count == 2, "Restoring from the manager saves the replaced tree for recovery in turn.");
        await ExerciseInlineBookmarkFolder();
        window.CloseRequested();
        main.CloseRequested();
        await ExerciseBookmarkOutline(app, token);
        await ExerciseBookmarksBarUnderStrip(app, token);
        await ExerciseSideBookmarks(app, token);

        Button Action(string name) => VisualChildren(window).OfType<Button>().Single(button =>
            button.IsVisible && AutomationProperties.GetName(button) == name);
        void Click(string name) => InvokeBookmarkButton(Action(name));
        Button Row(string name) => Action(name);
        void OpenMore() => Click("More bookmark actions");
        async Task ClickMore(string header)
        {
            await Idle(window, token);
            var menu = PresentationSource.CurrentSources.OfType<HwndSource>().Where(source => source.RootVisual != null)
                .SelectMany(source => VisualChildren(source.RootVisual)).OfType<ContextMenu>()
                .Single(item => item.IsOpen && item.PlacementTarget == Action("More bookmark actions"));
            var choice = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
            ((IInvokeProvider)new MenuItemAutomationPeer(choice).GetPattern(PatternInterface.Invoke)).Invoke();
        }

        async Task ExerciseInlineBookmarkFolder()
        {
            Check(window.Active?.Url == Address.Bookmarks && VisualChildren(window).OfType<Grid>()
                .Any(item => AutomationProperties.GetName(item) == "Bookmarks page"), "Bookmarks occupies a reusable internal tab.");
            var manager = window.Active;
            window.ShowLibrary(LibraryPage.Bookmarks);
            await Idle(window, token);
            Check(window.Active == manager, "Reopening bookmarks selects the existing tab.");

            var windowCount = Application.Current.Windows.Count;
            var before = work.ExportBookmarks();
            Click("New folder");
            await Idle(window, token);
            TextBox NameField() => VisualChildren(window).OfType<TextBox>().Single(box =>
                box.IsVisible && AutomationProperties.GetName(box) == "Folder name");
            NameField().Text = "Discard this folder";
            Press(NameField(), Key.Escape);
            await Idle(window, token);
            Check(work.ExportBookmarks() == before && Application.Current.Windows.Count == windowCount,
                "Escape discards the inline folder draft without opening a native window.");

            Click("New folder");
            await Idle(window, token);
            NameField().Text = "Project notes";
            Press(NameField(), Key.Enter);
            await Idle(window, token);
            Check(work.BookmarkFolderPaths().Contains("Project notes") && Row("Project notes").IsVisible,
                "Enter creates a top-level folder and shows its row.");

            var actions = Row("Project notes").ContextMenu;
            var inside = actions.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "New folder inside…"));
            inside.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await Idle(window, token);
            NameField().Text = "Sources";
            Click("Make folder");
            await Idle(window, token);
            Check(work.BookmarkFolderPaths().Contains("Project notes / Sources") &&
                work.ExpandedBookmarkFolders.Contains("Project notes") && Row("Sources").IsVisible &&
                Application.Current.Windows.Count == windowCount, "The folder action creates an inline child under its expanded parent.");

            var instant = app.Prefs.InstantMotion;
            try
            {
                app.Prefs.InstantMotion = false;
                bool HasChild() => VisualChildren(window).OfType<Button>().Any(button =>
                    button.IsVisible && AutomationProperties.GetName(button) == "Sources");
                Decorator? Revealing() => VisualChildren(window).OfType<Decorator>()
                    .SingleOrDefault(element => element.ClipToBounds && Equals(element.Tag, "Project notes"));
                Row("Project notes").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(!work.ExpandedBookmarkFolders.Contains("Project notes"), "Closing updates the folder state immediately.");
                if (Design.MotionAllowed)
                    Check(Revealing() is { IsHitTestVisible: false } && HasChild(),
                        "A closing branch stays clipped while it animates away and stops accepting input.");
                await WaitForBookmarks(() => !HasChild(), token);

                Row("Project notes").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (Design.MotionAllowed)
                    Check(Revealing() != null, "An opening branch uses a clipped height animation.");
                await WaitForBookmarks(() => Revealing() == null && HasChild(), token);
                app.Prefs.InstantMotion = true;
                Row("Project notes").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                Check(Revealing() == null && !HasChild(), "Reduced motion closes the branch immediately.");
            }
            finally { app.Prefs.InstantMotion = instant; }

            var barPrefs = (app.Prefs.ShowBookmarksBar, app.Prefs.BookmarksInSidebar, app.Prefs.BookmarksNewTabOnly);
            try
            {
                app.Prefs.ShowBookmarksBar = true;
                app.Prefs.BookmarksInSidebar = app.Prefs.BookmarksNewTabOnly = false;
                window.ExecuteCommand("closeTab");
                window.RefreshPreferences();
                await Idle(window, token);
                var bar = VisualChildren(window).OfType<Grid>().Single(item =>
                    item.IsVisible && AutomationProperties.GetName(item) == "Bookmarks bar");
                var newFolder = bar.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "New folder…"));
                newFolder.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                await Idle(window, token);
                Check(window.Active?.Url == Address.Bookmarks && NameField().IsVisible,
                    "The bar opens the inline folder editor in the Bookmarks tab.");
                Press(NameField(), Key.Escape);
            }
            finally
            {
                (app.Prefs.ShowBookmarksBar, app.Prefs.BookmarksInSidebar, app.Prefs.BookmarksNewTabOnly) = barPrefs;
            }
        }

        static void Press(FrameworkElement element, Key key) => element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(element), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static void InvokeBookmarkButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task WaitForBookmarks(Func<bool> ready, CancellationToken token)
    {
        for (var until = DateTime.UtcNow.AddSeconds(12); !ready();)
        {
            Check(DateTime.UtcNow < until, "The bookmark operation settles.");
            await Task.Delay(30, token);
        }
    }

    private static async Task ExerciseBookmarkDrag(BrowserWindow window, Library work, Func<string, Button> row,
        CancellationToken token)
    {
        var original = work.ExportBookmarks();
        Drag("Later", "First & Earlier", .2, cancel: true);
        Check(work.ExportBookmarks() == original, "Escape clears the insertion indicator without moving bookmarks.");
        Drag("Later", "First & Earlier", .2);
        Check(work.BookmarkTree().Select(node => node.Label).SequenceEqual(["Later", "First & Earlier", "Reference"]),
            "A release above a bookmark reorders the manager tree.");
        await Idle(window, token);
        Drag("Later", "Reference", .5);
        await Idle(window, token);
        Check(work.BookmarkTree().Single(node => node.Label == "Reference").Children.Last().Label == "Later" &&
            row("Later").IsVisible, "A release in the center of a folder moves the bookmark into it and opens the folder.");

        var nested = work.ExportBookmarks();
        Drag("Reference", "Empty", .5, valid: false);
        Check(work.ExportBookmarks() == nested, "A drag into a descendant refuses to move the folder.");
        await Idle(window, token);
        Drag("Later", "Reference", .9);
        Check(work.BookmarkTree().Single(node => node.Label == "Reference").Children.First().Label == "Later",
            "A release at the lower edge of an open folder inserts its first child.");
        await Idle(window, token);
        Drag("First & Earlier", "Empty", .5, springOpen: true);
        Check(work.BookmarkTree().Single(node => node.Label == "Reference").Children.Single(node => node.Label == "Empty")
            .Children.Single().Label == "First & Earlier", "After spring-opening a folder, the rebuilt row accepts the drop.");

        void Drag(string from, string to, double ratio, bool cancel = false, bool valid = true, bool springOpen = false)
        {
            var source = row(from);
            var target = row(to);
            var outline = ((Grid)target.Content).Children.OfType<Border>().Single();
            var drag = new RoutedOleDrag(DragPoint(source, .5, .5));
            var started = false;
            window.BookmarkDragForSmoke = (button, data) =>
            {
                started = true;
                drag.Begin(button, data);
                var effect = drag.Over(window, DragPoint(target, .5, ratio));
                Check((effect == DragDropEffects.Move) == valid &&
                    (outline.BorderThickness != new Thickness(0)) == valid, "Dragging gives feedback only over an eligible target.");
                if (springOpen)
                {
                    WaitForDragTimer(900);
                    var opened = row(to);
                    Check(opened != target && AutomationProperties.GetItemStatus(opened) == "Open",
                        "A held drag opens a folded folder before the button is released.");
                    drag.Over(window, DragPoint(opened, .5, ratio));
                }
                if (cancel) drag.Escape();
                else drag.Release();
            };
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var mouse = Mouse.PrimaryDevice;
            var inputSource = typeof(MouseDevice).GetField("_inputSource", fields)!;
            var lastPosition = typeof(MouseDevice).GetField("_lastPosition", fields)!;
            var beforeSource = inputSource.GetValue(mouse);
            var beforePosition = lastPosition.GetValue(mouse);
            var presentation = PresentationSource.FromVisual(window)!;
            var input = Activator.CreateInstance(inputSource.FieldType, fields | BindingFlags.Public, null, [presentation], null);
            var keys = new byte[256];
            Check(GetKeyboardState(keys), "Read the isolated dispatcher input state.");
            try
            {
                var pressed = (byte[])keys.Clone();
                pressed[1] = 0x80; // VK_LBUTTON, for the WPF move event on this thread.
                Check(SetKeyboardState(pressed), "Set the isolated dispatcher input state.");
                inputSource.SetValue(mouse, input);
                var center = source.TranslatePoint(new Point(source.ActualWidth / 2, source.ActualHeight / 2), window);
                MoveTo(center);
                source.RaiseEvent(new MouseButtonEventArgs(mouse, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                MoveTo(center);
                source.RaiseEvent(new MouseEventArgs(mouse, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
                Check(!started, "A stationary press does not start a drag.");
                MoveTo(center + new Vector(SystemParameters.MinimumHorizontalDragDistance + 4, 0));
                source.RaiseEvent(new MouseEventArgs(mouse, Environment.TickCount) { RoutedEvent = Mouse.PreviewMouseMoveEvent });
                Check(started && outline.BorderThickness == new Thickness(0), "Dragging past the threshold starts a drag and clears its marker on exit.");
            }
            finally
            {
                window.BookmarkDragForSmoke = null;
                inputSource.SetValue(mouse, beforeSource);
                lastPosition.SetValue(mouse, beforePosition);
                Check(SetKeyboardState(keys), "Restore the isolated dispatcher input state.");
            }

            void MoveTo(Point point) => lastPosition.SetValue(mouse, presentation.CompositionTarget!.TransformToDevice.Transform(point));
        }
    }

    private sealed class NativeDialogs
    {
        private readonly uint thread = GetCurrentThreadId();

        internal NativeDialogs()
        {
            Check(BookmarkDesktopName(GetThreadDesktop(thread))?.StartsWith("SearchBookmarkSmoke-", StringComparison.Ordinal) == true,
                "The bookmark smoke test requires its disposable desktop.");
        }

        // Run on the same isolated desktop as the other modal dialog tests.
        // Match the owner and thread, since the system dialog title is localized.
        internal async Task VerifyCertificate(Window owner, SiteConnection connection, CancellationToken token)
        {
            var handle = new WindowInteropHelper(owner).Handle;
            var observe = Task.Run(async () =>
            {
                nint dialog = 0;
                await WaitForBookmarks(() => (dialog = NativeWindow(null, handle)) != 0, token);
                try
                {
                    await WaitForBookmarks(() =>
                    {
                        bool matched = false;
                        EnumChildWindows(dialog, (child, _) => !(matched = Caption(child).Contains("example.test")), 0);
                        return matched;
                    }, token);
                }
                finally
                {
                    if (GetWindow(dialog, 4) == handle) PostMessageW(dialog, 0x0010, 0, 0); // WM_CLOSE
                }
            }, token);
            connection.DisplayCertificate(owner);
            await observe;
        }

        [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);

        internal async Task Run(string title, Action open, CancellationToken token, string? path = null,
            string? expectedName = null, string? confirmation = null, string? expectedMessage = null, bool approve = false,
            Func<Task>? afterOpen = null)
        {
            var operate = Task.Run(async () =>
            {
                var dialog = await Find(title, token);
                if (path == null)
                {
                    if (expectedName != null) await SetFileName(dialog, null, expectedName, token);
                    if (expectedMessage != null) CheckMessage(dialog, expectedMessage);
                    Submit(dialog, approve ? 1 : 2);
                }
                else
                {
                    await SetFileName(dialog, path, expectedName, token);
                    Submit(dialog, 1);
                }
                await WaitForBookmarks(() => !IsWindow(dialog), token);
                if (confirmation == null) return;
                dialog = await Find(confirmation, token);
                if (expectedMessage != null) CheckMessage(dialog, expectedMessage);
                Submit(dialog, approve ? 1 : 2);
                await WaitForBookmarks(() => !IsWindow(dialog), token);
            }, token);
            // Dispatch the opener separately so unexpected native modal dialogs cannot block the worker.
            var opening = Application.Current.Dispatcher.InvokeAsync(open).Task;
            if (await Task.WhenAny(opening, operate) == operate) await operate;
            await opening;
            if (afterOpen != null) await afterOpen();
            await operate;
        }

        private async Task<nint> Find(string title, CancellationToken token)
        {
            nint found = 0;
            try
            {
                await WaitForBookmarks(() => (found = NativeWindow(title)) != 0, token);
            }
            catch (InvalidOperationException failure)
            {
                throw new InvalidOperationException($"Native dialog '{title}' did not appear.", failure);
            }
            return found;
        }

        internal nint NativeWindow(string? title, nint owner = 0)
        {
            nint found = 0;
            EnumThreadWindows(thread, (window, _) =>
            {
                if (!IsWindowVisible(window) || title != null && Caption(window) != title ||
                    owner != 0 && GetWindow(window, 4) != owner) return true;
                var name = new StringBuilder(32);
                GetClassNameW(window, name, name.Capacity);
                if (name.ToString() != "#32770") return true;
                found = window;
                return false;
            }, 0);
            return found;
        }

        private static async Task SetFileName(nint dialog, string? file, string? expected, CancellationToken token)
        {
            nint edit = 0;
            var controls = new List<string>();
            try
            {
                await WaitForBookmarks(() =>
                {
                    controls.Clear();
                    EnumChildWindows(dialog, (child, _) =>
                    {
                        var name = new StringBuilder(128);
                        GetClassNameW(child, name, name.Capacity);
                        var id = GetDlgCtrlID(child);
                        controls.Add($"{name}:{id}");
                        // The shell uses cmb13 for the classic field and 1001 in its DirectUI edit host.
                        if (name.ToString() != "Edit" || id is not (0x47c or 1001)) return true;
                        edit = child;
                        return false;
                    }, 0);
                    return edit != 0;
                }, token);
            }
            catch (InvalidOperationException failure)
            {
                throw new InvalidOperationException("The file-name edit was unavailable. Controls " + string.Join(", ", controls), failure);
            }
            if (expected != null)
                Check(Caption(edit) == expected, $"The native dialog suggests '{expected}', got '{Caption(edit)}'.");
            if (file != null)
            {
                SendBookmarkDialogText(edit, 0x000c, 0, file); // WM_SETTEXT
                Check(Caption(edit) == file, "The native file picker accepted the fixture path.");
            }
        }

        private static void CheckMessage(nint dialog, string expected)
        {
            var found = false;
            EnumChildWindows(dialog, (child, _) => !(found = Caption(child).Contains(expected, StringComparison.Ordinal)), 0);
            Check(found, $"The confirmation includes '{expected}'.");
        }

        private static void Submit(nint dialog, int button)
        {
            var control = GetDlgItem(dialog, button);
            Check(control != 0 && PostMessageW(control, 0x00F5, 0, 0), "The native dialog received a button click."); // BM_CLICK
        }

        private static string Caption(nint window)
        {
            var text = new StringBuilder(2048);
            GetWindowTextW(window, text, text.Capacity);
            return text.ToString();
        }

        private delegate bool EnumerateWindow(nint window, nint parameter);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread, EnumerateWindow callback, nint parameter);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint window, EnumerateWindow callback, nint parameter);
        [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] private static extern nint GetDlgItem(nint window, int id);
        [DllImport("user32.dll")] private static extern int GetDlgCtrlID(nint window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetWindowTextW(nint window, StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetClassNameW(nint window, StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        private static extern nint SendBookmarkDialogText(nint window, uint message, nint wParam, string lParam);
    }
}
