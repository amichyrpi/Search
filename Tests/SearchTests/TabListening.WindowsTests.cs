using System.Reflection;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseTabListening(BrowserWindow window, string origin, CancellationToken token)
    {
        var space = window.ActiveProfileSpace;
        var before = window.PreparedPageCount;
        var closed = new List<Tab>();
        for (int i = 0; i < 40; i++)
        {
            var tab = new Tab { Name = $"Listener {i}", Url = $"{origin}/listener-{i}" };
            space.Tabs.Add(tab);
            var page = window.GetPage(tab);
            if (i == 0)
            {
                window.RefreshPreferences();
                await Idle(window, token);
            }
            var once = Handlers(tab);
            Check(once.Count(handler => handler.Target == page) >= 2 && window.GetPage(tab) == page &&
                window.GetPage(tab) == page && once.SequenceEqual(Handlers(tab)) && window.PreparedPageCount == before + 1,
                "Repeated preparation keeps one set of sound and address listeners.");
            tab.PlayingAudio = true;
            window.ClosePreparedTab(tab);
            Check(page.IsDisposed && !tab.PlayingAudio && window.PreparedPageCount == before && !space.Tabs.Contains(tab),
                "Closing a prepared page releases the live page and its player.");
            closed.Add(tab);
        }
        await Idle(window, token);
        Check(closed.All(tab => Handlers(tab).Length == 0),
            "Neither the page nor recycled sidebar controls retain a closed tab's listeners.");

        static Delegate[] Handlers(Tab tab) => typeof(Tab).GetEvents(BindingFlags.Instance | BindingFlags.Public)
            .Select(info => typeof(Tab).GetField(info.Name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(tab))
            .OfType<Delegate>().SelectMany(handler => handler.GetInvocationList()).ToArray();
    }
}

internal sealed partial class BrowserWindow
{
    internal int PreparedPageCount => web.Count;
    internal void ClosePreparedTab(Tab tab) => CloseTab(tab, single: true, remember: false);
}
