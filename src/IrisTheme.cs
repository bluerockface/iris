namespace Iris.Cushty;

/// <summary>Custom semantic colours matching Iris's CSS design tokens.</summary>
public sealed record IrisColors(
    ColorF Sidebar,
    ColorF GaugeLow,
    ColorF GaugeMid,
    ColorF GaugeHigh,
    ColorF SparkMem,
    ColorF SparkDisk)
{
    public static readonly IrisColors Dark = new(
        Sidebar: ColorF.FromRgb(0x0F1520),
        GaugeLow: ColorF.FromRgb(0x38D399),
        GaugeMid: ColorF.FromRgb(0xF6B347),
        GaugeHigh: ColorF.FromRgb(0xF16A78),
        SparkMem: ColorF.FromRgb(0x6AA7FF),
        SparkDisk: ColorF.FromRgb(0xA78BFA));

    public static readonly IrisColors Light = new(
        Sidebar: ColorF.FromRgb(0xF1F5F9),
        GaugeLow: ColorF.FromRgb(0x059669),
        GaugeMid: ColorF.FromRgb(0xD97706),
        GaugeHigh: ColorF.FromRgb(0xDC2626),
        SparkMem: ColorF.FromRgb(0x2563EB),
        SparkDisk: ColorF.FromRgb(0x7C3AED));
}

public static class IrisTheme
{
    public static readonly int[] AccentHues = [344, 210, 152, 272];
    public static readonly string[] AccentNames = ["Rose", "Blue", "Emerald", "Violet"];

    public static readonly ColorF[] AccentSwatches =
    [
        ColorF.FromRgb(0xE34C75), // Rose (hue 344)
        ColorF.FromRgb(0x3B82F6), // Blue (hue 210)
        ColorF.FromRgb(0x2CB67D), // Emerald (hue 152)
        ColorF.FromRgb(0x9B6BFF), // Violet (hue 272)
    ];

    public static Theme CreateDark(int accentIndex)
    {
        ColorF accent = AccentSwatches[Math.Clamp(accentIndex, 0, AccentSwatches.Length - 1)];
        return (Theme.Dark with
        {
            // Compact pro type scale matching original Iris CSS.
            FontSize = 13,
            CaptionSize = 11,
            SmallSize = 12,
            LeadSize = 14,
            HeadingSize = 16,
            TitleSize = 20,
            DisplaySize = 26,
            Background = ColorF.FromRgb(0x0B0F16),
            Surface = ColorF.FromRgb(0x121926),
            RaisedSurface = ColorF.FromRgb(0x172030),
            Border = ColorF.FromRgb(0x94ADCE) with { A = 0.13f },
            Text = ColorF.FromRgb(0xE8EEF7),
            MutedText = ColorF.FromRgb(0x93A6BE),
            Field = ColorF.FromRgb(0x172030),
            FieldBorder = ColorF.FromRgb(0xA8C2E4) with { A = 0.22f },
            Stripe = ColorF.FromRgb(0x94ADCE) with { A = 0.04f },
            Hover = ColorF.FromRgb(0x94ADCE) with { A = 0.10f },
            AppColors = IrisColors.Dark,
        }).WithAccent(accent);
    }

    public static Theme CreateLight(int accentIndex)
    {
        ColorF accent = AccentSwatches[Math.Clamp(accentIndex, 0, AccentSwatches.Length - 1)];
        return (Theme.Light with
        {
            FontSize = 13,
            CaptionSize = 11,
            SmallSize = 12,
            LeadSize = 14,
            HeadingSize = 16,
            TitleSize = 20,
            DisplaySize = 26,
            Background = ColorF.FromRgb(0xF8FAFC),
            Surface = ColorF.FromRgb(0xFFFFFF),
            RaisedSurface = ColorF.FromRgb(0xF1F5F9),
            AppColors = IrisColors.Light,
        }).WithAccent(accent);
    }

    public static Theme Follow(int accentIndex) => Theme.Follow(CreateLight(accentIndex), CreateDark(accentIndex));
}
