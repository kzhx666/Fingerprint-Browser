using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace KZManager;

/// <summary>现代双主题配色引擎（Linear / Win11 Fluent 风格），支持原生暗色标题栏同步。</summary>
public static class Theme
{
    public sealed record Palette(
        string Bg, string Card, string CardHover, string Line,
        string Text, string TextDim, string Accent, string AccentHover, string AccentSoft,
        string Green, string GreenSoft,
        string Red, string RedSoft,
        string Amber, string AmberSoft,
        string Header, string RowHover, string RowSel,
        string Dim2, string Scroll, string BorderHi,
        string AltRow, string PrimaryText, string Surface);

    public static readonly Palette Dark = new(
        Bg:          "#0B0E14",
        Card:        "#141923",
        CardHover:   "#1B2230",
        Line:        "#222B3A",
        Text:        "#F1F5F9",
        TextDim:     "#94A3B8",
        Accent:      "#4F7DFF",
        AccentHover: "#638EFF",
        AccentSoft:  "#172544",
        Green:       "#22C55E",
        GreenSoft:   "#11291D",
        Red:         "#F43F5E",
        RedSoft:     "#2C151D",
        Amber:       "#F59E0B",
        AmberSoft:   "#2B2111",
        Header:      "#0F131B",
        RowHover:    "#181F2C",
        RowSel:      "#1A2945",
        Dim2:        "#64748B",
        Scroll:      "#334155",
        BorderHi:    "#334155",
        AltRow:      "#111620",
        PrimaryText: "#FFFFFF",
        Surface:     "#10151F");

    public static readonly Palette Light = new(
        Bg:          "#F5F7FB",
        Card:        "#FFFFFF",
        CardHover:   "#F1F5F9",
        Line:        "#E2E8F0",
        Text:        "#0F172A",
        TextDim:     "#475569",
        Accent:      "#2563EB",
        AccentHover: "#1D4ED8",
        AccentSoft:  "#EFF6FF",
        Green:       "#16A34A",
        GreenSoft:   "#ECFDF5",
        Red:         "#E11D48",
        RedSoft:     "#FFF1F2",
        Amber:       "#D97706",
        AmberSoft:   "#FFFBEB",
        Header:      "#FFFFFF",
        RowHover:    "#F1F5F9",
        RowSel:      "#DBEAFE",
        Dim2:        "#94A3B8",
        Scroll:      "#CBD5E1",
        BorderHi:    "#CBD5E1",
        AltRow:      "#FAFBFD",
        PrimaryText: "#FFFFFF",
        Surface:     "#F8FAFC");

    public static string Current { get; private set; } = "dark";
    public static bool IsLight => Current == "light";

    public static void Apply(string name)
    {
        var p = string.Equals(name, "light", StringComparison.OrdinalIgnoreCase)
            ? Light : Dark;
        Current = ReferenceEquals(p, Light) ? "light" : "dark";

        var res = Application.Current?.Resources;
        if (res is null) return;

        void Set(string key, string hex)
            => res[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

        Set("B_Bg", p.Bg);
        Set("B_Card", p.Card);
        Set("B_CardHover", p.CardHover);
        Set("B_Line", p.Line);
        Set("B_Text", p.Text);
        Set("B_TextDim", p.TextDim);
        Set("B_TextMuted", p.TextDim);
        Set("B_Accent", p.Accent);
        Set("B_AccentHover", p.AccentHover);
        Set("B_AccentSoft", p.AccentSoft);
        Set("B_Green", p.Green);
        Set("B_GreenSoft", p.GreenSoft);
        Set("B_Red", p.Red);
        Set("B_RedSoft", p.RedSoft);
        Set("B_Amber", p.Amber);
        Set("B_AmberSoft", p.AmberSoft);
        Set("B_Header", p.Header);
        Set("B_RowHover", p.RowHover);
        Set("B_RowSel", p.RowSel);
        Set("B_Dim2", p.Dim2);
        Set("B_Scroll", p.Scroll);
        Set("B_BorderHi", p.BorderHi);
        Set("B_AltRow", p.AltRow);
        Set("B_PrimaryText", p.PrimaryText);
        Set("B_Surface", p.Surface);

        // 同步刷新所有已打开窗口的 Windows 11 原生标题栏暗色/亮色模式
        if (Application.Current?.Windows is not null)
        {
            foreach (Window w in Application.Current.Windows)
                ApplyWindowTitleBar(w);
        }
    }

    public static string Toggle()
    {
        var next = Current == "dark" ? "light" : "dark";
        Apply(next);
        return next;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>同步 Windows 11 原生窗口标题栏深浅色，消除深色主题下的白色标题栏割裂感。</summary>
    public static void ApplyWindowTitleBar(Window? win)
    {
        if (win is null) return;
        try
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = IsLight ? 0 : 1;
            // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Win10 2004+ / Win11)
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch { }
    }
}
