namespace Search.Windows;

internal static class RecorderScripts
{
    // Both scripts run in named CDP isolated worlds. Page globals and any
    // prototype overrides there are outside these worlds.
    private const string FieldPrivacy = """
        const editable = el => el && (el.isContentEditable || el.matches("input,textarea,select"));
        const sensitive = el => {
            if (!el || el.closest("[data-private],[data-sensitive]")) return true;
            if (el.matches('input[type="password"],input[type="hidden"],input[type="file"]')) return true;
            const hints = ["autocomplete", "name", "id", "aria-label", "placeholder"]
                .map(attr => el.getAttribute(attr) || "").join(" ").toLowerCase();
            return /passw|pass.?code|one.?time|otp|2fa|mfa|token|secret|credential|credit.?card|cc-|cvv|cvc|ssn|social.?security/.test(hints);
        };
        const valueField = el => editable(el) && !sensitive(el) &&
            (el.isContentEditable || el.matches("select,textarea,input:not([type]),input[type=text],input[type=search],input[type=email],input[type=tel],input[type=url],input[type=number]"));
        """;

    internal static string Capture(string bindingName, bool includeValues) => $$"""
        (() => {
            if (window !== window.top || !/^https?:$/.test(location.protocol)) return false;
            if (globalThis.searchRecorderStop) return true;
            const notify = globalThis["{{bindingName}}"];
            if (typeof notify !== "function") return false;
            const captureValues = {{(includeValues ? "true" : "false")}};
            {{FieldPrivacy}}
            const controller = new AbortController();
            const listen = (type, handler) =>
                window.addEventListener(type, handler, {capture: true, passive: true, signal: controller.signal});
            const send = step => notify(JSON.stringify(step));
            const round = n => Math.round(n * 100) / 100;
            const from = e => {
                const node = e.composedPath()[0];
                return node instanceof Element && node.getRootNode() === document ? node : null;
            };
            const selectors = el => {
                if (!el || el.getRootNode() !== document) return [];
                const parts = [];
                for (let node = el; node && parts.length < 24; node = node.parentElement) {
                    if (/^[A-Za-z][A-Za-z0-9_-]{0,79}$/.test(node.id)) {
                        const id = "#" + CSS.escape(node.id);
                        if (document.querySelectorAll(id).length === 1) {
                            parts.unshift(id);
                            break;
                        }
                    }
                    const position = node.parentElement ? Array.prototype.indexOf.call(node.parentElement.children, node) + 1 : 1;
                    parts.unshift(CSS.escape(node.localName) + ":nth-child(" + position + ")");
                }
                const path = parts.join(" > ");
                return path.length <= 512 && document.querySelector(path) === el ? [[path]] : [];
            };
            const pointer = (type, event, button) => {
                if (!event.isTrusted || event.clientX < 0 || event.clientY < 0 ||
                    event.clientX > innerWidth || event.clientY > innerHeight) return;
                const node = from(event);
                const target = node?.closest("a[href],button,input,textarea,select,label,summary,[role],[tabindex],[contenteditable]") || node;
                if (!target || sensitive(target) || (target.matches("label") && target.control && sensitive(target.control))) return;
                const path = selectors(target);
                if (!path.length) return;
                const rect = target.getBoundingClientRect();
                send({type, selectors: path, button, offsetX: round(event.clientX - rect.left), offsetY: round(event.clientY - rect.top)});
            };
            listen("click", e => { if (e.detail === 1 && e.button === 0) pointer("click", e, "primary"); });
            listen("dblclick", e => { if (e.button === 0) pointer("doubleClick", e, "primary"); });
            listen("auxclick", e => { if (e.button === 1) pointer("click", e, "auxiliary"); });
            listen("contextmenu", e => { if (e.button === 2) pointer("click", e, "secondary"); });
            const field = event => {
                let el = from(event);
                while (el?.isContentEditable && el.parentElement?.isContentEditable) el = el.parentElement;
                return el;
            };
            if (captureValues) {
                const excluded = new WeakSet();
                for (const kind of ["paste", "drop"]) listen(kind, e => {
                    const el = field(e);
                    if (e.isTrusted && el) excluded.add(el);
                });
                listen("input", e => {
                    if (!e.isTrusted) return;
                    const el = field(e);
                    if (!valueField(el) || excluded.has(el)) return;
                    if (!el.matches("select") &&
                        !(e.inputType === "insertText" || e.inputType === "insertCompositionText" ||
                          e.inputType === "insertLineBreak" || e.inputType === "insertParagraph" ||
                          /^deleteContent/.test(e.inputType))) {
                        excluded.add(el);
                        return;
                    }
                    const path = selectors(el);
                    const value = el.isContentEditable ? el.textContent : el.value;
                    if (path.length && typeof value === "string" && value.length <= 4096)
                        send({type: "change", selectors: path, value});
                });
            }
            const keys = new Set(["Enter", "Tab", "Escape", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight",
                "Home", "End", "PageUp", "PageDown", " "]);
            const scrollKeys = new Set(["ArrowUp", "ArrowDown", "Home", "End", "PageUp", "PageDown", " "]);
            let scrollInput = -Infinity;
            const keyboard = type => e => {
                const el = from(e);
                if (!e.isTrusted || !el || e.repeat || e.isComposing || e.ctrlKey || e.metaKey || e.altKey ||
                    e.shiftKey || !keys.has(e.key) || (editable(el) && (sensitive(el) || e.key === " "))) return;
                if (!editable(el) && scrollKeys.has(e.key) && type === "keyDown") scrollInput = performance.now();
                send({type, key: e.key});
            };
            listen("keydown", keyboard("keyDown"));
            listen("keyup", keyboard("keyUp"));
            listen("wheel", e => { if (e.isTrusted) scrollInput = performance.now(); });
            const timers = new Map();
            listen("scroll", e => {
                if (!e.isTrusted || performance.now() - scrollInput > 1200) return;
                const el = e.target instanceof Element && e.target !== document.scrollingElement ? e.target : null;
                if (!el && e.target !== document && e.target !== document.scrollingElement) return;
                clearTimeout(timers.get(el));
                if (!timers.has(el) && timers.size >= 16) return;
                timers.set(el, setTimeout(() => {
                    timers.delete(el);
                    const path = selectors(el);
                    if (!el || path.length) send({type: "scroll", selectors: path,
                        x: round(el ? el.scrollLeft : scrollX), y: round(el ? el.scrollTop : scrollY)});
                }, 180));
            });
            globalThis.searchRecorderStop = () => {
                controller.abort();
                for (const timer of timers.values()) clearTimeout(timer);
                delete globalThis.searchRecorderStop;
            };
            listen("pagehide", globalThis.searchRecorderStop);
            return true;
        })()
        """;

