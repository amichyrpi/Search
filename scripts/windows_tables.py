"""Generate typed Windows tables from Swift literal declarations in the pinned release."""

import argparse
import json

from swift_to_csharp import children, text, csharp_string, swift_escapes
from swift_transpile import read_blobs, swift_files
from windows_parity import BASELINE, ROOT
from windows_regressions import PARSER


def declarations(node):
    if node.type == "property_declaration":
        binding = node.child_by_field_name("name")
        value = node.child_by_field_name("value")
        if binding and value and value.type in {"array_literal", "dictionary_literal"}:
            yield text(binding), value
    for child in children(node):
        yield from declarations(child)


def literal(node):
    if node.has_error:
        raise ValueError(f"Invalid source at {node.start_point}")
    if node.type == "line_string_literal":
        return json.loads(text(node))
    if node.type in {"array_literal", "tuple_expression"}:
        return [literal(child) for child in children(node)]
    if node.type == "dictionary_literal":
        return {literal(key): literal(value) for key, value in zip(
            node.children_by_field_name("key"), node.children_by_field_name("value"), strict=True)}
    raise ValueError(f"Nonliteral {node.type} at {node.start_point}")


def field(tree, name):
    matches = [value for key, value in declarations(tree) if key == name]
    if len(matches) != 1:
        raise ValueError(f"Expected one literal binding for {name}, found {len(matches)}")
    return literal(matches[0])


def shield_rules(sources):
    shield = sources["Shield"]
    youtube = sources["YouTubeAds"]
    sites = {"reddit.com": field(shield, "reddit"),
             "soundcloud.com": field(sources["SoundCloudAds"], "boxes")}
    for domains, selector in field(shield, "slotsBySite"):
        for domain in domains:
            if not domain.startswith("*") or not domain[1:]:
                raise ValueError(f"Review the new Shield site pattern {domain}")
            sites.setdefault(domain[1:], []).append(selector)
    rules = {"unwanted": field(shield, "unwanted"), "youtubeSlots": field(youtube, "tiles"),
             "youtubePaths": field(youtube, "paths"), "slots": field(shield, "slots"), "siteSlots": sites}
    return json.dumps(rules, ensure_ascii=False, indent=2) + "\n"


def icon_tables(sources):
    arc, spaces = sources["ImportArc"], sources["Spaces"]
    symbols, names = field(spaces, "icons"), field(spaces, "iconNames")
    zen = {word: symbol for symbol, values in field(arc, "groups") for word in values}
    emoji = {word: symbol for symbol, values in field(arc, "byEmoji") for word in values}
    mappings = [("ArcIcons", field(arc, "byArcIcon")), ("ZenIcons", zen), ("EmojiIcons", emoji)]
    lines = ["namespace Search.Core;", "", "public static partial class ImportArc", "{"]
    lines.append("    public static IReadOnlyDictionary<string, string> Icons { get; } = new Dictionary<string, string>")
    lines.append("    {")
    for symbol, name in zip(symbols, names, strict=True):
        lines.append(f"        [{csharp_string(symbol)}] = {csharp_string(name)},")
    lines.append("    };")
    for name, mapping in mappings:
        if not mapping or set(mapping.values()) - set(symbols):
            raise ValueError(f"Unknown symbol in {name}")
        comparison = "Ordinal" if name == "EmojiIcons" else "OrdinalIgnoreCase"
        lines.extend(["", f"    private static readonly Dictionary<string, string> {name} = new(StringComparer.{comparison})", "    {"])
        for word, symbol in mapping.items():
            lines.append(f"        [{csharp_string(word)}] = {csharp_string(symbol)},")
        lines.append("    };")
    lines.extend(["", "    private static readonly (string Symbol, string[] Words)[] NameIcons =", "    ["])
    for symbol, words in field(arc, "byWord"):
        if symbol not in symbols:
            raise ValueError(f"Unknown symbol {symbol}")
        lines.append(f"        ({csharp_string(symbol)}, [{', '.join(csharp_string(word) for word in words)}]),")
    lines.extend(["    ];", "}"])
    return "\n".join(lines) + "\n"


def descendants(node):
    yield node
    for child in children(node):
        yield from descendants(child)


