using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Search.Core;

// Counts stay in the destination library. Bookmark ownership lives on the nodes
// themselves so a replacement can withdraw just the selected source profiles.
public sealed record ImportRecord(DateTimeOffset Date, int Bookmarks = 0, int Places = 0, int Passwords = 0,
    int Spaces = 0, int Pins = 0, int Tabs = 0)
{
    internal string Summary()
    {
        var parts = new List<string>();
        Add(Bookmarks, "bookmark");
        Add(Places, "place");
        Add(Passwords, "password");
        Add(Spaces, "space");
        Add(Pins, "pinned tab");
        Add(Tabs, "open tab");
        var what = parts.Count switch
        {
            0 => "Nothing new",
            1 => parts[0],
            _ => string.Join(", ", parts.SkipLast(1)) + " and " + parts[^1]
        };
        return $"{what}, {Date.ToLocalTime():d MMM}";

        void Add(int count, string noun)
        {
            if (count > 0) parts.Add($"{count:N0} {noun}" + (count == 1 ? "" : "s"));
        }
    }
}

public sealed partial class Library
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ImportRecord>? ImportRecords { get; set; }

    // A manually selected folder can have a personal name. Do not retain it.
    private static string ImportKey(string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    internal ImportRecord? LastImport(string source) => ImportRecords?.GetValueOrDefault(ImportKey(source));

    internal void NoteImport(string source, int bookmarks = 0, int removed = 0, int places = 0,
        int passwords = 0, int spaces = 0, int pins = 0, int tabs = 0)
    {
        var key = ImportKey(source);
        var now = DateTimeOffset.UtcNow;
        ImportRecords ??= [];
        var previous = ImportRecords.GetValueOrDefault(key) ?? new ImportRecord(now);
        ImportRecords[key] = new(now, Total(previous.Bookmarks, bookmarks, removed), Total(previous.Places, places),
            Total(previous.Passwords, passwords), Total(previous.Spaces, spaces), Total(previous.Pins, pins),
            Total(previous.Tabs, tabs));
        if (ImportRecords.Count > 128)
            ImportRecords.Remove(ImportRecords.MinBy(pair => pair.Value?.Date ?? DateTimeOffset.MinValue).Key);

        static int Total(int current, int added, int removed = 0) =>
            (int)Math.Min(int.MaxValue, Math.Max(0L, (long)current - removed) + Math.Max(0, added));
    }
}
