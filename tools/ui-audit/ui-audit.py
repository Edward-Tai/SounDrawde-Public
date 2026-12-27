# -*- coding: utf-8 -*-
"""声渊 UI 一致性检查（规范 §9）

用法：
    python tools/ui-audit/ui-audit.py [仓库 src 路径]

输出：各指标现值 + 阈值判定；任一「硬门槛」不达标 → 退出码 1。
硬门槛（=0）：写死颜色、FontSize 字面量、CornerRadius 字面量、
              Button 的 ControlTemplate 数量（1~5 且全集中在 Themes/Components.xaml）、Panel.ZIndex 字面量、靠左按钮行。
软门槛（警告）：Margin 组合 ≤28 且 ≥95% 落 4px 网格、Padding 组合 ≤14。
"""

import os
import re
import sys

# CI（windows-latest，cp1252 控制台）上 print 中文会 UnicodeEncodeError 直接崩；
# 这里强制标准输出/错误切成 UTF-8，坏字符替换而不是抛异常。
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass
from collections import Counter

DEFAULT_ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                            "..", "..", "src", "SoundVault.App")

# 白名单：工具栏图标簇靠左是正确语义（可在该行加注释 ui-audit: allow-left-buttons）
BUTTON_ROW_ALLOWLIST = set()

HEX_RE = re.compile(r'#[0-9A-Fa-f]{6,8}\b')
CS_COLOR_RE = re.compile(r'Color\.From(?:Argb|Rgb)\s*\(\s*(?:0x[0-9A-Fa-f]+\s*,\s*)+0x[0-9A-Fa-f]+\s*\)')
FONTSIZE_RE = re.compile(r'FontSize\s*=\s*"([0-9.]+)"')
CORNER_RE = re.compile(r'CornerRadius\s*=\s*"([0-9][^"]*)"')
MARGIN_RE = re.compile(r'Margin\s*=\s*"([^"]+)"')
PADDING_RE = re.compile(r'Padding\s*=\s*"([^"]+)"')
ZINDEX_RE = re.compile(r'Panel\.ZIndex\s*=\s*"([0-9]+)"')

BUTTON_TPL_RE2 = re.compile(r'<ControlTemplate[^>]*TargetType\s*=\s*"Button"')
STACK_H_RE = re.compile(r'<StackPanel[^>]*Orientation\s*=\s*"Horizontal"', re.I)
BUTTONISH_RE = re.compile(r'<(Button|ToggleButton)\b', re.I)


def walk(root):
    xaml, cs = [], []
    for base, dirs, files in os.walk(root):
        low = base.lower()
        if os.sep + "obj" in low or os.sep + "bin" in low:
            continue
        for f in files:
            p = os.path.join(base, f)
            if f.endswith(".xaml"):
                xaml.append(p)
            elif f.endswith(".cs"):
                cs.append(p)
    return xaml, cs


def read(p):
    with open(p, encoding="utf-8", errors="replace") as fh:
        return fh.read()


def is_quad_grid(v):
    parts = [p.strip() for p in v.split(",")]
    if len(parts) == 1:
        parts = parts * 4
    if len(parts) == 2:
        parts = [parts[0], parts[1], parts[0], parts[1]]
    try:
        nums = [float(p) for p in parts]
    except ValueError:
        return True  # 资源引用（{DynamicResource ...}）不算违规
    return all(abs(n % 4) < 1e-6 for n in nums)


