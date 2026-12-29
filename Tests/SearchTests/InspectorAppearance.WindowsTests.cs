using System.Windows.Automation;
using System.Windows.Media.Imaging;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseInspectorAppearance(App app, string origin, CancellationToken token)
    {
        if (!app.IsTest || !new Uri(origin).IsLoopback) throw new InvalidOperationException();
        var prefs = app.Prefs;
        prefs.EnableDeveloperTools = prefs.DeveloperToolsFull = prefs.DeveloperToolsLite = true;
        prefs.InspectorTheme = Look.Dark;
        prefs.DeveloperDock = InspectorDock.Bottom;
        prefs.DeveloperDockWidth = 270;
        prefs.DeveloperDockHeight = 338;
        var space = new Workspace { Profile = "InspectorLayout" };
        var window = app.OpenWindow(new WindowSession { Width = 1350, Height = 750, SpaceId = space.Id, Spaces = [space] });
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/inspector-first"));
            await WaitFor(page, "/inspector-first", token);
            await page.Execute("""
                document.documentElement.lang = "en";
                document.body.innerHTML = '<header id="navigation"></header><main class="content" id="results"><a href="/news">News</a></main>';
                """);
            window.ToggleWebInspector();
            var view = page.Inspector!;
            T Field<T>(string id) where T : FrameworkElement => VisualChildren(view).OfType<T>()
                .Single(c => AutomationProperties.GetAutomationId(c) == id);
            Button ButtonNamed(string name) => VisualChildren(view).OfType<Button>()
                .Single(c => AutomationProperties.GetName(c) == name);
            void Save(string name)
            {
                if (Environment.GetEnvironmentVariable("SEARCH_CAPTURE_INSPECTOR") != "1") return;
                var image = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                var scene = new DrawingVisual();
                using (var context = scene.RenderOpen())
                    context.DrawRectangle(new VisualBrush(view) { AutoLayoutContent = false }, null, new Rect(view.RenderSize));
                image.Render(scene);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var output = File.Create(Path.Combine(app.DataPath, name + ".png"));
                encoder.Save(output);
            }
            await Idle(window, token);
            var tree = Field<TreeView>("WebInspectorElements");
            await Poll(() => tree.Items.Count > 0 ? tree : null, token, "Elements loads the document.");
            await Idle(window, token);
            Save("elements");
            var splitter = Field<GridSplitter>("WebInspectorElementSplitter");
            Check(splitter.ResizeDirection == GridResizeDirection.Columns, "Wide Elements places details beside the DOM.");
            var mode = Field<ComboBox>("WebInspectorElementMode");
            if (!SystemParameters.HighContrast)
                Check(mode.Template.FindName("MenuSurface", mode) is Border, "Element details uses the Search picker.");
            var body = await Poll(() => VisualChildren(tree).OfType<TreeViewItem>()
                .FirstOrDefault(row => row.Header?.ToString()?.StartsWith("<body") == true), token, "The HTML branch opens by default.");
            body.IsExpanded = true;
            await Poll(() => body.Items.OfType<TreeViewItem>().FirstOrDefault(row => row.Header?.ToString()?.Contains("results") == true),
                token, "Expanding the body loads its children.");
            await Idle(window, token);
            if (!SystemParameters.HighContrast)
            {
                var header = body.Items.OfType<TreeViewItem>().First(row => row.Header?.ToString()?.Contains("navigation") == true);
                var text = VisualChildren(header).OfType<TextBlock>().Single(label => Equals(label.DataContext, header.Header));
                var attribute = text.Inlines.OfType<System.Windows.Documents.Run>().Single(run => run.Text == "\"navigation\"");
                attribute.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                Check(tree.SelectedItem == header, "Right-clicking a coloured attribute selects the corresponding node.");
            }
            var dom = Field<TextBox>("WebInspectorDOMFilter");
            dom.Text = "results";
            await Poll(() => tree.SelectedItem is TreeViewItem { Tag: InspectorNode node } row &&
                node.Title.Contains("results", StringComparison.Ordinal) ? row : null, token, "Find selects a matching DOM row.");
            await Poll(() => Field<TextBox>("WebInspectorNode").Text.Contains("News", StringComparison.Ordinal) ? view : null,
                token, "Selecting a node populates its markup.");
            await Idle(window, token);
            Save("selected");
            ButtonNamed("Show Styles").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(Equals(mode.SelectedItem, "Styles") && Field<TextBox>("WebInspectorStyleFilter").IsVisible, "Style tab opens the styles filter.");
            await Poll(() => Field<TextBox>("WebInspectorNode").Text.Length != 0 ? view : null, token, "Styles populate for the selected element.");
            await Idle(window, token);
            Save("styles");
            view.ShowTool(InspectorTool.Console);
            await Idle(window, token);
            Check(Field<TextBox>("WebInspectorFilter").Text == "", "Searching the DOM leaves the console filter alone.");
            Save("console");
            view.ShowTool(InspectorTool.Elements);
            await Idle(window, token);
            var dock = ButtonNamed("Dock Web Inspector");
            ClickInspectorMenuItem(dock, "Dock right");
            await Idle(window, token);
            Check(splitter.ResizeDirection == GridResizeDirection.Rows && dom.ActualWidth > 80 && mode.IsVisible &&
                Field<Button>("WebInspectorMoreTools").IsVisible, "Narrow Elements stacks its panes and keeps search, picker and tools accessible.");
            Save("narrow");
            foreach (var panel in InspectorToolLayout.Default.Where(panel => panel != InspectorTool.Elements))
            {
                view.ShowTool(panel);
                await Idle(window, token);
                Save("narrow-" + panel);
                if (panel == InspectorTool.Sources)
                {
                    var sourceSplit = Field<GridSplitter>("WebInspectorSourceSplitter");
                    Check(sourceSplit.ResizeDirection == GridResizeDirection.Rows &&
                        Field<TextBox>("WebInspectorSourcesSearch").ActualWidth >= 120,
                        "A narrow Sources dock keeps the search and code panes usable.");
                    view.TryInspectorKey(Key.Y, ModifierKeys.Control | ModifierKeys.Shift);
                    await Idle(window, token);
                    Check(!sourceSplit.IsVisible, "Hiding the source navigator releases its vertical space.");
                    view.TryInspectorKey(Key.Y, ModifierKeys.Control | ModifierKeys.Shift);
                    await Idle(window, token);
                    Check(sourceSplit.IsVisible, "Restoring the navigator restores its divider.");
                }
                if (panel == InspectorTool.Network)
                {
                    Check(Field<TextBox>("WebInspectorNetworkFilter").ActualWidth >= 120, "Network filter fits the minimum dock.");
                    if (!SystemParameters.HighContrast)
                    {
                        var requests = Field<ListView>("WebInspectorNetworkRequests");
                        var heading = VisualChildren(requests).OfType<GridViewColumnHeader>().First(h => h.Role == GridViewColumnHeaderRole.Padding);
                        Check(heading.Template.FindName("Surface", heading) is Border { Background: SolidColorBrush fill } &&
                            fill.Color == ((SolidColorBrush)view.FindResource("Frame")).Color, "The unused network header area follows the inspector theme.");
                    }
                }
                if (panel == InspectorTool.Application)
                {
                    var sections = Field<ComboBox>("ApplicationSectionsPicker");
                    Check(sections.IsVisible, "Narrow Application provides a section picker.");
                    sections.SelectedItem = "Session storage";
                    Check(Equals(Field<ListBox>("ApplicationSections").SelectedItem, "Session storage"), "Section selection is shared.");
                }
            }
            view.ShowTool(InspectorTool.Elements);
            ClickInspectorMenuItem(dock, "Dock bottom");
            await Idle(window, token);
            foreach (var panel in InspectorToolLayout.Default.Where(panel => panel != InspectorTool.Elements))
            {
                view.ShowTool(panel);
                await Idle(window, token);
                Save(panel.ToString());
            }
            view.ShowTool(InspectorTool.Elements);
            window.SetInspectorTheme(Look.Light);
            await Idle(window, token);
            Save("light");
            ButtonNamed("DevTools settings").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(window, token);
            Check(view.SettingsShown && AutomationProperties.GetItemStatus(ButtonNamed("DevTools preferences")) == "Selected",
                "The header gear opens Preferences.");
            Save("preferences");
        }
        finally { window.CloseRequested(); }
    }
}
