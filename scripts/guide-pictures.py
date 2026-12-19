#!/usr/bin/env python3
"""Makes the pictures of the user guide from pages that the plugin's tests rendered.

The tests of the class GuidePictureScenes fill a store with example data, render the plugin's own
pages with it and, when EXCHANGEPAY_GUIDE_PICTURES names a folder, save every page there under the
name of its picture. This script lays each saved page out with BTCPay Server's own style sheets
(taken from the submodule) and writes a PNG file next to the guide's other pictures. No browser is
needed and no server is started.

    cd tests/BTCPayServer.Plugins.ExchangePay.Tests
    EXCHANGEPAY_GUIDE_PICTURES=/tmp/guide-pages dotnet test --filter-class "*GuidePictureScenes"
    cd ../..
    python3 scripts/guide-pictures.py /tmp/guide-pages docs/guide/assets/images

Needs: Python 3 with weasyprint and beautifulsoup4, pdftoppm (poppler) and convert (ImageMagick);
for the pictures of the checkout also node, with "npm ci" run once in scripts/guide-checkout.

The first line of a saved page may carry the picture's choices in a comment:

    <!-- picture: only=#Rows; width=960; frame=menu -->

only    one or more CSS selectors, separated by " | "; the picture shows those parts of the page
        and nothing else (the first match of each, in the order given)
drop    CSS selectors, separated by " | ", of parts that are left out; they are applied one after
        the other, each to what the earlier ones left
width   the width of the page's content in CSS pixels (960 without it); for the frame "menu" the
        width of the menu (280, BTCPay Server's own, without it)
frame   "page" (the content of a page, the default), "menu" (BTCPay Server's side menu),
        "bare" (the markup alone on the page's background) or "checkout" (the plugin's part of
        BTCPay Server's checkout: the saved page holds the plugin's checkout partial and the
        invoice's data, scripts/guide-checkout/render.js lets Vue render the two, which needs
        node and "npm install" in that folder once, and the result stands in the column of
        BTCPay Server's checkout page, 400 wide as on a phone unless a width is given)
"""
import argparse
import re
import subprocess
import sys
import tempfile
import warnings
from pathlib import Path
from urllib.parse import quote, unquote
from xml.etree import ElementTree

sys.setrecursionlimit(20000)

import tinycss2  # noqa: E402
from bs4 import BeautifulSoup, XMLParsedAsHTMLWarning  # noqa: E402
from weasyprint import HTML  # noqa: E402

warnings.filterwarnings("ignore", category=XMLParsedAsHTMLWarning)

REPO = Path(__file__).resolve().parent.parent
WWWROOT = REPO / "submodules" / "btcpayserver" / "BTCPayServer" / "wwwroot"
# The order BTCPay Server's own layout asks for them.
SHEETS = [
    "main/bootstrap/bootstrap.css",
    "main/layout.css",
    "main/site.css",
    "main/fonts/OpenSans.css",
    "main/themes/default.css",
]
VIEWPORT = 1240  # wide enough for the rules BTCPay Server keeps for a desktop
SCALE = 1.5      # device pixels per CSS pixel in the PNG file

# What the layout engine needs said plainly. It lays the page out for paper: nothing scrolls, nothing
# sticks, and two of the style sheets' constructions (a font size taken from a variable on the root,
# a flex column around the whole page) stop it.
BASE_CSS = """
@page { size: %(viewport)dpx 12000px; margin: 0 }
html { font-size: 16px !important }
body { font-size: 14px !important; display: block !important; min-height: 0 !important; margin: 0; }
#mainContent { display: block !important; margin: 0 !important; width: %(width)dpx; }
#mainContent > section { display: block; padding: 32px 40px !important; margin: 0 !important; max-width: none !important; }
.sticky-header { position: static !important; margin: 0 !important; padding: 0 0 var(--btcpay-space-l) !important; background: transparent !important; flex-wrap: nowrap !important; }
.sticky-header > div:last-child:not(:first-child) { display: block !important; flex: 0 0 auto; white-space: nowrap; }
.sticky-header > div:last-child:not(:first-child) > * { display: inline-block; vertical-align: top; margin-left: var(--btcpay-space-m); }
svg.icon { width: var(--icon-size, 1rem); height: var(--icon-size, 1rem); }
.only-part + .only-part { margin-top: 24px; }
.breadcrumb-item + .breadcrumb-item::before { float: none !important; display: inline-block; }
summary { display: block; }
details > summary::before { content: "\\25B8"; display: inline-block; width: 1em; }
details[open] > summary::before { content: "\\25BE"; }
.btn { white-space: nowrap; }
.text-break { word-break: normal !important; overflow-wrap: break-word !important; }
"""

