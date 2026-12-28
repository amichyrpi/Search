using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static async Task ExerciseLiveRate(TabPage page, CancellationToken token)
    {
        var core = page.Core!;
        Check(new Uri(core.Source).IsLoopback, "Live rate tests require the local player fixture.");
        using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}").WaitAsync(token));
        var frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        using var world = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
            JsonSerializer.Serialize(new { frameId, worldName = "Search.TestLiveRate" })).WaitAsync(token));
        var contextId = world.RootElement.GetProperty("executionContextId").GetInt32();

        // A separate world has the native accessor and sees the same media element.
        // The child's first inline script runs before its DOM is ready.
        await page.Execute("""
            (() => {
              const fixture = document.createElement('div');
              fixture.id = 'rate-fixture';
              fixture.hidden = true;
              fixture.innerHTML = '<video id="live"></video><video id="ordinary"></video>';
              const frame = document.createElement('iframe');
              frame.srcdoc = '<video></video><script>const v = document.querySelector("video");' +
                'v.playbackRate = 0.96; v.playbackRate = 1; window.firstRate = v.playbackRate;<\/script>';
              fixture.append(frame);
              document.body.append(fixture);
            })()
            """);
        try
        {
            await WaitForDocumentCheck(page, "document.querySelector('#rate-fixture iframe').contentWindow.firstRate === 1",
                "The first script in a child frame reads its requested speed.", token);
            await Native("""
                globalThis.live = document.getElementById('live');
                globalThis.ordinary = document.getElementById('ordinary');
                const childVideo = document.querySelector('#rate-fixture iframe').contentDocument.querySelector('video');
                childVideo.playbackRate === 1.0001 && live.playbackRate === 1
                """, "Document-start rate adjustment reaches embedded players independently.");
            Check(await page.Execute("""
                (() => {
                  const d = Object.getOwnPropertyDescriptor(HTMLMediaElement.prototype, 'playbackRate');
                  let refused = false;
                  try { d.get.call({}); } catch (e) { refused = e instanceof TypeError; }
                  const v = document.getElementById('live');
                  const other = document.getElementById('ordinary');
                  v.playbackRate = 1;
                  other.playbackRate = 1.5;
                  other.playbackRate = 1;
                  return d.enumerable && d.configurable && d.get.name === 'get playbackRate' &&
                    d.set.name === 'set playbackRate' && refused && v.playbackRate === 1;
                })()
                """) == "true", "The page retains the playbackRate descriptor and receiver checks.");
            await Native("live.playbackRate === 1 && ordinary.playbackRate === 1",
                "Ordinary menu speeds leave the native 1x rate alone.");
            await page.Execute("document.getElementById('live').playbackRate = 1.04");
            await Native("live.playbackRate === 1.04", "The requested catch-up rate is used directly.");
            Check(await page.Execute("""
                (() => {
                  const v = document.getElementById('live');
                  v.playbackRate = 1;
                  try { v.playbackRate = NaN; } catch (e) { return e instanceof TypeError && v.playbackRate === 1; }
                  return false;
                })()
                """) == "true", "A rejected speed preserves the page-visible value.");
            await Native("live.playbackRate === 1.0001 && ordinary.playbackRate === 1 && (live.playbackRate = 1.5) === 1.5",
                "Returning to 1x adjusts only the nudged player.");
            Check(await page.Execute("document.getElementById('live').playbackRate === 1.5") == "true",
                "An external rate change takes precedence over the player's previous request.");

            // Test the hostname rule without navigating to a service or making a media request.
            Check(await page.Execute("""
                (() => {
                  function released(hostname) {
                    const location = { hostname };
                    class HTMLMediaElement {
                      get playbackRate() { return this.real; }
                      set playbackRate(value) { this.real = value; }
                    }
                """ + "\n" + LiveRate.Script + "\n" + """
                    const v = new HTMLMediaElement();
                    v.playbackRate = 2;
                    v.playbackRate = 1;
                    return v.playbackRate === 1 && v.real;
                  }
                  return ['youtube.com','www.youtube.com','www.youtube-nocookie.com'].every(h => released(h) === 1.0001)
                    && ['notyoutube.com','youtube.com.example','localhost'].every(h => released(h) === 1);
                })()
                """) == "true", "Only the intended YouTube hosts adjust the release of a 2x hold.");
        }
        finally { await page.Execute("document.getElementById('rate-fixture')?.remove()"); }

        async Task Native(string expression, string message)
        {
            using var result = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                JsonSerializer.Serialize(new { expression, contextId, returnByValue = true })).WaitAsync(token));
            Check(result.RootElement.GetProperty("result").TryGetProperty("value", out var value) &&
                value.ValueKind == JsonValueKind.True, message);
        }
    }
}
