namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseExtensionRulesAndPins(App app, BrowserWindow window, Workspace space,
        CancellationToken token)
    {
        var folder = Directory.CreateDirectory(Path.Combine(app.DataPath, "Pin witness")).FullName;
        File.WriteAllText(Path.Combine(folder, "manifest.json"), """
            {"manifest_version":3,"name":"Pin witness","version":"1",
             "action":{"default_popup":"popup.html"},"options_page":"options.html",
             "permissions":["declarativeNetRequest","declarativeNetRequestFeedback"],
             "host_permissions":["https://*.greasyfork.org/*","https://*.fbpurity.com/*","https://gitlab.com/*"]}
            """);
        File.WriteAllText(Path.Combine(folder, "popup.html"), "<!doctype html><body>Rules</body>");
        File.WriteAllText(Path.Combine(folder, "options.html"), "<!doctype html><title>P</title><body>Options</body>");
        var id = UnpackedExtension.PathId(folder);
        var status = "";
        var catalog = window.CurrentExtensions;
        var profile = await window.BrowserProfile().WaitAsync(token) ?? throw new InvalidOperationException("No profile.");
        Check(await window.InstallUnpacked(folder, () => true, _ => true, message => status = message).WaitAsync(token),
            "The reviewed rule fixture installs. " + status);
        try
        {
            await window.ShowExtension(id, side: false).WaitAsync(token);
            var core = await Poll(() => window.OpenExtensionPopup?.Control.CoreWebView2, token, "Missing rules popup.");
            await Poll(() => core.Source == "chrome-extension://" + id + "/popup.html" ? core : null, token,
                "The rules fixture loads in the reviewed extension origin.");
            // WebView2 uses Chromium's native rule matcher. No URL in this diagnostic is requested.
            await core.ExecuteScriptAsync("""
                window.outcome = "";
                (async () => {
                    const dnr = chrome.declarativeNetRequest;
                    if (!dnr) throw Error("declarativeNetRequest unavailable");
                    if (!dnr.testMatchOutcome) throw Error("testMatchOutcome unavailable");
                    const regexSubstitution = "https://www.tampermonkey.net/script_installation.php#url=\\0";
                    const rule = (id, regexFilter, requestDomains) => ({id, priority:3,
                      action: {type:"redirect", redirect: {regexSubstitution}},
                      condition: {regexFilter, requestDomains, resourceTypes:["main_frame"], requestMethods:["get"]}});
                    const rules = [
                      rule(1, "^https?://update.greasyfork\\.org/(?:[^/]+/)?scripts/([^/-]+).*/.*\\.user\\.js(?:$|\\?|\\#)",
                           ["greasyfork.org","update.greasyfork.org"]),
                      rule(2, "^https?://www\\.fbpurity\\.com/.*\\.user\\.js", ["fbpurity.com"]),
                      rule(3, "^(?:https?|ftp):\\/\\/gitlab\\.com\\/.*\\.user\\.js", ["gitlab.com"]),
                      rule(4, "^https?://greasyfork.org:8080/x", ["greasyfork.org"]),
                      rule(5, "^https?://greasyfork.org/x|https?://bank\\.example/", ["greasyfork.org"]),
                      rule(6, "^https?://greasyfork.org/(?:a|b)\\.user\\.js(?:$|\\?|\\#)", ["greasyfork.org"]),
                      rule(7, "^https?://greasyfork.org/?evil\\.com/", ["greasyfork.org"]),
                      rule(8, "^https?://greasyfork.org/*evil\\.com/", ["greasyfork.org"]),
                      rule(9, "^https?://notgreasyfork\\.org/.*\\.user\\.js", ["greasyfork.org"]),
                      rule(10, "^https?://example\\.com/.*\\.user\\.js", ["greasyfork.org"]),
                      {...rule(11, "\\.site\\.com\\/ads\\.js", ["site.com"]), action:{type:"block"}},
                      rule(12, "^https?://.*\\.greasyfork\\.org/wildcard", ["greasyfork.org"]),
                      rule(13, "^https?://greasyfork\\.org:[0-9]+/port", ["greasyfork.org"]),
                      rule(14, "^https?://greasyfork.?org/optional", ["greasyfork.org"])
                    ];
                    await dnr.updateSessionRules({addRules:rules});
                    const saved = await dnr.getSessionRules();
                    if (saved.length !== rules.length ||
                        saved.some(r => r.id !== 11 && r.action.redirect?.regexSubstitution !== regexSubstitution))
                      throw Error("Lost a rule or its substitution");
                    const install = "https://update.greasyfork.org/en/scripts/2-name/a.user.js?v=1";
                    for (const [url, id, type="main_frame", method="get"] of [
                      [install, 1], [install, 0, "sub_frame"], [install, 0, "main_frame", "post"],
                      [install.replace("update.", "updatex"), 0],
                      ["https://www.fbpurity.com/x.user.js", 2], ["https://gitlab.com/x.user.js", 3],
                      ["https://greasyfork.org:8080/x", 4], ["https://greasyfork.org/x", 5],
                      ["https://bank.example/", 0], ["https://greasyfork.org/a.user.js", 6],
                      ["https://greasyfork.orgevil.com/", 0], ["https://notgreasyfork.org/x.user.js", 0],
                      ["https://example.com/x.user.js", 0], ["https://cdn.site.com/ads.js", 11],
                      ["https://other.example/.site.com/ads.js", 0],
                      ["https://x.greasyfork.org/wildcard", 12], ["https://other.example/.greasyfork.org/wildcard", 0],
                      ["https://greasyfork.org:8082/port", 13], ["https://greasyforkxorg/optional", 0]
                    ]) {
                      const {matchedRules} = await dnr.testMatchOutcome({url, type, method});
                      if (matchedRules.length !== (id ? 1 : 0) || id && matchedRules[0].ruleId !== id)
                        throw Error(url + " " + type + " " + method + " matched " + JSON.stringify(matchedRules));
                    }
                    const start = performance.now();
                    const long = await dnr.isRegexSupported({regex:"^https://" + "a".repeat(4000) + "!"});
                    if (typeof long.isSupported !== "boolean" || performance.now() - start >= 1000)
                      throw Error("Slow validation of an unterminated host");
                    await dnr.updateSessionRules({removeRuleIds:rules.map(r => r.id)});
                    window.outcome = "ok";
                })().catch(e => window.outcome = String(e));
                """).WaitAsync(token);
            string result;
            do
            {
                await Task.Delay(20, token);
                result = await core.ExecuteScriptAsync("window.outcome").WaitAsync(token);
            } while (result == "\"\"");
            Check(result == "\"ok\"", "Native request domains and substitution should agree. " + result);
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await ExercisePinCross(window, space, id, token);
        }
        finally
        {
            window.RunShortcut(Key.Escape, ModifierKeys.None);
            await (await profile.GetBrowserExtensionsAsync()).Single(item => item.Id == id).RemoveAsync();
            catalog.ForgetExtension(id);
            catalog.ExtensionFolders.Remove(id);
        }
    }
}