MENU_CSS = """
/* The menu is drawn by BTCPay Server's own rules for #mainMenu and #mainNav (layout.css). They fix the
   panel to the left edge of the window, as high as the window, and let it scroll; on paper it stands in
   the flow of the page and is as high as its lines. */
#mainMenu { position: static !important; display: block !important; height: auto !important; }
#mainNav { display: block !important; height: auto !important; overflow: visible !important; padding-bottom: var(--btcpay-space-m); }
/* A line of the menu is a box in a row of text. Left on the row's baseline, a line that begins with a
   light came out half as high again as a line without one: the layout engine seems to take such a
   line's baseline from its upper edge. Hung from the top of its row, every line is as high as its
   padding and its text make it. */
#mainNav .navbar-nav > li.nav-item .nav-link { vertical-align: top; }
"""

# What the checkout page loads after the sheets above (Views/UIInvoice/Checkout.cshtml), and the script
# that renders the plugin's checkout component from a saved page.
CHECKOUT_SHEET = "checkout/checkout.css"
CHECKOUT_RENDER = REPO / "scripts" / "guide-checkout" / "render.js"

CHECKOUT_CSS = """
/* The column is drawn by BTCPay Server's own rules for .public-page-wrap and .tile (site.css) and for
   #Checkout (checkout.css). They make it a flex column at least as high as the window. The layout
   engine gives the one tile in such a column the width of the page, not of the column, and on paper
   the column is as high as its content. */
#Checkout { display: block !important; min-height: 0 !important; }
/* Bootstrap lifts the label of a floating field that holds a text and makes room for it above the text.
   Its two rules for that also name ":placeholder-shown" in their lists of selectors; the layout engine
   does not know the word and drops both rules whole. They are said again, with Bootstrap's values, for
   the kind of field the checkout has. The room below the text stays what site.css makes it. */
.form-floating > .form-control-plaintext { padding-top: 1.625rem; }
.form-floating > .form-control-plaintext ~ label { color: rgba(var(--btcpay-body-text-rgb), 0.65); transform: scale(0.85) translateY(-0.5rem) translateX(0.15rem); }
/* The QR code is a drawing that names no size of its own, in a box that takes its width from it. By
   the rules of CSS such a drawing is 300 wide; the layout engine gives the box no width at all. */
.payment-box .qr-container > div { width: 300px; }
/* The mark over the QR code is taken out of the flow of a box that centres what it holds. By the rules
   of CSS it stands in the middle of that box and over the code, cut to the round inner edge of its
   white ring. The layout engine leaves it in the corner and under the code, and cuts a picture only
   where its box hides what overflows, at the inner edge of the border. So the place and the layer are
   said, and the ring, which BTCPay Server makes of padding, is said as a border of the same width and
   colour. Half of the mark's 64 and twice the ring's 4 is 36. */
.payment-box .qr-container img.qr-icon { left: 50%; top: 50%; margin: -36px 0 0 -36px; z-index: 1; padding: 0; border: var(--icon-border-size) solid var(--icon-border-color); overflow: hidden; }
/* The tile's shadow is BTCPay Server's --btcpay-box-shadow-lg: 10 down, blurred over 20, a tenth black.
   The layout engine draws a blurred shadow in eight pieces, and at the pictures' resolution the lines
   where two pieces meet show. Twenty rings without blur, each a two-hundredth black and two wider than
   the one inside it, fade over the same 40 and are drawn in one piece each. */
"""
CHECKOUT_CSS += ".tile { box-shadow: %s; }\n" % ", ".join(f"0 10px 0 {spread}px rgba(0, 0, 0, 0.005)" for spread in range(19, -21, -2))