def engine_tables(sources):
    """Join the title, query and suggestion switches on each Swift enum case."""
    def switches(tree):
        for switch in descendants(tree):
            if switch.type != "switch_statement":
                continue
            entries = {}
            for entry in children(switch):
                if entry.type != "switch_entry":
                    continue
                pattern, body = children(entry)
                key = text(pattern).removeprefix(".")
                if key == "custom":
                    continue
                (statement,) = children(body)
                entries[key] = literal(statement.child_by_field_name("result"))
            if "google" in entries:
                yield entries

    titles, pages = switches(sources["Engine"])
    (suggestions,) = switches(sources["EngineSuggest"])
    if titles.keys() != pages.keys() or pages.keys() != suggestions.keys():
        raise ValueError("Inconsistent search provider cases")
    lines = ["namespace Search.Core;", "", "public sealed partial record SearchEngine", "{",
             "    public static readonly SearchEngine[] BuiltIn =", "    ["]
    for key in titles:
        values = [csharp_string(table[key]) for table in (titles, pages, suggestions)]
        lines.append(f"        new({', '.join(values)}),")
    lines.extend(["    ];", "}"])
    return "\n".join(lines) + "\n"


def site_tables(sources):
    """Translate the release site's constructor literals, including the two localized hosts."""

    def localized(node):
        if node.type == "simple_identifier" and text(node) == "amazon":
            return "Amazon"
        if node.type != "line_string_literal":
            raise ValueError(f"Unknown search site value at {node.start_point}")
        source = text(node)
        for variable in ("language", "amazon"):
            marker = "\\(" + variable + ")"
            if marker in source:
                before, after = source.split(marker)
                return f'{csharp_string(before[1:])} + {variable.title()} + {csharp_string(after[:-1])}'
        return csharp_string(literal(node))

    (binding,) = [node for node in descendants(sources["SiteSearch"])
                  if node.type == "property_declaration" and node.child_by_field_name("name")
                  and text(node.child_by_field_name("name")) == "made"]
    (sites,) = [node for node in descendants(binding) if node.type == "array_literal"
                and children(node) and children(node)[0].type == "call_expression"]
    lines = ["namespace Search.Core;", "", "public static partial class SiteSearch", "{",
             "    public static IReadOnlyList<SearchSite> BuiltIn { get; } =", "    ["]
    for call in children(sites):
        if call.type != "call_expression" or text(children(call)[0]) != "SearchSite":
            raise ValueError(f"Unsupported search site at {call.start_point}")
        args = {text(arg.child_by_field_name("name")): arg.child_by_field_name("value")
                for arg in descendants(call) if arg.type == "value_argument"}
        aliases = literal(args.pop("aliases")) if "aliases" in args else []
        if set(args) != {"name", "host", "template"}:
            raise ValueError(f"Unknown search options {args}")
        fields = [localized(args[key]) for key in ("name", "host", "template")]
        fields.extend(csharp_string(alias) for alias in aliases)
        lines.append(f"        new({', '.join(fields)}),")
    lines.extend(["    ];", "}"])
    return "\n".join(lines) + "\n"


def swift_script(tree, name):
    (value,) = [node.child_by_field_name("value") for node in descendants(tree)
                if node.type == "property_declaration" and node.child_by_field_name("name")
                and text(node.child_by_field_name("name")) == name]
    if value.has_error or value.type not in {"multi_line_string_literal", "raw_string_literal"}:
        raise ValueError(f"Expected a release script for {name}")
    raw = text(value).splitlines()
    margin = raw[-1].index('"""')
    body = "\n".join(line[margin:] for line in raw[1:-1])
    if value.type == "raw_string_literal":
        if raw[0] != '#"""' or raw[-1].strip() != '"""#' or "\\#" in body:
            raise ValueError(f"Unsupported raw Swift script for {name}")
        return body
    return swift_escapes(body, "", value)


def script_class(class_name, script, **additional):
    lines = ["namespace Search.Core;", "", f"public static partial class {class_name}", "{"]
    for member, code in {"Script": script, **additional}.items():
        lines += [f'    public const string {member} = """',
                  *[("        " + line).rstrip() for line in code.splitlines()], '        """;']
    return "\n".join([*lines, "}", ""])


