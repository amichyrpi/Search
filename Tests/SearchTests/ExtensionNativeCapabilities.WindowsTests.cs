using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Search.Windows;

internal static partial class SmokeTest
{
    private static void WriteExtensionNetworkCases(string folder, string origin)
    {
        void Write(string file, string text) => File.WriteAllText(Path.Combine(folder, file), text);
        Write("offscreen.html", "<!doctype html><title>DOM parser</title>");
        Write("public.js", "document.documentElement.dataset.publicScript='yes'");
        Write("private.js", "document.documentElement.dataset.privateScript='yes'");
        Write("exposed.txt", "exposed");
        Write("rules.json", JsonSerializer.Serialize(new object[]
        {
            new { id = 1, action = new { type = "modifyHeaders",
                    requestHeaders = new[] { new { header = "X-Fixture-Rule", operation = "set", value = "active" } } },
                condition = new { urlFilter = "|" + origin + "/header|", resourceTypes = new[] { "xmlhttprequest" } } },
            new { id = 2, action = new { type = "redirect", redirect = new { regexSubstitution = origin + @"/redirected/\2" } },
                condition = new { regexFilter = "^" + origin.Replace(".", @"\.") + "/(entry|next)/(?:alt/)?([a-z]+)$",
                    resourceTypes = new[] { "xmlhttprequest" } } },
            new { id = 3, action = new { type = "redirect", redirect = new { extensionPath = "/exposed.txt" } },
                condition = new { urlFilter = "|" + origin + "/public-redirect|", resourceTypes = new[] { "xmlhttprequest" } } }
        }));
        Write("mark.js", """
            const data = document.documentElement.dataset;
            data.fixture = 'applied';
            data.runs = String(Number(data.runs || 0) + 1);
            if (location.protocol === 'http:') (async () => {
                const load = path => new Promise(resolve => {
                    const el = document.createElement('script');
                    el.onload = () => resolve(true);
                    el.onerror = () => resolve(false);
                    el.src = chrome.runtime.getURL(path);
                    document.head.appendChild(el);
                });
                const get = async path => {
                    try { return await (await fetch(path,{credentials:'omit'})).text(); }
                    catch { return 'refused'; }
                };
                data.networkCases = JSON.stringify({ public:await load('public.js'), private:await load('private.js'),
                    header:await get('/header'), group:await get('/entry/alt/sample'), exposed:await get('/public-redirect') });
            })();
            """);
        Write("worker.js", $$"""
            chrome.runtime.onMessage.addListener((message,sender,reply) => {
                if (sender.id !== chrome.runtime.id || message !== 'socket') return false;
                const socket = new WebSocket('{{origin.Replace("http:", "ws:")}}/socket');
                socket.binaryType = 'arraybuffer';
                let text = false;
                socket.onopen = () => {socket.send('fixture'); socket.send(new Uint8Array([1,2]));};
                socket.onmessage = ({data}) => {
                    if (data === 'fixture') text = true;
                    if (data instanceof ArrayBuffer) {reply(text && String(new Uint8Array(data)) === '1,2'); socket.close();}
                };
                socket.onerror = () => reply(false);
                return true;
            });
            """);
    }

    private static string ExtensionApiCases(string origin, string route) => $$$"""
        async function probe(op) {try {return await op();} catch {return 'unavailable';}}
        const r = {};
        r.socket = await probe(() => chrome.runtime.sendMessage('socket'));
        r.identity = await probe(() => chrome.identity.getRedirectURL('done') === 'https://' + chrome.runtime.id + '.chromiumapp.org/done');
        r.optional = await probe(async () => {
            for (const p of ['clipboardRead','clipboardWrite','history'])
                if (await chrome.permissions.contains({permissions:[p]})) return false;
            return await chrome.permissions.contains({permissions:['scripting']});
        });
        r.removal = await probe(async () => {
            const all = {origins:['<all_urls>']};
            const named = {origins:['http://127.0.0.1/*']};
            const before = await chrome.permissions.getAll();
            const removed = await probe(() => chrome.permissions.remove(all));
            const after = await chrome.permissions.getAll();
            return {before:before.origins,removed,after:after.origins,named:await chrome.permissions.contains(named)};
        });
        r.offscreen = await probe(async () => {
            const options = {url:'offscreen.html',reasons:['DOM_PARSER'],justification:'Test document lifecycle'};
            await chrome.offscreen.createDocument(options);
            try {
                let duplicate = false;
                try {await chrome.offscreen.createDocument(options); duplicate = true;} catch {}
                return !duplicate;
            } finally {await chrome.offscreen.closeDocument();}
        });
        r.devtoolsHidden = !chrome.devtools;
        r.capture = typeof navigator.mediaDevices?.getDisplayMedia === 'function';
        const listener = () => {};
        const listen = (event,...args) => {
            event.addListener(listener,...args);
            const active = event.hasListener(listener);
            event.removeListener(listener);
            return active && !event.hasListener(listener);
        };
        r.group = await probe(() => listen(chrome.tabGroups.onUpdated));
        r.idle = await probe(() => listen(chrome.idle.onStateChanged));
        r.auth = await probe(() => listen(chrome.webRequest.onAuthRequired,{urls:['http://127.0.0.1/{{{route.TrimStart('/')}}}']}));
        r.tab = await probe(async () => {
            const tab = (await chrome.tabs.query({})).find(t => t.url === '{{{origin + route}}}');
            const read = await chrome.tabs.get(tab.id);
            r.groupQuery = await probe(async () => {
                const match = group => group.windowId === read.windowId;
                const options = {windowId:read.windowId};
                const groups = await chrome.tabGroups.query(options);
                const callback = await new Promise(resolve => chrome.tabGroups.query(options, resolve));
                return {count:groups.length,consistent:groups.every(match) && callback.every(match)};
            });
            return read.windowId === tab.windowId && read.id === tab.id;
        });
        r.commands = await probe(async () => (await chrome.commands.getAll()).some(c=>c.name === 'fixture'));
        return r;
        """;

    private static async Task EchoWorkerSocket(NetworkStream stream, string key, CancellationToken token)
    {
        // RFC 6455 handshake for the disposable loopback test only.
        var accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(
            Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n" +
            $"Connection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), token);
        using var socket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(10));
        var data = new byte[128];
        for (var index = 0; index < 2; index++)
        {
            var frame = await socket.ReceiveAsync(data.AsMemory(), token);
            if (!frame.EndOfMessage || frame.MessageType == WebSocketMessageType.Close) return;
            await socket.SendAsync(data.AsMemory(0, frame.Count), frame.MessageType, true, token);
        }
    }
}