def holds(condition):
    """Whether a media condition is true on the screen the pictures stand for."""
    condition = condition.strip().lower()
    if not condition:
        return True
    if "," in condition:
        return any(holds(part) for part in condition.split(","))
    if condition.startswith("not "):
        return not holds(condition[4:])
    if condition.startswith("only "):
        return holds(condition[5:])
    if " and " in condition:
        return all(holds(part) for part in condition.split(" and "))
    if condition in ("all", "screen"):
        return True
    if condition == "print":
        return False
    found = re.match(r"\(\s*(min|max)-(width|height)\s*:\s*([0-9.]+)(px|em|rem)\s*\)$", condition)
    if found:
        size = float(found.group(3)) * (1 if found.group(4) == "px" else 16)
        have = VIEWPORT if found.group(2) == "width" else 900
        return have >= size if found.group(1) == "min" else have <= size
    if condition in ("(prefers-reduced-motion: reduce)", "(hover: hover)", "(pointer: fine)"):
        return True
    return False


def for_the_screen(rules):
    """The layout engine knows paper only: the rules kept for a screen of this width are taken out of
    their conditions, and the rules for other screens and for paper are left out."""
    kept = []
    for rule in rules:
        if rule.type == "at-rule" and rule.lower_at_keyword == "media":
            if holds(tinycss2.serialize(rule.prelude)):
                kept.extend(for_the_screen(tinycss2.parse_rule_list(rule.content, skip_comments=True, skip_whitespace=True)))
        elif rule.type == "at-rule" and rule.lower_at_keyword == "supports":
            kept.extend(for_the_screen(tinycss2.parse_rule_list(rule.content, skip_comments=True, skip_whitespace=True)))
        else:
            kept.append(rule)
    return kept


def sheet(path):
    text = path.read_text(encoding="utf-8")
    rules = for_the_screen(tinycss2.parse_stylesheet(text, skip_comments=True, skip_whitespace=True))
    text = "\n".join(rule.serialize() for rule in rules)

    def absolute(found):
        address = found.group(2)
        if re.match(r"(data:|https?:|file:|#)", address):
            return found.group(0)
        return 'url("' + (path.parent / address.split("?")[0].split("#")[0]).resolve().as_uri() + '")'

    return re.sub(r"url\(\s*(['\"]?)([^'\")]+)\1\s*\)", absolute, text)


def options_of(text):
    first = text.lstrip().split("\n", 1)[0]
    found = re.match(r"<!--\s*picture:(.*?)-->", first)
    options = {}
    if found:
        for part in found.group(1).split(";"):
            if "=" in part:
                key, value = part.split("=", 1)
                options[key.strip()] = value.strip()
    return options


def icons():
    sprite = BeautifulSoup((WWWROOT / "img" / "icon-sprite.svg").read_text(encoding="utf-8"), "html.parser")
    return {symbol.get("id"): symbol for symbol in sprite.find_all("symbol")}


def inline_icons(soup, symbols):
    """An icon points into BTCPay Server's sprite file; the layout engine wants the drawing itself."""
    for use in soup.find_all("use"):
        name = (use.get("href") or use.get("xlink:href") or "").split("#")[-1]
        svg = use.find_parent("svg")
        symbol = symbols.get(name)
        if svg is None or symbol is None:
            continue
        svg["viewBox"] = symbol.get("viewBox", "0 0 24 24")
        svg["xmlns"] = "http://www.w3.org/2000/svg"
        for attribute in ("fill", "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin"):
            if symbol.get(attribute) and not svg.get(attribute):
                svg[attribute] = symbol[attribute]
        use.replace_with(BeautifulSoup(symbol.decode_contents(), "html.parser"))


