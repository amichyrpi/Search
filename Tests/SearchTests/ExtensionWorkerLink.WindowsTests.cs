using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // MV3 runs on Chromium's native worker host. No manifest rewriting or
    // worker shim is necessary to round-trip non-exportable keys in IndexedDB.
    private static async Task ExerciseExtensionWorkers(App app, BrowserWindow window, CoreWebView2Profile profile,
        CancellationToken token)
    {
        Check(app.IsTest && !profile.IsInPrivateModeEnabled, "Worker fixtures require an isolated regular test profile.");
        var catalog = window.CurrentExtensions;
        var root = Directory.CreateDirectory(Path.Combine(app.DataPath, "workers-" + Guid.NewGuid().ToString("N")));
        foreach (var kind in new[] { "classic", "module" })
        {
            var package = root.CreateSubdirectory(kind);
            var source = package.CreateSubdirectory("source").FullName;
            var outside = root.CreateSubdirectory("outside").FullName;
            var worker = kind == "module" ? "import './dep.js';\n" : "importScripts('dep.js');\n";
            var settings = kind == "module" ? ",\"type\":\"module\"" : "";
            var manifest = $$"""
                {"manifest_version":3,"name":"Worker {{kind}}","version":"1",
                 "action":{"default_popup":"popup.html"},
                 "background":{"service_worker":"linked/worker.js"{{settings}}} }
                """;
            File.WriteAllText(Path.Combine(package.FullName, "manifest.json"), manifest);
            File.WriteAllText(Path.Combine(package.FullName, "popup.html"), "<!doctype html><body><script src='popup.js'></script>");
            File.WriteAllText(Path.Combine(package.FullName, "popup.js"), """
                chrome.runtime.sendMessage('test').then(
                  reply => document.body.textContent = reply,
                  error => document.body.textContent = 'Error ' + error.message);
                """);
            File.WriteAllText(Path.Combine(source, "dep.js"), $"self.workerKind = '{kind}';");
            worker += """
                chrome.runtime.onMessage.addListener((message, sender, respond) => {
                    if (message !== 'test' || sender.id !== chrome.runtime.id) return;
                    roundTrip().then(respond, error => respond('Error ' + error.message));
                    return true;
                });
                function result(request) {
                    return new Promise((resolve, reject) => {
                        request.onsuccess = () => resolve(request.result);
                        request.onerror = () => reject(request.error);
                    });
                }
                async function roundTrip() {
                    const open = indexedDB.open('fixture', 1);
                    open.onupgradeneeded = () => open.result.createObjectStore('keys');
                    const db = await result(open);
                    try {
                        const key = await crypto.subtle.generateKey({name:'AES-GCM',length:128}, false, ['encrypt']);
                        await result(db.transaction('keys','readwrite').objectStore('keys').put(key, 1));
                        const saved = await result(db.transaction('keys').objectStore('keys').get(1));
                        if (!(saved instanceof CryptoKey) || saved.extractable || saved.algorithm.name !== 'AES-GCM')
                            throw Error('The saved CryptoKey is missing.');
                        return self.workerKind + ':' + self.location.pathname;
                    } finally { db.close(); }
                }
                """;
            File.WriteAllText(Path.Combine(source, "worker.js"), worker);
            var bystander = Path.Combine(outside, "worker.js");
            File.WriteAllText(bystander, "untouched");
            var links = new List<string>();
            try
            {
                Link("linked", source);
                Link("external", outside);
                using var snapshot = new UnpackedExtension(package.FullName, Path.Combine(root.FullName, "staged"));
                snapshot.CheckReview();
                Check(snapshot.Copied && !UnpackedExtension.HasLinks(snapshot.Folder) &&
                    File.ReadAllText(Path.Combine(snapshot.Folder, "linked", "worker.js")) == worker &&
                    !Directory.Exists(Path.Combine(snapshot.Folder, "external")), "The approved local worker is a plain package copy.");
                var extension = await profile.AddBrowserExtensionAsync(snapshot.Folder).WaitAsync(token);
                var id = extension.Id;
                try
                {
                    app.RegisterExtension(catalog, extension, snapshot.Folder, package.FullName);
                    await window.ShowExtension(id, side: false).WaitAsync(token);
                    var core = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "Missing worker popup.");
                    var result = "";
                    for (int attempt = 0; attempt < 160; attempt++)
                    {
                        result = await core.ExecuteScriptAsync("document.body?.textContent || ''").WaitAsync(token);
                        if (result != "\"\"" && result != "null") break;
                        await Task.Delay(30, token);
                    }
                    Check(result == $"\"{kind}:/linked/worker.js\"", $"The {kind} worker did not load from the reviewed copy. Got {result}.");
                    Check(!core.Settings.IsWebMessageEnabled && !core.Settings.AreHostObjectsAllowed,
                        "Native worker communication requires no browser bridge.");
                    await Poll(() => window.OpenExtensionPopup is { WorkerReady: true } view ? view : null, token,
                        "WebView2 did not confirm the requested worker start in this package scope.");
                    window.RunShortcut(Key.Escape, ModifierKeys.None);
                }
                finally
                {
                    await extension.RemoveAsync();
                    catalog.ForgetExtension(id);
                    catalog.ExtensionFolders.Remove(id);
                    app.ExtensionsChanged(catalog);
                }
                Check(File.ReadAllText(Path.Combine(package.FullName, "manifest.json")) == manifest &&
                    File.ReadAllText(Path.Combine(source, "worker.js")) == worker && File.ReadAllText(bystander) == "untouched",
                    "Worker startup must leave both the development tree and excluded files intact.");
            }
            finally
            {
                foreach (var link in links)
                    if (!RemoveWorkerFixtureJunction(link))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            void Link(string name, string target)
            {
                var path = Path.Combine(package.FullName, name);
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/d /v:off /c mklink /J \"%WORKER_LINK%\" \"%WORKER_TARGET%\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = package.FullName
                };
                start.Environment["WORKER_LINK"] = path;
                start.Environment["WORKER_TARGET"] = target;
                using var command = Process.Start(start)!;
                command.WaitForExit();
                Check(command.ExitCode == 0, "Unable to make isolated worker fixture. " + command.StandardError.ReadToEnd());
                links.Add(path);
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool RemoveWorkerFixtureJunction(string path);
}
