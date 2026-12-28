namespace Search.Core;

public sealed partial class Library
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperSnippets? InspectorSnippets { get; set; }
}

public sealed class DeveloperSnippets
{
    public sealed class Snippet
    {
        public string Name { get; set; } = "";
        public string Text { get; set; } = "";
    }

    public List<Snippet> Items { get; set; } = [];

    public Snippet Create()
    {
        var names = Items.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        var number = 1;
        while (names.Contains($"Script snippet #{number}")) number++;
        var snippet = new Snippet { Name = $"Script snippet #{number}" };
        Items.Add(snippet);
        return snippet;
    }

    public bool Rename(Snippet snippet, string name)
    {
        name = name.Trim();
        if (name.Length == 0 || !Items.Contains(snippet) || Items.Any(item => item != snippet && item.Name == name))
            return false;
        snippet.Name = name;
        return true;
    }
}

public enum InspectorDock
{
    Right,
    Bottom,
    Left
}

public static class InspectorLayout
{
    private static readonly double[] Levels = [0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3];

    public static int ZoomSteps => Levels.Length;
    public static int ZoomIndex(double scale) => Enumerable.Range(0, Levels.Length).MinBy(i => Math.Abs(Levels[i] - scale));
    public static double ZoomAt(int index) => Levels[Math.Clamp(index, 0, Levels.Length - 1)];

    public static double Zoomed(double scale, int step)
    {
        if (step == 0) return 1;
        if (!double.IsFinite(scale)) scale = 1;
        return ZoomAt(ZoomIndex(scale) + Math.Sign(step));
    }

    public static double DefaultExtent(InspectorDock dock) => dock == InspectorDock.Bottom ? 338 : 485;

    public static double StoredExtent(InspectorDock dock, double requested)
    {
        if (!double.IsFinite(requested)) return DefaultExtent(dock);
        return Math.Max(dock == InspectorDock.Bottom ? 182 : 270, requested);
    }

    public static double Extent(InspectorDock dock, double available, double requested)
    {
        // The release stage keeps an 80-point strip of the page visible.
        // Clamping for a small window must not overwrite the preferred size.
        return Math.Min(Math.Max(0, available - 80), StoredExtent(dock, requested));
    }

    public static double Drag(InspectorDock dock, double width, double height) => dock switch
    {
        InspectorDock.Left => width,
        InspectorDock.Bottom => -height,
        _ => -width
    };
}

public enum InspectorFind
{
    None,
    Field,
    Next,
    Previous
}

public static class InspectorKeys
{
    public static InspectorFind Find(bool focused, char key, bool control, bool shift, bool alt) =>
        !focused || !control || alt ? InspectorFind.None : key switch
        {
            'F' when !shift => InspectorFind.Field,
            'G' => shift ? InspectorFind.Previous : InspectorFind.Next,
            _ => InspectorFind.None
        };
}
