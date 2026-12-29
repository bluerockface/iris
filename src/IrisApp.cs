namespace Iris.Cushty;

public sealed partial class IrisApp : App
{
    private const int TabProcesses = 0;
    private const int TabNetwork = 1;
    private const int TabStorage = 2;
    private const int TabStartup = 3;
    private const int TabHardware = 4;

    private static readonly SelectOption[] IntervalLabels = ["Manual", "1s", "2s", "5s"];
    private static readonly double[] IntervalSeconds = [0, 1.0, 2.0, 5.0];

    // Clean 24x24 Lucide-style stroked icons (round caps and joins).
    private static readonly VectorPath ProcessIcon = new PathBuilder()
        .Path("M3 12h3.5l2.5-7 5 14 2.5-7H21")
        .Build()
        .WithStroke(2f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath NetworkIcon = new PathBuilder()
        .Circle(12, 12, 9)
        .Path("M3 12h18M12 3a13.5 13.5 0 0 1 0 18M12 3a13.5 13.5 0 0 0 0 18")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath StorageIcon = new PathBuilder()
        .Path("M3.5 12h17M5.5 5h13l2 7v5a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2v-5zM7.5 15.5h.01M11 15.5h.01")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath StartupIcon = new PathBuilder()
        .Path("M17.66 6.34a8 8 0 1 1-11.32 0M12 3v8")
        .Build()
        .WithStroke(2f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath HardwareIcon = new PathBuilder()
        .Path("M9 9h6v6H9zM5 5h14v14H5zM9 2v3M15 2v3M9 19v3M15 19v3M2 9h3M2 15h3M19 9h3M19 15h3")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private readonly SystemSampler _sampler = new();
    private readonly NetworkService _network = new();
    private readonly StorageService _storage = new();
    private readonly StartupService _startup = new();
    private readonly ToastState _toasts = new();
    private readonly PaletteState _paletteState = new();
    private readonly PaletteCommand<Command>[] _paletteCommands;

    private readonly IrisSettings _settings;
    private readonly bool _isSoftwareGpu;
    private bool _showTableSparklines;
    private int _activeTab = TabProcesses;
    private int _accentIndex;
    private bool _showThemePicker;
    private bool _showShortcuts;
    private bool _showStartupStats;
    private bool _initialSampleDone;
    private bool _initialized;
    private double _nextPoll = double.PositiveInfinity;

    public IrisApp()
        : this(IrisSettings.Load())
    {
    }

    public IrisApp(IrisSettings settings)
    {
        _settings = settings;
        long beforeDxgi = StartupMetrics.ElapsedMs();
        _isSoftwareGpu = GpuSampler.IsSoftwareAdapter();
        StartupMetrics.DxgiMs = StartupMetrics.ElapsedMs() - beforeDxgi;
        StartupMetrics.IsSoftwareGpu = _isSoftwareGpu;
        _showTableSparklines = settings.TableSparklines ?? !_isSoftwareGpu;
        _accentIndex = Math.Clamp(settings.AccentIndex, 0, IrisTheme.AccentSwatches.Length - 1);
        _table = CreateProcessTable(_showTableSparklines, Math.Clamp(settings.SortColumn, 0, 6), settings.SortDescending);
        _activeTab = Math.Clamp(settings.ActiveTab, 0, TabHardware);
        _treeView = settings.TreeView;
        _groupSelect.Selected = Math.Clamp(settings.GroupByIndex, 0, GroupOptions.Length - 1);
        _filterText = settings.ProcessFilter;
        _filterEditor.Value = _filterText;
        _intervalSelect.Selected = Math.Clamp(settings.RefreshIntervalIndex, 0, IntervalSeconds.Length - 1);
        _netIntervalSelect.Selected = Math.Clamp(settings.NetIntervalIndex, 0, IntervalSeconds.Length - 1);
        _netResolveHosts = settings.NetResolveHosts;
        _scanIncludeHidden = settings.ScanIncludeHidden;
        if (!string.IsNullOrWhiteSpace(settings.ScanPath))
        {
            _scanPathEditor.Value = settings.ScanPath;
        }

        _table.SortColumn = Math.Clamp(settings.SortColumn, 0, 6);
        _table.SortDescending = settings.SortDescending;
        _lastSortColumn = _table.SortColumn;
        _lastSortDescending = _table.SortDescending;
        Theme = settings.IsDark ? IrisTheme.CreateDark(_accentIndex) : IrisTheme.CreateLight(_accentIndex);
        _paletteCommands =
        [
            new("Focus Search", FocusActiveSearchCommand, "Navigate", new KeyChord(Keys.F, KeyModifiers.Ctrl), Keywords: "filter find"),
            new("Go to Processes", SelectTabCommand(TabProcesses), "Navigate", new KeyChord(Keys.D1, KeyModifiers.Ctrl), Keywords: "cpu ram task"),
            new("Go to Network", SelectTabCommand(TabNetwork), "Navigate", new KeyChord(Keys.D2, KeyModifiers.Ctrl), Keywords: "tcp udp sockets"),
            new("Go to Storage", SelectTabCommand(TabStorage), "Navigate", new KeyChord(Keys.D3, KeyModifiers.Ctrl), Keywords: "disk treemap benchmark"),
            new("Go to Startup", SelectTabCommand(TabStartup), "Navigate", new KeyChord(Keys.D4, KeyModifiers.Ctrl), Keywords: "boot apps registry"),
            new("Go to Hardware", SelectTabCommand(TabHardware), "Navigate", new KeyChord(Keys.D5, KeyModifiers.Ctrl), Keywords: "cpu gpu ram motherboard bios cpuz specs"),
            new("Refresh Current View", RefreshActiveCommand, "Actions", new KeyChord(Keys.R, KeyModifiers.Ctrl), Keywords: "reload poll"),
            new("Toggle Light / Dark Theme", ToggleDarkModeCommand, "Theme", Keywords: "appearance mode"),
            new("Accent: Rose", SetAccentCommand(0), "Theme"),
            new("Accent: Blue", SetAccentCommand(1), "Theme"),
            new("Accent: Emerald", SetAccentCommand(2), "Theme"),
            new("Accent: Violet", SetAccentCommand(3), "Theme"),
            new("New Process…", OpenNewProcessCommand, "Processes", Keywords: "launch run"),
            new("Toggle Lock Finder", ToggleLockFinderCommand, "Processes", new KeyChord(Keys.L, KeyModifiers.Ctrl), Keywords: "locked file handle"),
            new("Toggle Process Tree View", CtrlToggleTreeCommand, "Processes", new KeyChord(Keys.T, KeyModifiers.Ctrl), Keywords: "hierarchy parent child"),
            new("Toggle Table Sparklines", ToggleTableSparklinesCommand, "Processes", Keywords: "performance gpu warp cpu"),
            new("Restart Windows Explorer", RestartExplorerCommand, "Processes", Keywords: "shell taskbar"),
            new("Keyboard Shortcuts", ToggleShortcutsCommand, "Help", Keywords: "keys hotkeys"),
            new("Startup Timings", ToggleStartupStatsCommand, "Help", Keywords: "perf boot latency speed ms"),
        ];
    }

    protected override void Started(UiContext ui)
    {
        if (string.IsNullOrEmpty(_scanPathEditor.Value))
        {
            _scanPathEditor.Value = OperatingSystem.IsWindows() ? @"C:\" : "/";
        }

        // Kick off process + GPU baseline sampling on a background thread so the window paints instantly.
        BeginInitialSample();
        if (_activeTab == TabStorage)
        {
            BeginRefreshDrives();
        }
        _nextPoll = ui.Now + IntervalSeconds[_intervalSelect.Selected];
        _initialized = true;

        if (_activeTab == TabProcesses)
        {
            Focus("process-search");
        }
        else if (_activeTab == TabNetwork)
        {
            _netFocusPending = true;
        }
        else if (_activeTab == TabStartup)
        {
            _startup.Refresh();
            ApplyStartupFilter();
            _startupInitialized = true;
            if (_startupFiltered.Count > 0)
            {
                Focus("startup-table", 0);
            }
        }
        else if (_activeTab == TabHardware)
        {
            BeginRefreshHardware();
        }
    }

    private void BeginInitialSample()
    {
        _isPollingProcesses = true;
        _ = Task.Run(() =>
        {
            try
            {
                long start = StartupMetrics.ElapsedMs();
                _sampler.Sample();
                StartupMetrics.FirstSampleMs = StartupMetrics.ElapsedMs() - start;
                StartupMetrics.ReadyMs = StartupMetrics.ElapsedMs();
            }
            finally
            {
                Post(InitialSampleReadyCommand);
            }
        });
    }

    [Command]
    private void InitialSampleReady()
    {
        _initialSampleDone = true;
        ProcessesPolled();
        if (_activeTab == TabNetwork)
        {
            RefreshNetworkData();
        }
        else
        {
            _netInitialized = false;
        }

        if (_activeTab == TabProcesses && _filtered.Count > 0)
        {
            Focus("process-table", 0);
        }
    }

    [Command]
    private void ToggleStartupStats() => _showStartupStats = !_showStartupStats;

    protected override void Render()
    {
        if (StartupMetrics.FirstFrameMs < 0)
        {
            StartupMetrics.FirstFrameMs = StartupMetrics.ElapsedMs();
        }

        if (!_initialized)
        {
            ApplyFilterAndSort();
            _initialized = true;
        }

        // Global Ctrl+ chord shortcuts (never conflict with typing in text fields)
        Shortcut(Keys.K, KeyModifiers.Ctrl, OpenPaletteCommand);
        Shortcut(Keys.P, KeyModifiers.Ctrl | KeyModifiers.Shift, OpenPaletteCommand);
        Shortcut(Keys.F, KeyModifiers.Ctrl, FocusActiveSearchCommand);
        Shortcut(Keys.D1, KeyModifiers.Ctrl, SelectTabCommand(TabProcesses));
        Shortcut(Keys.D2, KeyModifiers.Ctrl, SelectTabCommand(TabNetwork));
        Shortcut(Keys.D3, KeyModifiers.Ctrl, SelectTabCommand(TabStorage));
        Shortcut(Keys.D4, KeyModifiers.Ctrl, SelectTabCommand(TabStartup));
        Shortcut(Keys.D5, KeyModifiers.Ctrl, SelectTabCommand(TabHardware));
        Shortcut(Keys.R, KeyModifiers.Ctrl, RefreshActiveCommand);
        Shortcut(Keys.T, KeyModifiers.Ctrl, CtrlToggleTreeCommand);
        Shortcut(Keys.L, KeyModifiers.Ctrl, CtrlToggleLockCommand);
        Shortcut(Keys.N, KeyModifiers.Ctrl, CtrlNewProcessCommand);
        Shortcut(Keys.P, KeyModifiers.Ctrl, CtrlPinProcessCommand);
        Shortcut(Keys.M, KeyModifiers.Ctrl, CtrlToggleNetModeCommand);
        Shortcut(Keys.D, KeyModifiers.Ctrl, CtrlToggleDnsCommand);
        Shortcut(Keys.B, KeyModifiers.Ctrl, CtrlToggleBenchCommand);
        Shortcut(Keys.F1, ToggleShortcutsCommand);
        Shortcut(Keys.Escape, DismissOverlayCommand);

        IrisColors palette = Colors.App<IrisColors>();

        using (Content("Iris").Pad(0).Gap(0).Direction(Axis.Row))
        {
            RenderSidebar(palette);

            using (Column(id: "view-host").Grow().FillHeight().MinWidth(0))
            {
                switch (_activeTab)
                {
                    case TabProcesses:
                        RenderProcessesView(palette);
                        break;
                    case TabNetwork:
                        RenderNetworkView(palette);
                        break;
                    case TabStorage:
                        RenderStorageView(palette);
                        break;
                    case TabStartup:
                        RenderStartupView(palette);
                        break;
                    case TabHardware:
                        RenderHardwareView(palette);
                        break;
                }
            }
        }

        RenderProcessDialogs();
        RenderShortcutsDialog();
        RenderStartupStatsDialog();

        CommandPalette(
            _paletteState,
            _paletteCommands,
            ClosePaletteCommand,
            words: new PaletteWords { Name = "Iris Commands", Search = "Type a command…", NoMatches = "No matching commands" });

        Toasts(_toasts, ToastCommand);
    }

    private void RenderSidebar(IrisColors palette)
    {
        using (Column(id: "sidebar", role: Role.Navigation, label: "Primary navigation")
            .Width(80)
            .FillHeight()
            .PadY(12)
            .PadX(6)
            .Gap(8)
            .ItemsCenter()
            .Fill(palette.Sidebar)
            .BorderEnd(1, Colors.Border)
            .ScrollY())
        {
            // Iris aperture ring mark
            using (Column().Gap(5).ItemsCenter().PadBottom(10).FillWidth().BorderBottom(1, Colors.Border))
            {
                using (Column()
                    .Size(38)
                    .Radius(10)
                    .Fill(Colors.Tint(Colors.Accent, 0.16f))
                    .Border(1, Colors.Tint(Colors.Accent, 0.4f))
                    .ItemsCenter()
                    .JustifyCenter())
                {
                    Box()
                        .Absolute(6, 6)
                        .Size(26)
                        .RingArc(Colors.Accent, Colors.Accent, 300, 4.5f, Colors.Tint(Colors.Accent, 0.25f), 13);
                    Box()
                        .Size(8)
                        .Radius(4)
                        .Fill(Colors.Accent);
                }

                Text("IRIS").Caption().Bold().Muted();
            }

            // Primary nav items
            using (Column().Gap(6).FillWidth().Grow())
            {
                NavButton("Processes", ProcessIcon, TabProcesses);
                NavButton("Network", NetworkIcon, TabNetwork);
                NavButton("Storage", StorageIcon, TabStorage);
                NavButton("Startup", StartupIcon, TabStartup);
                NavButton("Hardware", HardwareIcon, TabHardware);
            }

            // Accent swatch popover
            if (_showThemePicker)
            {
                using (Column(id: "accent-picker")
                    .Gap(6)
                    .Pad(6)
                    .Radius(8)
                    .Fill(Colors.RaisedSurface)
                    .Border(1, Colors.Border)
                    .ItemsCenter())
                {
                    for (int i = 0; i < IrisTheme.AccentSwatches.Length; i++)
                    {
                        bool active = i == _accentIndex;
                        ColorF swatchColor = IrisTheme.AccentSwatches[i];
                        Button("", SetAccentCommand(i), ButtonKind.Ghost, id: i, label: IrisTheme.AccentNames[i])
                            .Size(24)
                            .Radius(12)
                            .Fill(swatchColor)
                            .Border(active ? 2 : 0, Colors.Text);
                    }
                }
            }

            SidebarFooterButton("Cmd", OpenPaletteCommand, "Command palette (Ctrl+K)", "Command palette (Ctrl+K / Ctrl+Shift+P)");
            SidebarFooterButton("Keys", ToggleShortcutsCommand, "Keyboard shortcuts (F1)", "Keyboard shortcuts (F1)");
            SidebarFooterButton(
                Colors.IsDark ? "Light" : "Dark",
                ToggleDarkModeCommand,
                Colors.IsDark ? "Switch to light theme" : "Switch to dark theme");
            SidebarFooterButton("Accent", ToggleThemePickerCommand, "Change accent color");
        }
    }

    private void NavButton(string title, VectorPath icon, int tabIndex)
    {
        bool active = _activeTab == tabIndex;
        ColorF fill = active ? Colors.Tint(Colors.Accent, 0.16f) : ColorF.Transparent;
        ColorF textColor = active ? Colors.AccentText : Colors.MutedText;

        using (Column(id: title)
            .FillWidth()
            .PadY(8)
            .Gap(3)
            .ItemsCenter()
            .Radius(8)
            .Fill(fill)
            .HoverFill(Colors.Hover)
            .Role(Role.Tab)
            .Label(title)
            .Focusable()
            .OnClick(SelectTabCommand(tabIndex))
            .OnKey(Keys.Enter, SelectTabCommand(tabIndex)))
        {
            Icon(icon, 20).TextColor(textColor);
            Text(title).Caption().TextColor(textColor).Bold(active).Ellipsis();
        }
    }

    private void RenderStartupStatsDialog()
    {
        if (!_showStartupStats)
        {
            return;
        }

        using (Dialog().OnDismiss(ToggleStartupStatsCommand).DismissOnScrim().Width(380))
        {
            DialogTitle("Startup Timings");
            using (Column().Gap(6))
            {
                TimingRow("Settings load", StartupMetrics.SettingsMs);
                TimingRow("Font lookup", StartupMetrics.FontsMs);
                TimingRow("DXGI adapter check", StartupMetrics.DxgiMs);
                TimingRow("First frame painted", StartupMetrics.FirstFrameMs);
                TimingRow("GPU PDH counter init", StartupMetrics.GpuPdhInitMs);
                TimingRow("First process sample (bg)", StartupMetrics.FirstSampleMs);
                Box().Height(1).Fill(Colors.Border);
                TimingRow("Total until live rows", StartupMetrics.ReadyMs);

                using (Row(id: "adapter-kind").FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().PadTop(4))
                {
                    Text("Graphics adapter").Caption().Muted();
                    Badge(StartupMetrics.IsSoftwareGpu ? "Software (WARP)" : "Hardware GPU",
                        StartupMetrics.IsSoftwareGpu ? NoticeKind.Warning : NoticeKind.Success);
                }
            }

            using (Row().Justify(Justify.End).PadTop(8))
            {
                Button("Close", ToggleStartupStatsCommand, ButtonKind.Primary).Default();
            }
        }
    }

    private void TimingRow(string label, long ms)
    {
        using (Row(id: label).FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
        {
            Text(label).Small().Muted();
            if (ms >= 0)
            {
                Text($"{ms} ms").Small().Bold().Font(FontId.Monospace);
            }
            else
            {
                Text("—").Small().Muted().Font(FontId.Monospace);
            }
        }
    }

    private void RenderShortcutsDialog()
    {
        if (!_showShortcuts)
        {
            return;
        }

        using (Dialog().OnDismiss(ToggleShortcutsCommand).DismissOnScrim().Width(480))
        {
            DialogTitle("Keyboard Shortcuts");
            using (Column().Gap(4).MaxHeight(460).ScrollY())
            {
                ShortcutRow("Ctrl+K / Ctrl+Shift+P", "Command palette");
                ShortcutRow("Ctrl+1 – 5", "Switch views (Processes, Network, Storage, Startup, Hardware)");
                ShortcutRow("Ctrl+F", "Focus search/filter box");
                ShortcutRow("Ctrl+R", "Refresh current view");
                ShortcutRow("↓ / Enter (in search)", "Jump into table rows");
                ShortcutRow("↑ ↓ PgUp PgDn Home End", "Navigate table rows");
                ShortcutRow("Enter (in Processes)", "Open process detail drawer");
                ShortcutRow("Delete / Shift+Delete", "End process / End process tree");
                ShortcutRow("Ctrl+P / Ctrl+C", "Pin selected / Copy PID");
                ShortcutRow("Ctrl+T / Ctrl+L / Ctrl+N", "Tree view / Lock Finder / New Process");
                ShortcutRow("Ctrl+M / Ctrl+D", "Network: By Process / Resolve DNS");
                ShortcutRow("Ctrl+B / Alt+↑", "Storage: Benchmark / Go Up folder");
                ShortcutRow("Space / Enter (in Startup)", "Toggle Enable / Disable");
                ShortcutRow("F1", "Toggle this help dialog");
                ShortcutRow("Esc", "Dismiss dialog, drawer, or search");
            }

            using (Row().Justify(Justify.End).PadTop(8))
            {
                Button("Close", ToggleShortcutsCommand, ButtonKind.Primary).Default();
            }
        }
    }

    private void ShortcutRow(string keys, string desc)
    {
        using (Row(id: keys).FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().PadY(2))
        {
            Text(desc).Small();
            Text(keys).Caption().Font(FontId.Monospace).PadX(8).PadY(2).Radius(4).Fill(Colors.Well);
        }
    }

    private static ColorF GaugeColor(float percent, IrisColors palette)
    {
        if (percent < 60f)
        {
            return palette.GaugeLow;
        }

        if (percent < 85f)
        {
            return palette.GaugeMid;
        }

        return palette.GaugeHigh;
    }

    private static string FormatBytesString(ulong bytes) => bytes switch
    {
        >= 1024UL * 1024UL * 1024UL * 1024UL => $"{bytes / (1024.0 * 1024.0 * 1024.0 * 1024.0):0.00} TB",
        >= 1024UL * 1024UL * 1024UL => $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB",
        >= 1024UL * 1024UL => $"{bytes / (1024.0 * 1024.0):0.0} MB",
        >= 1024UL => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };

    private void FormatByteSize(ulong bytes, ColorF? color = null, TextAlign? align = null)
    {
        Element<Command> text;
        if (bytes >= 1024UL * 1024UL * 1024UL * 1024UL)
        {
            text = Text($"{bytes / (1024.0 * 1024.0 * 1024.0 * 1024.0):0.00} TB").Small().Font(FontId.Monospace).TextColor(color);
        }
        else if (bytes >= 1024UL * 1024UL * 1024UL)
        {
            text = Text($"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB").Small().Font(FontId.Monospace).TextColor(color);
        }
        else if (bytes >= 1024UL * 1024UL)
        {
            text = Text($"{bytes / (1024.0 * 1024.0):0.0} MB").Small().Font(FontId.Monospace).TextColor(color);
        }
        else if (bytes >= 1024UL)
        {
            text = Text($"{bytes / 1024.0:0.0} KB").Small().Font(FontId.Monospace).TextColor(color);
        }
        else
        {
            text = Text($"{bytes} B").Small().Font(FontId.Monospace).TextColor(color);
        }

        if (align is TextAlign textAlign)
        {
            text.TextAlign(textAlign);
        }
    }

    private void FormatRateText(double bytesPerSec, ColorF? color = null, bool lead = false)
    {
        TextSize size = lead ? TextSize.Lead : TextSize.Small;
        if (bytesPerSec >= 1024.0 * 1024.0)
        {
            Text($"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s").TextSize(size).Bold().TextColor(color);
        }
        else if (bytesPerSec >= 1024.0)
        {
            Text($"{bytesPerSec / 1024.0:0.0} KB/s").TextSize(size).Bold().TextColor(color);
        }
        else
        {
            Text($"{bytesPerSec:0} B/s").TextSize(size).Bold().TextColor(color);
        }
    }

    private Element<Command> ProButton(string text, Command click, ButtonKind kind = ButtonKind.Standard, string? label = null)
        => Button(text, click, kind, id: label ?? text, label: label).Small().PadX(10).PadY(4).Radius(6);

    private Element<Command> MicroButton(string text, Command click, ButtonKind kind = ButtonKind.Ghost, string? label = null)
        => Button(text, click, kind, id: label ?? text, label: label).Caption().PadX(7).PadY(3).Radius(5);

    private void SidebarFooterButton(string text, Command click, string label, string? tooltip = null)
    {
        Element<Command> btn = Button(text, click, ButtonKind.Ghost, id: label, label: label)
            .FillWidth()
            .Caption()
            .PadY(4)
            .PadX(2)
            .Radius(5)
            .Ellipsis();

        if (tooltip != null)
        {
            btn.Tooltip(tooltip);
        }
    }

    [Command]
    private void SelectTab(int tab)
    {
        _activeTab = tab;
        _settings.ActiveTab = tab;
        _settings.Save();
        if (tab == TabProcesses)
        {
            if (_filtered.Count > 0)
            {
                Focus("process-table", 0);
            }
        }
        else if (tab == TabNetwork)
        {
            if (!_netInitialized || _resolveDuringPoll != _netResolveHosts)
            {
                RefreshNetworkData();
            }

            int rowCount = _netMode == 0 ? _netFiltered.Count : _netProcFiltered.Count;
            if (rowCount > 0)
            {
                _netFocusPending = false;
                Focus(_netMode == 0 ? "net-conn-table" : "net-proc-table", 0);
            }
            else
            {
                _netFocusPending = true;
            }
        }
        else if (tab == TabStartup)
        {
            if (!_startupInitialized)
            {
                _startup.Refresh();
                ApplyStartupFilter();
                _startupInitialized = true;
            }

            if (_startupFiltered.Count > 0)
            {
                Focus("startup-table", 0);
            }
        }
        else if (tab == TabStorage)
        {
            if (_storage.Drives.Count == 0 && !_drivesLoading)
            {
                BeginRefreshDrives();
            }
        }
        else if (tab == TabHardware)
        {
            if (!_hardwareLoaded && !_hardwareLoading)
            {
                BeginRefreshHardware();
            }
        }
    }

    [Command]
    private void RefreshActive()
    {
        switch (_activeTab)
        {
            case TabProcesses:
                RefreshProcesses();
                break;
            case TabNetwork:
                RefreshNetworkData();
                break;
            case TabStorage:
                BeginRefreshDrives();
                break;
            case TabStartup:
                _startup.Refresh();
                ApplyStartupFilter();
                break;
            case TabHardware:
                BeginRefreshHardware();
                break;
        }
    }

    [Command]
    private void OpenPalette() => _paletteState.Open();

    [Command]
    private void ClosePalette() => _paletteState.Close();

    [Command]
    private void ToggleShortcuts() => _showShortcuts = !_showShortcuts;

    [Command]
    private void ToggleThemePicker() => _showThemePicker = !_showThemePicker;

    public override void OnWindowChanged(UiContext ui, WindowChanges changes)
    {
        if (changes.HasFlag(WindowChanges.State))
        {
            _settings.Maximized = Window.State == WindowState.Maximized;
        }

        if ((changes.HasFlag(WindowChanges.Size) || changes.HasFlag(WindowChanges.Position)) && Window.State == WindowState.Normal)
        {
            if (float.IsFinite(Window.Bounds.Width) && float.IsFinite(Window.Bounds.Height))
            {
                int width = (int)MathF.Round(Window.Bounds.Width);
                int height = (int)MathF.Round(Window.Bounds.Height);
                if (width >= IrisSettings.MinWidth && height >= IrisSettings.MinHeight)
                {
                    _settings.Width = width;
                    _settings.Height = height;
                }
            }

            if (Window.Bounds.X is int bx && Window.Bounds.Y is int by &&
                bx is >= -7680 and <= 7680 && by is >= -4320 and <= 4320)
            {
                _settings.X = bx;
                _settings.Y = by;
            }
        }
    }

    private void SaveCurrentSettings()
    {
        _settings.AccentIndex = _accentIndex;
        _settings.IsDark = Colors.IsDark;
        _settings.ActiveTab = _activeTab;
        _settings.TreeView = _treeView;
        _settings.GroupByIndex = _groupSelect.Selected;
        _settings.ProcessFilter = _filterText;
        _settings.RefreshIntervalIndex = _intervalSelect.Selected;
        _settings.SortColumn = _table.SortColumn;
        _settings.SortDescending = _table.SortDescending;
        _settings.NetIntervalIndex = _netIntervalSelect.Selected;
        _settings.NetResolveHosts = _netResolveHosts;
        _settings.ScanPath = _scanPathEditor.Value.Trim();
        _settings.ScanIncludeHidden = _scanIncludeHidden;
        _settings.Maximized = Window.State == WindowState.Maximized;
        if (Window.State == WindowState.Normal)
        {
            if (float.IsFinite(Window.Bounds.Width) && float.IsFinite(Window.Bounds.Height))
            {
                int width = (int)MathF.Round(Window.Bounds.Width);
                int height = (int)MathF.Round(Window.Bounds.Height);
                if (width >= IrisSettings.MinWidth && height >= IrisSettings.MinHeight)
                {
                    _settings.Width = width;
                    _settings.Height = height;
                }
            }

            if (Window.Bounds.X is int bx && Window.Bounds.Y is int by &&
                bx is >= -7680 and <= 7680 && by is >= -4320 and <= 4320)
            {
                _settings.X = bx;
                _settings.Y = by;
            }
        }

        _settings.Save();
    }

    public override void OnClosed(UiContext ui)
    {
        _scanCts?.Cancel();
        _benchCts?.Cancel();
        _lockCts?.Cancel();
        _thermal.Dispose();
        _sampler.Dispose();
        SaveCurrentSettings();
    }

    [Command]
    private void SetAccent(int index)
    {
        _accentIndex = Math.Clamp(index, 0, IrisTheme.AccentSwatches.Length - 1);
        _settings.AccentIndex = _accentIndex;
        Theme = Colors.IsDark ? IrisTheme.CreateDark(_accentIndex) : IrisTheme.CreateLight(_accentIndex);
        _showThemePicker = false;
        _settings.Save();
    }

    [Command]
    private void ToggleDarkMode()
    {
        bool nextDark = !Colors.IsDark;
        _settings.IsDark = nextDark;
        Theme = nextDark ? IrisTheme.CreateDark(_accentIndex) : IrisTheme.CreateLight(_accentIndex);
        _settings.Save();
    }

    [Command]
    private void DismissOverlay()
    {
        if (_showDiskContextMenu)
        {
            _showDiskContextMenu = false;
        }
        else if (_showProcContextMenu)
        {
            _showProcContextMenu = false;
        }
        else if (_showThemePicker)
        {
            _showThemePicker = false;
        }
        else if (_showStartupStats)
        {
            _showStartupStats = false;
        }
        else if (_showShortcuts)
        {
            _showShortcuts = false;
        }
        else if (_showNewProcess)
        {
            _showNewProcess = false;
        }
        else if (_confirmRestartExplorer)
        {
            _confirmRestartExplorer = false;
        }
        else if (_confirmKill)
        {
            CancelKill();
        }
        else if (_showLockFinder)
        {
            CloseLockFinder();
        }
        else if (_activeTab == TabProcesses && FocusIsIn("process-search"))
        {
            if (_filterText.Length > 0)
            {
                _filterEditor.Value = "";
                _filterText = "";
                ApplyFilterAndSort();
            }

            if (_filtered.Count > 0)
            {
                Focus("process-table", 0);
            }
        }
        else if (_activeTab == TabNetwork && FocusIsIn("network-filter"))
        {
            if (_netFilterText.Length > 0)
            {
                _netFilterEditor.Value = "";
                _netFilterText = "";
                ApplyNetFilter();
            }

            Focus(_netMode == 0 ? "net-conn-table" : "net-proc-table", 0);
        }
        else if (_activeTab == TabStorage && (_scanning || _benchmarking))
        {
            _scanCts?.Cancel();
            _benchCts?.Cancel();
        }
        else if (_activeTab == TabStartup && FocusIsIn("startup-filter"))
        {
            if (_startupFilterText.Length > 0)
            {
                _startupFilterEditor.Value = "";
                _startupFilterText = "";
                ApplyStartupFilter();
            }

            Focus("startup-table", 0);
        }
        else if (_selectedPid > 0)
        {
            _selectedPid = -1;
        }
    }

    [Command]
    private void CtrlToggleTree()
    {
        if (_activeTab == TabProcesses)
        {
            ToggleTreeView();
        }
    }

    [Command]
    private void CtrlToggleLock()
    {
        if (_activeTab != TabProcesses)
        {
            _activeTab = TabProcesses;
        }

        ToggleLockFinder();
    }

    [Command]
    private void CtrlNewProcess()
    {
        if (_activeTab == TabProcesses)
        {
            OpenNewProcess();
        }
    }

    [Command]
    private void CtrlPinProcess()
    {
        if (_activeTab == TabProcesses)
        {
            TogglePinSelected();
        }
    }

    [Command]
    private void CtrlToggleNetMode()
    {
        if (_activeTab == TabNetwork)
        {
            ToggleNetMode();
        }
    }

    [Command]
    private void CtrlToggleDns()
    {
        if (_activeTab == TabNetwork)
        {
            ToggleNetResolve();
        }
    }

    [Command]
    private void CtrlToggleBench()
    {
        if (_activeTab == TabStorage)
        {
            ToggleStorageMode();
        }
    }

    [Command]
    private void FocusActiveSearch()
    {
        switch (_activeTab)
        {
            case TabProcesses:
                Focus("process-search");
                break;
            case TabNetwork:
                Focus("network-filter");
                break;
            case TabStorage:
                Focus(_storageMode == 0 ? "scan-path" : "bench-path");
                break;
            case TabStartup:
                Focus("startup-filter");
                break;
        }
    }

    [Command]
    private void Toast()
    {
    }
}
