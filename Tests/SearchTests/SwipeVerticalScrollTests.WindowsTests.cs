namespace Search.Windows;

internal static partial class SmokeTest
{
    // The Windows recognizer supplies cumulative distances. Replay the v1.0.30
    // wheel deltas over a live tab with real Back and Forward entries.
    private static async Task ExerciseSwipeVerticalScroll(TabPage page, Point point, Func<Border?> overlay,
        CancellationToken token)
    {
        var before = page.Source;
        var feedback = new List<bool>();
        async Task WaitForPull()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (overlay() == null) await Task.Delay(10, timeout.Token);
        }

        page.StartSwipe(point, feedback.Add);
        page.MoveSwipe(9, -2, 1);
        await WaitForPull();
        for (int i = 1; i <= 20; i++) page.MoveSwipe(9 + i * 4, -2 - i * 20, 1);
        page.FinishSwipe();
        Check(overlay() == null && feedback.Count == 0, "A vertical turn clears the initial horizontal pull.");

        page.StartSwipe(point, feedback.Add);
        page.MoveSwipe(0, -10, 1);
        for (int i = 1; i <= 11; i++) page.MoveSwipe(i * 8, -12, 1);
        page.FinishSwipe();
        await Task.Delay(100, token);
        Check(overlay() == null && feedback.Count == 0 && page.Source == before,
            "The first vertical sample locks the axis, even across a long sideways drift.");

        // Start another gesture immediately while the previous page query is in flight.
        page.StartSwipe(point, feedback.Add);
        page.MoveSwipe(8, 0, 1);
        page.MoveSwipe(9, -20, 1);
        page.FinishSwipe();
        foreach (var slope in new[] { 0, -10 })
        {
            feedback.Clear();
            page.StartSwipe(point, feedback.Add);
            for (int i = 1; i <= 6; i++) page.MoveSwipe(i * 20, i * slope, 1);
            await WaitForPull();
            Check(feedback.SequenceEqual([true]), "A new sideways swipe arms independently, including a tilted swipe.");
            page.CancelSwipe();
            Check(overlay() == null && page.Source == before, "Cancellation dismisses the overlay without navigating.");
        }
    }
}
