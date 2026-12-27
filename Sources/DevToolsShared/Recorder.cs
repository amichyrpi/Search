using System.Text.Json;

namespace Search.Core;

public enum RecorderAction { setViewport, navigate, click, doubleClick, change, keyDown, keyUp, scroll, waitForElement }

public sealed record RecorderStep(RecorderAction Action)
{
    public string[][] Selectors { get; private init; } = [];
    public string? Url { get; private init; }
    public string? Value { get; private init; }
    public string? Key { get; private init; }
    public double? OffsetX { get; private init; }
    public double? OffsetY { get; private init; }
    public double? X { get; private init; }
    public double? Y { get; private init; }
    public int? Width { get; private init; }
    public int? Height { get; private init; }
    public string? Button { get; private init; }
    public bool Navigates { get; init; }
    public string? Destination { get; private init; }

    public static RecorderStep Viewport(int width, int height) => new(RecorderAction.setViewport)
    {
        Width = LiteEmulation.ClampSize(width),
        Height = LiteEmulation.ClampSize(height)
    };

    public static string? CapturedUrl(Uri? address)
    {
        if (address is not { IsAbsoluteUri: true } || address.Host.Length == 0 ||
            address.Scheme is not ("http" or "https")) return null;
        var clean = address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return clean.Length <= 8000 ? clean : null;
    }

    public static RecorderStep? Navigation(Uri? address) => CapturedUrl(address) is { } url
        ? new(RecorderAction.navigate) { Url = url } : null;

    public string Summary
    {
        get
        {
            var selector = Selectors.FirstOrDefault()?.FirstOrDefault() ?? "";
            return Action switch
            {
                RecorderAction.setViewport => $"Set viewport {Width} × {Height}",
                RecorderAction.navigate => $"Navigate to {Url}",
                RecorderAction.click => (Button == "secondary" ? "Right-click " : Button == "auxiliary" ? "Middle-click " : "Click ") + selector,
                RecorderAction.doubleClick => $"Double-click {selector}",
                RecorderAction.change => $"Change {selector}",
                RecorderAction.keyDown => $"Key down {Key}",
                RecorderAction.keyUp => $"Key up {Key}",
                RecorderAction.scroll => $"Scroll to {X:0.##}, {Y:0.##}" + (selector.Length == 0 ? "" : $" in {selector}"),
                RecorderAction.waitForElement => $"Wait for {selector}",
                _ => ""
            };
        }
    }

    public Dictionary<string, object> ToJson()
    {
        var fields = new Dictionary<string, object> { ["type"] = Action.ToString() };
        if (Action is not (RecorderAction.setViewport or RecorderAction.navigate)) fields["target"] = "main";
        if (Selectors.Length > 0) fields["selectors"] = Selectors;
        if (Url is not null) fields["url"] = Url;
        if (Value is not null) fields["value"] = Value;
        if (Key is not null) fields["key"] = Key;
        if (OffsetX is { } ox) fields["offsetX"] = ox;
        if (OffsetY is { } oy) fields["offsetY"] = oy;
        if (X is { } x) fields["x"] = x;
        if (Y is { } y) fields["y"] = y;
        if (Button is not (null or "primary")) fields["button"] = Button;
        if (Action == RecorderAction.setViewport)
        {
            fields["width"] = Width ?? 0;
            fields["height"] = Height ?? 0;
            fields["deviceScaleFactor"] = 1;
            fields["isMobile"] = fields["hasTouch"] = fields["isLandscape"] = false;
        }
        if (Navigates || Action == RecorderAction.navigate)
        {
            var navigation = new Dictionary<string, string> { ["type"] = "navigation" };
            if ((Url ?? Destination) is { } address) navigation["url"] = address;
            fields["assertedEvents"] = new[] { navigation };
        }
        return fields;
    }

    public static RecorderStep Read(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) throw Invalid("step");
        var type = ReadString(data, "type", 32);
        if (!Enum.TryParse<RecorderAction>(type, out var action) || type != action.ToString())
            throw Invalid("step type");
        if (data.TryGetProperty("target", out _) && ReadString(data, "target", 10) != "main")
            throw Invalid("step target");
        if (data.TryGetProperty("frame", out var frame) &&
            (frame.ValueKind != JsonValueKind.Array || frame.GetArrayLength() != 0))
            throw Invalid("frame");

