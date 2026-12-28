// On demand only. Keep the nodes in the inspector's object group so selecting a
// result can reveal the original element even if the page reorders its siblings.
(() => {
    const elements = [], labels = [], fills = new Map(), fonts = new Map();
    const unused = new Map(), media = new Map(), contrast = new Map();
    const summary = { Elements: 0, "External stylesheets": 0, "Inline style elements": 0,
        "Unreadable style sheets": 0, "Style rules": 0, "Media queries": 0 };
    Object.assign(summary, { "Type selectors": 0, "ID selectors": 0, "Class selectors": 0,
        "Universal selectors": 0, "Attribute selectors": 0, "Non-simple selectors": 0 });

    // Count each selector by its rightmost compound. A comma in :is() or a
    // quoted attribute value stays inside the same selector.
    function countSelectors(text) {
        let part = "", last = "", count = 0, depth = 0, quote = "", escaped = false;
        for (const ch of text + ",") {
            if (escaped) { escaped = false; continue; }
            if (ch === "\\") { escaped = true; continue; }
            if (quote) { if (ch === quote) quote = ""; continue; }
            if (ch === "'" || ch === '"') { quote = ch; continue; }
            if (ch === "(" || ch === "[") {
                if (!depth) part += ch;
                depth++;
                continue;
            }
            if (ch === ")" || ch === "]") { depth = Math.max(0, depth - 1); continue; }
            if (depth) continue;
            if (!/[\s>,+~]/.test(ch)) { part += ch; continue; }
            if (part) { last = part; count++; part = ""; }
            if (ch !== "," || !last) continue;
            if (/^(?:\p{L}|[-_])|\|\p{L}/u.test(last)) summary["Type selectors"]++;
            if (last.includes("#")) summary["ID selectors"]++;
            if (last.includes(".")) summary["Class selectors"]++;
            if (last.includes("*")) summary["Universal selectors"]++;
            if (last.includes("[")) summary["Attribute selectors"]++;
            if (count > 1) summary["Non-simple selectors"]++;
            count = 0;
            last = "";
        }
    }
    const seen = new Set(), colors = new Map();
    function add(group, title, index, swatch, rank) {
        if (!group.has(title)) group.set(title, { title, nodes: [], swatch, rank });
        const item = group.get(title);
        if (index == null) item.count = (item.count || 0) + 1;
        else if (item.nodes.at(-1) !== index) item.nodes.push(index);
    }
    function readSheet(sheet, depth = 0) {
        if (!sheet || seen.has(sheet) || depth > 20) return;
        seen.add(sheet);
        if (!depth) summary[sheet.href ? "External stylesheets" : "Inline style elements"]++;
        try { readRules(sheet.cssRules, depth); }
        catch { summary["Unreadable style sheets"]++; }
    }
    function readRules(rules, depth) {
        if (depth > 20) return;
        for (const rule of rules) {
            if (rule instanceof CSSImportRule) readSheet(rule.styleSheet, depth + 1);
            if (rule instanceof CSSStyleRule) {
                if (++summary["Style rules"] <= 60000) countSelectors(rule.selectorText.slice(0, 400));
                else summary["Style rules sampled"] = 60000;
            }
            if (rule instanceof CSSMediaRule) {
                add(media, rule.conditionText.slice(0, 300));
                summary["Media queries"]++;
            }
            if (rule.cssRules) readRules(rule.cssRules, depth + 1);
        }
    }
    function sheets(root) {
        for (const sheet of root.styleSheets) readSheet(sheet);
        for (const sheet of root.adoptedStyleSheets || []) readSheet(sheet);
    }
    // Chromium serializes sRGB computed colours as rgb or rgba. Keep wider
    // gamuts by name without guessing their contrast in an sRGB space.
    function rgb(value) {
        if (!colors.has(value)) {
            const m = /^rgba?\((\d+), (\d+), (\d+)(?:, ([\d.]+))?\)$/.exec(value);
            colors.set(value, m ? [+m[1], +m[2], +m[3], +(m[4] ?? 1)] : null);
        }
        return colors.get(value);
    }
    const hex = color => "#" + color.map((v, i) => Math.round(i === 3 ? v * 255 : v)
        .toString(16).padStart(2, "0")).join("").slice(0, color[3] === 1 ? 6 : 8);
    const over = (color, base) => !color ? null : color[3] === 1 ? color : !base ? null :
        [0, 1, 2].map(i => color[i] * color[3] + base[i] * (1 - color[3])).concat(1);
    function luminance(c) {
        const linear = c.slice(0,3).map(v => v / 255).map(v => v <= .04045 ? v / 12.92 : ((v + .055) / 1.055) ** 2.4);
        return linear[0] * .2126 + linear[1] * .7152 + linear[2] * .0722;
    }
    function color(kind, value, index) {
        if (!value || value === "none" || value.startsWith("url(")) return;
        const parsed = rgb(value);
        if (parsed?.[3] === 0) return;
        const name = parsed ? hex(parsed) : value.slice(0, 120);
        add(fills, kind + "   " + name, index, parsed ? name : undefined);
    }
    function checkText(s, bg, i) {
        add(fonts, s.fontFamily.slice(0, 300) + "   " + s.fontSize + " / " + s.lineHeight + "   " + s.fontWeight, i);
        const fg = rgb(s.color);
        if (!bg || !fg || !fg[3]) return;
        const a = luminance(over(fg, bg)), b = luminance(bg);
        const ratio = (Math.max(a, b) + .05) / (Math.min(a, b) + .05);
        const size = parseFloat(s.fontSize);
        const threshold = size >= 24 || (size >= 18.66 && +s.fontWeight >= 700) ? 3 : 4.5;
        if (ratio < threshold) add(contrast, hex(fg) + " on " + hex(bg) + "   " +
            (Math.floor(ratio * 100) / 100).toFixed(2) + " < " + threshold, i, hex(fg), ratio);
    }
    function checkUnused(node, s, i) {
        function check(prop, reason) {
            const value = s.getPropertyValue(prop);
            if (!value || value === "auto" || value === "baseline" ||
                (prop.startsWith("margin") && parseFloat(value) === 0)) return;
            add(unused, prop + ": " + value.slice(0, 80) + "   ·   " + reason, i);
        }
        if (s.position === "static")
            for (const side of ["left","right","top","bottom"]) check(side, "Static positioning");
        if (s.display === "inline" && !/^(img|iframe|video|audio|canvas|svg|input|select|textarea|button|object|embed|meter|progress)$/.test(node.localName)
            && !(node instanceof SVGElement)) {
            check("width", "Inline element");
            check("height", "Inline element");
        }
        if (/^(block|grid|flex|flow-root|list-item)$/.test(s.display)) check("vertical-align", "Block-level element");
        if (s.display === "table-cell")
            for (const side of ["left","right","top","bottom"]) check("margin-" + side, "Table cell");
    }
    sheets(document);
    const stack = [[document.documentElement, [255,255,255,1]]];
    while (stack.length) {
        const [node, inherited] = stack.pop();
        if (!node) continue;
        summary.Elements++;
        let bg = null;
        if (elements.length < 25000) {
            const i = elements.length;
            elements.push(node);
            labels.push((node.localName + (node.id ? "#" + node.id : "") +
                [...node.classList].slice(0,3).map(c => "." + c).join("")).slice(0,160));
            const s = getComputedStyle(node);
            bg = s.backgroundImage === "none" ? over(rgb(s.backgroundColor), inherited) : null;
            checkUnused(node, s, i);
            if (s.display !== "none" && s.visibility !== "hidden" && node.getClientRects().length) {
                color("Background", s.backgroundColor, i);
                const svg = node instanceof SVGGraphicsElement && node.localName !== "svg";
                if (svg) color("Fill", s.fill, i);
                if (Array.prototype.some.call(node.childNodes, child => child.nodeType === 3 && child.data.trim())) {
                    color("Text", s.color, i);
                    if (!svg) checkText(s, bg, i);
                }
                for (const side of ["Top","Bottom","Left","Right"])
                    if (parseFloat(s["border" + side + "Width"]) > 0) color("Border", s["border" + side + "Color"], i);
            }
            if (node.shadowRoot) sheets(node.shadowRoot);
        }
        for (const root of [node.shadowRoot, node])
            for (let child = root?.lastElementChild; child; child = child.previousElementSibling) stack.push([child, bg]);
    }
    if (summary.Elements > elements.length) summary["Elements sampled"] = elements.length;
    const sorted = group => Array.from(group.values()).sort((a,b) => a.rank - b.rank ||
        (b.count ?? b.nodes.length) - (a.count ?? a.nodes.length));
    return { elements, data: { labels, groups: [
        Object.entries(summary).map(([title,count]) => ({title,count,nodes:[]})),
        sorted(fills), sorted(fonts), sorted(unused), sorted(media), sorted(contrast)
    ] } };
})()
