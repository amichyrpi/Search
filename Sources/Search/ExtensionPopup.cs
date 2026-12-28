using System.Text.Json;
using System.Text.Json.Serialization;

namespace Search.Core;

public sealed record ExtensionAction(string Title, string Badge, string? Popup, bool Enabled)
{
    public string? Panel { get; init; }
    public bool? OpenPanelOnClick { get; init; }

    public static ExtensionAction? Read(string id, string title, string badge, string popup, bool enabled = true,
        string? panel = null, bool? openPanelOnClick = null)
    {
        if (title.Length > 512 || badge.Length > 128 || popup.Length > 4096) return null;
        if (panel != null && ExtensionEntry.Page(id, panel) == null) return null;
        if (popup.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(popup, UriKind.Absolute, out var address) || !ExtensionEntry.Owns(id, address))
                return null;
            popup = address.PathAndQuery + address.Fragment;
        }
        if (popup != "" && ExtensionEntry.Page(id, popup) == null) return null;
        return new(Address.Clean(title), Address.Clean(badge), popup == "" ? null : popup, enabled)
        {
            Panel = panel, OpenPanelOnClick = openPanelOnClick
        };
    }
}

public sealed partial record ExtensionEntry(string Name, string? Popup, string? Panel, string? Options)
{
    private static readonly JsonDocumentOptions ManifestOptions = new()
    {
        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 64
    };

    public bool Pinned { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Version { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnpackedSource { get; set; }
    public string? ActionTitle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackgroundWorker { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasAction { get; init; }
    // Both the title and popup can change during a worker's lifetime. Keep
    // those values separate from the installed manifest and out of backups.
    [JsonIgnore] public ExtensionAction? LiveAction { get; set; }
    [JsonIgnore] public ExtensionAction DefaultAction => LiveAction ??
        new ExtensionAction(ActionTitle ?? Name, "", Popup, true) { Panel = Panel };
    [JsonIgnore] public string? ActionPopup => LiveAction == null ? Popup : LiveAction.Popup;
    [JsonIgnore] public string? ActionLabel => LiveAction?.Title ?? ActionTitle;
    public PopupSize? Size { get; set; }

    public static ExtensionEntry Read(string title, string manifest)
    {
        using var doc = JsonDocument.Parse(manifest, ManifestOptions);
        var root = doc.RootElement;
        string? Value(string name, string? key = null)
        {
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var item)) return null;
            if (key != null && (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out item))) return null;
            return item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        }
        var popup = Value("action", "default_popup") ?? Value("browser_action", "default_popup")
            ?? Value("page_action", "default_popup");
        var panel = Value("side_panel", "default_path") ?? Value("sidebar_action", "default_panel");
        var actionTitle = Value("action", "default_title") ?? Value("browser_action", "default_title")
            ?? Value("page_action", "default_title");
        return new ExtensionEntry(Address.Clean(title), popup, panel, Value("options_ui", "page") ?? Value("options_page"))
        {
            Version = Value("version") is { } version ? Address.Clean(version) : null,
            ActionTitle = actionTitle != null ? Address.Clean(actionTitle) : null,
            BackgroundWorker = Value("background", "service_worker"),
            HasAction = root.ValueKind == JsonValueKind.Object && new[] { "action", "browser_action", "page_action" }
                .Any(key => root.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Object),
            SiteAccess = ExtensionSiteAccess.Read(root)
        };
    }

