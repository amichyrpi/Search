using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseBusyScrolling(TabPage page, string dataPath, CancellationToken token)
    {
        // Count layout queries during a fixed number of scrolls. A wall clock
        // threshold would depend on the machine, refresh rate and current load.
        Check(await page.Execute("""
            (() => {
                document.body.innerHTML = '<main>' + '<article><b>Headline</b><div>Details</div></article>'.repeat(4000) + '</main>';
                document.body.style.cssText = 'margin:0; padding:0';
                const root = document.scrollingElement, feed = document.querySelector('main');
                const style = window.getComputedStyle;
                let queries = 0, events = 0, samples = 0, first = 0, worst = 0, previous = 0;
                window.getComputedStyle = function(el, ...args) {
                    if (el === root) queries++;
                    return style.call(this, el, ...args);
                };
                const sizes = () => {
                    // A feed updates a gutter on scroll and sizes the cards in
                    // its next animation callback. A synchronous style read
                    // in between forces two layouts on the same frame.
                    feed.style.paddingLeft = (++events % 2) + 'px';
                    requestAnimationFrame(frame);
                };
                addEventListener('scroll', sizes, {passive:true});
                function frame(now) {
                    if (!first) first = now;
                    if (previous) worst = Math.max(worst, now - previous);
                    previous = now;
                    if (++samples <= 120) {
                        feed.style.paddingRight = (events % 2) + 'px';
                        scrollBy(0, 40);
                        return;
                    }
                    window.getComputedStyle = style;
                    removeEventListener('scroll', sizes);
                    const bar = document.querySelector('[data-search-scrollbars]')?.shadowRoot?.querySelector('[data-axis=vertical]');
                    const timelines = typeof ScrollTimeline === 'function';
                    window.busyResult = {queries, events, y:scrollY, duration:now-first, worst,
                        top:bar?.getBoundingClientRect().top, timelines,
                        linked:timelines && bar?.getAnimations().some(a => a.timeline instanceof ScrollTimeline)};
                }
                requestAnimationFrame(frame);
                return true;
            })()
            """) == "true", "The long feed starts scrolling.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (await page.Execute("!!window.busyResult").WaitAsync(limit.Token) != "true")
            await Task.Delay(80, limit.Token);
        var report = await page.Execute("window.busyResult") ?? "null";
        await File.WriteAllTextAsync(Path.Combine(dataPath, "scroll-cost.json"), report, token);
        using var json = JsonDocument.Parse(report);
        var result = json.RootElement;
        var events = result.GetProperty("events").GetInt32();
        Check(events > 60 && result.GetProperty("y").GetInt32() == 4800 && result.GetProperty("top").GetDouble() > 0,
            "The dense feed and its thumb both move during a sustained scroll. " + report);
        if (result.GetProperty("timelines").GetBoolean())
        {
            // Allow the initial measurement, occasional resize notifications
            // and the overflow samples even on a slow software renderer.
            var budget = 4 + result.GetProperty("duration").GetDouble() / 200;
            Check(result.GetProperty("linked").GetBoolean() && result.GetProperty("queries").GetInt32() <= budget,
                "The scroll-linked thumb should only resample layout periodically. " + report);
        }
    }
}
