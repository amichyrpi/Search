namespace Search.Core;

public static class SpaceFolders
{
    /// <summary>Save a space's own pin homes, then its distinct open pages.</summary>
    public static IReadOnlyList<Bookmark> Pages(Workspace space)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pages = new List<Bookmark>();
        foreach (var tab in space.Tabs.Where(tab => !tab.Private && tab.SharedPinUrl is null)
                     .OrderByDescending(tab => tab.IsPin))
        {
            var address = tab.IsPin ? tab.PinHome ?? tab.Url : tab.Url;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) ||
                url.Scheme is not ("http" or "https" or "file")) continue;
            var clean = Address.WithoutCredentials(url).AbsoluteUri;
            var title = tab.IsPin ? tab.Name ?? tab.PinTitle ?? tab.Label : tab.Label;
            if (seen.Add(clean)) pages.Add(new Bookmark(title, clean));
        }
        return pages;
    }
}

public sealed partial class Library
{
    public string? AddSpaceBookmarkFolder(Workspace space)
    {
        var root = Root();
        var folder = NewFolder(root, space.Name);
        if (folder == null) return null;
        root.Items.Remove(folder);
        root.Items.Insert(0, folder);
        foreach (var bookmark in SpaceFolders.Pages(space))
            folder.Items.Add(BookmarkNode.Page(bookmark with { Folder = folder.Path }));
        Keep(root.Children);
        return folder.Path;
    }
}