def extension_measure(sources):
    return script_class("ExtensionPopup", swift_script(sources["ExtensionPopup"], "preferred"),
                        Reach=swift_script(sources["ExtensionPopup"], "reach"))


def player_scripts(sources):
    return script_class("Player", swift_script(sources["Player"], "still"),
                        Again=swift_script(sources["Player"], "again"))


def page_script(name, field_name="script"):
    def convert(sources):
        return script_class(name, swift_script(sources[name], field_name))
    return convert


def contact_forms(sources):
    # Reuse the release's field classification, grouping, visibility checks
    # and fill animations without importing the WebKit message handlers.
    tree = sources["Forms"]
    (script,) = [node.child_by_field_name("value") for node in descendants(tree)
                 if node.type == "property_declaration" and node.child_by_field_name("name")
                 and text(node.child_by_field_name("name")) == "script"]
    raw = text(script)
    def section(start, end):
        start = "      " + start
        end = "      " + end
        if raw.count(start) != 1 or raw.count(end) != 1:
            raise ValueError(f"Check contact script boundaries near {start}")
        part = raw[raw.index(start):raw.index(end, raw.index(start))]
        return swift_escapes("\n".join(line[6:] for line in part.splitlines()), "", script)
    code = "\n".join([
        section("function passwordBox(el)", "// Password boxes something typed or filled into"),
        section("function pair(near)", "// The password box last typed or filled into"),
        section("function couldBeName(el, loose, blind)", "// The name box of a first step, if this page is one"),
        section("function cells(el)", "// The box a code was last offered under"),
        section("function forPasskeys(el)", "// What the box the caret is in was judged to be"),
        section("var contactToken =", "// The forms of a frame,"),
    ])
    # Only a button's caption can inform the sign-in heuristic. A text
    # input with role=button must never expose its contents to the judge.
    caption = "=== 'input' ? b.value : b.textContent"
    if code.count(caption) != 1:
        raise ValueError("Check sign-in button caption")
    code = code.replace(caption, "=== 'input' ? (['submit', 'button'].includes(b.type) ? b.getAttribute('value') : '') : b.textContent")
    # WebView2 has no payment autofill. Keep the release's payment field
    # hints separate from contact fields, without bringing across any code
    # that reads a card number or stores or fills payment details.
    cards = swift_script(sources["Cards"], "core")
    start = "  var guesses = ["
    end = "  ];"
    if cards.count(start) != 1:
        raise ValueError("Check payment field guesses in Cards.swift")
    guesses = cards[cards.index(start):cards.index(end, cards.index(start)) + len(end)]
    guesses = "\n".join(line[2:] for line in guesses.splitlines()).replace("var guesses =", "var paymentFields =", 1)
    code = guesses + """
function paymentBox(tags, hints) {
  return tags.some(tag => tag.startsWith('cc-')) || paymentFields.some(rule => rule[1].test(hints));
}
function reservedBox(el) {
  return paymentBox(tokens(el), words(el)) || codeBox(el);
}
function accountBox(el) {
  return reservedBox(el) ? null : judge(el);
}
""" + code
    # A descendant of a form can belong to another form through its form=
    # attribute. An input handler can also reassign or relabel later controls.
    # Recheck the live role and owner before reading or writing any value.
    for anchor, guard in [
        ("  var w = words(el).replace(notEmail, ' ');", "  if (paymentBox(all, w) || codeBox(el)) return null;"),
        ("  if (!el || el.disabled || el.readOnly) return false;",
         """  if (el.matches(':disabled, [aria-disabled="true" i], [aria-readonly="true" i]')) return false;"""),
        ("    if (scope.tagName !== 'FORM' && formOf(all[i]) !== form) continue;",
         "    if (el && all[i].form !== el.form) continue;"),
        ("  var filled = 0, took = [];", "  var owner = el.form;"),
        ("    var box = b.box, kind = b.kind, tag = (box.tagName || '').toLowerCase();",
         """    if (active() !== el || el.form !== owner || box.form !== owner || !box.isConnected) return;
    var current = contactKind(box);
    if (!current || current.kind !== kind || (!alone && current.group !== b.group)) return;"""),
        ("    var o = select.options[i];", "    if (o.matches(':disabled')) continue;"),
    ]:
        if code.count(anchor) != 1:
            raise ValueError(f"Check checkout boundary near {anchor}")
        code = code.replace(anchor, anchor + "\n" + guard)
    return script_class("ContactForms", code)


