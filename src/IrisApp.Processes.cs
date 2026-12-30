using System.Collections.Concurrent;
using System.Text;

namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private const int ColName = 0;
    private const int ColPid = 1;
    private const int ColCpu = 2;
    private const int ColGpu = 3;
    private const int ColMemory = 4;
    private const int ColDisk = 5;
    private const int ColStatus = 6;

    private readonly List<ProcessRow> _filtered = [];
    private readonly List<NetConnectionRow> _selectedProcConns = [];
    private readonly HashSet<int> _expandedPids = [];
    private readonly HashSet<int> _treeParentPids = [];
    private readonly Dictionary<int, ProcessRow> _treeByPid = [];
    private readonly Dictionary<int, List<ProcessRow>> _treeChildren = [];
    private readonly List<List<ProcessRow>> _treeListPool = [];
    private readonly List<ProcessRow> _treeRoots = [];
    private readonly List<ProcessRow> _treeOrdered = [];
    private readonly HashSet<int> _treeVisited = [];
    private readonly HashSet<int> _detailLoadingPids = [];
    private readonly ConcurrentQueue<(int Pid, string Name, SystemSampler.ProcessDetail Detail)> _completedDetails = new();
    private readonly Dictionary<int, LockOwnerInfo> _lockOwnersByPid = [];
    private bool _showProcContextMenu;
    private int _contextMenuPid = -1;
    private readonly TextEditor _filterEditor = new(64) { KeepsUndo = false };
    private readonly TextEditor _newProcEditor = new(260) { KeepsUndo = false };
    private readonly TextEditor _lockPathEditor = new(320) { KeepsUndo = false };
    private readonly SelectState _intervalSelect = new() { Selected = 2 }; // 2s default
    private readonly SelectState _groupSelect = new() { Selected = 0 };    // None / Status
    private TableState _table;

    private static TableState CreateProcessTable(bool includeSparklines, int sortCol, bool sortDesc)
    {
        if (includeSparklines)
        {
            return new TableState(
                new TableColumn("Process", 190, 120, Share: 1),
                new TableColumn("PID", 72, 56, Align: TextAlign.End),
                new TableColumn("CPU", 72, 58, Align: TextAlign.End),
                new TableColumn("GPU", 68, 54, Align: TextAlign.End),
                new TableColumn("Memory", 104, 80, Align: TextAlign.End),
                new TableColumn("Disk", 102, 82, Align: TextAlign.End),
                new TableColumn("Status", 94, 74),
                new TableColumn("CPU ~", 70, 56),
                new TableColumn("Mem ~", 70, 56))
            {
                RowHeight = 32,
                SortColumn = sortCol,
                SortDescending = sortDesc,
                Striped = true,
                Density = TableDensity.Compact,
            };
        }

        return new TableState(
            new TableColumn("Process", 220, 140, Share: 1),
            new TableColumn("PID", 76, 60, Align: TextAlign.End),
            new TableColumn("CPU", 76, 60, Align: TextAlign.End),
            new TableColumn("GPU", 72, 56, Align: TextAlign.End),
            new TableColumn("Memory", 108, 84, Align: TextAlign.End),
            new TableColumn("Disk", 108, 84, Align: TextAlign.End),
            new TableColumn("Status", 96, 76))
        {
            RowHeight = 30,
            SortColumn = sortCol,
            SortDescending = sortDesc,
            Striped = true,
            Density = TableDensity.Compact,
        };
    }

    private static readonly SelectOption[] GroupOptions = ["Flat", "By Status"];

    private int _selectedPid = -1;
    private bool _confirmKill;
    private int _confirmKillPid = -1;
    private string _confirmKillName = "";
    private bool _killTree;
    private bool _confirmRestartExplorer;
    private bool _showNewProcess;
    private bool _treeView;
    private bool _showLockFinder;
    private bool _lockScanning;
    private bool _isPollingProcesses;
    private string _lockStatus = "";
    private HashSet<int>? _lockingPids;
    private CancellationTokenSource? _lockCts;
    private int _lastSortColumn = ColCpu;
    private bool _lastSortDescending = true;
    private string _filterText = "";

    private void RenderProcessesView(IrisColors palette)
    {
        // Polling schedule for active live view
        double interval = IntervalSeconds[Math.Clamp(_intervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        if (interval > 0)
        {
            At(_nextPoll, PollProcessesCommand);
        }

        RenderResourceBar(palette);
        RenderToolbar();

        using (Row(id: "process-body").Grow().FillWidth().MinHeight(0).Gap(0)
            .OnKey(Keys.C, KeyModifiers.Ctrl, CopySelectedPidCommand)
            .OnKey(Keys.Delete, RequestKillCommand)
            .OnKey(Keys.Delete, KeyModifiers.Shift, RequestKillTreeCommand)
            .OnKey(Keys.Right, ExpandSelectedTreeNodeCommand)
            .OnKey(Keys.Left, CollapseSelectedTreeNodeCommand)
            .OnKey(Keys.Enter, OpenSelectedDrawerCommand))
        {
            RenderProcessTable(palette);

            ProcessRow? selected = FindSelectedProcess();
            if (selected != null)
            {
                RenderDetailDrawer(selected, palette);
            }
        }
    }

    private void RenderProcessDialogs()
    {
        if (_confirmKill)
        {
            if (_confirmKillPid > 0)
            {
                if (_killTree)
                {
                    Confirm(
                        "Kill process tree?",
                        Format($"Terminate {_confirmKillName} (PID {_confirmKillPid}) and all child processes?"),
                        "Kill Tree",
                        ConfirmKillCommand,
                        CancelKillCommand);
                }
                else
                {
                    Confirm(
                        "Kill process?",
                        Format($"Terminate {_confirmKillName} (PID {_confirmKillPid})?"),
                        "Kill",
                        ConfirmKillCommand,
                        CancelKillCommand);
                }
            }
            else
            {
                _confirmKill = false;
            }
        }

        if (_confirmRestartExplorer)
        {
            Confirm(
                "Restart Windows Explorer?",
                "This closes and relaunches explorer.exe. The taskbar and open Explorer windows will briefly disappear.",
                "Restart",
                ConfirmRestartExplorerCommand,
                CancelRestartExplorerCommand);
        }

        if (_showNewProcess)
        {
            using (Dialog().OnDismiss(CloseNewProcessCommand).DismissOnScrim().Width(420))
            {
                DialogTitle("Start New Process");
                using (Field("Executable or command"))
                {
                    TextField(_newProcEditor, "e.g. notepad.exe, cmd.exe, wt.exe", id: "new-proc-input")
                        .FillWidth()
                        .OnKey(Keys.Enter, LaunchNewProcessCommand);
                }

                using (Row().Gap(8).Justify(Justify.End).PadTop(8))
                {
                    Button("Cancel", CloseNewProcessCommand);
                    Button("Launch", LaunchNewProcessCommand, ButtonKind.Primary).Default();
                }
            }
        }
    }

    private void RenderResourceBar(IrisColors palette)
    {
        SystemTelemetry tel = _sampler.Telemetry;
        bool narrow = Below(680);
        bool twoByTwo = !narrow && Below(1120);

        using (Column(id: "resource-bar", role: Role.Region, label: "System resources")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .Fill(Colors.Surface)
            .BorderBottom(1, Colors.Border))
        {
            ColorF ramColor = tel.RamPercent >= 90f ? palette.GaugeHigh
                : tel.RamPercent >= 80f ? palette.GaugeMid
                : palette.SparkMem;
            ColorF cpuColor = GaugeColor(tel.CpuPercent, palette);
            float? gpuPct = tel.GpuPercent;
            ColorF gpuColor = gpuPct is float g ? GaugeColor(g, palette) : Colors.MutedText;

            if (twoByTwo)
            {
                using (Row().FillWidth().Gap(10))
                {
                    MetricRingGraphCard("cpu-card", "CPU", tel.CpuPercent, cpuColor, _sampler.CpuHistory, stacked: false);
                    MetricRingGraphCard("ram-card", "RAM", tel.RamPercent, ramColor, _sampler.RamHistory, stacked: false);
                }

                using (Row().FillWidth().Gap(10))
                {
                    MetricRingGraphCard("gpu-card", "GPU", gpuPct, gpuColor, _sampler.GpuHistory, stacked: false);
                    DiskMetricCard(tel.TotalDiskBytesPerSec, palette, stacked: false);
                }
            }
            else
            {
                using (Row().FillWidth().Gap(10).Direction(narrow ? Axis.Column : Axis.Row))
                {
                    MetricRingGraphCard("cpu-card", "CPU", tel.CpuPercent, cpuColor, _sampler.CpuHistory, stacked: narrow);
                    MetricRingGraphCard("ram-card", "RAM", tel.RamPercent, ramColor, _sampler.RamHistory, stacked: narrow);
                    MetricRingGraphCard("gpu-card", "GPU", gpuPct, gpuColor, _sampler.GpuHistory, stacked: narrow);
                    DiskMetricCard(tel.TotalDiskBytesPerSec, palette, stacked: narrow);
                }
            }

            // Quiet secondary metadata bar (single line, with Commit integrated cleanly)
            using (Row().FillWidth().Gap(14).ItemsCenter().Wrap())
            {
                QuietStatText("Memory", Format($"{tel.RamUsed / (1024.0 * 1024.0 * 1024.0):0.0} / {tel.RamTotal / (1024.0 * 1024.0 * 1024.0):0.0} GB"));
                ColorF? commitColor = tel.CommitPercent >= 95f ? palette.GaugeHigh
                    : tel.CommitPercent >= 85f ? palette.GaugeMid
                    : null;
                QuietStatText("Commit", Format($"{tel.CommitUsed / (1024.0 * 1024.0 * 1024.0):0.0} / {tel.CommitTotal / (1024.0 * 1024.0 * 1024.0):0.0} GB ({tel.CommitPercent:0}%)"), commitColor);
                QuietStatText("Cores", Format($"{tel.CpuCores}"));
                StatReadoutUptimeQuiet("Uptime", tel.UptimeSeconds);
                QuietStatText("Processes", Format($"{tel.ProcessCount}"));
                if (tel.BatteryPercent is int batteryPct)
                {
                    QuietStatText("Battery", tel.BatteryCharging ? Format($"{batteryPct}% AC") : Format($"{batteryPct}%"));
                }

                Spacer();

                // Clickable startup timing readout (opens detailed breakdown dialog)
                if (StartupMetrics.FirstFrameMs >= 0)
                {
                    long displayMs = StartupMetrics.ReadyMs >= 0 ? StartupMetrics.ReadyMs : StartupMetrics.FirstFrameMs;
                    Button(
                        Format($"Start {displayMs} ms"),
                        ToggleStartupStatsCommand,
                        ButtonKind.Ghost)
                        .Caption()
                        .PadX(6)
                        .PadY(2)
                        .Radius(4)
                        .Muted()
                        .Tooltip("Show startup timing breakdown");
                }
                else if (!_initialSampleDone)
                {
                    Text("Loading…").Caption().Muted();
                }

                using (Row().Gap(5).ItemsCenter())
                {
                    bool live = IntervalSeconds[_intervalSelect.Selected] > 0;
                    Box().Size(6).Radius(3).Fill(live ? palette.GaugeLow : Colors.MutedText);
                    Text(live ? "Live" : "Paused").Caption().TextColor(live ? palette.GaugeLow : Colors.MutedText);
                }
            }
        }
    }

    private void MetricRingGraphCard(string id, string label, float? percent, ColorF color, PlotSeries series, bool stacked)
    {
        float clamped = percent is float p ? Math.Clamp(p, 0f, 100f) : 0f;
        ColorF arcColor = percent.HasValue ? color : ColorF.Transparent;

        using (Row(id: id)
            .Share(!stacked)
            .FillWidth(stacked)
            .Height(56)
            .PadX(10)
            .PadY(8)
            .Gap(10)
            .Radius(8)
            .Fill(Colors.Background)
            .Border(1, Colors.Border)
            .ItemsCenter())
        {
            using (Column().Size(38).ItemsCenter().JustifyCenter().KeepSize())
            {
                Box()
                    .Absolute(0, 0)
                    .Size(38)
                    .RingArc(arcColor, arcColor, clamped * 3.6f, 3.5f, Colors.Well, 19)
                    .Snap();
                if (percent.HasValue)
                {
                    Text($"{MathF.Round(clamped):0}").Caption().Bold().Center();
                }
                else
                {
                    Text("—").Caption().Muted().Center();
                }
            }

            using (Column().Gap(1).MinWidth(50).KeepSize())
            {
                Text(label).Caption().Muted().Bold();
                if (percent.HasValue)
                {
                    Text($"{clamped:0.0}%").Lead().Bold().TextColor(color);
                }
                else
                {
                    Text("—").Lead().Bold().Muted();
                }
            }

            using (Row().Grow().MinWidth(48).Height(34).PadX(4).PadY(3).Radius(5).Fill(Colors.Tint(color, 0.05f)).Clip())
            {
                Plot(series, 1.5f, _isSoftwareGpu ? 0f : 0.18f, label: label)
                    .Grow()
                    .FillHeight()
                    .TextColor(color)
                    .Snap();
            }
        }
    }

    private void DiskMetricCard(ulong bytesPerSec, IrisColors palette, bool stacked)
    {
        using (Row(id: "disk-card")
            .Share(!stacked)
            .FillWidth(stacked)
            .Height(56)
            .PadX(10)
            .PadY(8)
            .Gap(10)
            .Radius(8)
            .Fill(Colors.Background)
            .Border(1, Colors.Border)
            .ItemsCenter())
        {
            using (Column()
                .Size(38)
                .Radius(19)
                .Fill(Colors.Tint(palette.SparkDisk, 0.14f))
                .ItemsCenter()
                .JustifyCenter()
                .KeepSize())
            {
                Icon(StorageIcon, 18, label: "Disk I/O").TextColor(palette.SparkDisk);
            }

            using (Column().Gap(1).MinWidth(74).KeepSize())
            {
                Text("DISK I/O").Caption().Muted().Bold();
                FormatRateText(bytesPerSec, palette.SparkDisk, lead: true);
            }

            using (Row().Grow().MinWidth(48).Height(34).PadX(4).PadY(3).Radius(5).Fill(Colors.Tint(palette.SparkDisk, 0.05f)).Clip())
            {
                Plot(_sampler.DiskHistory, 1.5f, _isSoftwareGpu ? 0f : 0.18f, label: "Disk I/O Rate")
                    .Grow()
                    .FillHeight()
                    .TextColor(palette.SparkDisk)
                    .Snap();
            }
        }
    }

    private void QuietStatText(string label, ReadOnlySpan<char> value, ColorF? valueColor = null)
    {
        using (Row(id: label).Gap(5).ItemsBaseline())
        {
            Text(label).Caption().Muted();
            Text(value).Caption().Bold().Font(FontId.Monospace).TextColor(valueColor);
        }
    }

    private void StatReadoutUptimeQuiet(string label, ulong seconds)
    {
        ulong days = seconds / 86400;
        ulong hours = (seconds % 86400) / 3600;
        ulong minutes = (seconds % 3600) / 60;

        using (Row(id: label).Gap(5).ItemsBaseline())
        {
            Text(label).Caption().Muted();
            if (days > 0)
            {
                Text($"{days}d {hours}h").Caption().Bold().Font(FontId.Monospace);
            }
            else if (hours > 0)
            {
                Text($"{hours}h {minutes}m").Caption().Bold().Font(FontId.Monospace);
            }
            else
            {
                Text($"{minutes}m").Caption().Bold().Font(FontId.Monospace);
            }
        }
    }

    private void RenderToolbar()
    {
        using (Column(id: "process-toolbar")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .Fill(Colors.Background)
            .BorderBottom(1, Colors.Border))
        {
            using (Row().FillWidth().Gap(6).ItemsCenter().Wrap())
            {
                TextField(_filterEditor, "Filter: name, cpu>10, mem>200mb, pid:1234  (Ctrl+F)", id: "process-search", label: "Filter processes")
                    .Grow()
                    .MinWidth(180)
                    .Small()
                    .PadY(4)
                    .OnChange(FilterChangedCommand)
                    .OnKey(Keys.Down, JumpToProcessTableCommand)
                    .OnKey(Keys.Enter, JumpToProcessTableAndOpenCommand);

                if (_filterText.Length > 0)
                {
                    MicroButton("Clear", ClearFilterCommand, ButtonKind.Ghost, label: "Clear filter");
                }

                ProButton(
                    _treeView ? "Flat" : "Tree",
                    ToggleTreeViewCommand,
                    _treeView ? ButtonKind.Primary : ButtonKind.Ghost,
                    label: "Toggle process tree view");

                ProButton(
                    "Lock",
                    ToggleLockFinderCommand,
                    _showLockFinder ? ButtonKind.Primary : ButtonKind.Ghost,
                    label: "Toggle Lock Finder (Ctrl+L)");

                ProButton("+ New", OpenNewProcessCommand, ButtonKind.Ghost, label: "Start new process");
                ProButton("Explorer", RestartExplorerCommand, ButtonKind.Ghost, label: "Restart Windows Explorer");
                ProButton("Export", ExportProcessesCsvCommand, ButtonKind.Ghost, label: "Export processes CSV");

                Box().Width(1).Height(18).Fill(Colors.Border);

                Select(_groupSelect, GroupOptions, GroupChangedCommand, label: "Group processes")
                    .Width(96)
                    .Small();

                Select(_intervalSelect, IntervalLabels, IntervalChangedCommand, label: "Refresh interval")
                    .Width(76)
                    .Small();

                ProButton("Refresh", RefreshProcessesCommand, ButtonKind.Standard, label: "Refresh processes");
            }

            // Inline Lock Finder Bar
            if (_showLockFinder)
            {
                using (Row(id: "lock-finder-bar")
                    .FillWidth()
                    .Gap(6)
                    .PadX(10)
                    .PadY(6)
                    .Radius(6)
                    .Fill(Colors.Surface)
                    .Border(1, Colors.Border)
                    .ItemsCenter()
                    .Wrap())
                {
                    Text("Lock Finder").Caption().Bold().TextColor(Colors.AccentText);
                    TextField(_lockPathEditor, "Paste locked file or folder path and press Enter…", id: "lock-path-input", label: "Locked file or folder path")
                        .Grow()
                        .MinWidth(200)
                        .Small()
                        .PadY(3)
                        .OnKey(Keys.Enter, RunLockLookupCommand);

                    ProButton("File…", BrowseLockFileCommand, ButtonKind.Standard, label: "Choose file to check for locks");
                    ProButton("Folder…", BrowseLockFolderCommand, ButtonKind.Standard, label: "Choose folder to check for locks");

                    if (_lockScanning)
                    {
                        Spinner().Size(14);
                        ProButton("Cancel", CancelLockLookupCommand, ButtonKind.Destructive);
                    }
                    else
                    {
                        ProButton("Check", RunLockLookupCommand, ButtonKind.Primary);
                    }

                    Button(Icons.Close, CloseLockFinderCommand, ButtonKind.Ghost, label: "Close Lock Finder").Pad(4);
                }

                if (_lockStatus.Length > 0)
                {
                    using (Row().FillWidth().Gap(8).ItemsCenter())
                    {
                        Badge(_lockingPids is { Count: > 0 } ? "Locked" : "Info", _lockingPids is { Count: > 0 } ? NoticeKind.Warning : NoticeKind.Info);
                        Text(_lockStatus).Caption().Muted();
                        if (_lockingPids != null)
                        {
                            Button("Clear filter", ClearLockFilterCommand, ButtonKind.Link);
                        }
                    }
                }
            }

            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween))
            {
                Text($"{_filtered.Count} of {_sampler.Processes.Count} processes").Caption().Muted();
                Text("F1 for shortcuts · Ctrl+K for commands").Caption().Muted();
            }
        }
    }

    private void RenderProcessTable(IrisColors palette)
    {
        if (!_treeView && (_table.SortColumn != _lastSortColumn || _table.SortDescending != _lastSortDescending))
        {
            _lastSortColumn = _table.SortColumn;
            _lastSortDescending = _table.SortDescending;
            ApplySort();
        }

        using (Column(id: "process-table-wrap").Grow().FillHeight().MinWidth(0).Pad(12))
        {
            using (Card().Grow().FillWidth().Pad(0).Clip())
            {
                using (Container<Command> table = Table(_table, _filtered.Count, TableChangedCommand, id: "process-table")
                    .Grow()
                    .FillWidth()
                    .OnContextMenu(OpenProcessContextMenuCommand))
                {
                    foreach (int index in table.RowsOnScreen)
                    {
                        if (index < 0 || index >= _filtered.Count)
                        {
                            continue;
                        }

                        ProcessRow proc = _filtered[index];
                        ColorF cpuColor = GaugeColor(proc.CpuPercent, palette);

                        using (TableRow(_table, index, id: proc.Pid).Snap())
                        {
                            bool isPinned = _settings.PinnedProcesses.Contains(proc.Name);
                            bool hasKids = _treeView && _treeParentPids.Contains(proc.Pid);
                            bool isExpanded = _expandedPids.Contains(proc.Pid);

                            if (_treeView)
                            {
                                using (Row().Gap(4).ItemsCenter().PadStart(Math.Min(proc.TreeDepth, 6) * 12))
                                {
                                    if (hasKids)
                                    {
                                        Button(isExpanded ? "▾" : "▸", ToggleTreeNodeCommand(proc.Pid), ButtonKind.Ghost)
                                            .Caption()
                                            .MinWidth(24)
                                            .MinHeight(24)
                                            .Pad(0)
                                            .Label(isExpanded ? Format($"Collapse {proc.Name}") : Format($"Expand {proc.Name}"));
                                    }
                                    else if (proc.TreeDepth > 0)
                                    {
                                        Text("·").Small().Muted();
                                    }

                                    if (isPinned)
                                    {
                                        Text("★").Small().TextColor(Colors.Accent);
                                    }

                                    Text(proc.Name).Small().Bold().Ellipsis();
                                }
                            }
                            else if (isPinned)
                            {
                                using (Row().Gap(4).ItemsCenter())
                                {
                                    Text("★").Small().TextColor(Colors.Accent);
                                    Text(proc.Name).Small().Bold().Ellipsis();
                                }
                            }
                            else
                            {
                                Text(proc.Name).Small().Bold().Ellipsis();
                            }

                            Text($"{proc.Pid}").Small().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
                            Text($"{proc.CpuPercent:0.0}%").Small().Font(FontId.Monospace).TextColor(proc.CpuPercent >= 10 ? cpuColor : null).TextAlign(TextAlign.End);
                            if (proc.GpuPercent >= 0.1f)
                            {
                                Text($"{proc.GpuPercent:0.0}%").Small().Font(FontId.Monospace).TextColor(proc.GpuPercent >= 10 ? GaugeColor(proc.GpuPercent, palette) : null).TextAlign(TextAlign.End);
                            }
                            else
                            {
                                Text("—").Small().Muted().TextAlign(TextAlign.End);
                            }

                            FormatByteSize(proc.MemoryBytes, align: TextAlign.End);
                            FormatDiskCell(proc.DiskBytesPerSec);
                            // Quiet status indicator: only abnormal states get a loud pill badge.
                            if (proc.Status == "Running")
                            {
                                using (Row().Gap(6).ItemsCenter())
                                {
                                    Box().Size(6).Radius(3).Fill(palette.GaugeLow);
                                    Text("Running").Caption().Muted();
                                }
                            }
                            else
                            {
                                Badge(proc.Status, NoticeKind.Warning);
                            }

                            if (_showTableSparklines)
                            {
                                // Line-only sparklines (area = 0) avoid full-height gradient overdraw during scrolling.
                                ColorF sparkCpuColor = cpuColor with { A = proc.CpuPercent >= 1f ? 0.9f : 0.45f };
                                ColorF sparkMemColor = palette.SparkMem with { A = 0.55f };
                                using (Row().FillWidth().ItemsCenter().JustifyCenter().PadX(6))
                                {
                                    Plot(proc.CpuSpark, 1.25f, 0f, label: "CPU trend")
                                        .FillWidth()
                                        .Height(16)
                                        .TextColor(sparkCpuColor)
                                        .Snap();
                                }

                                using (Row().FillWidth().ItemsCenter().JustifyCenter().PadX(6))
                                {
                                    Plot(proc.MemSpark, 1.25f, 0f, label: "Memory trend")
                                        .FillWidth()
                                        .Height(16)
                                        .TextColor(sparkMemColor)
                                        .Snap();
                                }
                            }
                        }
                    }
                }
            }
        }

        if (_showProcContextMenu && _contextMenuPid > 0)
        {
            ProcessRow? ctxRow = FindProcessByPid(_contextMenuPid);
            if (ctxRow == null)
            {
                _showProcContextMenu = false;
            }
            else
            {
                bool ctxPinned = _settings.PinnedProcesses.Contains(ctxRow.Name);
                using (ContextMenu().OnDismiss(CloseProcessContextMenuCommand))
                {
                    MenuHeading(ctxRow.Name);
                    MenuItem("Open Details", CtxOpenDetailsCommand);
                    MenuItem(ctxPinned ? "Unpin Process" : "Pin Process", CtxTogglePinCommand);
                    MenuItem("View in Network", CtxViewNetworkCommand);
                    MenuSeparator();
                    MenuItem("Copy PID", CtxCopyPidCommand);
                    MenuItem("Copy Name", CtxCopyNameCommand);
                    if (!string.IsNullOrEmpty(ctxRow.ExePath))
                    {
                        MenuItem("Copy Path", CtxCopyPathCommand);
                        MenuItem("Open File Location", CtxRevealExeCommand);
                    }

                    MenuSeparator();
                    MenuItem("End Process", CtxKillCommand);
                    MenuItem("End Process Tree", CtxKillTreeCommand);
                }
            }
        }
    }

    private void FormatDiskCell(ulong bytesPerSec)
    {
        if (bytesPerSec >= 1024UL * 1024UL)
        {
            Text($"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s").Small().Font(FontId.Monospace).TextAlign(TextAlign.End);
        }
        else if (bytesPerSec >= 1024UL)
        {
            Text($"{bytesPerSec / 1024.0:0.0} KB/s").Small().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
        }
        else
        {
            Text("—").Small().Muted().TextAlign(TextAlign.End);
        }
    }

    private void RenderDetailDrawer(ProcessRow proc, IrisColors palette)
    {
        using (Column(id: "process-drawer", role: Role.Complementary, label: "Process details")
            .Width(296)
            .FillHeight()
            .Pad(12)
            .Gap(8)
            .Fill(Colors.Surface)
            .BorderStart(1, Colors.Border)
            .ScrollY())
        {
            // Header
            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween).Gap(8))
            {
                using (Column().Gap(2).Grow().MinWidth(0))
                {
                    Text(proc.DisplayName ?? proc.Name).Lead().Bold().Ellipsis();
                    if (!string.IsNullOrEmpty(proc.DisplayName) && !string.Equals(proc.DisplayName, proc.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        Text(proc.Name).Caption().Muted().Font(FontId.Monospace).Ellipsis();
                    }

                    using (Row().Gap(6).ItemsCenter())
                    {
                        Badge(proc.Status, proc.Status == "Running" ? NoticeKind.Success : NoticeKind.Warning);
                        if (proc.IsElevated is bool elevated)
                        {
                            Badge(elevated ? "Elevated" : "Standard", elevated ? NoticeKind.Warning : NoticeKind.Neutral);
                        }
                    }
                }

                Button(Icons.Close, CloseDrawerCommand, ButtonKind.Ghost, label: "Close details").Pad(4);
            }

            // Compact 2-column metadata grid (all info above the fold!)
            using (Column().FillWidth().Gap(8).Pad(10).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
            {
                using (Row().FillWidth().Gap(12))
                {
                    DrawerStatCell("PID", Format($"{proc.Pid}"));
                    DrawerStatCell("Parent", proc.ParentPid > 0 ? Format($"{proc.ParentPid}") : "—");
                }

                using (Row().FillWidth().Gap(12))
                {
                    DrawerStatCell("CPU", Format($"{proc.CpuPercent:0.0}%"));
                    DrawerStatCell("GPU", proc.GpuPercent >= 0.1f ? Format($"{proc.GpuPercent:0.0}%") : "—");
                }

                using (Row().FillWidth().Gap(12))
                {
                    using (Column(id: "mem-cell").Share().Gap(1))
                    {
                        Text("Memory").Caption().Muted();
                        FormatByteSize(proc.MemoryBytes);
                    }

                    using (Column(id: "disk-cell").Share().Gap(1))
                    {
                        Text("Disk I/O").Caption().Muted();
                        if (proc.DiskBytesPerSec > 0)
                        {
                            FormatRateText(proc.DiskBytesPerSec);
                        }
                        else
                        {
                            Text("—").Caption().Muted().Font(FontId.Monospace);
                        }
                    }
                }

                using (Row().FillWidth().Gap(12))
                {
                    DrawerStatCell("Handles", Format($"{proc.HandleCount:N0}"));
                    DrawerStatCell("Threads", Format($"{proc.ThreadCount:N0}"));
                }

                if (!string.IsNullOrEmpty(proc.UserName))
                {
                    DrawerMetaRow("User", proc.UserName);
                }

                if (proc.StartTime is DateTime started)
                {
                    DrawerMetaRow("Started", $"{started:yyyy-MM-dd HH:mm:ss}");
                }
            }

            // Active Network Connections for this PID
            if (_selectedProcConns.Count > 0)
            {
                using (Column().FillWidth().Gap(6).Pad(10).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
                {
                    using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
                    {
                        Text($"Network Connections ({_selectedProcConns.Count})").Caption().Muted().Bold();
                        MicroButton("View in Network", JumpToProcessNetworkCommand, ButtonKind.Link, label: "Filter Network view to this process");
                    }

                    int limit = Math.Min(_selectedProcConns.Count, 8);
                    for (int i = 0; i < limit; i++)
                    {
                        NetConnectionRow conn = _selectedProcConns[i];
                        using (Row(id: i).FillWidth().Justify(Justify.SpaceBetween).Gap(6).ItemsCenter())
                        {
                            Text($"{conn.Protocol} {conn.RemoteAddr}").Caption().Font(FontId.Monospace).Ellipsis().Grow();
                            Text(conn.State).Caption().Muted();
                        }
                    }
                }
            }

            // Live CPU & Memory sparkline cards
            using (Row().FillWidth().Gap(8))
            {
                using (Column().Share().Gap(4).Pad(8).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
                {
                    using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsBaseline())
                    {
                        Text("CPU").Caption().Muted().Bold();
                        Text($"{proc.CpuPercent:0.0}%").Caption().Bold().TextColor(GaugeColor(proc.CpuPercent, palette));
                    }

                    Plot(proc.CpuSpark, 1.5f, 0.22f, label: "Selected process CPU")
                        .FillWidth()
                        .Height(42)
                        .TextColor(GaugeColor(proc.CpuPercent, palette))
                        .Snap();
                }

                using (Column().Share().Gap(4).Pad(8).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
                {
                    using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsBaseline())
                    {
                        Text("Memory").Caption().Muted().Bold();
                        FormatByteSize(proc.MemoryBytes, palette.SparkMem);
                    }

                    Plot(proc.MemSpark, 1.5f, 0.22f, label: "Selected process memory")
                        .FillWidth()
                        .Height(42)
                        .TextColor(palette.SparkMem)
                        .Snap();
                }
            }

            // Executable Path
            using (Column().FillWidth().Gap(4).Pad(10).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
            {
                using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
                {
                    Text("Executable").Caption().Muted().Bold();
                    if (!string.IsNullOrEmpty(proc.ExePath))
                    {
                        using (Row().Gap(4))
                        {
                            MicroButton("Copy", CopySelectedPathCommand, ButtonKind.Ghost, label: "Copy executable path");
                            MicroButton("Open", RevealSelectedExeCommand, ButtonKind.Ghost, label: "Open folder in Explorer");
                        }
                    }
                }

                Text(string.IsNullOrEmpty(proc.ExePath) ? "—" : proc.ExePath).Caption().Font(FontId.Monospace).Wrap();
            }

            // Locked files attributed to this PID (from Lock Finder)
            if (_lockOwnersByPid.TryGetValue(proc.Pid, out LockOwnerInfo? lockOwner) && lockOwner.LockedFiles.Count > 0)
            {
                using (Column().FillWidth().Gap(4).Pad(10).Radius(6).Fill(Colors.Tint(Colors.Warning, 0.12f)).Border(1, Colors.Warning))
                {
                    Text($"Locked Files ({lockOwner.LockedFiles.Count})").Caption().Bold();
                    foreach (string lockedFile in lockOwner.LockedFiles)
                    {
                        Text(lockedFile, id: lockedFile).Caption().Font(FontId.Monospace).Wrap();
                    }
                }
            }

            // Working Directory
            if (!string.IsNullOrEmpty(proc.WorkingDirectory))
            {
                using (Column().FillWidth().Gap(4).Pad(10).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
                {
                    using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
                    {
                        Text("Working Directory").Caption().Muted().Bold();
                        MicroButton("Copy", CopySelectedCwdCommand, ButtonKind.Ghost, label: "Copy working directory");
                    }

                    Text(proc.WorkingDirectory).Caption().Font(FontId.Monospace).Wrap();
                }
            }

            // Command Line
            using (Column().FillWidth().Gap(4).Pad(10).Radius(6).Fill(Colors.Background).Border(1, Colors.Border))
            {
                using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
                {
                    Text("Command Line").Caption().Muted().Bold();
                    if (!string.IsNullOrEmpty(proc.CommandLine))
                    {
                        MicroButton("Copy", CopySelectedCmdLineCommand, ButtonKind.Ghost, label: "Copy command line");
                    }
                }

                Text(string.IsNullOrEmpty(proc.CommandLine) ? "—" : proc.CommandLine).Caption().Font(FontId.Monospace).Wrap();
            }

            // Secondary actions
            bool isPinned = _settings.PinnedProcesses.Contains(proc.Name);
            using (Row().FillWidth().Gap(6).Wrap())
            {
                ProButton(isPinned ? "Unpin" : "Pin", TogglePinSelectedCommand, ButtonKind.Standard);
                ProButton("Copy PID", CopySelectedPidCommand, ButtonKind.Standard);
                ProButton("Copy Name", CopySelectedNameCommand, ButtonKind.Standard);
            }

            Spacer();

            // Danger actions
            using (Row().FillWidth().Gap(8))
            {
                ProButton("End Process", RequestKillCommand, ButtonKind.Destructive).Share();
                ProButton("End Tree", RequestKillTreeCommand, ButtonKind.Standard).Share();
            }
        }
    }

    private void DrawerStatCell(string label, ReadOnlySpan<char> value)
    {
        using (Column(id: label).Share().Gap(1))
        {
            Text(label).Caption().Muted();
            Text(value).Caption().Bold().Font(FontId.Monospace).Ellipsis();
        }
    }

    private void DrawerMetaRow(string label, string value)
    {
        using (Row(id: label).FillWidth().Justify(Justify.SpaceBetween).Gap(8).ItemsCenter())
        {
            Text(label).Caption().Muted();
            Text(value).Caption().Font(FontId.Monospace).Ellipsis();
        }
    }

    private ProcessRow? FindSelectedProcess() => FindProcessByPid(_selectedPid);

    private ProcessRow? FindProcessByPid(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        foreach (ProcessRow row in _sampler.Processes)
        {
            if (row.Pid == pid)
            {
                return row;
            }
        }

        return null;
    }

    private ProcessFilter _processFilter = new("");

    private void ApplyFilterAndSort()
    {
        _filtered.Clear();
        if (_processFilter.Query != _filterText)
        {
            _processFilter = new ProcessFilter(_filterText);
        }

        foreach (ProcessRow row in _sampler.Processes)
        {
            row.TreeDepth = 0;
            if (_lockingPids != null && !_lockingPids.Contains(row.Pid))
            {
                continue;
            }

            if (_processFilter.Matches(row))
            {
                _filtered.Add(row);
            }
        }

        if (_treeView)
        {
            OrderAsTree();
        }
        else
        {
            ApplySort();
        }

        // Keep table highlight synced to the selected PID after re-sorting on live polls.
        if (_selectedPid > 0)
        {
            int newIndex = -1;
            for (int i = 0; i < _filtered.Count; i++)
            {
                if (_filtered[i].Pid == _selectedPid)
                {
                    newIndex = i;
                    break;
                }
            }

            if (newIndex >= 0 && _table.FocusRow != newIndex)
            {
                _table.Choose(newIndex);
            }
        }
    }

    private void OrderAsTree()
    {
        foreach (List<ProcessRow> list in _treeChildren.Values)
        {
            list.Clear();
            _treeListPool.Add(list);
        }

        _treeByPid.Clear();
        _treeChildren.Clear();
        _treeRoots.Clear();

        foreach (ProcessRow row in _filtered)
        {
            _treeByPid[row.Pid] = row;
        }

        foreach (ProcessRow row in _filtered)
        {
            if (row.ParentPid != 0 && row.ParentPid != row.Pid && _treeByPid.ContainsKey(row.ParentPid))
            {
                if (!_treeChildren.TryGetValue(row.ParentPid, out List<ProcessRow>? list))
                {
                    if (_treeListPool.Count > 0)
                    {
                        int last = _treeListPool.Count - 1;
                        list = _treeListPool[last];
                        _treeListPool.RemoveAt(last);
                    }
                    else
                    {
                        list = [];
                    }

                    _treeChildren[row.ParentPid] = list;
                }

                list.Add(row);
            }
            else
            {
                _treeRoots.Add(row);
            }
        }

        _treeRoots.Sort(static (a, b) => b.CpuPercent.CompareTo(a.CpuPercent));
        _treeParentPids.Clear();
        foreach (var pair in _treeChildren)
        {
            if (pair.Value.Count > 0)
            {
                _treeParentPids.Add(pair.Key);
            }
        }

        _treeOrdered.Clear();
        _treeVisited.Clear();

        void Visit(ProcessRow node, int depth)
        {
            if (!_treeVisited.Add(node.Pid))
            {
                return;
            }

            node.TreeDepth = depth;
            _treeOrdered.Add(node);
            if (_expandedPids.Contains(node.Pid) && _treeChildren.TryGetValue(node.Pid, out List<ProcessRow>? kids))
            {
                kids.Sort(static (a, b) => b.CpuPercent.CompareTo(a.CpuPercent));
                foreach (ProcessRow kid in kids)
                {
                    Visit(kid, depth + 1);
                }
            }
        }

        foreach (ProcessRow root in _treeRoots)
        {
            Visit(root, 0);
        }

        _filtered.Clear();
        _filtered.AddRange(_treeOrdered);
    }

    private void ApplySort()
    {
        int col = _table.SortColumn;
        bool desc = _table.SortDescending;
        bool groupByStatus = _groupSelect.Selected == 1;

        _filtered.Sort((left, right) =>
        {
            // Keep pinned processes anchored at the top.
            bool leftPinned = _settings.PinnedProcesses.Contains(left.Name);
            bool rightPinned = _settings.PinnedProcesses.Contains(right.Name);
            if (leftPinned != rightPinned)
            {
                return leftPinned ? -1 : 1;
            }

            if (groupByStatus)
            {
                int statusCmp = string.Compare(left.Status, right.Status, StringComparison.OrdinalIgnoreCase);
                if (statusCmp != 0)
                {
                    return statusCmp;
                }
            }

            int cmp = col switch
            {
                ColName => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase),
                ColPid => left.Pid.CompareTo(right.Pid),
                ColCpu => left.CpuPercent.CompareTo(right.CpuPercent),
                ColGpu => left.GpuPercent.CompareTo(right.GpuPercent),
                ColMemory => left.MemoryBytes.CompareTo(right.MemoryBytes),
                ColDisk => left.DiskBytesPerSec.CompareTo(right.DiskBytesPerSec),
                ColStatus => string.Compare(left.Status, right.Status, StringComparison.OrdinalIgnoreCase),
                _ => left.CpuPercent.CompareTo(right.CpuPercent),
            };

            if (cmp == 0)
            {
                cmp = left.Pid.CompareTo(right.Pid);
            }

            return desc ? -cmp : cmp;
        });
    }

    [Command]
    private void PollProcesses()
    {
        if (Window.State == WindowState.Minimized)
        {
            double interval = IntervalSeconds[Math.Clamp(_intervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
            _nextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
            return;
        }

        BeginPollProcesses();
    }

    [Command]
    private void RefreshProcesses() => BeginPollProcesses();

    private void BeginPollProcesses()
    {
        double interval = IntervalSeconds[Math.Clamp(_intervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _nextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;

        if (_isPollingProcesses)
        {
            return;
        }

        _isPollingProcesses = true;
        _ = Task.Run(() =>
        {
            try
            {
                // Run ALL process enumeration, I/O counters, and PDH GPU init/sampling off the UI thread
                // so slow Citrix/Cloud PC counters can never freeze input.
                _sampler.Sample();
            }
            finally
            {
                Post(ProcessesPolledCommand);
            }
        });
    }

    [Command]
    private void ProcessesPolled()
    {
        _isPollingProcesses = false;
        _sampler.ApplyPendingSample();
        ApplyFilterAndSort();
    }

    [Command]
    private void IntervalChanged()
    {
        double interval = IntervalSeconds[Math.Clamp(_intervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _nextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
        _settings.RefreshIntervalIndex = _intervalSelect.Selected;
        _settings.Save();
    }

    [Command]
    private void FilterChanged()
    {
        _filterText = _filterEditor.Value;
        _settings.ProcessFilter = _filterText;
        ApplyFilterAndSort();
    }

    [Command]
    private void JumpToProcessTable()
    {
        if (_filtered.Count > 0)
        {
            Focus("process-table", 0);
        }
    }

    private void BeginPopulateDetail(ProcessRow row)
    {
        if (row.DetailLoaded || !_detailLoadingPids.Add(row.Pid))
        {
            return;
        }

        int pid = row.Pid;
        string name = row.Name;
        _ = Task.Run(() =>
        {
            try
            {
                SystemSampler.ProcessDetail detail = SystemSampler.ReadDetail(pid);
                _completedDetails.Enqueue((pid, name, detail));
            }
            finally
            {
                Post(ProcessDetailReadyCommand);
            }
        });
    }

    [Command]
    private void ProcessDetailReady()
    {
        while (_completedDetails.TryDequeue(out var entry))
        {
            _detailLoadingPids.Remove(entry.Pid);
            ProcessRow? row = FindProcessByPid(entry.Pid);
            if (row != null && string.Equals(row.Name, entry.Name, StringComparison.OrdinalIgnoreCase))
            {
                SystemSampler.ApplyDetail(row, entry.Detail);
            }
        }
    }

    [Command]
    private void JumpToProcessTableAndOpen()
    {
        if (_filtered.Count > 0)
        {
            Focus("process-table", 0);
            ProcessRow row = _filtered[0];
            _selectedPid = row.Pid;
            BeginPopulateDetail(row);
            RefreshSelectedProcessConnections();
        }
    }

    [Command]
    private void OpenSelectedDrawer()
    {
        int focused = _table.FocusRow;
        if (focused >= 0 && focused < _filtered.Count)
        {
            ProcessRow row = _filtered[focused];
            _selectedPid = row.Pid;
            BeginPopulateDetail(row);
            RefreshSelectedProcessConnections();
        }
    }

    [Command]
    private void ClearFilter()
    {
        _filterEditor.Value = "";
        _filterText = "";
        _settings.ProcessFilter = "";
        _settings.Save();
        ApplyFilterAndSort();
    }

    [Command]
    private void ToggleTableSparklines()
    {
        _showTableSparklines = !_showTableSparklines;
        _settings.TableSparklines = _showTableSparklines;
        _settings.Save();
        _table = CreateProcessTable(_showTableSparklines, _table.SortColumn, _table.SortDescending);
        ApplyFilterAndSort();
        _toasts.Show(_showTableSparklines ? "Table sparklines enabled" : "Table sparklines disabled (low-CPU mode)", NoticeKind.Info);
    }

    [Command]
    private void ToggleTreeView()
    {
        _treeView = !_treeView;
        _settings.TreeView = _treeView;
        _settings.Save();
        ApplyFilterAndSort();
    }

    [Command]
    private void TableChanged()
    {
        if (!_treeView && (_table.SortColumn != _lastSortColumn || _table.SortDescending != _lastSortDescending))
        {
            _lastSortColumn = _table.SortColumn;
            _lastSortDescending = _table.SortDescending;
            _settings.SortColumn = _table.SortColumn;
            _settings.SortDescending = _table.SortDescending;
            _settings.Save();
            ApplySort();
        }

        int focused = _table.FocusRow;
        if (focused >= 0 && focused < _filtered.Count)
        {
            ProcessRow row = _filtered[focused];
            _selectedPid = row.Pid;
            BeginPopulateDetail(row);
            RefreshSelectedProcessConnections();
        }
        else if (_table.SelectedCount == 0)
        {
            _selectedPid = -1;
            _selectedProcConns.Clear();
        }
    }

    private void RefreshSelectedProcessConnections()
    {
        UpdateSelectedConnections();
        if (_selectedPid > 0 && Now - _lastNetworkPoll >= 2)
        {
            RefreshNetworkData(forDrawer: true);
        }
    }

    private void UpdateSelectedConnections()
    {
        _selectedProcConns.Clear();
        if (_selectedPid <= 0)
        {
            return;
        }

        foreach (NetConnectionRow conn in _network.Connections)
        {
            if (conn.Pid == _selectedPid)
            {
                _selectedProcConns.Add(conn);
            }
        }
    }

    [Command]
    private void GroupChanged()
    {
        _settings.GroupByIndex = _groupSelect.Selected;
        _settings.Save();
        ApplyFilterAndSort();
    }

    [Command]
    private void TogglePinSelected()
    {
        ProcessRow? row = FindSelectedProcess();
        if (row == null)
        {
            return;
        }

        if (!_settings.PinnedProcesses.Remove(row.Name))
        {
            _settings.PinnedProcesses.Add(row.Name);
            _toasts.Show($"Pinned {row.Name}", NoticeKind.Success);
        }
        else
        {
            _toasts.Show($"Unpinned {row.Name}", NoticeKind.Neutral);
        }

        _settings.Save();
        ApplyFilterAndSort();
    }

    [Command]
    private void CopySelectedPid()
    {
        ProcessRow? row = FindSelectedProcess();
        if (row != null)
        {
            SetClipboard(row.Pid.ToString());
            _toasts.Show($"Copied PID {row.Pid}", NoticeKind.Success);
        }
    }

    [Command]
    private void CopySelectedName()
    {
        ProcessRow? row = FindSelectedProcess();
        if (row != null)
        {
            SetClipboard(row.Name);
            _toasts.Show($"Copied {row.Name}", NoticeKind.Success);
        }
    }

    [Command]
    private void CopySelectedPath()
    {
        ProcessRow? row = FindSelectedProcess();
        if (!string.IsNullOrEmpty(row?.ExePath))
        {
            SetClipboard(row.ExePath);
            _toasts.Show("Copied executable path", NoticeKind.Success);
        }
    }

    [Command]
    private void CopySelectedCwd()
    {
        ProcessRow? row = FindSelectedProcess();
        if (!string.IsNullOrEmpty(row?.WorkingDirectory))
        {
            SetClipboard(row.WorkingDirectory);
            _toasts.Show("Copied working directory", NoticeKind.Success);
        }
    }

    [Command]
    private void ToggleTreeNode(int pid)
    {
        if (!_expandedPids.Remove(pid))
        {
            _expandedPids.Add(pid);
        }

        ApplyFilterAndSort();
    }

    [Command]
    private void ExpandSelectedTreeNode()
    {
        if (_treeView && _selectedPid > 0 && _treeParentPids.Contains(_selectedPid))
        {
            _expandedPids.Add(_selectedPid);
            ApplyFilterAndSort();
        }
    }

    [Command]
    private void CollapseSelectedTreeNode()
    {
        if (_treeView && _selectedPid > 0 && _expandedPids.Remove(_selectedPid))
        {
            ApplyFilterAndSort();
        }
    }

    [Command]
    private void OpenProcessContextMenu()
    {
        int row = _table.MenuRow;
        if (row >= 0 && row < _filtered.Count)
        {
            _contextMenuPid = _filtered[row].Pid;
            _selectedPid = _contextMenuPid;
            BeginPopulateDetail(_filtered[row]);
            RefreshSelectedProcessConnections();
            _showProcContextMenu = true;
        }
    }

    [Command]
    private void CloseProcessContextMenu() => _showProcContextMenu = false;

    [Command]
    private void CtxOpenDetails()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        ProcessRow? row = FindProcessByPid(_selectedPid);
        if (row != null)
        {
            BeginPopulateDetail(row);
            RefreshSelectedProcessConnections();
        }
    }

    [Command]
    private void CtxTogglePin()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        TogglePinSelected();
    }

    [Command]
    private void CtxViewNetwork()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        JumpToProcessNetwork();
    }

    [Command]
    private void CtxCopyPid()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        CopySelectedPid();
    }

    [Command]
    private void CtxCopyName()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        CopySelectedName();
    }

    [Command]
    private void CtxCopyPath()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        CopySelectedPath();
    }

    [Command]
    private void CtxRevealExe()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        RevealSelectedExe();
    }

    [Command]
    private void CtxKill()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        RequestKill();
    }

    [Command]
    private void CtxKillTree()
    {
        _showProcContextMenu = false;
        _selectedPid = _contextMenuPid;
        RequestKillTree();
    }

    [Command]
    private void CopySelectedCmdLine()
    {
        ProcessRow? row = FindSelectedProcess();
        if (!string.IsNullOrEmpty(row?.CommandLine))
        {
            SetClipboard(row.CommandLine);
            _toasts.Show("Copied command line", NoticeKind.Success);
        }
    }

    [Command]
    private void JumpToProcessNetwork()
    {
        ProcessRow? row = FindSelectedProcess();
        if (row == null)
        {
            return;
        }

        _netFilterText = row.Pid.ToString();
        _netFilterEditor.Value = _netFilterText;
        _netMode = 0;
        _netStateSelect.Selected = 0;
        _activeTab = TabNetwork;
        _settings.ActiveTab = TabNetwork;
        _settings.Save();
        ApplyNetFilter();
        RefreshNetworkData();
    }

    [Command]
    private void RevealSelectedExe()
    {
        ProcessRow? row = FindSelectedProcess();
        if (!string.IsNullOrEmpty(row?.ExePath))
        {
            if (!SystemSampler.TryRevealInExplorer(row.ExePath, out string? error))
            {
                _toasts.Show(error ?? "Unable to reveal file", NoticeKind.Error);
            }
        }
    }

    [Command]
    private void ToggleLockFinder()
    {
        _showLockFinder = !_showLockFinder;
        if (_showLockFinder)
        {
            Focus("lock-path-input");
        }
        else
        {
            _lockingPids = null;
            _lockStatus = "";
            ApplyFilterAndSort();
        }
    }

    [Command]
    private void CloseLockFinder()
    {
        _lockCts?.Cancel();
        _showLockFinder = false;
        _lockingPids = null;
        _lockStatus = "";
        ApplyFilterAndSort();
    }

    [Command]
    private void ClearLockFilter()
    {
        _lockingPids = null;
        _lockStatus = "";
        ApplyFilterAndSort();
    }

    [Command]
    private async void BrowseLockFile()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog { Kind = FileDialogKind.Open });
        if (pick.Paths.Length > 0)
        {
            _lockPathEditor.Value = pick.Paths[0];
            RunLockLookup();
        }
    }

    [Command]
    private async void BrowseLockFolder()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog { Kind = FileDialogKind.Folder });
        if (!string.IsNullOrEmpty(pick.Path))
        {
            _lockPathEditor.Value = pick.Path;
            RunLockLookup();
        }
    }

    [Command]
    private void CancelLockLookup() => _lockCts?.Cancel();

    [Command]
    private async void RunLockLookup()
    {
        string path = _lockPathEditor.Value.Trim().Trim('"');
        if (string.IsNullOrEmpty(path))
        {
            _toasts.Show("Enter a file or folder path to check.", NoticeKind.Warning);
            return;
        }

        _lockCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lockCts = cts;
        _lockScanning = true;
        _lockStatus = "Scanning open handles and Restart Manager locks…";

        try
        {
            LockLookupResult result = await LockFinderService.FindLockersAsync(path, cts.Token);
            if (!ReferenceEquals(_lockCts, cts))
            {
                return;
            }

            List<LockOwnerInfo> owners = result.Owners;
            _lockOwnersByPid.Clear();
            foreach (LockOwnerInfo owner in owners)
            {
                _lockOwnersByPid[owner.Pid] = owner;
            }

            string skippedNote = result.AccessDeniedProcesses > 0
                ? $" ({result.AccessDeniedProcesses} protected/elevated skipped — run as Admin for full scan)"
                : "";

            if (owners.Count == 0)
            {
                _lockingPids = null;
                if (result.Truncated)
                {
                    _lockStatus = $"No locks found in first {result.Scanned} files (folder truncated).{skippedNote}";
                }
                else if (result.HandlesInspected > 0)
                {
                    _lockStatus = $"No active locks found ({result.HandlesInspected:N0} handles checked).{skippedNote}";
                }
                else
                {
                    _lockStatus = $"No active locks found ({result.Scanned} file(s) checked).{skippedNote}";
                }

                _toasts.Show("No locking processes found", NoticeKind.Info);
            }
            else
            {
                _lockingPids = new HashSet<int>(owners.Select(static o => o.Pid));
                string summary = string.Join(", ", owners.Take(3).Select(static o => $"{o.AppName} ({o.Pid})"));
                _lockStatus = owners.Count > 3
                    ? $"Locked by {owners.Count} processes: {summary}…{skippedNote}"
                    : $"Locked by: {summary}{skippedNote}";
                _toasts.Show($"Found {owners.Count} locking process(es)", NoticeKind.Warning);
            }

            ApplyFilterAndSort();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_lockCts, cts))
            {
                _lockStatus = "Lock lookup cancelled.";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_lockCts, cts))
            {
                _lockStatus = $"Error: {ex.Message}";
                _toasts.Show(ex.Message, NoticeKind.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_lockCts, cts))
            {
                _lockScanning = false;
                _lockCts = null;
            }

            cts.Dispose();
        }
    }

    [Command]
    private void CloseDrawer() => _selectedPid = -1;

    [Command]
    private void RequestKill()
    {
        ProcessRow? target = FindSelectedProcess();
        if (target != null)
        {
            _confirmKillPid = target.Pid;
            _confirmKillName = target.Name;
            _killTree = false;
            _confirmKill = true;
        }
    }

    [Command]
    private void RequestKillTree()
    {
        ProcessRow? target = FindSelectedProcess();
        if (target != null)
        {
            _confirmKillPid = target.Pid;
            _confirmKillName = target.Name;
            _killTree = true;
            _confirmKill = true;
        }
    }

    [Command]
    private void CancelKill()
    {
        _confirmKill = false;
        _confirmKillPid = -1;
        _confirmKillName = "";
    }

    [Command]
    private void ConfirmKill()
    {
        int pid = _confirmKillPid;
        string name = _confirmKillName;
        bool tree = _killTree;
        _confirmKill = false;
        _confirmKillPid = -1;
        _confirmKillName = "";
        if (pid <= 0)
        {
            return;
        }

        bool ok = tree
            ? SystemSampler.TryKillTree(pid, out string? err)
            : SystemSampler.TryKill(pid, out err);

        if (ok)
        {
            _toasts.Show($"Terminated {name} (PID {pid})", NoticeKind.Success);
            if (_selectedPid == pid)
            {
                _selectedPid = -1;
            }

            BeginPollProcesses();
        }
        else
        {
            _toasts.Show(err ?? "Failed to terminate process", NoticeKind.Error);
        }
    }

    [Command]
    private void OpenNewProcess()
    {
        _newProcEditor.Value = "";
        _showNewProcess = true;
        Focus("new-proc-input");
    }

    [Command]
    private void CloseNewProcess() => _showNewProcess = false;

    [Command]
    private void LaunchNewProcess()
    {
        if (SystemSampler.TryLaunch(_newProcEditor.Value, out string? error))
        {
            _toasts.Show($"Launched {_newProcEditor.Value}", NoticeKind.Success);
            _showNewProcess = false;
        }
        else
        {
            _toasts.Show(error ?? "Failed to launch process", NoticeKind.Error);
        }
    }

    [Command]
    private void RestartExplorer() => _confirmRestartExplorer = true;

    [Command]
    private void CancelRestartExplorer() => _confirmRestartExplorer = false;

    [Command]
    private void ConfirmRestartExplorer()
    {
        _confirmRestartExplorer = false;
        if (SystemSampler.TryRestartExplorer(out string? error))
        {
            _toasts.Show("Restarted Windows Explorer", NoticeKind.Success);
        }
        else
        {
            _toasts.Show(error ?? "Failed to restart Explorer", NoticeKind.Error);
        }
    }

    [Command]
    private async void ExportProcessesCsv()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Save,
            FileName = "iris-processes.csv",
        });

        if (string.IsNullOrEmpty(pick.Path))
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Name,PID,ParentPID,CPU,GPU,MemoryBytes,DiskBytesPerSec,Status");
        foreach (ProcessRow r in _filtered)
        {
            sb.AppendLine($"{SystemSampler.EscapeCsv(r.Name)},{r.Pid},{r.ParentPid},{r.CpuPercent:0.00},{r.GpuPercent:0.00},{r.MemoryBytes},{r.DiskBytesPerSec},{SystemSampler.EscapeCsv(r.Status)}");
        }

        try
        {
            await File.WriteAllTextAsync(pick.Path, sb.ToString());
            _toasts.Show($"Exported {_filtered.Count} processes to CSV", NoticeKind.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Export failed: {ex.Message}", NoticeKind.Error);
        }
    }
}
