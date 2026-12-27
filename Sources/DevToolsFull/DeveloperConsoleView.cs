namespace Search.Core;

public sealed class DeveloperConsoleHistoryCursor
{
    private string[]? entries;
    private readonly Dictionary<int, string> edits = [];
    private int index;
    private string draft = "";

    public string? Move(int offset, string current, DeveloperConsoleHistory history)
    {
        if (entries is null)
        {
            entries = history.Snapshot();
            index = entries.Length;
        }
        if (entries.Length == 0)
        {
            Reset();
            return null;
        }
        if (index == entries.Length) draft = current;
        else if (current == entries[index]) edits.Remove(index);
        else edits[index] = current;
        index = (int)Math.Clamp((long)index + offset, 0, entries.Length);
        if (index < entries.Length) return edits.GetValueOrDefault(index, entries[index]);

        return draft;
    }

    public void Reset()
    {
        entries = null;
        edits.Clear();
        draft = "";
    }
}