def pdf_unclip(sources):
    # Chromium repeats fixed layers on each sheet and clips them to one page.
    # Return these ancestors to normal flow for pagination, within the same
    # style snapshot that the release restores once printing finishes.
    script = swift_script(sources["PDFUnclip"], "unclip")
    anchor = "s.setProperty('bottom', 'auto', 'important');"
    if script.count(anchor) != 1:
        raise ValueError("Check PDF scroll container positioning")
    script = script.replace(anchor, "s.setProperty('position', 'static', 'important');")
    # Chromium lazily serializes CSSOM mutations. Materialize the style before
    # removing it or an originally absent attribute can reappear as style="".
    restore = swift_script(sources["PDFUnclip"], "restore")
    remove = "el.removeAttribute('style');"
    if restore.count(remove) != 1:
        raise ValueError("Check PDF scroll container restoration")
    restore = restore.replace(remove, "{ el.getAttribute('style'); el.removeAttribute('style'); }")
    return script_class("PDFUnclip", script, Restore=restore)


def dusk(sources):
    # WebView2 reads the isolated world's state directly and forwards the
    # parent decision to child frames. WebKit's message handlers are absent.
    script = swift_script(sources["Dusk"], "script")
    slot = "/*COLOURS*/"
    if script.count(slot) != 1 or script.count("webkit.messageHandlers.officeDusk.postMessage") != 2:
        raise ValueError("Check Dusk's colour engine and state notifications")
    script = script.replace(slot, swift_script(sources["DuskColours"], "engine"))
    script = script.replace("webkit.messageHandlers.officeDusk.postMessage",
                            "(message => { if (!message.frame) searchDuskState(JSON.stringify(message)); })")
    # A WebView survives changes of window material (including full screen).
    # Make the release's alpha curve switchable without replacing a document
    # or duplicating the engine's stylesheet observers.
    script = script.replace("/*GLASSPAGES*/false", "true")
    script = script.replace("alpha * max(var(--office-dusk-mask",
                            "alpha * max(var(--office-dusk-paper, 1), var(--office-dusk-mask")
    script = script.replace("var text = base;", "var text = paper(base);")
    script = script.replace("ground.replaceSync(base);", """
      var opaque = !config.glass;
      var paper = function (css) {
        return css.replace(':root {', ':root { --office-dusk-paper: ' + (opaque ? 1 : 0) + ';');
      };
      ground.replaceSync(paper(base));""")
    script = script.replace("if (on === showing) return;", """
          if (opaque !== !config.glass) {
            opaque = !config.glass;
            ground.cssRules[0].style.setProperty('--office-dusk-paper', opaque ? '1' : '0');
            grounded = null;
          }
          if (on === showing) return;""")
    if script.count("--office-dusk-paper") != 3:
        raise ValueError("Check the Dusk glass hooks")
    return script_class("Dusk", script)


def hover_links(sources):
    script = swift_script(sources["StatusLine"], "script")
    post = "webkit.messageHandlers.link.postMessage"
    if script.count(post) != 1:
        raise ValueError("Unexpected hovered link relay")
    return script_class("StatusLine", script.replace(post, "__searchHoveredLink"))


def known_sites(sources):
    known = field(sources["History"], "known")
    if not known or len({host for host, _ in known}) != len(known):
        raise ValueError("Expected distinct release history hosts")
    return "\n".join(["namespace Search.Core;", "", "public static partial class History", "{",
                      "    public static readonly (string Host, string Title)[] Known =",
                      "    [", *[f"        ({csharp_string(host)}, {csharp_string(title)}),"
                                for host, title in known], "    ];", "}", ""])