def plain_controls(soup):
    """A choice list is drawn as the box a browser shows: the chosen line and nothing else."""
    for select in soup.find_all("select"):
        chosen = select.find("option", selected=True) or select.find("option")
        box = soup.new_tag("div")
        box["class"] = (select.get("class") or []) + ["picture-select"]
        if select.get("id"):
            box["id"] = select["id"]
        box.string = chosen.get_text(strip=True) if chosen else ""
        select.replace_with(box)
    for button in soup.find_all("button"):
        button.name = "span"
        for attribute in ("type", "name", "value"):
            if button.has_attr(attribute):
                del button[attribute]
    for group in soup.find_all("fieldset"):
        group.name = "div"
    for legend in soup.find_all("legend"):
        legend.name = "div"
        legend["class"] = (legend.get("class") or []) + ["picture-legend"]
    for details in soup.find_all("details"):
        if not details.has_attr("open"):
            for child in list(details.children):
                if getattr(child, "name", None) != "summary":
                    child.extract()
    for zone in soup.select("span[timezone]"):
        zone.string = "UTC"
    for area in soup.find_all("textarea"):
        box = soup.new_tag("div")
        box["class"] = (area.get("class") or []) + ["picture-textarea"]
        box.string = area.get_text()
        area.replace_with(box)
    for field in soup.find_all("input"):
        kind = (field.get("type") or "text").lower()
        if kind in ("hidden",):
            field.decompose()
        elif kind in ("checkbox", "radio"):
            mark = soup.new_tag("span")
            classes = ["picture-check", "picture-" + kind]
            if "btcpay-toggle" in (field.get("class") or []):
                classes.append("picture-toggle")
            if field.has_attr("checked"):
                classes.append("is-on")
            if field.has_attr("disabled"):
                classes.append("is-off-limits")
            mark["class"] = classes
            holder = field.parent
            if holder is not None and "form-check" in (holder.get("class") or []):
                holder["class"] = holder["class"] + ["picture-holds-toggle" if "picture-toggle" in classes else "picture-holds-check"]
            field.replace_with(mark)
        elif kind in ("text", "number", "password", "email", "url", "search", "datetime-local", "date"):
            box = soup.new_tag("div")
            box["class"] = (field.get("class") or []) + ["picture-input"]
            value = field.get("value") or ""
            if kind == "password" and value:
                value = "\u2022" * min(len(value), 16)
            if value:
                box.string = value
            else:
                hint = soup.new_tag("span")
                hint["class"] = ["picture-placeholder"]
                hint.string = field.get("placeholder") or "\u00a0"
                box.append(hint)
            field.replace_with(box)


CONTROLS_CSS = """
.picture-input, .picture-select, .picture-textarea { display: block; min-height: 38px; line-height: 1.5; overflow: hidden; white-space: nowrap; }
.picture-textarea { white-space: pre-wrap; min-height: 76px; }
.picture-placeholder { color: var(--btcpay-form-placeholder, var(--btcpay-body-text-muted)); }
.picture-select { background-image: none; position: relative; }
.picture-select::after { content: ""; position: absolute; right: 14px; top: 15px; border: 5px solid transparent; border-top-color: var(--btcpay-body-text-muted); }
.input-group > .picture-input { flex: 1 1 auto; width: 1%; }
.picture-select.w-auto, .picture-input.w-auto { display: table; min-width: 6em; padding-right: 2.5rem; }
.d-flex > div > .picture-input { min-width: 16em; }
.d-flex > div > .form-label { white-space: nowrap; }
.picture-check { display: inline-block; flex-shrink: 0; width: 16px; height: 16px; margin-right: 8px; vertical-align: -3px; border: 1px solid var(--btcpay-form-border, #8b98a5); background: var(--btcpay-form-bg, #fff); border-radius: 4px; }
.picture-radio { border-radius: 50%; }
.picture-check.is-on { background: var(--btcpay-primary); border-color: var(--btcpay-primary); }
.picture-check.picture-checkbox.is-on::after { content: ""; display: block; width: 5px; height: 9px; margin: 1px 0 0 5px; border: solid #fff; border-width: 0 2px 2px 0; transform: rotate(45deg); }
.picture-radio.is-on { background: #fff; border: 5px solid var(--btcpay-primary); }
.picture-toggle { width: 40px; height: 22px; border-radius: 11px; border: 0; background: var(--btcpay-toggle-bg, #ced4da); position: relative; vertical-align: -6px; }
.picture-toggle::after, .picture-check.picture-toggle.is-on::after { content: ""; display: block; position: absolute; top: 3px; left: 3px; width: 16px; height: 16px; margin: 0; border: 0; border-radius: 50%; background: #fff; transform: none; }
.picture-check.picture-toggle.is-on { background: var(--btcpay-primary); }
.picture-check.picture-toggle.is-on::after { left: 21px; }
.form-check { padding-left: 0 !important; }
.form-check.picture-holds-check { padding-left: 26px !important; }
.form-check.picture-holds-check > .picture-check { float: left; margin: 3px 0 0 -26px; }
.form-check.picture-holds-toggle { padding-left: 52px !important; }
.form-check.picture-holds-toggle > .picture-toggle { float: left; margin: 0 0 0 -52px; }
.picture-legend { display: block; }
"""


