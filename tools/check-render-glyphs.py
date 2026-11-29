# 校验：界面可渲染文本里的每个中文字，内嵌字体子集里都要有对应字形。
#
# 用法：python tools/check-render-glyphs.py
# 退出码 0 = 全部可渲染；1 = 有缺字（会列出来源与字符）。
#
# 0.7.0 踩过一次：新增文案含「材」「牵」等字，字体子集里没有 →
# InterfacePolishUiTests 直接报 Missing catalog glyph，界面上是一个空白方块。

import json
import pathlib
import sys
import xml.etree.ElementTree as ET

from fontTools.ttLib import TTFont

ROOT = pathlib.Path(__file__).resolve().parent.parent
FONT = ROOT / "FpsTune.Wpf/Assets/Fonts/FpsTuneText-Regular.ttf"
CATALOG = ROOT / "catalog/catalog.json"
STRINGS = ROOT / "FpsTune.Wpf/Resources/Strings.zh-CN.xaml"

CJK_MIN, CJK_MAX = 0x2E80, 0x9FFF


def glyphs(path):
    font = TTFont(path, fontNumber=0)
    return set(font.getBestCmap())


def needs_render_check(ch):
    code = ord(ch)
    if code < 0x20 or ch in "\r\n\t":
        return False
    # 只关心中文与全角标点：ASCII 一定有。
    return code >= CJK_MIN or 0x3000 <= code <= 0x303F or 0xFF00 <= code <= 0xFF60


def collect():
    """(来源, 文本) 列表，只收界面真的会画出来的字符串。"""
    out = []
    catalog = json.loads(CATALOG.read_text(encoding="utf-8-sig"))
    for item in catalog["items"]:
        iid = item.get("id", "?")
        for key in ("name", "description", "sideEffect"):
            if isinstance(item.get(key), str):
                out.append((f"catalog:{iid}.{key}", item[key]))

    tree = ET.parse(STRINGS)
    for node in tree.getroot():
        key = node.get("{http://schemas.microsoft.com/winfx/2006/xaml}Key")
        if key and node.text:
            out.append((f"strings:{key}", node.text))
    return out


def main():
    # Windows 控制台默认 GBK，中文提示会变成乱码；统一切到 UTF-8。
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    have = glyphs(FONT)
    missing = {}
    for source, text in collect():
        for ch in text:
            if needs_render_check(ch) and ord(ch) not in have:
                missing.setdefault(ch, set()).add(source)

    if not missing:
        print("OK: 可渲染文本没有缺字。")
        return 0

    print(f"FAIL: {len(missing)} 个字符在内嵌字体里没有字形")
    for ch, sources in sorted(missing.items()):
        sample = ", ".join(sorted(sources)[:4])
        print(f"  U+{ord(ch):04X} {ch}  <- {sample}")
    return 1


if __name__ == "__main__":
    sys.exit(main())
