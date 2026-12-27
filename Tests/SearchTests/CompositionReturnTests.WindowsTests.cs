namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseCompositionReturn(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only a local typing fixture.");
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680 });
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/composition"));
            await WaitFor(page, "/composition", token);
            await page.Execute("""
                document.body.innerHTML = '<input><iframe src="/composition-child"></iframe>';
                """);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            while (await page.Execute("frames[0]?.location.pathname === '/composition-child' && frames[0].document.readyState === 'complete'") != "true")
                await Task.Delay(20, timeout.Token);

            foreach (var target in new[] { "window", "frames[0]" })
            {
                var result = await page.Execute($$"""
                    (() => {
                      const view = {{target}};
                      const box = view.document.body.appendChild(view.document.createElement('input'));
                      let sent = 0, ups = 0, keys = 0;
                      box.onkeydown = e => { keys++; if (e.key === 'Enter' && !e.isComposing) sent++; };
                      box.onkeyup = e => { if (e.key === 'Enter') ups++; };
                      const press = (type, keyCode, isComposing = false, code = 'Enter', key = 'Enter') =>
                        box.dispatchEvent(new view.KeyboardEvent(type,
                          {key, code, keyCode, which:keyCode, isComposing, bubbles:true, cancelable:true}));
                      if (!press('keydown', 229) || !press('keyup', 13) || sent || ups || keys) return false;
                      if (!press('keydown', 13, true) || sent || ups || keys) return false;
                      press('keydown', 65, false, 'KeyA', 'a');
                      press('keydown', 13);
                      press('keyup', 13);
                      if (sent !== 1 || ups !== 1 || keys !== 2) return false;
                      press('keydown', 229, false, 'NumpadEnter', 'Process');
                      press('keyup', 13, false, 'NumpadEnter');
                      press('keyup', 13);
                      return sent === 1 && ups === 2 && keys === 2;
                    })()
                    """);
                Check(result == "true", $"Composition consumes only the IME Return pair and preserves default handling in {target}.");
            }
        }
        finally { window.CloseRequested(); }
    }
}