    public static string[] IconPaths(string manifest, int pixels = 32, bool actionArtwork = true)
    {
        using var doc = JsonDocument.Parse(manifest, ManifestOptions);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
        var root = doc.RootElement;
        var paths = new List<string>();
        if (actionArtwork)
            foreach (var key in new[] { "action", "browser_action", "page_action" })
                if (root.TryGetProperty(key, out var action) && action.ValueKind == JsonValueKind.Object &&
                    action.TryGetProperty("default_icon", out var icon)) Add(icon);
        if (root.TryGetProperty("icons", out var icons)) Add(icons);
        return paths.Distinct(StringComparer.Ordinal).ToArray();

        void Add(JsonElement icon)
        {
            if (icon.ValueKind == JsonValueKind.String) paths.Add(icon.GetString()!);
            if (icon.ValueKind != JsonValueKind.Object) return;
            paths.AddRange(icon.EnumerateObject().Where(item => item.Value.ValueKind == JsonValueKind.String)
                .Select(item => (Size: int.TryParse(item.Name, out var size) ? size : 0, Path: item.Value.GetString()!))
                .Where(item => item.Size > 0).OrderBy(item => item.Size < pixels)
                .ThenBy(item => item.Size < pixels ? -item.Size : item.Size)
                .Select(item => item.Path));
        }
    }

    public static string[]? IconParts(string path)
    {
        if (path.Length is 0 or > 4096 || path.StartsWith("//", StringComparison.Ordinal)) return null;
        var parts = path.TrimStart('/').Split('/');
        return parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') ||
            part.Any(c => char.IsControl(c) || "\\:*?\"<>|".Contains(c))) ? null : parts;
    }

    public static Uri? Page(string id, string? path)
    {
        if (id.Length != 32 || id.Any(c => c is < 'a' or > 'p') || string.IsNullOrWhiteSpace(path) ||
            path.Length > 4096 || path.Any(c => char.IsControl(c) || c == '\\') ||
            path.StartsWith("//", StringComparison.Ordinal)) return null;
        var file = Uri.UnescapeDataString(path.Split('?', '#')[0]);
        if (file.Trim('/').Length == 0 || file.Contains(':') || file.Contains('\\') || file.Contains("//") ||
            file.Split('/').Any(piece => piece == ".." || piece.Any(char.IsControl))) return null;
        var root = new Uri("chrome-extension://" + id + "/");
        return Uri.TryCreate(root, path, out var page) && Owns(id, page) ? page : null;
    }

    public static bool Owns(string id, Uri page) => page is
        { IsAbsoluteUri: true, Scheme: "chrome-extension", UserInfo.Length: 0, IsDefaultPort: true } && page.Host == id;

    public static bool IsPageAddress(Uri page) => page is { IsAbsoluteUri: true, Scheme: "chrome-extension" } &&
        Page(page.Host, page.PathAndQuery + page.Fragment)?.AbsoluteUri == page.AbsoluteUri;

    public static ExtensionEntry? OptionsFor(ExtensionCatalog catalog, Uri address) =>
        address is { IsAbsoluteUri: true, Scheme: "chrome-extension" } &&
        catalog.ExtensionPages.GetValueOrDefault(address.Host) is { Enabled: true } entry &&
        Page(address.Host, entry.Options)?.AbsoluteUri == address.AbsoluteUri ? entry : null;
}

public sealed partial class Tab
{
    // The menu grants access to one manifest page. Only a pin can remember
    // that destination across sessions. The runtime checks the manifest again.
    [JsonIgnore] public Uri? OpenedExtensionOptions { get; set; }

    public bool IsExtensionOptions(Uri address) => !Private && ExtensionEntry.IsPageAddress(address) &&
        (OpenedExtensionOptions?.AbsoluteUri == address.AbsoluteUri ||
            IsPin && (SharedPinUrl ?? PinHome) == address.AbsoluteUri);
}

// A failed worker start may be retried once its turn arrives. Each installed
// extension owns a separate instance. Reloading replaces that instance.
internal sealed class ExtensionWorkerRestarts
{
    internal enum Decision { Now, Later, Waiting, GiveUp, Stopped }
    internal const int Limit = 5;
    internal static readonly TimeSpan Longest = TimeSpan.FromMinutes(8);
    internal static readonly TimeSpan Healthy = TimeSpan.FromMinutes(10);
    internal int Attempts { get; private set; }
    internal DateTimeOffset? Last { get; private set; }
    internal DateTimeOffset? Pending { get; private set; }
    internal bool GaveUp { get; private set; }
    internal bool CanWake { get; private set; } = true;
    internal static TimeSpan WaitAfter(int attempts) =>
        attempts <= 0 ? TimeSpan.Zero : TimeSpan.FromMinutes(1 << Math.Min(attempts - 1, 3));

