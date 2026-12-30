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

    internal static void CheckMemory()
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

    // Closing a group retires many frames on the same dispatcher turn. One
    // in-flight snapshot covers the whole browser, including all its profiles.
    private static readonly Dictionary<uint, HashSet<uint>> retiring = [];

    internal static void Watch(CoreWebView2 core)
    {
        try
        {
            var id = core.FrameId;
            if (id == 0 || !Uri.TryCreate(core.Source, UriKind.Absolute, out var source) ||
                source.Scheme is not ("http" or "https")) return;
            var browser = core.BrowserProcessId;
            if (retiring.TryGetValue(browser, out var frames))
            {
                frames.Add(id);
                return;
            }
            var environment = core.Environment;
            frames = [id];
            retiring.Add(browser, frames);
            _ = FindRenderers(environment, browser, frames);
        }
        catch (Exception error) when (Unavailable(error)) { }
    }

    // Request the snapshot before the first controller is dropped. Missing
    // associations (including races with destruction) are inconclusive.
    private static async Task FindRenderers(CoreWebView2Environment environment, uint browser, HashSet<uint> frames)
    {
        try
        {
            var before = await environment.GetProcessExtendedInfosAsync().WaitAsync(TimeSpan.FromSeconds(4));
            foreach (var entry in before)
            {
                if (entry.ProcessInfo.Kind != CoreWebView2ProcessKind.Renderer) continue;
                var matched = false;
                foreach (var frame in entry.AssociatedFrameInfos) matched |= frames.Remove(frame.FrameId);
                if (matched) _ = CheckRenderer(environment, entry.ProcessInfo.ProcessId);
                if (frames.Count == 0) break;
            }
        }
        catch (Exception error) when (Unavailable(error) || error is TimeoutException) { }
        finally { retiring.Remove(browser); }
    }

    private static async Task CheckRenderer(CoreWebView2Environment environment, int pid)
    {
        try
        {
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