        var selectors = ReadSelectors(data);
        if (selectors.Length == 0 && action is RecorderAction.click or RecorderAction.doubleClick or
            RecorderAction.change or RecorderAction.waitForElement) throw Invalid("selectors");
        var step = new RecorderStep(action) { Selectors = selectors };
        if (data.TryGetProperty("assertedEvents", out var events))
        {
            if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() > 1)
                throw Invalid("asserted events");
            if (events.GetArrayLength() == 1)
            {
                var navigation = events[0];
                if (navigation.ValueKind != JsonValueKind.Object || ReadString(navigation, "type", 20) != "navigation")
                    throw Invalid("asserted event");
                step = step with
                {
                    Navigates = action != RecorderAction.navigate,
                    Destination = ReadString(navigation, "url", 8000) is { } destination ? WebUrl(destination) : null
                };
            }
        }
        return action switch
        {
            RecorderAction.setViewport => step with { Width = Dimension(data, "width"), Height = Dimension(data, "height") },
            RecorderAction.navigate => step with { Url = WebUrl(ReadString(data, "url", 8000)) },
            RecorderAction.click or RecorderAction.doubleClick => step with
            {
                OffsetX = Number(data, "offsetX"),
                OffsetY = Number(data, "offsetY"),
                Button = ReadString(data, "button", 16) switch
                {
                    null or "primary" => null,
                    "auxiliary" => "auxiliary",
                    "secondary" => "secondary",
                    _ => throw Invalid("button")
                }
            },
            RecorderAction.change => step with { Value = ReadString(data, "value", 100_000) ?? throw Invalid("value") },
            RecorderAction.keyDown or RecorderAction.keyUp => step with
            {
                Key = ReadString(data, "key", 32) is { Length: > 0 } key ? key : throw Invalid("key")
            },
            RecorderAction.scroll => step with { X = Number(data, "x") ?? 0, Y = Number(data, "y") ?? 0 },
            RecorderAction.waitForElement => step,
            _ => throw Invalid("step type")
        };
    }

    private static string WebUrl(string? address)
    {
        if (address is null || address.Any(char.IsControl) || address != address.Trim() ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0) throw Invalid("URL");
        return address;
    }

    private static string[][] ReadSelectors(JsonElement data)
    {
        if (!data.TryGetProperty("selectors", out var entries)) return [];
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 10) throw Invalid("selectors");
        return entries.EnumerateArray().Select(entry =>
        {
            if (entry.ValueKind == JsonValueKind.String) return new[] { Part(entry) };
            if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() is < 1 or > 5)
                throw Invalid("selectors");
            return entry.EnumerateArray().Select(Part).ToArray();
        }).ToArray();

        static string Part(JsonElement part) =>
            part.ValueKind == JsonValueKind.String && part.GetString() is { Length: > 0 and <= 2000 } value &&
            !value.Contains('\0') ? value : throw Invalid("selector");
    }

    private static int Dimension(JsonElement data, string key) =>
        Number(data, key) is >= 50 and <= 4096 and { } number && number == Math.Truncate(number)
            ? (int)number : throw Invalid("viewport");

    private static double? Number(JsonElement data, string key)
    {
        if (!data.TryGetProperty(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
            double.IsFinite(number) && Math.Abs(number) <= 1_000_000 ? number : throw Invalid(key);
    }

    private static string? ReadString(JsonElement data, string key, int limit)
    {
        if (!data.TryGetProperty(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.Length <= limit
            ? text : throw Invalid(key);
    }

    private static InvalidDataException Invalid(string field) => new($"Invalid Recorder {field}.");
}

public sealed record RecorderFlow(string Title, IReadOnlyList<RecorderStep> Steps)
{
    public const int MostSteps = 2_000;
    public const int LargestFile = 5_000_000;

    public static RecorderFlow Import(ReadOnlyMemory<byte> data)
    {
        if (data.Length > LargestFile) throw new InvalidDataException("The recording exceeds 5 MB.");
        using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 24 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("steps", out var steps) ||
            steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() > MostSteps)
            throw new InvalidDataException("Invalid Recorder steps.");
        try
        {
            var title = root.TryGetProperty("title", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString() ?? "" : "Imported recording";
            return new(title.Length <= 200 ? title : title[..200],
                steps.EnumerateArray().Select(RecorderStep.Read).ToArray());
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidDataException("Invalid text in the Recorder file.", error);
        }
    }

    public byte[] Export()
    {
        if (Steps.Count > MostSteps) throw new InvalidDataException("The recording exceeds 2000 steps.");
        var data = JsonSerializer.SerializeToUtf8Bytes(
            new { title = Title, steps = Steps.Select(step => step.ToJson()) });
        if (data.Length > LargestFile) throw new InvalidDataException("The recording exceeds 5 MB.");
        return data;
    }
}