def main():
    root = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else DEFAULT_ROOT)
    xaml, cs = walk(root)

    hex_hits, cs_color_hits = [], []
    font_hits, corner_hits, zindex_hits = [], [], []
    margins, paddings = Counter(), Counter()
    button_tpl = 0
    button_tpl_outside = []
    button_rows = []

    for p in xaml:
        rel = os.path.relpath(p, root)
        lines = read(p).split("\n")
        in_stack_row = False
        is_theme = ("\\themes\\" in p.lower())
        is_components = (rel.replace("\\", "/").lower() == "themes/components.xaml")
        for i, line in enumerate(lines, 1):
            for m in HEX_RE.findall(line):
                if is_theme:
                    continue
                hex_hits.append((rel, i, m))
            for m in FONTSIZE_RE.findall(line):
                font_hits.append((rel, i, m))
            for m in CORNER_RE.findall(line):
                # 规范 §3.4：单边圆角 a,a,b,b 允许保留字面量（WPF 没有单边 token）
                if len([x for x in m.split(",") if x.strip()]) == 4:
                    continue
                corner_hits.append((rel, i, m))
            for m in ZINDEX_RE.findall(line):
                zindex_hits.append((rel, i, m))
            for m in MARGIN_RE.findall(line):
                if m.strip().startswith("{"):
                    continue
                margins[m] += 1
            for m in PADDING_RE.findall(line):
                if m.strip().startswith("{"):
                    continue
                paddings[m] += 1
            if BUTTON_TPL_RE2.search(line):
                button_tpl += 1
                if not is_components:
                    button_tpl_outside.append((rel, i))
            if STACK_H_RE.search(line):
                # 外层自己靠右/居中的行不算违规（弹窗页脚等）
                row_aligned = bool(re.search(r'HorizontalAlignment\s*=\s*"(Right|Center|Left)"', line))

                # ItemsPanel 里声明的横向 StackPanel（页签条 / 列表项面板）不是"按钮行"
                if "ItemTemplate" in line or "ItemsPanelTemplate" in line:
                    row_aligned = True

                in_stack_row = True
                stack_aligned = row_aligned
            if in_stack_row:
                if BUTTONISH_RE.search(line):
                    # 页签簇（DetailTabButton）与图标工具栏是"靠左是对的"形态，不算违规
                    is_tab = "DetailTabButton" in line
                    if not stack_aligned and not is_tab and "IconBtn" not in line:
                        if "ui-audit: allow-left-buttons" not in line and (rel, i) not in BUTTON_ROW_ALLOWLIST:
                            button_rows.append((rel, i))
                    in_stack_row = False
                elif "</StackPanel" in line:
                    in_stack_row = False

    for p in cs:
        rel = os.path.relpath(p, root)
        # AccentTheme / SurfaceTheme 就是"颜色派生"本身，是唯一来源，不计入违规
        cs_is_palette = p.replace(chr(92), "/").endswith(("Services/AccentTheme.cs", "Services/SurfaceTheme.cs", "Services/Palette.cs"))
        for i, line in enumerate(read(p).split("\n"), 1):
            if cs_is_palette:
                break
            for m in CS_COLOR_RE.findall(line):
                cs_color_hits.append((rel, i))
    total_colors = len(hex_hits) + len(cs_color_hits)

    grid_ok = sum(c for m, c in margins.items() if is_quad_grid(m))
    total_margins = sum(margins.values())
    grid_ratio = (grid_ok / total_margins * 100) if total_margins else 100.0

    hard_fail = []
    warn = []

    def check(cond, label, hard=True):
        if not cond:
            (hard_fail if hard else warn).append(label)

    check(total_colors == 0, "写死颜色 = %d" % total_colors)
    check(len(font_hits) == 0, "FontSize 字面量 = %d" % len(font_hits))
    check(len(corner_hits) == 0, "CornerRadius 字面量 = %d" % len(corner_hits))
    check(1 <= button_tpl <= 5, "Button ControlTemplate = %d（应为 1~5）" % button_tpl)
    check(len(button_tpl_outside) == 0, "散落外档 Button ControlTemplate = %d" % len(button_tpl_outside))
    check(len(zindex_hits) == 0, "Panel.ZIndex 字面量 = %d" % len(zindex_hits))
    check(len(button_rows) == 0, "靠左按钮行 = %d" % len(button_rows))
    check(len(margins) <= 28, "Margin 组合 = %d（应 ≤28）" % len(margins), hard=False)
    check(grid_ratio >= 95.0, "Margin 4px 网格比例 = %.1f%%（应 ≥95%%）" % grid_ratio, hard=False)
    check(len(paddings) <= 14, "Padding 组合 = %d（应 ≤14）" % len(paddings), hard=False)

    out = []
    out.append("声渊 UI 检查（规范 §9）  根目录：" + root)
    out.append("")
    out.append("| 指标 | 现值 | 阈值 |")
    out.append("|---|---|---|")
    out.append("| 写死颜色 | %d | 0 |" % total_colors)
    out.append("| FontSize 字面量 | %d | 0 |" % len(font_hits))
    out.append("| CornerRadius 字面量 | %d | 0 |" % len(corner_hits))
    out.append("| Button ControlTemplate | %d | 1~5 |" % button_tpl)
    out.append("| 散落外档 Button Template | %d | 0 |" % len(button_tpl_outside))
    out.append("| Panel.ZIndex 字面量 | %d | 0 |" % len(zindex_hits))
    out.append("| 靠左按钮行 | %d | 0 |" % len(button_rows))
    out.append("| Margin 组合 | %d | ≤28 |" % len(margins))
    out.append("| Margin 4px 网格 | %.1f%% | ≥95%% |" % grid_ratio)
    out.append("| Padding 组合 | %d | ≤14 |" % len(paddings))
    out.append("")

    if hex_hits or cs_color_hits:
        out.append("写死颜色前 10 处：")
        for rel, i, v in (hex_hits[:5] + [(a, b, "#") for a, b in cs_color_hits[:5]]):
            out.append("  %s:%d  %s" % (rel, i, v))
        out.append("")
    if font_hits:
        out.append("FontSize 字面量前 10 处：")
        for rel, i, v in font_hits[:10]:
            out.append("  %s:%d  %s" % (rel, i, v))
        out.append("")
    if corner_hits:
        out.append("CornerRadius 字面量前 10 处：")
        for rel, i, v in corner_hits[:10]:
            out.append("  %s:%d  %s" % (rel, i, v))
        out.append("")
    if button_tpl_outside:
        out.append("散落于 Themes/Components.xaml 外的 Button ControlTemplate：")
        for rel, i in button_tpl_outside[:10]:
            out.append("  %s:%d" % (rel, i))
        out.append("")
    if button_rows:
        out.append("靠左按钮行：")
        for rel, i in button_rows[:10]:
            out.append("  %s:%d" % (rel, i))
        out.append("")

    if hard_fail:
        out.append("硬门槛未过（退出码 1）：")
        for f in hard_fail:
            out.append("  - " + f)
    else:
        out.append("硬门槛全部通过 ✓")

    if warn:
        out.append("警告：")
        for w in warn:
            out.append("  - " + w)

    text = "\n".join(out)
    print(text)

    os.makedirs(os.path.join(os.path.dirname(os.path.abspath(__file__)), "out"), exist_ok=True)
    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "out", "ui-audit.txt"),
              "w", encoding="utf-8") as fh:
        fh.write(text + "\n")

    return 1 if hard_fail else 0


if __name__ == "__main__":
    sys.exit(main())
