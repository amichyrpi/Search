using System.Collections.ObjectModel;
using System.Windows.Data;

namespace Search.Windows;

internal sealed partial class InspectorView
{
    private readonly StackPanel messageControls = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
    private readonly Grid messagePane = new() { Visibility = Visibility.Collapsed };
    private readonly ComboBox messageDirection = new() { MinWidth = 75 };
    private readonly TextBox messageFilter = new() { Width = 145 };
    private readonly ListView messageList = new() { SelectionMode = SelectionMode.Single };
    private readonly ObservableCollection<DeveloperNetworkMessage> displayedMessages = [];
    private readonly TextBox messagePreview = new()
    {
        IsReadOnly = true, IsUndoEnabled = false, FontFamily = ChromeFonts.Mono, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed
    };
    private long clearedMessages;
    private long lastMessageCount = -1;
    private long lastDroppedCount;
    private bool eventColumns;

    private void BuildMessages(StackPanel controls, Grid content)
    {
        StyleList(messageDirection, "WebInspectorMessageDirection", "Message direction");
        messageDirection.ItemsSource = new[] { "All", "Send", "Receive" };
        messageDirection.SelectedIndex = 0;
        SetEntry(messageFilter, "WebInspectorMessageFilter", "Filter messages using a regular expression");
        messageFilter.TextChanged += (_, _) => RenderMessages(force: true);
        messageDirection.SelectionChanged += (_, _) => RenderMessages(force: true);
        messageControls.Children.Add(Design.Button("Clear", "Clear network messages", () =>
        {
            clearedMessages = responseRequest?.Messages.Total ?? 0;
            RenderMessages(force: true);
        }));
        messageControls.Children.Add(messageDirection);
        messageControls.Children.Add(messageFilter);
        controls.Children.Add(messageControls);

        StyleList(messageList, "WebInspectorNetworkMessages", "Network messages");
        messageList.ItemsSource = displayedMessages;
        SetEntry(messagePreview, "WebInspectorMessagePreview", "Selected message");
        messageList.FontFamily = ChromeFonts.Mono;
        messageList.SelectionChanged += (_, _) =>
        {
            var frame = messageList.SelectedItem as DeveloperNetworkMessage;
            messagePreview.Text = frame == null ? "" : frame.Preview() + (frame.Truncated ? "\n… (truncated)" : "");
            messagePreview.Visibility = frame == null ? Visibility.Collapsed : Visibility.Visible;
            messagePane.ColumnDefinitions[1].Width = frame == null ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        };
        messagePane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        messagePane.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        messagePane.Children.Add(messageList);
        Grid.SetColumn(messagePreview, 1);
        messagePane.Children.Add(messagePreview);
        content.Children.Add(messagePane);
    }

    private void ResetMessages()
    {
        messageControls.Visibility = messagePane.Visibility = Visibility.Collapsed;
        displayedMessages.Clear();
        messageDirection.SelectedIndex = 0;
        messageFilter.Clear();
        clearedMessages = 0;
        lastMessageCount = -1;
    }

    private void RenderMessages(bool force = false)
    {
        if (responseRequest is not { } request || responseSelector.SelectedItem is not "Messages") return;
        var events = request.IsEventSource;
        var messages = request.Messages;
        if (!force && lastMessageCount == messages.Total && lastDroppedCount == messages.Dropped && eventColumns == events) return;
        if (lastMessageCount < 0 || eventColumns != events)
        {
            eventColumns = events;
            messageDirection.Visibility = events ? Visibility.Collapsed : Visibility.Visible;
            messageControls.Visibility = messagePane.Visibility = Visibility.Visible;
            networkDetails.Visibility = Visibility.Collapsed;
            var grid = new GridView { AllowsColumnReorder = false };
            if (events)
            {
                Column("Event type", nameof(DeveloperNetworkMessage.EventName), 96);
                Column("Event ID", nameof(DeveloperNetworkMessage.EventId), 80);
            }
            else Column("Direction", nameof(DeveloperNetworkMessage.Direction), 88);
            Column("Data", nameof(DeveloperNetworkMessage.Summary), 220);
            if (!events) Column("Length", nameof(DeveloperNetworkMessage.Length), 70);
            Column("Time", nameof(DeveloperNetworkMessage.Clock), 110);
            messageList.View = grid;
            void Column(string title, string binding, int width) => grid.Columns.Add(new GridViewColumn
                { Header = MakeColumnHeader(title), Width = width, DisplayMemberBinding = new Binding(binding) });
        }

        // A live burst should leave the selected preview and scroll position alone.
        // Re-run the filter for the whole buffer only when its parameters change.
        var after = force ? clearedMessages : Math.Max(clearedMessages, lastMessageCount);
        if (force) displayedMessages.Clear();
        else while (displayedMessages.Count > 0 && displayedMessages[0].Id <= messages.Dropped)
            displayedMessages.RemoveAt(0);
        DeveloperMessageKind? kind = messageDirection.SelectedIndex switch
        {
            1 => DeveloperMessageKind.Sent, 2 => DeveloperMessageKind.Received, _ => null
        };
        foreach (var row in messages.Filter(messageFilter.Text, events ? null : kind, after))
            displayedMessages.Add(row);
        lastMessageCount = messages.Total;
        lastDroppedCount = messages.Dropped;
        var dropped = Math.Max(0, messages.Dropped - clearedMessages);
        var shown = displayedMessages.Count == 0 ? messages.Total <= clearedMessages ? "No messages" : "No matching messages" :
            displayedMessages.Count == 1 ? "1 message" : $"{displayedMessages.Count} messages";
        responseStatus.Text = shown + (dropped > 0 ? $" · {dropped} older messages discarded" : "");
    }
}
