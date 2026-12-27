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
        LivePinId = LivePinId ?? Id, Url = PinHome ?? Url, Name = Name, Title = PinTitle ?? Title,
        Pinned = true, PinnedAsRow = PinnedAsRow, PinHome = PinHome, PinTitle = PinTitle,
        PinLetter = PinLetter, GroupId = GroupId, Muted = Muted
    };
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
        var row = new Workspace
        {
            Id = Space.Id, Name = Space.Name, Profile = Space.Profile, Color = Space.Color, SeparateSignIns = Space.SeparateSignIns,
            Icon = Space.Icon, Gradient = Space.Gradient, Strength = Space.Strength, DefaultTwinSpace = Space.DefaultTwinSpace,
            Tabs = [moving], ActiveId = moving.Id
        };
        if (keepsPins)
        {
            // Keep the space's pins available even when the new window hides them.
            // Each window owns its tab rows and any live page attached to them.
            var pins = Space.Tabs.Where(tab => tab != moving && tab.Pinned && !tab.Private)
                .Select(tab => (Original: tab.Id, Copy: tab.CopyWindowPin())).ToArray();
            row.Tabs.InsertRange(0, pins.Select(pin => pin.Copy));
            row.Groups = Space.Groups.Where(group => group.PinFolder).Select(group => new TabGroup
            {
                Id = group.Id, ParentId = group.ParentId, Name = group.Name, PinFolder = true,
                Collapsed = group.Collapsed, FolderColour = group.FolderColour, FeedUrl = group.FeedUrl,
                Items = group.Items?.ToList()
            }).ToList();
            var copiedIds = pins.ToDictionary(pin => pin.Original, pin => pin.Copy.Id);
            foreach (var split in Space.Splits)
            {
                var kept = split.Where(copiedIds.ContainsKey).ToArray();
                if (kept.Length < 2) continue;
                var ids = kept.Select(id => copiedIds[id]).ToArray();
                row.Splits.Add(ids.ToList());
                row.SetSplitShape(Space.ShapeFor(kept) with { Tabs = ids });
            }
        }
        return new WindowSession
        {
            MovingTab = true, PrivateWindow = Session.PrivateWindow,
            Pinless = keepsPins && prefs.TabsOutPinless,
            Spaces = [row], SpaceId = row.Id
        };
    }
}
