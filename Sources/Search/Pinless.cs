using System.Text.Json.Serialization;

namespace Search.Core;

public sealed partial class Preferences
{
    [JsonPropertyName("tabs.outPinless")]
    public bool TabsOutPinless { get; set; }
}

public sealed partial class WindowSession
{
    [JsonPropertyName("pinless"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Pinless { get; set; }
}

public sealed partial class Tab
{
    public Tab CopyWindowPin() => new()
    {
        LivePinId = LivePinId ?? Id, SyncPinId = SyncPinId, Url = PinHome ?? Url, Name = Name, Title = PinTitle ?? Title,
        Pinned = true, PinnedAsRow = PinnedAsRow, PinHome = PinHome, PinTitle = PinTitle,
        PinLetter = PinLetter, GroupId = GroupId, Muted = Muted
    };
}

public sealed partial class Workspace
{
    public Workspace CopyWindowPins(Tab? except = null)
    {
        var row = new Workspace
        {
            Id = Id, Name = Name, Profile = Profile, Color = Color, SeparateSignIns = SeparateSignIns,
            Icon = Icon, Gradient = Gradient, Strength = Strength, DefaultTwinSpace = DefaultTwinSpace,
            LandHere = [.. LandHere],
            Groups = Groups.Where(group => group.PinFolder).Select(group => new TabGroup
            {
                Id = group.Id, ParentId = group.ParentId, AfterPin = group.AfterPin, Name = group.Name, PinFolder = true,
                Collapsed = group.Collapsed, FolderColour = group.FolderColour, FeedUrl = group.FeedUrl,
                Items = group.Items?.ToList()
            }).ToList()
        };
        var copiedIds = new Dictionary<Guid, Guid>();
        foreach (var tab in Tabs.Where(tab => tab != except && tab.Pinned && !tab.Private))
        {
            var copy = tab.CopyWindowPin();
            row.Tabs.Add(copy);
            copiedIds.Add(tab.Id, copy.Id);
        }
        foreach (var split in Splits)
        {
            var kept = split.Where(copiedIds.ContainsKey).ToArray();
            if (kept.Length < 2) continue;
            var ids = kept.Select(id => copiedIds[id]).ToArray();
            row.Splits.Add(ids.ToList());
            row.SetSplitShape(ShapeFor(kept) with { Tabs = ids });
        }
        return row;
    }
}

public sealed partial class Browser
{
    public bool HidesPins => !Session.PrivateWindow && Session.Pinless;
    public bool Hides(Tab tab) => HidesPins && tab.IsPin;
    public bool OffersPinless => !Session.PrivateWindow && (prefs.TabsOutPinless || HidesPins);
    public string PinlessTitle => HidesPins ? "Show Pins in This Window" : "Hide Pins in This Window";
    public IEnumerable<Tab> DrawnTabs => Space.Tabs.Where(tab => !Hides(tab));

    // A window can give away its last page, but a lone blank belongs here
    // unless the user is dropping it into a window that already exists.
    public bool CanTearOff(ReadOnlySpan<Tab> moving, bool existingWindow)
    {
        if (moving.IsEmpty) return false;
        if (existingWindow) return true;
        foreach (var tab in moving)
            if (tab.Url != Address.Blank) return true;
        return DrawnTabs.Skip(moving.Length).Any();
    }

    public bool CanMoveToWindow(Tab[] moving, Browser target)
    {
        if (target == this || Session.PrivateWindow || moving.Length == 0 || Space.Profile != target.Space.Profile ||
            moving.DistinctBy(tab => tab.Id).Count() != moving.Length) return false;
        return moving.All(tab => !tab.IsPin && Space.Tabs.Contains(tab) &&
            (!target.Session.PrivateWindow || tab.Private) && !target.Space.Tabs.Exists(other => other.Id == tab.Id));
    }

    public int WindowArrivalSlot()
    {
        var tabs = Space.Tabs;
        var first = tabs.TakeWhile(tab => tab.IsPin).Count();
        var panes = Space.Panes;
        return prefs.NewTabPosition switch
        {
            NewTabPlacement.Top => first,
            NewTabPlacement.BesideCurrent when Active != null =>
                Math.Max(first, tabs.FindLastIndex(tab => panes.Contains(tab.Id)) + 1),
            _ => tabs.Count
        };
    }

    public void TogglePinless()
    {
        if (!OffersPinless) return;
        Session.Pinless = !Session.Pinless;
        Selection.Clear();
        LeaveHiddenPin();
    }

    // The pinned pages still belong to their space and keep their live controllers.
    public void LeaveHiddenPin()
    {
        if (Active is not { } current || !Hides(current)) return;
        if (DrawnTabs.MaxBy(tab => tab.LastUsed) is { } recent) Select(recent);
        else Open();
    }

    public WindowSession NewWindowRecord(Tab moving, bool regular)
    {
        var keepsPins = regular && !Session.PrivateWindow;
        var row = keepsPins ? Space.CopyWindowPins(moving) : new Workspace
        {
            Id = Space.Id, Name = Space.Name, Profile = Space.Profile, Color = Space.Color, SeparateSignIns = Space.SeparateSignIns,
            Icon = Space.Icon, Gradient = Space.Gradient, Strength = Space.Strength, DefaultTwinSpace = Space.DefaultTwinSpace
        };
        row.Tabs.Add(moving);
        row.ActiveId = moving.Id;
        return new WindowSession
        {
            MovingTab = true, PrivateWindow = Session.PrivateWindow,
            Pinless = keepsPins && prefs.TabsOutPinless,
            Spaces = [row], SpaceId = row.Id
        };
    }
}
