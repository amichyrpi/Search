using Windows.Data.Pdf;
using Windows.Storage;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExercisePdfExport(App app, string origin, CancellationToken token)
    {
        Check(app.IsTest && new Uri(origin).IsLoopback, "Use only a local PDF export fixture.");
        var window = app.OpenWindow(new WindowSession { Width = 900, Height = 680 });
        try
        {
            var page = window.GetPage(window.OpenTab(origin + "/pdf-export"));
            await WaitFor(page, "/pdf-export", token);
            var core = page.Core!;
            var output = Path.Combine(app.DataPath, "scrolling-pane.pdf");
            const string unchanged = """
                window.beforePrintState === window.snapshot() && window.__searchPDFKept === 'page-owned'
                """;
            await page.Execute("""
                document.body.style.cssText = 'height:100vh;overflow:hidden;margin:0';
                document.body.innerHTML = '<div id="shell" style="position:fixed;inset:0;overflow:hidden">' +
                  '<div><section id="pane" style="height:80vh;overflow-y:auto;max-height:85vh">' +
                  '<div style="height:4200px">Opening</div>End of report</section></div></div>';
                const pane = document.querySelector('#pane');
                pane.scrollTop = 320;
                window.__searchPDFKept = 'page-owned';
                window.snapshot = () => JSON.stringify([document.documentElement, document.body,
                  document.querySelector('#shell'), pane.parentElement, pane].map(el => [el.getAttribute('style'), el.scrollTop]));
                window.beforePrintState = window.snapshot();
                """);
            Check(await page.Execute("document.querySelector('#pane').scrollTop === 320") == "true", "The page scrolls inside its own panel.");
            var other = window.GetPage(window.OpenTab(origin + "/different-active-page"));
            await WaitFor(other, "/different-active-page", token);
            await other.Execute("document.body.innerText = 'Different active page'");
            var saving = PdfExport.Save(core, output);
            Check(!await PdfExport.Save(core, output), "Repeated export cannot replace a pending layout snapshot.");
            Check(await saving.WaitAsync(token), "WebView2 exported the scrolling panel to a PDF.");
            Check(await page.Execute(unchanged) == "true", "PDF export restored inline styles, scroll offsets and the page's own variables.");
            var file = await StorageFile.GetFileFromPathAsync(output);
            var pdf = await PdfDocument.LoadFromFileAsync(file);
            Check(pdf.PageCount >= 4, "The PDF includes content beyond the visible panel.");

            // The browser's own PDF viewer checks the contents, independent of
            // the Windows PDF renderer used above for the page count.
            var viewer = window.GetPage(window.OpenTab(new Uri(output).AbsoluteUri));
            // The PDF viewer doesn't expose an HTML document.readyState.
            await viewer.StartAsync().WaitAsync(token);
            for (var n = 0; n < 200 && (viewer.Loading || viewer.Core?.Source != new Uri(output).AbsoluteUri); n++)
                await Task.Delay(50, token);
            Check(!viewer.Loading && viewer.Core?.Source == new Uri(output).AbsoluteUri,
                "The saved PDF loaded in the native viewer.");
            var find = viewer.Core!.Find;
            var options = app.Runtime.CreateFindOptions();
            options.FindTerm = "End of report";
            options.SuppressDefaultFindDialog = true;
            for (var n = 0; n < 30; n++)
            {
                await find.StartAsync(options).WaitAsync(TimeSpan.FromSeconds(6), token);
                if (find.MatchCount > 0) break;
                find.Stop();
                await Task.Delay(100, token);
            }
            Check(find.MatchCount == 1, "The original tab's last line is searchable in the saved PDF.");
            find.Stop();
            var again = Path.Combine(app.DataPath, "copied.pdf");
            Check(await PdfExport.Save(viewer.Core, again).WaitAsync(TimeSpan.FromSeconds(15), token), "An open PDF can be exported.");
            var saved = await PdfDocument.LoadFromFileAsync(await StorageFile.GetFileFromPathAsync(again));
            Check(saved.PageCount == pdf.PageCount, $"Export kept {saved.PageCount} of {pdf.PageCount} PDF pages.");
            window.Select(page.Tab);
            await Idle(window, token);
            var locked = Path.Combine(app.DataPath, "locked-export.pdf");
            using (var handle = File.Open(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                bool completed;
                try { completed = await PdfExport.Save(core, locked).WaitAsync(token); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
                {
                    completed = false;
                }
                Check(!completed && await page.Execute(unchanged) == "true",
                    "A failed export also restores styles and scroll positions.");
            }

            await page.Execute("""
                document.body.removeAttribute('style');
                document.querySelector('#shell').removeAttribute('style');
                document.body.appendChild(document.createElement('div')).style.height = '3000px';
                window.beforePrintState = window.snapshot();
                """);
            Check(await PdfExport.Save(core, Path.Combine(app.DataPath, "ordinary.pdf")).WaitAsync(token) &&
                await page.Execute(unchanged) == "true", "An ordinary scrolling document retains its own layout.");
            await ExercisePdfBehindFit(app, window, page, origin, token);
        }
        finally { window.CloseRequested(); }
    }
}
