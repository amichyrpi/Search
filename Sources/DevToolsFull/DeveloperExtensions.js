function installInspector(config) {
    "use strict";
    if (location.protocol !== "chrome-extension:" || location.hostname !== config.id ||
        globalThis.chrome?.runtime?.id !== config.id) return;
    if (window !== top) {
        try {
            if (top.location.href === config.address && top.chrome.devtools)
                Object.defineProperty(chrome, "devtools", { value: top.chrome.devtools, configurable: true });
        } catch { }
        return;
    }
    if (location.href !== config.address) return;
    const pending = new Map(), frames = new Map();
    let next = 0, selected = -1;
    const event = (changed) => {
        const listeners = new Set();
        return {
            addListener(f) {
                if (typeof f !== "function") throw new TypeError("Expected a listener");
                if (!listeners.size) changed?.(true);
                listeners.add(f);
            },
            removeListener(f) {
                if (listeners.delete(f) && !listeners.size) changed?.(false);
            },
            hasListener: f => listeners.has(f),
            hasListeners: () => listeners.size > 0,
            fire(...args) {
                for (const f of [...listeners]) {
                    try { f(...args); } catch (e) { console.error(e); }
                }
            }
        };
    };
    const ask = (method, data) => new Promise((resolve, reject) => {
        if (pending.size >= 16) return reject(new Error("Too many pending requests"));
        const request = ++next;
        const timer = setTimeout(() => {
            pending.delete(request);
            reject(new Error("No response from the inspector"));
        }, 12000);
        pending.set(request, result => {
            clearTimeout(timer);
            if (result.error) reject(new Error(result.error)); else resolve(result);
        });
        chrome.webview.postMessage({ request, method, ...data });
    });
    function update() {
        for (const [index, panel] of frames) {
            const show = selected === index;
            if (show && !panel.frame) {
                const frame = panel.frame = document.createElement("iframe");
                frame.style.cssText = "position:fixed;inset:0;width:100%;height:100%;border:none;z-index:2147483647;background:Canvas";
                frame.addEventListener("load", () => { panel.loaded = true; update(); });
                frame.src = panel.url;
                document.documentElement.append(frame);
            }
            if (!panel.frame) continue;
            panel.frame.style.display = show ? "block" : "none";
            if (!panel.loaded || panel.shown === show) continue;
            panel.shown = show;
            if (show) panel.api.onShown.fire(panel.frame.contentWindow);
            else panel.api.onHidden.fire();
        }
    }
    chrome.webview.addEventListener("message", ({ data }) => {
        if (typeof data.navigated === "string") {
            network.onNavigated.fire(data.navigated);
        } else if (data.selection === "sources" || data.selection === "elements") {
            panels[data.selection].onSelectionChanged.fire();
        } else if (Array.isArray(data.finished)) {
            for (const entry of data.finished) network.onRequestFinished.fire(entry);
        } else if (Number.isInteger(data.show)) {
            selected = data.show;
            update();
        } else {
            const deliver = pending.get(data.request);
            pending.delete(data.request);
            deliver?.(data);
        }
    });
    const network = {
        onNavigated: event(),
        onRequestFinished: event(enabled => ask("listen", {enabled}).catch(e => console.error(e))),
        getHAR(callback) {
            const promise = ask("har").then(({log}) => log);
            if (typeof callback !== "function") return promise;
            promise.then(callback, () => callback({entries: []}));
        }
    };
    const panels = {
        themeName: config.theme,
        elements: { onSelectionChanged: event() },
        sources: { onSelectionChanged: event() },
        openResource(url, lineNumber, columnNumber, callback) {
            if (typeof columnNumber === "function") { callback = columnNumber; columnNumber = 0; }
            const promise = ask("openResource", { url: String(url), line: lineNumber ?? 0, column: columnNumber ?? 0 })
                .then(() => undefined);
            if (typeof callback !== "function") return promise;
            promise.then(() => callback({}), error => callback({ isError: true, description: error.message }));
        },
        create(title, icon, path, callback) {
            const promise = ask("create", { title: String(title), icon: String(icon || ""), path: String(path) }).then(({ index, url }) => {
                const api = { onShown: event(), onHidden: event(), onSearch: event(),
                    show: () => ask("show", { index }) };
                frames.set(index, { api, url, shown: false });
                update();
                return api;
            });
            if (typeof callback !== "function") return promise;
            promise.then(callback, () => callback(undefined));
        }
    };
    const inspectedWindow = {
        tabId: config.tabId,
        getResources(callback) {
            const promise = ask("resources").then(({ urls }) => urls.map(url => ({
                url,
                getContent(done) {
                    const content = ask("content", {url}).then(({content, encoding}) => [content, encoding]);
                    if (typeof done !== "function") return content;
                    content.then(result => done(...result), () => done("", ""));
                }
            })));
            if (typeof callback !== "function") return promise;
            promise.then(callback, () => callback([]));
        },
        eval(expression, options, callback) {
            if (typeof options === "function") { callback = options; options = {}; }
            const promise = (async () => {
                try {
                    if (options && (options.useContentScriptContext || Object.keys(options).some(k => k !== "useContentScriptContext")))
                        throw new Error("Only the main page context is available");
                    const {json} = await ask("eval", { expression: String(expression) });
                    return [JSON.parse(json), undefined];
                } catch (e) {
                    return [undefined, { isError: true, code: "E_FAILED", description: e.message, details: [] }];
                }
            })();
            if (typeof callback !== "function") return promise.then(([value, error]) => {
                if (error) throw new Error(error.description);
                return value;
            });
            promise.then(result => callback(...result));
        },
        reload(options) {
            if (options && Object.keys(options).some(k => k !== "ignoreCache"))
                return Promise.reject(new Error("Only ignoreCache is supported for reload"));
            return ask("reload", { ignoreCache: !!options?.ignoreCache });
        }
    };
    Object.defineProperty(chrome, "devtools", { value: { panels, inspectedWindow, network }, configurable: true });
}
