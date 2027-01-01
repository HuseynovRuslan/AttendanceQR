"""Makes public/fonts/panel-signs.woff2: Lucide's line icons on the places of the emoji that the panel's pages use.

A page may go on writing «📷»; the panel's font list names this small font first, so the browser draws a camera icon
in the colour of the words beside it (see the end of src/fonts.css).

How to run it (needs `pip install fonttools brotli` and an unpacked copy of the npm package «lucide-static»):

    python scripts/panel-signs.py <lucide-static folder> public/fonts/panel-signs.woff2

To add a sign: write its line into ICON_OF_SIGN, run the script, and put the «range» it prints into the
unicode-range of 'Panel Signs' in src/fonts.css.
"""
import json
import sys

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.transformPen import TransformPen
from fontTools.pens.ttGlyphPen import TTGlyphPen
from fontTools.ttLib import TTFont

# The sign a page writes -> the name of the icon at https://lucide.dev/icons
ICON_OF_SIGN = {
    '📷': 'camera', '📸': 'camera', '⚠': 'triangle-alert', '👥': 'users', '👁': 'eye', '📋': 'clipboard-list',
    '📍': 'map-pin', '🔍': 'search', '🌙': 'moon', '🎂': 'cake', '🎉': 'party-popper', '📥': 'download',
    '📄': 'file-text', '🕒': 'clock', '🔄': 'refresh-cw', '🗓': 'calendar-days', '📅': 'calendar', '🎯': 'target',
    '🚪': 'log-out', '🏢': 'building-2', '🙋': 'hand', '🚶': 'user-x', '⚡': 'zap', '✋': 'hand', '📞': 'phone',
    '🗺': 'map', '☑': 'square-check', '☐': 'square', '✅': 'circle-check', '⏱': 'timer', '⏳': 'hourglass',
    '✕': 'x', '✖': 'x', '✓': 'check', '⛶': 'maximize', '📵': 'phone-off', '🤖': 'smartphone',
    '\uf8ff': 'smartphone', '👤': 'user', '☀': 'sun', '⭐': 'star', '🗑': 'trash-2', '➡': 'arrow-right',
    '📡': 'satellite-dish', '📴': 'wifi-off', '🏆': 'trophy', '🎭': 'eye', '📣': 'megaphone', '🔒': 'lock',
    '🖼': 'image', '🔔': 'bell', '＋': 'plus', '←': 'arrow-left', '→': 'arrow-right', '↑': 'arrow-up', '↓': 'arrow-down',
}

UNITS_PER_EM = 1000
ICON_WIDTH = 1180          # an icon is a little larger (1.18) than the text around it
MIDDLE_OF_A_CAPITAL = 350  # the icon stands on this height, so it sits level with the words

# An invisible character that often follows an emoji and asks for its coloured picture. It must take no room.
VARIATION_SELECTOR = 0xFE0F


def empty_glyph():
    return TTGlyphPen(None).glyph()


def draw_icons(lucide_folder):
    """Returns the glyphs by name, and the glyph name of every character."""
    lucide = TTFont(f'{lucide_folder}/font/lucide.ttf')
    with open(f'{lucide_folder}/font/codepoints.json') as file:
        code_of_icon = json.load(file)
    glyph_of_code = lucide.getBestCmap()
    lucide_glyphs = lucide.getGlyphSet()

    scale = ICON_WIDTH / lucide['head'].unitsPerEm
    lift = MIDDLE_OF_A_CAPITAL - ICON_WIDTH / 2

    glyphs = {'.notdef': empty_glyph(), 'vs16': empty_glyph()}
    glyph_of_character = {VARIATION_SELECTOR: 'vs16'}
    for sign, icon in ICON_OF_SIGN.items():
        name = icon.replace('-', '_')
        if name not in glyphs:
            pen = TTGlyphPen(None)
            lucide_glyphs[glyph_of_code[code_of_icon[icon]]].draw(TransformPen(pen, (scale, 0, 0, scale, 0, lift)))
            glyphs[name] = pen.glyph()
        glyph_of_character[ord(sign)] = name
    return glyphs, glyph_of_character


def build_font(glyphs, glyph_of_character):
    builder = FontBuilder(UNITS_PER_EM, isTTF=True)
    builder.setupGlyphOrder(list(glyphs))
    with_selector = [(code, VARIATION_SELECTOR, name) for code, name in glyph_of_character.items() if code != VARIATION_SELECTOR]
    builder.setupCharacterMap(glyph_of_character, uvs=with_selector)
    builder.setupGlyf(glyphs)

    drawn = builder.font['glyf']
    metrics = {}
    for name in glyphs:
        is_icon = name not in ('.notdef', 'vs16')
        left_edge = drawn[name].xMin if drawn[name].numberOfContours else 0
        metrics[name] = (ICON_WIDTH if is_icon else 0, left_edge)
    builder.setupHorizontalMetrics(metrics)

    # Lower than the panel's typeface, so a line with an icon is no taller than a line without.
    builder.setupHorizontalHeader(ascent=800, descent=-200)
    builder.setupOS2(sTypoAscender=800, sTypoDescender=-200, usWinAscent=800, usWinDescent=200)
    builder.setupNameTable({
        'familyName': 'Panel Signs',
        'styleName': 'Regular',
        'licenseDescription': 'Lucide, ISC licence, https://lucide.dev/license',
    })
    builder.setupPost()
    builder.font.flavor = 'woff2'
    return builder


def main():
    lucide_folder, out_file = sys.argv[1:]
    glyphs, glyph_of_character = draw_icons(lucide_folder)
    build_font(glyphs, glyph_of_character).save(out_file)
    print(len(glyphs) - 2, 'icons; range', ', '.join(f'U+{code:X}' for code in sorted(glyph_of_character)))


if __name__ == '__main__':
    main()
