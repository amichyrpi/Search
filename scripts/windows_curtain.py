"""Sync the JS picker in Curtain.Windows.cs with Search v1.0.30 Curtain.swift.

Run python scripts/windows_curtain.py to update the three JS constants, or
add --check to verify the committed copy. The C# world/host integration and
the WPF controls are handwritten and are outside the generated section.
"""

import argparse
import textwrap

from windows_parity import BASELINE, ROOT, git


TARGET = ROOT / "Sources/Search/Curtain.Windows.cs"
START = '    internal const string Pattern = """'
END = '    private const string Scope = """'

# This closure belongs only to the isolated world on the top frame. It keeps
# presses in order if several arrive while Windows is applying a previous one.
EVENTS = """  // Deliver picks only to the client waiting in this isolated world.
  var pending = [], receive = null;
  function post(item) {
    if (!receive) { pending.push(item); return; }
    var reply = receive;
    receive = null;
    reply(item);
  }
  window.__officeNextPick = function () {
    return pending.length ? Promise.resolve(pending.shift()) : new Promise(function (reply) { receive = reply; });
  };
"""


def replace(source, old, new, count=1):
    if source.count(old) != count:
        raise ValueError(f"Expected {count} occurrences of {old!r} in the pinned Swift picker")
    return source.replace(old, new)


def javascript(source, name):
    marker = f'    static let {name} = """\n'
    if source.count(marker) != 1:
        raise ValueError(f"Couldn't locate the {name} script")
    body = source.split(marker, 1)[1].split('\n    """', 1)[0]
    return textwrap.dedent(body).replace("\\\\", "\\")


def constant(access, name, script, *, interpolate=False):
    if '"""' in script:
        raise ValueError(f"Unexpected C# raw string delimiter in {name}")
    body = textwrap.indent("\n".join(line.rstrip() for line in script.splitlines()), " " * 8)
    declaration = "static readonly" if interpolate else "const"
    prefix = "$$" if interpolate else ""
    return f'    {access} {declaration} string {name} = {prefix}"""\n{body}\n        """;\n\n'


def pointer_gestures(picker):
    # WebView2 emits compatibility mouse events after pointer events. Follow
    # only the primary pointer, and release its preview on cancellation.
    def block(start, end, body):
        nonlocal picker
        first = picker.index(start)
        last = picker.index(end, first + len(start))
        picker = replace(picker, picker[first:last], body)

    block('  // Moving and resizing on', '  // What the hand sets', """  // A click hides the outlined thing and a drag moves it. With edge
  // resizing enabled, a drag can also start on its right or bottom edge.
  var resizing = false, press = null, EDGE = 10;
  var previews = new WeakMap();
""")
    picker = replace(picker, '    if (press) { e.preventDefault(); return drag(e); }',
                     '    if (press) {\n      if (press.pointer === e.pointerId) { swallow(e); drag(e); }\n      return;\n    }')
    block('    if (shaping && target) {', '    var el = document.elementFromPoint', """    var edge = resizing && !all && target ? edgeOf(target, e.clientX, e.clientY) : null;
    document.documentElement.style.cursor = cursorFor(edge);
    if (edge) return place(target);
""")
    picker = replace(picker, '  function onPress(e) {\n    if (!live) return;\n    swallow(e);',
                     '  function onPress(e) {\n    if (!live) return;\n    swallow(e);\n    if (e.button !== 0 || !e.isPrimary || press) return;')
    block('    if (shaping && !e.altKey) {', '\n  }', """    if (e.altKey) return take(el, true);
    var preview = previews.get(el);
    press = { el: el, pointer: e.pointerId, x: e.clientX, y: e.clientY,
              mode: (resizing && edgeOf(el, e.clientX, e.clientY)) || 'move',
              rect: el.getBoundingClientRect(), base: shift(el), moved: false,
              own: preview ? preview.own : own(el) };
    try { chrome().setPointerCapture(e.pointerId); } catch (e) {}""")
    picker = replace(picker, '    if (!live || !press) return;',
                     '    if (!live || !press || press.pointer !== e.pointerId) return;')
    picker = replace(picker, '    if (!p.moved) return take(el, false);',
                     '    if (!p.moved) {\n      if (previews.has(el)) clearPreview(p);\n      return take(el, false);\n    }')
    picker = replace(picker, '      putBack(p);\n      place(el);',
                     '      clearPreview(p);')
    block("    // The site's stylesheet holds it from here; the hand's own styles", '\n  }', """    // A second drag can start before the stylesheet takes over. Its
    // preview still has to restore the page's original inline styles.
    previews.set(el, p);
    setTimeout(function () {
      if (previews.get(el) === p && (!press || press.el !== el)) clearPreview(p);
    }, 700);
  }

  function clearPreview(p) {
    previews.delete(p.el);
    putBack(p);
    if (live && target === p.el) place(p.el);
  }

  function cancelPress() {
    if (!press) return;
    var p = press;
    press = null;
    if (p.moved || previews.has(p.el)) clearPreview(p);
    if (frame.hasPointerCapture(p.pointer)) frame.releasePointerCapture(p.pointer);
  }

  function onCancel(e) {
    swallow(e);
    if (press && press.pointer === e.pointerId) cancelPress();""")
    block('  var presses = ', '\n\n  function off()', """  var presses = ['pointerdown', 'mousedown', 'pointerup', 'mouseup', 'pointercancel',
                 'click', 'dblclick', 'contextmenu', 'touchstart', 'dragstart'];
  var pointerHandlers = { pointerdown: onPress, pointerup: onUp, pointercancel: onCancel };
  function handler(kind) { return pointerHandlers[kind] || swallow; }""")
    picker = replace(picker, '    if (press && press.moved) putBack(press);\n    press = null;',
                     '    cancelPress();')
    picker = replace(picker, "    document.removeEventListener('mousemove', onMove, true);\n",
                     '')
    picker = replace(picker, '    on: function (shapes) {',
                     '    on: function (resizeEdges) {')
    picker = replace(picker, '      shaping = !!shapes;',
                     '      resizing = !!resizeEdges;')
    picker = replace(picker, "      document.addEventListener('mousemove', onMove, true);\n",
                     '')
    return picker


