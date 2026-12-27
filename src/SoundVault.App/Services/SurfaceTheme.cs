using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SoundVault.App.Services;

/// <summary>
/// 面板"玻璃强度"、圆角倍率与胶囊立体样式：
/// 把主题里那几组半透明叠层的 alpha 统一按比例缩放，并统一产生全站 ClickPill / ClickPillOn 的 6 套冻结笔刷。
/// 关键点：**基准色来自当前主题**（深色是白色叠层、浅色是深色墨叠层），不能写死成白色，
/// 否则浅色模式下边框变成"白底上的白线"，整片界面看不见边（v0.18.2 修）。
/// </summary>
public static class SurfaceTheme
{
    public const double Default = 0.5;
    public const double DefaultRadius = 1.0;
    public const string DefaultPillStyle = "bevel";

    public static readonly string[] PillStyles = { "flat", "bevel", "keycap", "glass", "tactile", "metal" };

    internal sealed record PillBrushSet(
        Brush Bg,
        Brush HoverBg,
        Brush Border,
        Thickness BorderThickness,
        Brush OnBg,
        Brush OnHoverBg,
        Brush OnBorder,
        Thickness OnBorderThickness);

    private static readonly string[] Keys =
    {
        "PanelBg", "PanelBorder", "CardBg", "CardHover", "CardBorder",
        "HoverBg", "SearchBg", "ToolbarBg", "PillHoverBg",
        "SurfaceRaised", "BorderSubtle", "BorderStrong"
    };

    private static readonly (string Key, double Value)[] Radii =
    {
        ("R6", 6), ("R7", 7), ("R8", 8), ("R9", 9), ("R10", 10), ("R12", 12)
    };

    private static readonly Dictionary<string, Color> Baseline = new(StringComparer.Ordinal);

    public static double Current { get; private set; } = Default;
    public static double Radius { get; private set; } = DefaultRadius;
    public static string PillStyle { get; private set; } = DefaultPillStyle;

    public static string NormalizePillStyle(string? style)
    {
        if (string.IsNullOrWhiteSpace(style)) return DefaultPillStyle;
        string s = style.Trim().ToLowerInvariant();
        foreach (var valid in PillStyles)
            if (string.Equals(s, valid, StringComparison.Ordinal))
                return valid;
        return DefaultPillStyle;
    }

    /// <summary>换主题后调用：把主题自带的颜色记成基准色。</summary>
    public static void SetBaseline(ResourceDictionary theme)
    {
        Baseline.Clear();
        foreach (var key in Keys)
        {
            if (theme[key] is SolidColorBrush b) Baseline[key] = b.Color;
        }
    }

    /// <summary>强度 0–1、圆角倍率 0–1.6（1 = 设计原值）。</summary>
    public static void Apply(double strength, double radiusScale)
    {
        Current = Math.Clamp(strength, 0, 1);
        Radius = Math.Clamp(radiusScale, 0, 1.6);

        var res = Application.Current?.Resources;
        if (res is null) return;

        // 0 → ×0.35（很透）  0.5 → ×1.0（主题原值）  1 → ×1.65（很实）
        double factor = 0.35 + 1.3 * Current;

        foreach (var key in Keys)
        {
            if (!Baseline.TryGetValue(key, out var baseColor)) continue;

            byte a = (byte)Math.Clamp(Math.Round(baseColor.A * factor), 0, 255);
            var brush = new SolidColorBrush(Color.FromArgb(a, baseColor.R, baseColor.G, baseColor.B));
            brush.Freeze();
            res[key] = brush;
        }

        foreach (var (key, value) in Radii)
            res[key] = new CornerRadius(Math.Round(value * Radius, 1));

        RefreshPillStyle();
    }

    /// <summary>同時套用面板強度、圓角倍率與膠囊立體樣式。</summary>
    public static void Apply(double strength, double radiusScale, string? pillStyle)
    {
        PillStyle = NormalizePillStyle(pillStyle);
        Apply(strength, radiusScale);
    }

    /// <summary>僅切換膠囊立體樣式並立即寫入 Application.Resources。</summary>
    public static void ApplyPillStyle(string? style)
    {
        PillStyle = NormalizePillStyle(style);
        RefreshPillStyle();
    }

