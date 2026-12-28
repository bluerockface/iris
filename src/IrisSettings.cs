using System.Globalization;
using System.Text;

namespace Iris.Cushty;

/// <summary>
/// Tiny AOT-safe, zero-reflection persistence for Iris window geometry, theme, table state, and pinned processes.
/// Stored portably as iris.ini next to the executable using atomic writes.
/// </summary>
public sealed class IrisSettings
{
    public const int DefaultWidth = 1100;
    public const int DefaultHeight = 700;
    public const int MinWidth = 760;
    public const int MinHeight = 480;
    public const int MaxRestoredWidth = 3840;
    public const int MaxRestoredHeight = 2160;

    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "iris.ini");

    public int Width { get; set; } = DefaultWidth;
    public int Height { get; set; } = DefaultHeight;
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool Maximized { get; set; }
    public int AccentIndex { get; set; } = 1; // Blue
    public bool IsDark { get; set; } = true;
    public int ActiveTab { get; set; }
    public int SortColumn { get; set; } = 2; // CPU
    public bool SortDescending { get; set; } = true;
    public int RefreshIntervalIndex { get; set; } = 2; // 2s
    public bool TreeView { get; set; }
    public bool? TableSparklines { get; set; } // null = auto (on for hardware GPU, off for WARP/Cloud PCs)
    public int GroupByIndex { get; set; } // 0 = Flat, 1 = By Status
    public string ProcessFilter { get; set; } = "";
    public int NetIntervalIndex { get; set; } = 2; // 2s
    public bool NetResolveHosts { get; set; }
    public string ScanPath { get; set; } = "";
    public bool ScanIncludeHidden { get; set; } = true;
    public HashSet<string> PinnedProcesses { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static IrisSettings Load() => LoadFrom(FilePath);

    internal static IrisSettings LoadFrom(string filePath)
    {
        var settings = new IrisSettings();
        try
        {
            if (!File.Exists(filePath))
            {
                return settings;
            }

            foreach (string rawLine in File.ReadLines(filePath))
            {
                int eq = rawLine.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                ReadOnlySpan<char> key = rawLine.AsSpan(0, eq).Trim();
                ReadOnlySpan<char> val = rawLine.AsSpan(eq + 1).Trim();

                if (key.Equals("width", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w))
                {
                    settings.Width = Math.Clamp(w, MinWidth, MaxRestoredWidth);
                }
                else if (key.Equals("height", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h))
                {
                    settings.Height = Math.Clamp(h, MinHeight, MaxRestoredHeight);
                }
                else if (key.Equals("x", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) && x is >= -7680 and <= 7680)
                {
                    settings.X = x;
                }
                else if (key.Equals("y", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) && y is >= -4320 and <= 4320)
                {
                    settings.Y = y;
                }
                else if (key.Equals("maximized", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool max))
                {
                    settings.Maximized = max;
                }
                else if (key.Equals("accent", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int accent))
                {
                    settings.AccentIndex = Math.Clamp(accent, 0, IrisTheme.AccentSwatches.Length - 1);
                }
                else if (key.Equals("dark", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool dark))
                {
                    settings.IsDark = dark;
                }
                else if (key.Equals("tab", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tab))
                {
                    settings.ActiveTab = Math.Clamp(tab, 0, 3);
                }
                else if (key.Equals("sortCol", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sortCol))
                {
                    settings.SortColumn = Math.Clamp(sortCol, 0, 6);
                }
                else if (key.Equals("sortDesc", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool sortDesc))
                {
                    settings.SortDescending = sortDesc;
                }
                else if (key.Equals("interval", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int interval))
                {
                    settings.RefreshIntervalIndex = Math.Clamp(interval, 0, 3);
                }
                else if (key.Equals("tree", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool tree))
                {
                    settings.TreeView = tree;
                }
                else if (key.Equals("sparklines", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool sparklines))
                {
                    settings.TableSparklines = sparklines;
                }
                else if (key.Equals("groupBy", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int groupBy))
                {
                    settings.GroupByIndex = Math.Clamp(groupBy, 0, 1);
                }
                else if (key.Equals("processFilter", StringComparison.OrdinalIgnoreCase))
                {
                    settings.ProcessFilter = val.ToString();
                }
                else if (key.Equals("netInterval", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int netInterval))
                {
                    settings.NetIntervalIndex = Math.Clamp(netInterval, 0, 3);
                }
                else if (key.Equals("netResolve", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool netResolve))
                {
                    settings.NetResolveHosts = netResolve;
                }
                else if (key.Equals("scanPath", StringComparison.OrdinalIgnoreCase))
                {
                    settings.ScanPath = val.ToString();
                }
                else if (key.Equals("scanHidden", StringComparison.OrdinalIgnoreCase) && bool.TryParse(val, out bool scanHidden))
                {
                    settings.ScanIncludeHidden = scanHidden;
                }
                else if (key.Equals("pinned", StringComparison.OrdinalIgnoreCase) && val.Length > 0)
                {
                    string joined = val.ToString();
                    foreach (string name in joined.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        settings.PinnedProcesses.Add(name);
                    }
                }
            }
        }
        catch
        {
            // Fall back to defaults on unreadable or corrupted config.
        }

        return settings;
    }

    public void Save() => SaveTo(FilePath);

    internal void SaveTo(string filePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string pinned = PinnedProcesses.Count > 0
                ? string.Join('|', PinnedProcesses
                    .Select(static n => n.Replace('\n', ' ').Replace('\r', ' ').Replace('|', ' ').Trim())
                    .Where(static n => n.Length > 0)
                    .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))
                : "";

            var sb = new StringBuilder(512);
            sb.Append(CultureInfo.InvariantCulture, $"width={Math.Clamp(Width, MinWidth, MaxRestoredWidth)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"height={Math.Clamp(Height, MinHeight, MaxRestoredHeight)}\n");
            if (X.HasValue) sb.Append(CultureInfo.InvariantCulture, $"x={X.Value}\n");
            if (Y.HasValue) sb.Append(CultureInfo.InvariantCulture, $"y={Y.Value}\n");
            sb.Append(CultureInfo.InvariantCulture, $"maximized={Maximized}\n");
            sb.Append(CultureInfo.InvariantCulture, $"accent={Math.Clamp(AccentIndex, 0, IrisTheme.AccentSwatches.Length - 1)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"dark={IsDark}\n");
            sb.Append(CultureInfo.InvariantCulture, $"tab={Math.Clamp(ActiveTab, 0, 3)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"sortCol={Math.Clamp(SortColumn, 0, 6)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"sortDesc={SortDescending}\n");
            sb.Append(CultureInfo.InvariantCulture, $"interval={Math.Clamp(RefreshIntervalIndex, 0, 3)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"tree={TreeView}\n");
            if (TableSparklines.HasValue) sb.Append(CultureInfo.InvariantCulture, $"sparklines={TableSparklines.Value}\n");
            sb.Append(CultureInfo.InvariantCulture, $"groupBy={Math.Clamp(GroupByIndex, 0, 1)}\n");
            sb.Append($"processFilter={ProcessFilter.Replace('\n', ' ').Replace('\r', ' ')}\n");
            sb.Append(CultureInfo.InvariantCulture, $"netInterval={Math.Clamp(NetIntervalIndex, 0, 3)}\n");
            sb.Append(CultureInfo.InvariantCulture, $"netResolve={NetResolveHosts}\n");
            sb.Append($"scanPath={ScanPath.Replace('\n', ' ').Replace('\r', ' ')}\n");
            sb.Append(CultureInfo.InvariantCulture, $"scanHidden={ScanIncludeHidden}\n");
            sb.Append($"pinned={pinned}\n");
            string content = sb.ToString();

            string tempPath = filePath + ".tmp";
            File.WriteAllText(tempPath, content);
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            // Ignore write errors on read-only profiles.
        }
    }
}
