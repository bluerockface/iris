using System.Diagnostics;
using System.Reflection;
using Iris.Cushty;

StartupMetrics.Begin();

IrisSettings settings = IrisSettings.Load();
StartupMetrics.SettingsMs = StartupMetrics.ElapsedMs();

var window = new WindowOptions
{
    Title = "Iris",
    Width = settings.Width,
    Height = settings.Height,
    X = settings.X,
    Y = settings.Y,
    MinWidth = IrisSettings.MinWidth,
    MinHeight = IrisSettings.MinHeight,
    State = settings.Maximized ? WindowState.Maximized : WindowState.Normal,
    DesktopBlur = true,
};

long beforeFonts = StartupMetrics.ElapsedMs();
UiFontFiles? fonts = LoadIrisFonts();
StartupMetrics.FontsMs = StartupMetrics.ElapsedMs() - beforeFonts;

var desktop = new DesktopOptions
{
    Icon = LoadEmbeddedIcon("icon.png"),
    Fonts = fonts,
};

return DesktopHost.Run(new IrisApp(settings), window, desktop);

static byte[]? LoadEmbeddedIcon(string resourceName)
{
    using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
    if (stream == null)
    {
        return null;
    }

    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    return buffer.ToArray();
}

static UiFontFiles? LoadIrisFonts()
{
    if (!OperatingSystem.IsWindows())
    {
        return null;
    }

    string fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
    string segUiVar = Path.Combine(fontsDir, "SegUIVar.ttf");
    string segUiReg = Path.Combine(fontsDir, "segoeui.ttf");
    string segUiSemi = Path.Combine(fontsDir, "seguisb.ttf");
    string segUiBold = Path.Combine(fontsDir, "segoeuib.ttf");
    string segUiItalic = Path.Combine(fontsDir, "segoeuii.ttf");

    string cascadiaMono = Path.Combine(fontsDir, "CascadiaMono.ttf");
    string cascadiaCode = Path.Combine(fontsDir, "CascadiaCode.ttf");
    string consola = Path.Combine(fontsDir, "consola.ttf");

    string? mono = File.Exists(cascadiaMono) ? cascadiaMono
        : File.Exists(cascadiaCode) ? cascadiaCode
        : File.Exists(consola) ? consola
        : null;

    if (File.Exists(segUiVar))
    {
        return new UiFontFiles
        {
            Regular = segUiVar,
            Bold = segUiVar,
            Weight = 400,
            BoldWeight = 600,
            Monospace = mono,
        };
    }

    if (File.Exists(segUiReg))
    {
        return new UiFontFiles
        {
            Regular = segUiReg,
            Bold = File.Exists(segUiSemi) ? segUiSemi : File.Exists(segUiBold) ? segUiBold : segUiReg,
            Italic = File.Exists(segUiItalic) ? segUiItalic : null,
            Monospace = mono,
        };
    }

    return null;
}

internal static class StartupMetrics
{
    private static readonly Stopwatch Watch = new();

    public static long SettingsMs { get; set; }
    public static long FontsMs { get; set; }
    public static long DxgiMs { get; set; }
    public static long FirstFrameMs { get; set; } = -1;
    public static long FirstSampleMs { get; set; } = -1;
    public static long GpuPdhInitMs { get; set; } = -1;
    public static long ReadyMs { get; set; } = -1;
    public static bool IsSoftwareGpu { get; set; }

    public static void Begin() => Watch.Restart();
    public static long ElapsedMs() => Watch.ElapsedMilliseconds;
}