    internal Decision Ask(DateTimeOffset now)
    {
        CanWake = false;
        if (GaveUp) return Decision.Stopped;
        if (Attempts >= Limit)
        {
            Pending = null;
            GaveUp = true;
            return Decision.GiveUp;
        }
        var due = Last + WaitAfter(Math.Max(Attempts, 1));
        if (now < due)
        {
            if (Pending != null) return Decision.Waiting;
            Pending = due;
            return Decision.Later;
        }
        Attempts++;
        Last = now;
        Pending = null;
        return Decision.Now;
    }

    internal void Started(DateTimeOffset now)
    {
        Pending = null;
        CanWake = !GaveUp;
        if (!GaveUp && (Last == null || now - Last.Value >= Healthy)) Attempts = 0;
    }

    internal void CancelPending(DateTimeOffset due)
    {
        if (Pending == due) Pending = null;
    }
}

public sealed record PopupSize(double Width, double Height)
{
    public static PopupSize? WindowSize(double width, double height, double availableWidth, double availableHeight)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width < 200 || height < 150 ||
            !double.IsFinite(availableWidth) || !double.IsFinite(availableHeight) ||
            availableWidth <= 0 || availableHeight <= 0) return null;
        return new(Math.Min(width, availableWidth), Math.Min(height, availableHeight));
    }

    public static PopupSize? Bounded(double width, double height) =>
        !double.IsFinite(width) || !double.IsFinite(height) ? null :
            new PopupSize(Math.Clamp(Math.Ceiling(width), 25, 800), Math.Clamp(Math.Ceiling(height), 25, 600));
}

public enum ExtensionCardEdge { Below, Left, Right }

public static class ExtensionCardPlacement
{
    public static (double X, double Y) At(double windowWidth, double windowHeight, double width, double height,
        ExtensionCell? anchor, ExtensionCardEdge edge)
    {
        const double inset = 5;
        const double gap = 4;
        var maxX = Math.Max(inset, windowWidth - width - inset);
        var maxY = Math.Max(inset, windowHeight - height - inset);
        if (anchor is not { } cell) return (Math.Max(inset, (windowWidth - width) / 2), Math.Min(33, maxY));

        var y = cell.Bottom + gap;
        var x = cell.X;
        // The Windows card has no arrow. Near a corner, turn it inward when
        // the 52-point safe attachment would lie beyond the button itself.
        const double clearance = 52;
        if (edge != ExtensionCardEdge.Below && windowHeight >= clearance * 2)
        {
            var middle = cell.Y + cell.Height / 2;
            var target = Math.Clamp(middle, clearance, windowHeight - clearance);
            if (Math.Abs(target - middle) > cell.Height / 2)
            {
                var inside = target > middle ? cell.Bottom + gap : cell.Y - height - gap;
                if (inside >= inset && inside <= maxY)
                    return (Math.Clamp(cell.X + (cell.Width - width) / 2, inset, maxX), inside);
            }
        }
        switch (edge)
        {
            case ExtensionCardEdge.Below:
                var above = cell.Y - height - gap;
                if (y > maxY && above >= inset) y = above;
                break;
            default:
                var left = cell.X - width - gap;
                var right = cell.Right + gap;
                x = edge == ExtensionCardEdge.Right
                    ? right > maxX && left >= inset ? left : right
                    : left < inset && right <= maxX ? right : left;
                y = cell.Y + (cell.Height - height) / 2;
                break;
        }
        return (Math.Clamp(x, inset, maxX), Math.Clamp(y, inset, maxY));
    }
}