def address_commands(sources):
    """Keep Return aliases separate from extra words that only suggest a menu action."""
    tree = sources["AddressCommands"]
    cases, = [v for k, v in declarations(tree) if k == "allCases"]
    ids = {"settings": "preferences", "newPrivateTab": "private", "downloads": "download",
           "toggleSidebar": "layout", "openBlankTab": "blankTab"}
    words = {}
    for node in descendants(tree):
        if node.type != "switch_entry":
            continue
        pattern, *body = children(node)
        if not text(pattern).startswith(".") or len(body) != 1:
            continue
        arrays = [v for v in descendants(body[0]) if v.type == "array_literal"]
        if len(arrays) == 1 and "(" not in text(pattern):
            words[text(pattern)[1:]] = literal(arrays[0])
    keys = [text(case).removeprefix(".") for case in children(cases)]
    if not keys or set(words) != set(keys) | {"openBlankTab"}:
        raise ValueError("Check the release address word switch")
    lines = ["namespace Search.Core;", "", "public static partial class AddressCommands", "{",
             "    private static readonly Alias[] Aliases =", "    ["]
    for key in keys:
        values = [ids.get(key, key), words[key][0].title(), *words[key]]
        lines.append(f"        new({', '.join(map(csharp_string, values))}),")
    lines += ["    ];", "", "    private static readonly Dictionary<string, string> AlsoCalled = new()", "    {"]
    for key, extra in field(tree, "alsoCalled").items():
        lines.append(f"        [{csharp_string(key)}] = {csharp_string(extra)},")
    lines += ["    };", "", "    private static readonly HashSet<string> NeedsPage =", "    ["]
    for key in field(tree, "needsPage"):
        lines.append(f"        {csharp_string(key)},")
    return "\n".join([*lines, "    ];", "}", ""])


def popup_relay(sources):
    script = swift_script(sources["PopupGesture"], "script")
    for old, new in [("window.webkit.messageHandlers.officePopupGesture.postMessage", "postGesture"),
                     ("e.metaKey", "e.ctrlKey")]:
        if script.count(old) != 1:
            raise ValueError(f"Unexpected occurrence count for {old}")
        script = script.replace(old, new)
    return script_class("PopupGestureRelay", script)


def settings_keywords(_):
    # Reuse the release's search aliases even where a Windows row is renamed.
    from windows_parity import settings
    excluded = {"news.iphone", "about.feedback", "news.updates", "contacts.fill", "icloud", "icloud.erase", "handoff",
                "passwords.apple", "passwords.apple.keep", "passwords.apple.save", "extensions.safariApps", "scripting.setURL"}
    renamed = {
        "sync": "Sync devices through a folder",
        "quit.confirm": "Confirm before exiting Search",
        "downloads.ask": "Ask where to save each download",
        "downloads.rememberFolder": "Remember the last download folder in each space",
        "tabs.highContrast": "High contrast tab titles",
        "tabs.newPlace": "Open new tabs",
        "tabs.keysLeaveOutPins": "Pins counted by Next Tab, Previous Tab and number shortcuts",
        "search.engine": "Search engine",
        "search.shift": "Shift+Enter searches with",
        "field.top": "Enter takes the top suggestion",
        "fullscreen.keepsWindow": "Keep browsing in a separate window",
        "passwords.save": "Offer to save sign-ins",
        "cards.fill": "Addresses and cards saved in Search",
        "privacy.httpsFirst": "Try HTTPS first",
        "devtools": "Enable developer tools",
        "motion.light": "Save power in Energy Saver",
        "tabs.keepAwakeRing": "Ring kept-awake tabs in their icon’s colours",
        "tabs.groupColourBelow": "Show group color below the last tab",
        "tabs.shortcuts": "Show tab numbers while Ctrl is held",
        "passwords.fill.prove": "Require Windows Hello to fill Search logins",
        "privacy.gpc": "Send Global Privacy Control",
        "wheel.zoom": "Zoom with Ctrl and the mouse wheel",
        "hiding.shapes": "Resize with Hide Elements",
        "bench": "Allow local test plans",
        "note.translate": "Translate pages on this device",
    }
    rows = settings(include_words=True, include_icons=True, include_search=True)
    if not (excluded | renamed.keys()) <= rows.keys():
        raise ValueError("Check Windows settings aliases against release IDs")
    pages = {"general": "General", "appearance": "Appearance", "themes": "Themes", "tabs": "Tabs",
             "browsing": "Browsing", "spaces": "Spaces & Pins", "passwords": "Passwords", "privacy": "Privacy",
             "extensions": "Extensions", "keyboard": "Keyboard & Mouse", "about": "About"}
    lines = ["namespace Search.Windows;", "", "internal sealed partial class WpfSettings", "{",
             "    private static SettingEntry[] ReleaseSettings() =>", "    ["]
    seen = set()
    order = list(pages)
    for key, (page, title, words, icon, group, _, advanced, keys) in sorted(
            rows.items(), key=lambda pair: (order.index(pair[1][0]), pair[1][5])):
        if key in excluded:
            continue
        label = renamed.get(key, title.replace("⌘-", "Ctrl-").replace("⌘", "Ctrl+")
                            .replace("⌃", "Ctrl+").replace("⌥", "Alt"))
        terms = " ".join(dict.fromkeys([key, *words, *keys]))
        aliases = {
            "general.settingsFile": ["Bring Search settings over", "Export Search settings"],
            "downloads.folder": ["Download folder", "Space download folder", "Profile download folder"],
            "clear.history": ["Clear browsing history"],
            "tabs.numberStays": ["Number shortcuts always stay on the tab"],
            "tabs.shortcuts": ["Show tab numbers while Ctrl+Alt is held"]
        }.get(key, [])
        for alias in (key, label, *aliases):
            if alias in seen:
                raise ValueError(f"Duplicate settings lookup name {alias}")
            seen.add(alias)
        values = [key, label, icon, pages[page], group + (" advanced" if advanced else ""), terms, *aliases]
        lines.append(f"        new({', '.join(map(csharp_string, values))}),")
    return "\n".join([*lines, "    ];", "}", ""])



