namespace Search.Core;

public sealed partial class Browser
{
    public bool PlacePinFolder(TabGroup folder, Guid? parent, Guid? before = null,
        Tab? beside = null, bool after = false)
    {
        if (!Space.Groups.Contains(folder)) return false;
        var scene = MoveScene.Capture(Space);
        if (!PinTree.Move(Space, folder.Id, parent, before, beside, after) || scene.Matches(Space)) return false;
        RememberTabMove(scene);
        return true;
    }

    public TabGroup? NewPinFolder(string name, Guid? parent = null)
    {
        if (!PinTree.CanMake(Space, parent)) return null;
        var folder = new TabGroup
        {
            Name = string.IsNullOrWhiteSpace(name) ? "New Folder" : name.Trim(),
            PinFolder = true, ParentId = parent
        };
        Space.Groups.Add(folder);
        if (Space.Groups.Find(group => group.Id == parent) is { } outer) outer.Collapsed = false;
        prefs.PinFolders = prefs.ListPins = true;
        return folder;
    }

    public bool MovePinFolder(TabGroup folder, Workspace target)
    {
        var source = Space;
        if (!folder.PinFolder || !source.Groups.Contains(folder) || target == source ||
            !Session.Spaces.Contains(target) || !target.SharesStore(source)) return false;
        var ids = PinTree.Subtree(source, folder.Id);
        var tabs = source.Tabs.Where(tab => tab.GroupId is Guid id && ids.Contains(id)).ToArray();
        if (target.Groups.Any(group => ids.Contains(group.Id)) ||
            tabs.Any(tab => !tab.Pinned || tab.Private || target.Tabs.Exists(item => item.Id == tab.Id) ||
                source.Splits.Any(split => split.Contains(tab.Id)))) return false;
        folder.ParentId = null;
        folder.AfterPin = null;
        target.Groups.AddRange(source.Groups.Where(group => ids.Contains(group.Id)));
        source.Groups.RemoveAll(group => ids.Contains(group.Id));
        target.Tabs.InsertRange(target.Tabs.FindLastIndex(item => item.IsPin) + 1, tabs);
        PinTree.Arrange(target);
        foreach (var tab in tabs)
        {
            source.Tabs.Remove(tab);
            Selection.Remove(tab.Id);
        }
        if (source.Active is null)
        {
            if (source.Tabs.Where(item => !item.IsPin || !item.PutDown && !item.Waiting)
                .MaxBy(item => item.LastUsed) is { } next) Select(next);
            else Open();
        }
        return true;
    }

    public bool ShowInFoldedFolder(Tab tab, TabGroup folder, Func<Tab, bool> awake)
    {
        if (!tab.Pinned || !folder.PinFolder || !folder.Collapsed || tab.GroupId is not Guid id) return false;
        if (id == folder.Id) return tab == Active || prefs.PinFolderKeepsOpen && !tab.PutDown && awake(tab);
        return tab == Active && PinTree.Ancestors(Space, id).Contains(folder.Id);
    }

    public IReadOnlyList<Tab> FolderPins(TabGroup folder)
    {
        var ids = PinTree.Subtree(Space, folder.Id);
        return Space.Tabs.Where(tab => tab.Pinned && tab.GroupId is Guid id && ids.Contains(id)).ToArray();
    }

    public bool CanFilePinRows(Tab[] tabs) => prefs.PinFolders && prefs.ShowsPinRows && tabs.Length > 0 &&
        tabs.All(tab => Space.Tabs.Contains(tab) && !tab.Private && tab.SharedPinUrl is null &&
            (tab.Pinned ? tab.PinnedAsRow : IsPinWebPage(tab)) && SplitOf(tab) == null);

    public bool FilePinRows(Tab[] tabs, TabGroup? folder)
    {
        if (!CanFilePinRows(tabs) || folder != null && (!folder.PinFolder || folder.IsLive || !Space.Groups.Contains(folder)))
            return false;
        var group = folder?.Id;
        if (folder == null && tabs.Any(tab => !tab.Pinned) || tabs.All(tab => tab.GroupId == group)) return false;
        FilePinRows(tabs, group, MoveScene.Capture(Space));
        return true;
    }

    public bool MakeFolderWithPinRows(Tab[] tabs, string name)
    {
        if (!CanFilePinRows(tabs)) return false;
        var parent = Space.Groups.Find(folder => folder.Id == tabs[0].GroupId && folder.PinFolder && !folder.IsLive);
        var parentId = PinTree.CanMake(Space, parent?.Id) ? parent?.Id : parent?.ParentId;
        var before = MoveScene.Capture(Space);
        if (NewPinFolder(name, parentId) is not { } folder) return false;
        FilePinRows(tabs, folder.Id, before);
        return true;
    }

    private void FilePinRows(Tab[] tabs, Guid? group, MoveScene before)
    {
        var previous = tabs.Select(tab => tab.GroupId).ToArray();
        PinTree.Leaving(Space, tabs);
        Space.Tabs.RemoveAll(tabs.Contains);
        var end = Space.Tabs.FindLastIndex(tab => tab.Pinned && tab.PinnedAsRow && tab.GroupId == group);
        if (end < 0) end = Space.Tabs.FindLastIndex(tab => tab.IsPin);
        foreach (var tab in tabs) tab.SetPin(true, row: true, group);
        RemoveEmptyGroups(previous);
        Space.Tabs.InsertRange(end + 1, tabs);
        PinTree.Arrange(Space);
        RememberTabMove(before);
    }
}
