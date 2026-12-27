namespace Search.Core;

public enum InspectorDock
{
    Right,
    Bottom,
    Left
}

public static class InspectorLayout
{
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
