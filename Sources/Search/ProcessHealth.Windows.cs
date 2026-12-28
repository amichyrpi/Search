using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static class ProcessHealth
{
    private const long Growth = 64L << 20;
    private static long after;
    private static int checking;

    internal static void Install(App app)
    {
#if SEARCH_SMOKE_TESTS
        if (app.IsTest && Environment.GetEnvironmentVariable("SEARCH_PERF") == "1")
            FrameBench.Install(app);
#endif

        app.Deactivated += (_, _) => CheckMemory();
        var lastRules = app.Filters.Rules;
        app.Filters.Changed += () =>
        {
            if (ReferenceEquals(lastRules, app.Filters.Rules)) return;
            lastRules = app.Filters.Rules;
            _ = AfterRules(lastRules);
        };

        async Task AfterRules(FilterRules rules)
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (!app.IsExiting && ReferenceEquals(rules, lastRules)) CheckMemory();
        }
    }

    private static void CheckMemory()
    {
        if (Interlocked.Exchange(ref checking, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                if (process.WorkingSet64 <= after + Growth) return;
                // Ask the runtime to reclaim unused managed memory only when
                // worthwhile. Forcing the entire working set out also evicts live UI.
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                process.Refresh();
                after = process.WorkingSet64;
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            finally { Volatile.Write(ref checking, 0); }
        });
    }

    // Request the association snapshot before the caller drops the controller.
    // Missing associations (including races with destruction) are inconclusive.
    internal static void Watch(CoreWebView2 core)
    {
        try
        {
            var id = core.FrameId;
            if (id != 0 && Uri.TryCreate(core.Source, UriKind.Absolute, out var source) &&
                source.Scheme is "http" or "https")
                _ = CheckRenderer(core.Environment, id);
        }
        catch (Exception error) when (Unavailable(error)) { }
    }

    private static async Task CheckRenderer(CoreWebView2Environment environment, ulong frameId)
    {
        try
        {
            var before = await environment.GetProcessExtendedInfosAsync();
            var candidate = before.FirstOrDefault(entry =>
                entry.ProcessInfo.Kind == CoreWebView2ProcessKind.Renderer &&
                entry.AssociatedFrameInfos.Any(frame => frame.FrameId == frameId));
            if (candidate == null) return;
            var pid = candidate.ProcessInfo.ProcessId;
            DateTime born;
            TimeSpan cpu;
            using (var renderer = Process.GetProcessById(pid))
            {
                born = renderer.StartTime;
                cpu = renderer.TotalProcessorTime;
            }
            var elapsed = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(10));
            using var remaining = Process.GetProcessById(pid);
            var busy = (remaining.TotalProcessorTime - cpu).TotalSeconds / elapsed.Elapsed.TotalSeconds;
            if (busy < .8 || remaining.StartTime != born) return;
            var now = await environment.GetProcessExtendedInfosAsync();
            if (!now.Any(entry => entry.ProcessInfo.ProcessId == pid &&
                entry.ProcessInfo.Kind == CoreWebView2ProcessKind.Renderer && !entry.AssociatedFrameInfos.Any())) return;

            // Workers and extension contexts need not have an associated frame.
            // Report the suspect to diagnostics, leaving process lifetime to WebView2.
            Trace.TraceWarning("WebView2 renderer {0} used {1:P0} of a core after tab disposal with no frames left.", pid, busy);
        }
        catch (Exception error) when (Unavailable(error)) { }
    }

    private static bool Unavailable(Exception error) => error is InvalidOperationException or ArgumentException or
        Win32Exception or COMException or NotSupportedException or NotImplementedException or OperationCanceledException;
}
