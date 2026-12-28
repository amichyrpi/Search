using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal sealed partial class BrowserWindow
{
    internal bool PrintQuestionOpen { get; set; }
}

internal sealed partial class TabPage
{
    private readonly string printQuestion = "__searchPrint_" + Guid.NewGuid().ToString("N");

    private async Task InstallPagePrinting(CoreWebView2 core)
    {
        core.NavigationStarting += (_, _) => Tab.PrintRequests.Retire();
        core.SourceChanged += (_, args) =>
        {
            if (args.IsNewDocument && !disposed) Tab.PrintRequests.Committed(Source);
        };
        // Ask through the browser's own dialog event so the requesting frame's
        // origin comes from WebView2. Keep the original frame and native layout.
        // Browser commands use ShowPrintUI directly and never go through this path.
        await core.AddScriptToExecuteOnDocumentCreatedAsync($$"""
            (() => {
              const ask = window.confirm.bind(window), printFrame = window.print.bind(window);
              let printing = false;
              window.print = function print() {
                if (printing) return;
                printing = true;
                try {
                  if (ask({{JsonSerializer.Serialize(printQuestion)}})) {
                    {{(app.IsTest ? "return;" : "printFrame();")}}
                  }
                } finally { printing = false; }
              };
            })();
            """);
    }

    private Func<bool, bool>? BeginPagePrint()
    {
        var window = owner;
        bool InFront() => !disposed && owner == window && !window.IsClosed && window.IsEnabled &&
            (app.IsTest || window.IsActive) && window.WindowState != WindowState.Minimized &&
            !IsPeek && visible && control.IsVisible && window.Active == Tab && Tab.Url != Address.Blank;

        var printRequests = Tab.PrintRequests;
        if (!InFront() || window.PrintQuestionOpen || printRequests.Begin() is not { } ticket) return null;
        window.PrintQuestionOpen = true;
        return accepted =>
        {
            window.PrintQuestionOpen = false;
            if (!InFront()) printRequests.Retire();
            // WebView2 does not report the outcome of its native print dialog.
            // Count explicit refusals on our question, never assume a native cancel.
            return printRequests.Complete(ticket, accepted, Environment.TickCount64);
        };
    }
}