def gradient_in_user_space(address):
    """An SVG drawing in an address that holds the drawing itself, with every colour gradient of a
    rectangle said in the drawing's own units. A gradient is said in fractions of the shape it fills
    unless it says otherwise, and the layout engine paints such a gradient only at some places of a
    page: the plugin's mark lost its dark background on the QR code. Said in the drawing's units, the
    same gradient is painted everywhere. Anything else comes back as it was."""
    head, comma, drawing = address.partition(",")
    if not comma or not head.startswith("data:image/svg+xml") or head.endswith(";base64"):
        return address
    svg = "http://www.w3.org/2000/svg"
    try:
        root = ElementTree.fromstring(unquote(drawing))
    except ElementTree.ParseError:
        return address
    said = False
    for gradient in root.iter("{%s}linearGradient" % svg):
        filled = [shape for shape in root.iter() if shape.get("fill") == "url(#%s)" % gradient.get("id")]
        if gradient.get("gradientUnits") or gradient.get("gradientTransform") or len(filled) != 1 or filled[0].tag != "{%s}rect" % svg:
            continue
        try:
            left, top, width, height = (float(filled[0].get(name, "0")) for name in ("x", "y", "width", "height"))
            ends = [float(gradient.get(name, default)) for name, default in (("x1", "0"), ("y1", "0"), ("x2", "1"), ("y2", "0"))]
        except ValueError:
            continue
        for name, start, length, part in (("x1", left, width, ends[0]), ("y1", top, height, ends[1]), ("x2", left, width, ends[2]), ("y2", top, height, ends[3])):
            gradient.set(name, "%g" % (start + length * part))
        gradient.set("gradientUnits", "userSpaceOnUse")
        said = True
    if not said:
        return address
    ElementTree.register_namespace("", svg)
    return head + "," + quote(ElementTree.tostring(root, encoding="unicode"))


def checkout_markup(source):
    """The plugin's checkout component as a browser would have built it from the saved page: Vue renders
    the page's template with the page's data (scripts/guide-checkout/render.js). The answer is a page
    like the saved ones: the component's markup is its content, and the partial's style blocks stand
    beside it."""
    done = subprocess.run(["node", str(CHECKOUT_RENDER), str(source)], capture_output=True, text=True, encoding="utf-8")
    if done.returncode != 0:
        raise SystemExit(f"{source.name}: the checkout component could not be rendered.\n{done.stderr.strip()}")
    soup = BeautifulSoup(done.stdout, "html.parser")
    styles = "".join(str(style.extract()) for style in soup.find_all("style"))
    # A button that cannot be pressed is drawn paler. The pictures draw every button as a plain box, which
    # cannot be switched off, so such a button gets the class Bootstrap has for the same look.
    for button in soup.find_all("button", disabled=True):
        button["class"] = (button.get("class") or []) + ["disabled"]
    for image in soup.find_all("img", src=True):
        image["src"] = gradient_in_user_space(image["src"])
    return f"{styles}<main>{soup}</main>"