    internal const string Replay = """
        function(step) {
            if (window !== window.top || !/^https?:$/.test(location.protocol)) return "unavailable";
        """ + FieldPrivacy + """
            const normalize = s => String(s || "").replace(/\s+/g, " ").trim();
            const role = el => el.getAttribute("role") || ({
                a: "link", button: "button", summary: "button", input: "textbox", textarea: "textbox",
                select: "combobox", img: "img", h1: "heading", h2: "heading", h3: "heading"
            }[el.localName] || "");
            const name = el => {
                const ids = (el.getAttribute("aria-labelledby") || "").split(/\s+/).filter(Boolean);
                const labelled = ids.map(id => document.getElementById(id)?.textContent || "").join(" ");
                const labels = el.labels ? Array.from(el.labels, label => label.textContent).join(" ") : "";
                return normalize(labelled || el.getAttribute("aria-label") || labels || el.getAttribute("alt") ||
                    el.getAttribute("title") || el.getAttribute("placeholder") || el.textContent);
            };
            const resolve = selector => {
                try {
                    if (selector.startsWith("xpath/"))
                        return document.evaluate(selector.slice(6), document, null, XPathResult.FIRST_ORDERED_NODE_TYPE).singleNodeValue;
                    if (selector.startsWith("aria/") || selector.startsWith("text/")) {
                        const aria = selector.startsWith("aria/");
                        const match = /^(.*?)(?:\[role="([^"]*)"\])?$/.exec(selector.slice(5));
                        if (!match) return null;
                        const nodes = document.createTreeWalker(document.body || document.documentElement, NodeFilter.SHOW_ELEMENT);
                        for (let i = 0, el; i < 5000 && (el = nodes.nextNode()); i++) {
                            if (aria && (!match[2] || role(el) === match[2]) && name(el) === match[1]) return el;
                            if (!aria && normalize(el.textContent) === selector.slice(5) &&
                                !Array.from(el.children).some(child => normalize(child.textContent) === selector.slice(5))) return el;
                        }
                        return null;
                    }
                    return document.querySelector(selector.startsWith("pierce/") ? selector.slice(7) : selector);
                } catch { return null; }
            };
            const find = () => {
                for (const parts of step.selectors || []) {
                    const el = parts.length === 1 && resolve(parts[0]);
                    if (el instanceof Element) return el;
                }
                return null;
            };
            const destination = (url, target) => {
                try {
                    const browsing = (target || document.querySelector("base[target]")?.target || "_self").toLowerCase();
                    return ["_self", "_top", "_parent"].includes(browsing) &&
                        /^https?:$/.test(new URL(url, document.baseURI).protocol);
                } catch { return false; }
            };
            const maySubmit = (form, button) => {
                if (!form) return true;
                return destination(button?.hasAttribute("formaction") ? button.formAction : form.action,
                    button?.hasAttribute("formtarget") ? button.formTarget : form.target);
            };
            const click = (el, type, button, count) => {
                const rect = el.getBoundingClientRect();
                return el.dispatchEvent(new MouseEvent(type, {bubbles: true, cancelable: true, composed: true,
                    view: window, button, detail: count, buttons: type === "mousedown" ? [1, 4, 2][button] : 0,
                    clientX: rect.left + (step.offsetX ?? rect.width / 2),
                    clientY: rect.top + (step.offsetY ?? rect.height / 2)}));
            };
            if (step.type === "keyDown" || step.type === "keyUp") {
                const el = document.activeElement || document.body;
                if (!el || (editable(el) && sensitive(el))) return "blocked";
                const type = step.type === "keyDown" ? "keydown" : "keyup";
                const submit = type === "keydown" && step.key === "Enter" &&
                    el.matches("input") && valueField(el) && el.form;
                const button = submit && Array.from(el.form.elements)
                    .find(item => item.matches('button[type="submit"],button:not([type]),input[type="submit"]') && !item.disabled);
                if (submit && !maySubmit(el.form, button)) return "blocked";
                const accepted = el.dispatchEvent(new KeyboardEvent(type, {key: step.key, bubbles: true, cancelable: true, composed: true}));
                if (accepted && submit) button ? el.form.requestSubmit(button) : el.form.requestSubmit();
                return "ok";
            }
            if (step.type === "scroll" && !step.selectors?.length) {
                window.scrollTo({left: step.x, top: step.y, behavior: "instant"});
                return "ok";
            }
            const el = find();
            if (!el) return "missing";
            switch (step.type) {
            case "click":
            case "doubleClick": {
                if (el.matches(":disabled") || sensitive(el) ||
                    (el.matches("label") && el.control && sensitive(el.control))) return "blocked";
                const anchor = el.closest("a[href],area[href]");
                const submit = el.closest('button:not([type]),button[type="submit"],input[type="submit"],input[type="image"]');
                if ((anchor && (anchor.hasAttribute("download") || !destination(anchor.href, anchor.target))) ||
                    (submit && !maySubmit(submit.form, submit))) return "blocked";
                const button = step.button === "auxiliary" ? 1 : step.button === "secondary" ? 2 : 0;
                el.scrollIntoView({block: "center", inline: "center", behavior: "instant"});
                if (button === 2) { click(el, "contextmenu", button, 1); return "ok"; }
                const count = step.type === "doubleClick" ? 2 : 1;
                for (let i = 1; i <= count; i++) {
                    if (click(el, "mousedown", button, i) && i === 1) el.focus?.({preventScroll: true});
                    click(el, "mouseup", button, i);
                    click(el, button ? "auxclick" : "click", button, i);
                }
                if (count === 2) click(el, "dblclick", button, 2);
                return "ok";
            }
            case "change":
                if (!valueField(el) || el.matches(":disabled,[readonly]")) return "blocked";
                el.focus({preventScroll: true});
                if (el.isContentEditable) el.textContent = step.value;
                else el.value = step.value;
                if ((el.isContentEditable ? el.textContent : el.value) !== step.value) return "blocked";
                el.dispatchEvent(new Event("input", {bubbles: true, composed: true}));
                el.dispatchEvent(new Event("change", {bubbles: true}));
                return "ok";
            case "scroll":
                el.scrollTo({left: step.x, top: step.y, behavior: "instant"});
                return "ok";
            case "waitForElement":
                return "ok";
            default:
                return "unavailable";
            }
        }
        """;
}