    /// <summary>依目前主題、強調色與面板強度重算膠囊筆刷。</summary>
    public static void RefreshPillStyle()
    {
        var res = Application.Current?.Resources;
        if (res is null) return;

        bool isDark = AccentTheme.IsDarkSkin;
        Color accentBase = AccentTheme.Base;
        Color accentFill = AccentTheme.Fill(accentBase);

        var set = BuildPillBrushes(PillStyle, isDark, Current, accentBase, accentFill);
        res["PillBg"] = set.Bg;
        res["PillHoverBg"] = set.HoverBg;
        res["PillBorder"] = set.Border;
        res["PillBorderThickness"] = set.BorderThickness;
        res["PillOnBg"] = set.OnBg;
        res["PillOnHoverBg"] = set.OnHoverBg;
        res["PillOnBorder"] = set.OnBorder;
        res["PillOnBorderThickness"] = set.OnBorderThickness;
    }

    internal static PillBrushSet BuildPillBrushes(string? style, bool isDark, double strength, Color accentBase, Color accentFill)
    {
        string s = NormalizePillStyle(style);
        double clamped = Math.Clamp(strength, 0, 1);
        double factor = 0.35 + 1.3 * clamped;

        byte ScaleAlpha(byte baseA) => (byte)Math.Clamp(Math.Round(baseA * factor), 0, 255);
        byte ScaleAlphaClamped(byte baseA, byte minA, byte maxA) => (byte)Math.Clamp(Math.Round(baseA * factor), minA, maxA);

        static SolidColorBrush Solid(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static LinearGradientBrush Grad(Point start, Point end, params (double Offset, Color Color)[] stops)
        {
            var g = new LinearGradientBrush { StartPoint = start, EndPoint = end };
            foreach (var (off, col) in stops)
                g.GradientStops.Add(new GradientStop(col, off));
            g.Freeze();
            return g;
        }

        static Color Blend(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromArgb(
                (byte)Math.Round(a.A + (b.A - a.A) * t),
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        var vStart = new Point(0, 0);
        var vEnd = new Point(0, 1);
        var dStart = new Point(0, 0);
        var dEnd = new Point(1, 1);

        if (s == "flat")
        {
            Color bg = isDark ? Color.FromArgb(ScaleAlpha(0x14), 0xFF, 0xFF, 0xFF) : Color.FromArgb(ScaleAlpha(0xB8), 0xFF, 0xFF, 0xFF);
            Color hv = isDark ? Color.FromArgb(ScaleAlpha(0x26), 0xFF, 0xFF, 0xFF) : Color.FromArgb(ScaleAlpha(0x14), 0x00, 0x00, 0x00);
            Color bd = isDark ? Color.FromArgb(ScaleAlpha(0x14), 0xFF, 0xFF, 0xFF) : Color.FromArgb(ScaleAlpha(0x2E), 0x00, 0x00, 0x00);
            Color onBg = Color.FromArgb(0x24, accentFill.R, accentFill.G, accentFill.B);
            Color onHv = Color.FromArgb(0x3A, accentFill.R, accentFill.G, accentFill.B);
            Color onBd = Color.FromArgb(isDark ? (byte)0x80 : (byte)0xFF, accentBase.R, accentBase.G, accentBase.B);
            return new PillBrushSet(
                Solid(bg), Solid(hv), Solid(bd), new Thickness(1),
                Solid(onBg), Solid(onHv), Solid(onBd), new Thickness(1));
        }

        if (s == "bevel")
        {
            if (isDark)
            {
                return new PillBrushSet(
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x22, 0x10, 0x38), 0xFF, 0xFF, 0xFF)),
                        (0.55, Color.FromArgb(ScaleAlphaClamped(0x10, 0x08, 0x22), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x0A, 0x04, 0x16), 0xFF, 0xFF, 0xFF))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x32, 0x1E, 0x4A), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x1A, 0x0F, 0x2E), 0xFF, 0xFF, 0xFF))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF)),
                        (0.45, Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(0x75, 0x00, 0x00, 0x00))),
                    new Thickness(1),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x3E, accentFill.R, accentFill.G, accentFill.B)),
                        (1.0, Color.FromArgb(0x1C, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x52, accentFill.R, accentFill.G, accentFill.B)),
                        (1.0, Color.FromArgb(0x28, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0xCC, accentBase.R, accentBase.G, accentBase.B)),
                        (0.55, Color.FromArgb(0x80, accentBase.R, accentBase.G, accentBase.B)),
                        (1.0, Color.FromArgb(0x52, accentBase.R, accentBase.G, accentBase.B))),
                    new Thickness(1));
            }
            return new PillBrushSet(
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromArgb(0xFF, 0xEE, 0xF2, 0xF8))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF2))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)),
                    (0.45, Color.FromArgb(0x28, 0x0F, 0x17, 0x2A)),
                    (1.0, Color.FromArgb(0x42, 0x0F, 0x17, 0x2A))),
                new Thickness(1),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x42, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x1E, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x56, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x2C, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xDC, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x8A, accentFill.R, accentFill.G, accentFill.B))),
                new Thickness(1));
        }

        if (s == "keycap")
        {
            var thick = new Thickness(1, 1, 1, 2);
            if (isDark)
            {
                Color baseTop = Color.FromRgb(0x33, 0x3B, 0x49);
                Color baseMid = Color.FromRgb(0x24, 0x29, 0x34);
                Color baseBot = Color.FromRgb(0x1E, 0x23, 0x2D);
                Color onTop = Blend(baseTop, accentBase, 0.34);
                Color onMid = Blend(baseMid, accentFill, 0.24);
                Color onBot = Blend(baseBot, accentFill, 0.16);
                return new PillBrushSet(
                    Grad(vStart, vEnd, (0.0, baseTop), (0.55, baseMid), (1.0, baseBot)),
                    Grad(vStart, vEnd, (0.0, Color.FromRgb(0x3D, 0x46, 0x56)), (0.55, Color.FromRgb(0x2B, 0x31, 0x3F)), (1.0, Color.FromRgb(0x24, 0x29, 0x36))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF)),
                        (0.35, Color.FromArgb(0xFF, 0x0E, 0x11, 0x18)),
                        (1.0, Color.FromArgb(0xFF, 0x08, 0x0A, 0x10))),
                    thick,
                    Grad(vStart, vEnd, (0.0, onTop), (0.60, onMid), (1.0, onBot)),
                    Grad(vStart, vEnd, (0.0, Blend(onTop, Colors.White, 0.10)), (0.60, Blend(onMid, Colors.White, 0.06)), (1.0, onBot)),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0xE8, accentBase.R, accentBase.G, accentBase.B)),
                        (0.50, Color.FromArgb(0x9E, accentBase.R, accentBase.G, accentBase.B)),
                        (1.0, Color.FromArgb(0xFF, 0x09, 0x0E, 0x13))),
                    thick);
            }
            Color lTop = Color.FromRgb(0xFF, 0xFF, 0xFF);
            Color lMid = Color.FromRgb(0xEC, 0xEF, 0xF5);
            Color lBot = Color.FromRgb(0xDF, 0xE4, 0xEE);
            Color loTop = Blend(lTop, accentBase, 0.34);
            Color loBot = Blend(lBot, accentBase, 0.20);
            return new PillBrushSet(
                Grad(vStart, vEnd, (0.0, lTop), (0.58, lMid), (1.0, lBot)),
                Grad(vStart, vEnd, (0.0, lTop), (0.58, Color.FromRgb(0xE3, 0xE8, 0xF1)), (1.0, Color.FromRgb(0xD4, 0xDB, 0xE7))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                    (0.35, Color.FromArgb(0x42, 0x0F, 0x17, 0x2A)),
                    (1.0, Color.FromArgb(0x5C, 0x0F, 0x17, 0x2A))),
                thick,
                Grad(vStart, vEnd, (0.0, loTop), (1.0, loBot)),
                Grad(vStart, vEnd, (0.0, Blend(loTop, Colors.White, 0.14)), (1.0, loBot)),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                    (0.45, Color.FromArgb(0xB0, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0xA0, accentFill.R, accentFill.G, accentFill.B))),
                thick);
        }

        if (s == "glass")
        {
            if (isDark)
            {
                return new PillBrushSet(
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x30, 0x1A, 0x48), 0xFF, 0xFF, 0xFF)),
                        (0.52, Color.FromArgb(ScaleAlphaClamped(0x10, 0x08, 0x20), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x08, 0x04, 0x12), 0xFF, 0xFF, 0xFF))),
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x40, 0x26, 0x58), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x1A, 0x0E, 0x2A), 0xFF, 0xFF, 0xFF))),
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(0x58, 0xFF, 0xFF, 0xFF)),
                        (0.50, Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(0x0E, 0xFF, 0xFF, 0xFF))),
                    new Thickness(1),
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(0x52, accentFill.R, accentFill.G, accentFill.B)),
                        (1.0, Color.FromArgb(0x1A, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(0x66, accentFill.R, accentFill.G, accentFill.B)),
                        (1.0, Color.FromArgb(0x28, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(dStart, dEnd,
                        (0.0, Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)),
                        (0.55, Color.FromArgb(0x8C, accentBase.R, accentBase.G, accentBase.B)),
                        (1.0, Color.FromArgb(0x55, accentBase.R, accentBase.G, accentBase.B))),
                    new Thickness(1));
            }
            return new PillBrushSet(
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0xEE, 0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF))),
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF))),
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)),
                    (0.55, Color.FromArgb(0x26, 0x0F, 0x17, 0x2A)),
                    (1.0, Color.FromArgb(0x36, 0x0F, 0x17, 0x2A))),
                new Thickness(1),
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0x52, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x24, accentBase.R, accentBase.G, accentBase.B))),
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0x66, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x30, accentBase.R, accentBase.G, accentBase.B))),
                Grad(dStart, dEnd,
                    (0.0, Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                    (0.55, Color.FromArgb(0x90, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x70, accentFill.R, accentFill.G, accentFill.B))),
                new Thickness(1));
        }

        if (s == "tactile")
        {
            if (isDark)
            {
                return new PillBrushSet(
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x22, 0x10, 0x36), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x0E, 0x06, 0x1E), 0xFF, 0xFF, 0xFF))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(ScaleAlphaClamped(0x30, 0x1C, 0x48), 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(ScaleAlphaClamped(0x18, 0x0C, 0x2C), 0xFF, 0xFF, 0xFF))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
                        (0.50, Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
                        (1.0, Color.FromArgb(0x88, 0x00, 0x00, 0x00))),
                    new Thickness(1),
                    // 開啟態：內凹壓入感（上暗下亮反轉）
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x6E, 0x00, 0x00, 0x00)),
                        (1.0, Color.FromArgb(0x24, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0x5A, 0x00, 0x00, 0x00)),
                        (1.0, Color.FromArgb(0x34, accentFill.R, accentFill.G, accentFill.B))),
                    Grad(vStart, vEnd,
                        (0.0, Color.FromArgb(0xB4, 0x00, 0x00, 0x00)),
                        (0.55, Color.FromArgb(0x62, accentBase.R, accentBase.G, accentBase.B)),
                        (1.0, Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))),
                    new Thickness(1));
            }
            return new PillBrushSet(
                Grad(vStart, vEnd,
                    (0.0, Color.FromRgb(0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromRgb(0xEE, 0xF2, 0xF7))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromRgb(0xFF, 0xFF, 0xFF)),
                    (1.0, Color.FromRgb(0xE4, 0xEA, 0xF2))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                    (0.50, Color.FromArgb(0x26, 0x0F, 0x17, 0x2A)),
                    (1.0, Color.FromArgb(0x4A, 0x0F, 0x17, 0x2A))),
                new Thickness(1),
                // 淺色開啟態：內凹壓入感（上墨影下亮白）
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x30, 0x0F, 0x17, 0x2A)),
                    (0.32, Color.FromArgb(0x24, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x16, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x28, 0x0F, 0x17, 0x2A)),
                    (1.0, Color.FromArgb(0x2C, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x58, 0x0F, 0x17, 0x2A)),
                    (0.55, Color.FromArgb(0x80, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0xEC, 0xFF, 0xFF, 0xFF))),
                new Thickness(1));
        }

        // metal — 4-stop 金屬微弧
        if (isDark)
        {
            Color m0 = Color.FromRgb(0x3A, 0x42, 0x52);
            Color m1 = Color.FromRgb(0x2B, 0x31, 0x3E);
            Color m2 = Color.FromRgb(0x20, 0x25, 0x30);
            Color m3 = Color.FromRgb(0x29, 0x2F, 0x3B);
            return new PillBrushSet(
                Grad(vStart, vEnd, (0.0, m0), (0.36, m1), (0.62, m2), (1.0, m3)),
                Grad(vStart, vEnd,
                    (0.0, Color.FromRgb(0x44, 0x4E, 0x60)),
                    (0.36, Color.FromRgb(0x33, 0x3A, 0x49)),
                    (0.62, Color.FromRgb(0x26, 0x2C, 0x38)),
                    (1.0, Color.FromRgb(0x31, 0x38, 0x47))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)),
                    (0.45, Color.FromArgb(0xA6, 0x00, 0x00, 0x00)),
                    (1.0, Color.FromArgb(0xC0, 0x00, 0x00, 0x00))),
                new Thickness(1),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x70, accentBase.R, accentBase.G, accentBase.B)),
                    (0.40, Color.FromArgb(0x3D, accentFill.R, accentFill.G, accentFill.B)),
                    (0.68, Color.FromArgb(0x24, accentFill.R, accentFill.G, accentFill.B)),
                    (1.0, Color.FromArgb(0x42, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x84, accentBase.R, accentBase.G, accentBase.B)),
                    (0.40, Color.FromArgb(0x4E, accentFill.R, accentFill.G, accentFill.B)),
                    (0.68, Color.FromArgb(0x32, accentFill.R, accentFill.G, accentFill.B)),
                    (1.0, Color.FromArgb(0x52, accentBase.R, accentBase.G, accentBase.B))),
                Grad(vStart, vEnd,
                    (0.0, Color.FromArgb(0x74, 0xFF, 0xFF, 0xFF)),
                    (0.45, Color.FromArgb(0xB8, accentBase.R, accentBase.G, accentBase.B)),
                    (1.0, Color.FromArgb(0x90, accentBase.R, accentBase.G, accentBase.B))),
                new Thickness(1));
        }
        return new PillBrushSet(
            Grad(vStart, vEnd,
                (0.0, Color.FromRgb(0xFF, 0xFF, 0xFF)),
                (0.38, Color.FromRgb(0xE7, 0xEC, 0xF3)),
                (0.64, Color.FromRgb(0xD8, 0xDF, 0xE9)),
                (1.0, Color.FromRgb(0xE9, 0xEE, 0xF5))),
            Grad(vStart, vEnd,
                (0.0, Color.FromRgb(0xFF, 0xFF, 0xFF)),
                (0.38, Color.FromRgb(0xDF, 0xE5, 0xEF)),
                (0.64, Color.FromRgb(0xCF, 0xD7, 0xE3)),
                (1.0, Color.FromRgb(0xE2, 0xE8, 0xF1))),
            Grad(vStart, vEnd,
                (0.0, Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                (0.45, Color.FromArgb(0x46, 0x0F, 0x17, 0x2A)),
                (1.0, Color.FromArgb(0x58, 0x0F, 0x17, 0x2A))),
            new Thickness(1),
            Grad(vStart, vEnd,
                (0.0, Color.FromArgb(0x7A, accentBase.R, accentBase.G, accentBase.B)),
                (0.44, Color.FromArgb(0x42, accentBase.R, accentBase.G, accentBase.B)),
                (0.70, Color.FromArgb(0x2E, accentBase.R, accentBase.G, accentBase.B)),
                (1.0, Color.FromArgb(0x4C, accentBase.R, accentBase.G, accentBase.B))),
            Grad(vStart, vEnd,
                (0.0, Color.FromArgb(0x8E, accentBase.R, accentBase.G, accentBase.B)),
                (0.44, Color.FromArgb(0x54, accentBase.R, accentBase.G, accentBase.B)),
                (0.70, Color.FromArgb(0x3A, accentBase.R, accentBase.G, accentBase.B)),
                (1.0, Color.FromArgb(0x5A, accentBase.R, accentBase.G, accentBase.B))),
            Grad(vStart, vEnd,
                (0.0, Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                (0.45, Color.FromArgb(0xB8, accentBase.R, accentBase.G, accentBase.B)),
                (1.0, Color.FromArgb(0xA4, accentFill.R, accentFill.G, accentFill.B))),
            new Thickness(1));
    }
}