def document(text, options, symbols, sheets):
    soup = BeautifulSoup(text, "html.parser")
    main = soup.find("main") or soup.find("body") or soup
    for selector in filter(None, (s.strip() for s in options.get("drop", "").split("|"))):
        for element in main.select(selector):
            element.decompose()
    for element in main.find_all(["script", "template"]):
        element.decompose()
    if options.get("only"):
        parts = []
        for selector in filter(None, (s.strip() for s in options["only"].split("|"))):
            element = main.select_one(selector)
            if element is None:
                raise SystemExit(f"nothing on the page matches {selector!r}")
            parts.append(element)
        holder = soup.new_tag("div")
        for element in parts:
            part = soup.new_tag("div")
            part["class"] = ["only-part"]
            part.append(element.extract())
            holder.append(part)
        soup.append(holder)
        main = holder
    inline_icons(main, symbols)
    plain_controls(main)
    body = main.decode_contents() if main.name in ("main", "body", "[document]") else main.decode()
    width = int(options.get("width", 960))
    frame = options.get("frame", "page")
    css = BASE_CSS % {"viewport": VIEWPORT, "width": width} + CONTROLS_CSS
    if frame == "menu":
        # The two elements BTCPay Server's layout and its menu put around the menu's parts
        # (Views/Shared/_Layout.cshtml, Components/MainNav/Default.cshtml). The panel is as wide as
        # BTCPay Server's side menu unless the picture names a width.
        css += MENU_CSS
        wide = f' style="--sidebar-width: {width}px"' if "width" in options else ""
        inner = (f'<header id="mainMenu" class="btcpay-header d-flex flex-column"{wide}>'
                 f'<nav id="mainNav" class="d-flex flex-column justify-content-between">{body}</nav></header>')
    elif frame == "bare":
        inner = f'<div style="padding: 24px; width: {width}px">{body}</div>'
    elif frame == "checkout":
        # The elements BTCPay Server's checkout page puts around the component of a payment method
        # (Views/UIInvoice/Checkout.cshtml), and the sheet that page loads after the others. The plugin's
        # own style blocks follow, also where "only" cut the picture to a part of the component. The
        # column is as wide as the checkout's sheet makes it unless the picture names a width. The width
        # is said in a rule after the sheet's own: where the sheet gives the element a value, the layout
        # engine kept it against the same value in a style attribute.
        css += CHECKOUT_CSS + "".join(style.get_text() for style in soup.find_all("style"))
        if "width" in options:
            css += f"#Checkout {{ --wrap-max-width: {width}px; }}\n"
        sheets = sheets + [sheet(WWWROOT / CHECKOUT_SHEET)]
        inner = ('<div id="Checkout" class="checkout public-page-wrap"><main class="tile">'
                 f'<section id="payment">{body}</section></main></div>')
    else:
        inner = f'<main id="mainContent"><section>{body}</section></main>'
    styles = "".join(f"<style>{text}</style>" for text in sheets)
    return f'<!DOCTYPE html><html lang="en"><head><meta charset="utf-8">{styles}<style>{css}</style></head><body>{inner}</body></html>'


def picture(source, target, symbols, sheets):
    text = source.read_text(encoding="utf-8")
    options = options_of(text)
    if options.get("frame") == "checkout":
        text = checkout_markup(source)
    html = document(text, options, symbols, sheets)
    with tempfile.TemporaryDirectory() as folder:
        pdf = Path(folder) / "page.pdf"
        HTML(string=html, base_url=WWWROOT.as_uri() + "/").write_pdf(str(pdf))
        raw = Path(folder) / "page"
        subprocess.run(["pdftoppm", "-png", "-r", str(int(96 * SCALE)), "-f", "1", "-l", "1", "-singlefile", str(pdf), str(raw)], check=True)
        # The page's background is cut away around what was drawn, and a narrow edge of it is put back.
        subprocess.run(["convert", str(raw) + ".png", "-trim", "+repage", "-bordercolor", "#f8f9fa", "-border", "18",
                        "-strip", "-define", "png:compression-level=9", str(target)], check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("pages", type=Path, help="the folder with the pages the tests saved")
    parser.add_argument("pictures", type=Path, help="the folder the PNG files are written to")
    parser.add_argument("names", nargs="*", help="only these pictures (file names without .html)")
    arguments = parser.parse_args()
    arguments.pictures.mkdir(parents=True, exist_ok=True)
    symbols = icons()
    sheets = [sheet(WWWROOT / name) for name in SHEETS]
    sources = sorted(arguments.pages.glob("*.html"))
    if arguments.names:
        sources = [s for s in sources if s.stem in arguments.names]
    if not sources:
        raise SystemExit("no saved page was found")
    for source in sources:
        target = arguments.pictures / (source.stem + ".png")
        picture(source, target, symbols, sheets)
        print(f"{target.name}: written")


if __name__ == "__main__":
    main()
