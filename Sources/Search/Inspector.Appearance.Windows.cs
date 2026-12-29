using System.Windows.Automation;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Shapes;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private void InstallInspectorStyles()
    {
        TextElement.SetFontFamily(this, Design.SmallText);
        TextElement.SetFontSize(this, 12);
        UseLayoutRounding = true;
        if (SystemParameters.HighContrast) return;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/Search;component/InspectorTemplates.xaml", UriKind.Relative)
        });
        var picker = SearchPicker.StyleForScope();
        picker.Setters.Add(new Setter(MarginProperty, new Thickness(2, 0, 3, 0)));
        Resources[typeof(ComboBox)] = picker;
        Resources[typeof(DOMTreeItem)] = Resources[typeof(TreeViewItem)];
    }

    private static Border Toolbar(FrameworkElement controls)
    {
        var bar = new Border { Child = controls, BorderThickness = new Thickness(0, 0, 0, 1) };
        Design.Use(bar, BackgroundProperty, "Frame");
        Design.Use(bar, BorderBrushProperty, "Hairline");
        DockPanel.SetDock(bar, Dock.Top);
        return bar;
    }

    private static Button ToolIcon(string path, string name, Action action, double weight = 1.25)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(path), Width = 16, Height = 16,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, StrokeThickness = weight, IsHitTestVisible = false
        };
        var button = Design.Button(icon, name, action);
        Design.Use(icon, Shape.StrokeProperty, "Ink");
        button.Width = 24;
        button.Height = button.MinHeight = 22;
        button.Margin = new Thickness(0, 0, 2, 0);
        button.Padding = new Thickness(0);
        button.Tag = new CornerRadius(5);
        return button;
    }

    private static void CompactTab(Button button)
    {
        button.FontSize = 12;
        button.Height = button.MinHeight = 22;
        button.Padding = new Thickness(6, 0, 6, 0);
        button.Margin = new Thickness(0, 0, 4, 0);
        button.Tag = new CornerRadius(5);
    }

    private static void PaintTab(Button button, bool selected)
    {
        button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        AutomationProperties.SetItemStatus(button, selected ? "Selected" : "");
        if (selected) Design.Use(button, Control.BackgroundProperty, "Wash");
        else button.Background = Brushes.Transparent;
        Design.Use(button, Control.ForegroundProperty, selected ? "Ink" : "AddressHint");
    }

    // Keep the full set of sections reachable when there isn't space for a
    // second column. The list continues to own the selection and its actions.
    private static ComboBox SectionPicker(FrameworkElement panel, ListBox sections)
    {
        var picker = new ComboBox
        {
            ItemsSource = sections.ItemsSource,
            Margin = new Thickness(5, 3, 5, 3),
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(picker, AutomationProperties.GetAutomationId(sections) + "Picker");
        AutomationProperties.SetName(picker, AutomationProperties.GetName(sections));
        picker.SetBinding(ComboBox.SelectedIndexProperty, new Binding(nameof(ListBox.SelectedIndex))
        {
            Source = sections, Mode = BindingMode.TwoWay
        });
        DockPanel.SetDock(picker, Dock.Top);
        panel.SizeChanged += (_, e) =>
        {
            var compact = e.NewSize.Width < 460;
            var moveFocus = compact ? sections.IsKeyboardFocusWithin : picker.IsKeyboardFocusWithin;
            picker.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            sections.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            if (moveFocus) (compact ? (Control)picker : sections).Focus();
        };
        return picker;
    }

    // Let the splitter keep the user's proportions within each orientation.
    // Narrow docks need both full-width panes, including at a high tool zoom.
    private static Grid InspectorSplit(InspectorTool tool, FrameworkElement tree, FrameworkElement editor)
    {
        var sources = tool == InspectorTool.Sources;
        var split = new Grid { ClipToBounds = true };
        var divider = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext, Background = Brushes.Transparent,
            KeyboardIncrement = 12
        };
        AutomationProperties.SetName(divider, sources ? "Resize source navigator" : "Resize element details");
        AutomationProperties.SetAutomationId(divider, sources ? "WebInspectorSourceSplitter" : "WebInspectorElementSplitter");
        if (!SystemParameters.HighContrast) divider.SetResourceReference(Control.TemplateProperty, "InspectorSplitter");
        split.Children.Add(tree);
        split.Children.Add(editor);
        split.Children.Add(divider);
        var treeColumn = new ColumnDefinition { Width = new GridLength(sources ? 1 : 2, GridUnitType.Star), MinWidth = sources ? 120 : 210 };
        var detailsColumn = new ColumnDefinition { Width = new GridLength(sources ? 2 : 1, GridUnitType.Star), MinWidth = 240 };
        if (!sources) detailsColumn.MaxWidth = 460;
        var treeRow = new RowDefinition { Height = new GridLength(sources ? 1 : 3, GridUnitType.Star) };
        var detailsRow = new RowDefinition { Height = new GridLength(2, GridUnitType.Star) };
        bool? wide = null;
        void Layout(Size size)
        {
            if (tree.Visibility == Visibility.Collapsed)
            {
                if (divider.Visibility == Visibility.Collapsed) return;
                wide = null;
                divider.Visibility = Visibility.Collapsed;
                split.ColumnDefinitions.Clear();
                split.RowDefinitions.Clear();
                Grid.SetColumn(editor, 0);
                Grid.SetRow(editor, 0);
                return;
            }
            divider.Visibility = Visibility.Visible;
            var horizontal = size.Width >= (sources ? 460 : 555);
            treeRow.MinHeight = Math.Min(85, Math.Max(0, (size.Height - 5) * .4));
            detailsRow.MinHeight = Math.Min(102, Math.Max(0, (size.Height - 5) * .4));
            if (horizontal == wide) return;
            wide = horizontal;
            split.ColumnDefinitions.Clear();
            split.RowDefinitions.Clear();
            if (horizontal)
            {
                split.ColumnDefinitions.Add(treeColumn);
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
                split.ColumnDefinitions.Add(detailsColumn);
            }
            else
            {
                split.RowDefinitions.Add(treeRow);
                split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
                split.RowDefinitions.Add(detailsRow);
            }
            divider.ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows;
            Grid.SetColumn(divider, horizontal ? 1 : 0);
            Grid.SetRow(divider, horizontal ? 0 : 1);
            Grid.SetColumn(editor, horizontal ? 2 : 0);
            Grid.SetRow(editor, horizontal ? 0 : 2);
        }
        split.SizeChanged += (_, e) => Layout(e.NewSize);
        if (sources) tree.IsVisibleChanged += (_, _) => Layout(split.RenderSize);
        return split;
    }
}