def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    options = parser.parse_args()
    paths = [f"Sources/Search/{name}.swift" for name in
             ("Shield", "YouTubeAds", "SoundCloudAds", "AddressCommands", "ImportArc", "Spaces", "SiteSearch", "Engine", "EngineSuggest", "PopupGesture", "ExtensionPopup",
              "History", "Player", "VideoKeys", "AutoScroll", "ModernKeys", "CompositionReturn", "CutShort", "PDFUnclip", "PageFind", "StatusLine", "PageDrafts", "Dusk", "DuskColours", "Forms", "Cards")]
    trees = {path.split("/")[-1].removesuffix(".swift"): PARSER.parse(data).root_node
             for path, data in read_blobs(swift_files(BASELINE, paths))}
    rules = ROOT / "Sources" / "Search" / "Shield.json"
    if rules.is_symlink() or not rules.resolve().is_relative_to(ROOT):
        raise ValueError(f"Refusing redirected output {rules}")
    expected = shield_rules(trees)
    if not rules.exists() or rules.read_text(encoding="utf-8") != expected:
        if options.check:
            raise ValueError(f"Check {rules}")
        rules.write_text(expected, encoding="utf-8", newline="\n")
    print(f"{rules.name} from release {BASELINE[:12]}")
    marker = "// <auto-generated> scripts/windows_tables.py"
    for source, convert in [("SettingsIndex", settings_keywords), ("ImportArc", icon_tables), ("SiteSearch", site_tables), ("Engine", engine_tables),
                            ("AddressCommands", address_commands), ("PopupGesture", popup_relay), ("ExtensionPopup", extension_measure),
                            ("Player", player_scripts), ("History", known_sites),
                            ("VideoKeys", page_script("VideoKeys")), ("AutoScroll", page_script("AutoScroll")),
                            ("ModernKeys", page_script("ModernKeys", "pageScript")),
                            ("CompositionReturn", page_script("CompositionReturn")), ("PDFUnclip", pdf_unclip),
                            ("CutShort", page_script("CutShort")), ("Forms", contact_forms),
                            ("PageFind", page_script("PageFind")), ("StatusLine", hover_links),
                            ("PageDrafts", page_script("PageDrafts")), ("Dusk", dusk)]:
        path = ROOT / "Sources" / "Search" / (source + ".generated.cs")
        if path.is_symlink() or not path.resolve().is_relative_to(ROOT):
            raise ValueError(f"Refusing redirected output {path}")
        output = marker + "\n// Release " + BASELINE[:12] + "\n" + convert(trees)
        previous = path.read_text(encoding="utf-8") if path.exists() else ""
        if previous != output:
            if options.check or previous and not previous.startswith(marker + "\n"):
                raise ValueError(f"Check {path}")
            path.write_text(output, encoding="utf-8", newline="\n")
        print(f"{path.name} from release {BASELINE[:12]}")


if __name__ == "__main__":
    main()
