using System.Diagnostics;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void ExerciseSettingsFindTiming()
    {
        var entries = WpfSettings.SearchEntries;
        var pages = WpfSettings.PageNames.ToList();
        var ranks = entries.Select(entry => pages.IndexOf(entry.Page)).ToArray();
        Check(entries.Count == 280 && entries.Select(entry => entry.Id).Distinct().Count() == entries.Count &&
            ranks.All(rank => rank >= 0) && ranks.SequenceEqual(ranks.Order()),
            "Search indexes all portable settings once, in rail order.");
        string[] phrases = ["dark", "tabs", "space", "video", "password", "sidebar", "download", "new tab",
            "picture in picture", "keyboard shortcut", "cookies", "zoom"];
        string[] Find(string query)
        {
            var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return entries.Where(entry => entry.Matches(terms)).Select(entry => entry.Id).ToArray();
        }

        foreach (var phrase in phrases.Concat(["da", "ta", "dark mode", "sp", "CTRL+SHIFT+D", "sync.folder"]))
        {
            var words = phrase.ToLowerInvariant().Split(' ');
            var expected = entries.Where(entry => words.All(word => entry.Text.ToLowerInvariant().Contains(word)))
                .Select(entry => entry.Id);
            Check(Find(phrase).SequenceEqual(expected), $"Release search results for {phrase} preserve page and group order.");
        }
        var initial = Find("d");
        Check(initial.Contains("pages.dusk") && initial.Length < entries.Count / 2 && Find("  ").Length == 0,
            "One character looks for word starts, and empty input has no search results.");
        Check(Find("Ctrl+Shift+D").Contains("pages.dusk") && Find("sync.folder").Contains("sync"),
            "Windows help text and release preference keys are indexed.");

        var prefixes = phrases.SelectMany(phrase => Enumerable.Range(1, phrase.Length)
            .Select(length => phrase[..length])).ToArray();
        foreach (var prefix in prefixes) Find(prefix);
        var clock = Stopwatch.StartNew();
        for (var round = 0; round < 5; round++)
            foreach (var prefix in prefixes) Find(prefix);
        var milliseconds = clock.Elapsed.TotalMilliseconds / (5 * prefixes.Length);
        Check(milliseconds < 1, $"Index lookup took {milliseconds:F3} ms per key. The release budget is 1 ms.");
    }
}