def generate(source):
    sheets = javascript(source, "sheets")
    # Keep a reference to our own fallback style, avoiding any page element
    # (including a script) that was already using this id.
    sheets = replace(sheets, "var s = document.getElementById(id);\n  if (!s) {",
                     "var s = all[id];\n  if (!s || s.tagName !== 'STYLE') {")
    sheets = replace(sheets, "s.id = id;", "s.id = id;\n    all[id] = s;")

    # Reader removes author stylesheets on entry but keeps Search's sheets.
    sheets = replace(sheets, "made.replaceSync(css);",
                     "made.replaceSync('{{PageScripts.BrowserSheetMarker}}' + css);")

    marks = javascript(source, "marks")
    marks = replace(marks, "    guards = [];", "    var previous = guards;\n    guards = [];")
    marks = replace(marks, "    if (guards.length && !seen) {",
                    "    previous.forEach(function (g) {\n"
                    "      if (guards.some(function (next) { return next.k === g.k; })) return;\n"
                    "      document.querySelectorAll('[data-office-veiled~=\"' + g.k + '\"]').forEach(function (el) {\n"
                    "        mark(el, g.k, false);\n"
                    "      });\n"
                    "    });\n"
                    "    if (guards.length && !seen) {")

    picker = javascript(source, "picker")
    # Windows assembles these constants in Veiling.InSite. The pattern is also
    # exercised directly by the WebView2 tests.
    picker = replace(picker, "  \\(sheets)\n  \\(marks)\n", "")
    picker = replace(picker, "  \\(pattern)", "")
    picker = replace(picker, "window.webkit.messageHandlers.officeVeil.postMessage(", "post(", 6)
    picker = replace(picker, "  var frame = null", EVENTS + "  var frame = null")
    picker = replace(picker, "live = true;", "pending = [];\n      live = true;")
    picker = replace(picker, "⌥", "Alt", 2)
    picker = replace(picker, "-apple-system,", '"Segoe UI",system-ui,')
    picker = replace(picker, "BlinkMacSystemFont,", "")
    picker = replace(picker, "    if (!live || !target || e.metaKey",
                     "    if (live && e.key === 'Escape') { swallow(e); off(); return; }\n"
                     "    if (!live || !target || e.metaKey")
    # WebView2 can coalesce pointer moves. Use the actual release position
    # before committing the resize, even if the last move hasn't arrived.
    picker = replace(picker, "    var p = press, el = p.el;",
                     "    drag(e);\n    var p = press, el = p.el;")
    picker = replace(picker, "putBack(p); place(el); }, 700);",
                     "putBack(p); if (live && target === el) place(el); }, 700);")
    picker = pointer_gestures(picker)
    # Keep the fingerprint active while preview removes only its hide/shape rule.
    picker = replace(picker, "peek: function (css, sel) {\n      window.__officeSheet('office-veil', css);\n"
                     "      window.__officeGuard(css);",
                     "peek: function (css, sel, rule) {\n      window.__officeSheet('office-veil', css);\n"
                     "      window.__officeGuard(css + '\\n' + rule);")
    return (constant("internal", "Pattern", javascript(source, "pattern"))
            + constant("private", "Styles", sheets + "\n" + marks, interpolate=True)
            + constant("private", "Controls", picker))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="fail if the committed JavaScript differs")
    args = parser.parse_args()
    source = git("show", f"{BASELINE}:Sources/Search/Curtain.swift")
    existing = TARGET.read_text(encoding="utf-8")
    if existing.count(START) != 1 or existing.count(END) != 1 or existing.index(END) < existing.index(START):
        raise SystemExit("Cannot locate the generated picker constants in Curtain.Windows.cs")
    expected = existing[:existing.index(START)] + generate(source) + existing[existing.index(END):]
    if existing != expected:
        if args.check:
            raise SystemExit("Picker is stale. Run python scripts/windows_curtain.py.")
        TARGET.write_text(expected, encoding="utf-8", newline="\n")
    print("Curtain.Windows.cs matches the pinned Search picker.")


if __name__ == "__main__":
    main()
