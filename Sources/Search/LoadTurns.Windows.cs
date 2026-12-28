using System.Windows.Threading;

namespace Search.Windows;

internal sealed partial class App
{
    internal LoadTurns BackgroundLoads { get; } = new();
}

// Share the background budget across windows. No WebView2 controller is
// created for a waiting tab until a turn is free or it becomes visible.
internal sealed class LoadTurns
{
    internal int Limit { get; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
    private readonly Dictionary<TabPage, DispatcherTimer> running = [];
    private readonly LinkedList<TabPage> waiting = new();
    private readonly Dictionary<TabPage, LinkedListNode<TabPage>> queued = [];
    internal int LoadingCount => running.Count;
    internal int WaitingCount => waiting.Count;

    internal void Enqueue(TabPage page)
    {
        if (!page.CanStartBackground || running.ContainsKey(page) || queued.ContainsKey(page)) return;
        queued.Add(page, waiting.AddLast(page));
        Drain();
    }

    internal void Shown(TabPage page)
    {
        if (!queued.ContainsKey(page) && !running.ContainsKey(page)) return;
        Finish(page);
        _ = page.StartAsync();
    }

    internal void Finish(TabPage page)
    {
        if (queued.Remove(page, out var node)) waiting.Remove(node);
        if (!running.Remove(page, out var timer)) return;
        timer.Stop();
        Drain();
    }

    private void Drain()
    {
        while (running.Count < Limit && waiting.First is { } node)
        {
            var page = node.Value;
            waiting.RemoveFirst();
            queued.Remove(page);
            if (!page.CanStartBackground) continue;
            // Do not let a missing navigation event or a hung server hold
            // the queue. These release the slot without cancelling navigation.
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            running.Add(page, timer);
            var awaitingStart = true;
            timer.Tick += (_, _) =>
            {
                if (awaitingStart && page.Loading)
                {
                    awaitingStart = false;
                    timer.Interval = TimeSpan.FromSeconds(18);
                }
                else Finish(page);
            };
            // Defer controller creation until the foreground pane has finished
            // reparenting. A later selection or close invalidates this turn.
            page.View.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (running.GetValueOrDefault(page) != timer) return;
                if (!page.CanStartBackground) { Finish(page); return; }
                timer.Start();
                _ = page.StartAsync();
            });
        }
    }
}
