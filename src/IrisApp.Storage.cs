namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private static readonly SelectOption[] BenchSizeOptions = ["64 MB", "128 MB", "256 MB"];
    private static readonly int[] BenchSizeValues = [64, 128, 256];

    private static readonly ColorF[] TreemapColors =
    [
        ColorF.FromRgb(0x3B82F6), // blue
        ColorF.FromRgb(0xE34C75), // rose
        ColorF.FromRgb(0x10B981), // emerald
        ColorF.FromRgb(0x8B5CF6), // violet
        ColorF.FromRgb(0xF59E0B), // amber
        ColorF.FromRgb(0x06B6D4), // cyan
        ColorF.FromRgb(0xEC4899), // pink
        ColorF.FromRgb(0x6366F1), // indigo
    ];

    private readonly TextEditor _scanPathEditor = new(300) { KeepsUndo = false };
    private readonly TextEditor _benchPathEditor = new(300) { KeepsUndo = false, Value = Path.GetTempPath() };
    private readonly SelectState _benchSizeSelect = new() { Selected = 0 };
    private readonly TableState _diskChildrenTable = new(
        new TableColumn("Name", 180, 120, Share: 1),
        new TableColumn("Size", 88, 68, Align: TextAlign.End),
        new TableColumn("Share", 96, 70),
        new TableColumn("Files", 68, 52, Align: TextAlign.End))
    {
        RowHeight = 32,
        Striped = true,
        Density = TableDensity.Compact,
    };

    private int _storageMode; // 0 = Analyzer, 1 = Benchmark
    private bool _drivesLoading;
    private bool _scanIncludeHidden = true;
    private bool _scanning;
    private long _scanFiles;
    private long _scanBytes;
    private DiskNode? _scanRoot;
    private DiskNode? _currentDiskNode;
    private DiskNode? _treemapNode;
    private float _treemapW;
    private float _treemapH;
    private List<TreemapTile> _treemapTiles = [];
    private CancellationTokenSource? _scanCts;

    private bool _showDiskContextMenu;
    private DiskNode? _diskContextNode;
    private bool _benchmarking;
    private string _benchStatus = "";
    private string _resultPath = "";
    private int _resultSizeMb;
    private float _benchProgress;
    private CancellationTokenSource? _benchCts;

    private sealed record Workload(string Size, BenchmarkPhaseRow Read, BenchmarkPhaseRow Write, double Peak);
    private Workload[] _workloads = [];
    private BenchmarkPhaseRow? _copyResult;

    private void SetBenchmarkResults(List<BenchmarkPhaseRow> results)
    {
        var workloads = new List<Workload>(4);
        foreach (var group in results.Where(r => r.BlockSize > 0).GroupBy(r => r.BlockSize))
        {
            double peak = Math.Max(1, group.Max(r => r.ThroughputMbps));
            string size = group.Key >= 1048576 ? $"{group.Key / 1048576} MB" : $"{group.Key / 1024} KB";
            foreach (var pair in group.GroupBy(r => r.Pattern))
            {
                workloads.Add(new(size, pair.Single(r => !r.IsWrite), pair.Single(r => r.IsWrite), peak));
            }
        }

        _copyResult = results.Single(r => r.Pattern == "COPY");
        _workloads = workloads.ToArray();
    }
    private static string Capacity(ulong bytes) => bytes switch
    {
        >= 1UL << 40 => $"{bytes / (double)(1UL << 40):0.##} TB",
        >= 1UL << 30 => $"{bytes / (double)(1UL << 30):0.#} GB",
        _ => $"{bytes / (double)(1UL << 20):0.#} MB",
    };

    private void RenderStorageView(IrisColors palette)
    {
        // Header with mode toggle + drive summary strip
        using (Column(id: "storage-header", role: Role.Region, label: "Storage overview")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .Fill(Colors.Surface)
            .BorderBottom(1, Colors.Border))
        {
            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween).Gap(12).Wrap())
            {
                Text("Storage").Title().Bold();

                using (Row().Gap(6).ItemsCenter())
                {
                    if (_drivesLoading)
                    {
                        Spinner().Size(14);
                    }

                    MicroButton("Refresh Drives", RefreshDrivesCommand, ButtonKind.Ghost, label: "Refresh drive list");
                    ProButton("Analyzer", SetStorageModeCommand(0), _storageMode == 0 ? ButtonKind.Primary : ButtonKind.Standard);
                    ProButton("Benchmark", SetStorageModeCommand(1), _storageMode == 1 ? ButtonKind.Primary : ButtonKind.Standard);
                }
            }

            // Drive cards with animated usage bars
            if (_storage.Drives.Count > 0)
            {
                using (Column().FillWidth().MaxHeight(130).ScrollY())
                using (Row().FillWidth().Gap(8).Wrap())
                {
                    for (int i = 0; i < _storage.Drives.Count; i++)
                    {
                        DriveSummary drive = _storage.Drives[i];
                        string path = _storageMode == 0 ? _scanPathEditor.Value : _benchPathEditor.Value;
                        bool selected = path.StartsWith(drive.RootPath, OperatingSystem.IsWindows()
                            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                        ColorF barColor = GaugeColor(drive.UsedFraction * 100f, palette);

                        using (Column(id: drive.Name)
                            .MinWidth(180)
                            .MaxWidth(_storage.Drives.Count == 1 ? 460 : 660)
                            .Grow()
                            .PadX(12)
                            .PadY(8)
                            .Gap(5)
                            .Radius(8)
                            .Fill(Colors.Background)
                            .Border(1, selected ? Colors.Accent : Colors.Border)
                            .HoverFill(Colors.Hover)
                            .OnClick(PickDriveCommand(i)))
                        {
                            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter())
                            {
                                Text($"{drive.Name}  {drive.Label}").Small().Bold().Ellipsis().Grow();
                                Text($"{drive.UsedFraction * 100f:0}% used").Caption().Muted();
                            }

                            Progress(drive.UsedFraction, color: barColor).Height(4).Radius(3).Label(drive.Name);

                            Text($"{Capacity(drive.FreeBytes)} free of {Capacity(drive.TotalBytes)}").Caption().Muted();
                        }
                    }
                }
            }
        }

        if (_storageMode == 0)
        {
            RenderDiskAnalyzer(palette);
        }
        else
        {
            RenderDiskBenchmark(palette);
        }
    }

    private void RenderDiskAnalyzer(IrisColors palette)
    {
        // Toolbar
        using (Row(id: "analyzer-toolbar")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .ItemsCenter()
            .Fill(Colors.Background)
            .BorderBottom(1, Colors.Border)
            .Wrap())
        {
            TextField(_scanPathEditor, "Folder or drive path (e.g. C:\\)", id: "scan-path", label: "Scan path")
                .Grow()
                .MinWidth(200)
                .Small()
                .PadY(4)
                .OnKey(Keys.Enter, StartScanCommand);

            ProButton("Browse…", BrowseScanFolderCommand, ButtonKind.Standard, label: "Browse folder to analyze");

            Switch("Hidden/System", _scanIncludeHidden, ToggleScanHiddenCommand).Small();

            if (_scanning)
            {
                ProButton("Cancel", CancelScanCommand, ButtonKind.Destructive);
            }
            else
            {
                ProButton("Scan", StartScanCommand, ButtonKind.Primary);
            }

            if (_currentDiskNode?.Parent != null)
            {
                ProButton("Up", DiskGoUpCommand, ButtonKind.Standard, label: "Go to parent folder");
            }
        }

        if (_scanning)
        {
            using (Row().FillWidth().PadX(16).PadY(8).Gap(10).ItemsCenter().Fill(Colors.Tint(Colors.Accent, 0.10f)).BorderBottom(1, Colors.Border))
            {
                Spinner().Size(14);
                Text($"Scanning… {_scanFiles:N0} files").Small().Bold();
                FormatByteSize((ulong)Math.Max(0, _scanBytes), Colors.Accent);
            }
        }

        // Body: GPU Treemap + Children Table
        DiskNode? active = _currentDiskNode;
        if (active == null)
        {
            using (Column().Grow().FillWidth().ItemsCenter().JustifyCenter().Gap(8).Pad(24))
            {
                Text("Explore disk usage").Heading().Bold();
                Text("Choose a drive or folder above to see its largest files and folders.").Muted();
                Button("Scan Now", StartScanCommand, ButtonKind.Primary);
            }

            return;
        }

        bool stacked = Below(980);
        using (Column().Grow().FillWidth().MinHeight(0).Pad(12).Gap(10)
            .OnKey(Keys.Up, KeyModifiers.Alt, DiskGoUpCommand))
        {
            // Breadcrumb / active node header
            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween).Gap(8))
            {
                using (Row().Gap(8).ItemsCenter().MinWidth(0).Grow())
                {
                    Text(active.FullPath).Small().Bold().Font(FontId.Monospace).Ellipsis();
                    if (_currentDiskNode != _scanRoot && _scanRoot != null)
                    {
                        Button("Reset to Root", DiskResetRootCommand, ButtonKind.Link);
                    }
                }

                using (Row().Gap(10).ItemsCenter())
                {
                    FormatByteSize(active.SizeBytes, Colors.Accent);
                    Text($"{active.FileCount:N0} files").Caption().Muted();
                    Button("Reveal", RevealCurrentDiskNodeCommand, ButtonKind.Ghost, label: "Show folder in Explorer").Small();
                }
            }

            using (Row().Grow().FillWidth().MinHeight(0).Gap(12).Direction(stacked ? Axis.Column : Axis.Row))
            {
                // Native GPU Treemap Canvas sized dynamically to the window bounds.
                float winW = Window.Bounds.Width > 0 ? Window.Bounds.Width : 1100f;
                float winH = Window.Bounds.Height > 0 ? Window.Bounds.Height : 700f;
                float reservedW = stacked ? 120f : 548f; // sidebar + padding + children table
                float mapW = Math.Max(260f, winW - reservedW);
                float mapH = Math.Max(220f, stacked ? 260f : winH - 290f);

                using (Card().Share(stacked ? false : true).FillWidth(stacked).Grow(!stacked).MinHeight(240).Pad(8).Clip())
                {
                    if (!ReferenceEquals(_treemapNode, active) ||
                        MathF.Abs(_treemapW - mapW) > 1f ||
                        MathF.Abs(_treemapH - mapH) > 1f)
                    {
                        _treemapNode = active;
                        _treemapW = mapW;
                        _treemapH = mapH;
                        _treemapTiles = StorageService.ComputeTreemap(active, mapW, mapH);
                    }

                    List<TreemapTile> tiles = _treemapTiles;

                    using (Column(id: "treemap-canvas").Size(mapW, mapH).Grow().FillWidth().Clip())
                    {
                        foreach (TreemapTile tile in tiles)
                        {
                            ColorF tileColor = TreemapColors[tile.ColorIndex % TreemapColors.Length];
                            bool isDir = tile.Node.IsDirectory;
                            float drawW = Math.Max(2, tile.Width - 2);
                            float drawH = Math.Max(2, tile.Height - 2);
                            float frac = active.SizeBytes > 0 ? (float)((double)tile.Node.SizeBytes / active.SizeBytes * 100.0) : 0f;

                            using (Column(id: tile.Node.FullPath)
                                .Absolute(tile.X + 1, tile.Y + 1)
                                .Size(drawW, drawH)
                                .Pad(6)
                                .Gap(2)
                                .Radius(6)
                                .Fill(tileColor with { A = isDir ? 0.85f : 0.62f })
                                .Border(1, ColorF.FromRgb(0xFFFFFF) with { A = 0.16f })
                                .HoverFill(tileColor)
                                .Clip()
                                .Tooltip(tile.Node.Name)
                                .Label(tile.Node.Name)
                                .OnClick(isDir ? DrillIntoNodeCommand(tile.Node.FullPath) : null)
                                .OnContextMenu(OpenDiskTileMenuCommand(tile.Node.FullPath)))
                            {
                                ColorF labelColor = Colors.Readable(ColorF.FromRgb(0xFFFFFF), tileColor with { A = isDir ? 0.85f : 0.62f }, Colors.Surface);
                                if (drawW >= 54 && drawH >= 24)
                                {
                                    Text(tile.Node.Name).Caption().Bold().TextColor(labelColor).Ellipsis();
                                }

                                if (drawW >= 64 && drawH >= 40)
                                {
                                    if (drawW >= 120 && drawH >= 54)
                                    {
                                        double mb = tile.Node.SizeBytes / (1024.0 * 1024.0);
                                        if (mb >= 1024.0)
                                        {
                                            Text($"{mb / 1024.0:0.00} GB · {frac:0.0}%").Caption().TextColor(labelColor);
                                        }
                                        else
                                        {
                                            Text($"{mb:0.0} MB · {frac:0.0}%").Caption().TextColor(labelColor);
                                        }
                                    }
                                    else
                                    {
                                        Text($"{frac:0.0}%").Caption().TextColor(labelColor);
                                    }
                                }
                            }
                        }
                    }
                }

                // Children Breakdown Table
                using (Card().Width(stacked ? 0 : 420).FillWidth(stacked).FillHeight(!stacked).MinHeight(200).Pad(0).Clip())
                {
                    using (Container<Command> table = Table(_diskChildrenTable, active.Children.Count, id: "disk-children-table")
                        .Grow()
                        .FillWidth()
                        .OnContextMenu(OpenDiskRowMenuCommand))
                    {
                        foreach (int i in table.RowsOnScreen)
                        {
                            if (i < 0 || i >= active.Children.Count)
                            {
                                continue;
                            }

                            DiskNode child = active.Children[i];
                            float share = active.SizeBytes > 0 ? Math.Clamp((float)((double)child.SizeBytes / active.SizeBytes), 0f, 1f) : 0f;
                            ColorF rowColor = TreemapColors[i % TreemapColors.Length];

                            using (TableRow(_diskChildrenTable, i, id: child.FullPath))
                            {
                                if (child.IsDirectory)
                                {
                                    Button(child.Name, DrillIntoNodeCommand(child.FullPath), ButtonKind.Link, label: child.Name)
                                        .Ellipsis();
                                }
                                else
                                {
                                    Text(child.Name).Small().Ellipsis();
                                }

                                FormatByteSize(child.SizeBytes, align: TextAlign.End);
                                Progress(share, color: rowColor).Height(6).Radius(3).Label(child.Name).Snap();
                                Text($"{child.FileCount:N0}").Caption().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
                            }
                        }
                    }
                }
            }
        }

        if (_showDiskContextMenu && _diskContextNode != null)
        {
            DiskNode target = _diskContextNode;
            using (ContextMenu().OnDismiss(CloseDiskContextMenuCommand))
            {
                MenuHeading(target.Name);
                if (target.IsDirectory)
                {
                    MenuItem("Open Folder", DiskCtxDrillInCommand);
                    MenuItem("Rescan as Root", DiskCtxRescanCommand);
                }

                MenuItem("Show in Explorer", DiskCtxRevealCommand);
                MenuSeparator();
                MenuItem("Copy Path", DiskCtxCopyPathCommand);
                MenuItem("Copy Size", DiskCtxCopySizeCommand);
                MenuSeparator();
                MenuItem("Find Locking Processes", DiskCtxFindLocksCommand);
            }
        }
    }

    private void RenderDiskBenchmark(IrisColors palette)
    {
        using (Row(id: "bench-toolbar")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .ItemsCenter()
            .Fill(Colors.Background)
            .BorderBottom(1, Colors.Border)
            .Wrap())
        {
            TextField(_benchPathEditor, "Target folder for benchmark", id: "bench-path", label: "Benchmark folder")
                .Grow()
                .MinWidth(200)
                .Small()
                .PadY(4);

            ProButton("Browse…", BrowseBenchFolderCommand, ButtonKind.Standard, label: "Browse folder for benchmark");

            Select(_benchSizeSelect, BenchSizeOptions, null, label: "Test file size")
                .Width(86)
                .Small();

            if (_benchmarking)
            {
                ProButton("Cancel", CancelBenchmarkCommand, ButtonKind.Destructive);
            }
            else
            {
                ProButton("Run Benchmark", StartBenchmarkCommand, ButtonKind.Primary);
            }
        }

        using (Column().Grow().MinHeight(0).FillWidth().Pad(16).Gap(12).ScrollY())
        {
            if (_benchmarking)
            {
                using (Column().FillWidth().Gap(8))
                {
                    using (Row().FillWidth().Gap(8).ItemsCenter())
                    {
                        Spinner().Size(14);
                        Text(_benchStatus).Small().Bold().Grow();
                        Text($"{_benchProgress:P0}").Small().Muted();
                    }

                    Progress(_benchProgress, color: Colors.Accent).Height(5).Radius(3).Label("Benchmark progress").Snap();
                }
            }
            else if (_benchStatus.Length > 0)
            {
                Text(_benchStatus).Small().Bold().Wrap();
            }

            if (_copyResult != null)
            {
                RenderBenchmarkResults(palette, _copyResult);
            }
            else if (!_benchmarking)
            {
                using (Column().Grow().FillWidth().ItemsCenter().JustifyCenter().Gap(8).Pad(16))
                {
                    Text("Test drive performance").Heading().Bold();
                    Text("Compare sequential and random reads, writes and file copy speed.").Small().Muted().Wrap();
                    Text("Iris creates temporary files in the selected folder and removes them after the test.").Small().Muted().Wrap();
                }
            }
        }
    }

    private void RenderBenchmarkResults(IrisColors palette, BenchmarkPhaseRow copy)
    {
        bool compact = Below(940);
        float labelWidth = compact ? 105 : 154;
        float gap = compact ? 14 : 28;
        using (Card().FillWidth().Pad(compact ? 12 : 16).Gap(0))
        {
            using (Row().FillWidth().ItemsCenter().Gap(12).PadY(4))
            {
                Text(_benchStatus.Length == 0 && !_benchmarking ? "Benchmark results" : "Last completed run").Heading().Bold();
                Text($"{_resultSizeMb} MB").Small().Bold().Muted();
                Text(_resultPath).Small().Muted().Share().Ellipsis().Tooltip(_resultPath);
                if (_workloads.Length > 0)
                {
                    Text(_workloads[0].Read.Unbuffered ? "Direct I/O" : "Buffered I/O").Caption().Muted();
                }
            }

            using (Row().FillWidth().Gap(gap).PadY(10).BorderBottom(1, Colors.Border))
            {
                Text("Workload").Width(labelWidth).Small().Muted().Bold();
                Text("Read").Share().Body().Bold();
                Text("Write").Share().Body().Bold();
            }

            foreach (Workload workload in _workloads)
            {
                using (Row(id: workload.Read.Label).FillWidth().Gap(gap).ItemsCenter().PadY(10).BorderBottom(1, Colors.Border))
                {
                    using (Column().Width(labelWidth).Gap(3))
                    {
                        Text(workload.Read.Pattern == "SEQ" ? "Sequential" : "Random").Body().Bold();
                        Text($"{workload.Size} blocks").Small().Muted();
                    }

                    RenderBenchmarkCell(workload.Read, workload.Peak, palette.GaugeLow);
                    RenderBenchmarkCell(workload.Write, workload.Peak, palette.SparkMem);
                }
            }

            using (Row().FillWidth().Gap(gap).PadY(12).ItemsCenter())
            {
                Text("File copy").Width(labelWidth).Body().Bold();
                Text($"{copy.ThroughputMbps:N1} MB/s").Font(FontId.Monospace).Bold();
                Text($"{copy.Iops:N0} IOPS   {copy.DurationMs:N0} ms").Small().Muted();
                Text("Same drive").Small().Muted();
            }

            Text("Bars compare speeds within each block size.").Caption().Muted();
        }
    }

    private void RenderBenchmarkCell(BenchmarkPhaseRow phase, double peak, ColorF color)
    {
        using (Column(id: phase.Label).Share().MinWidth(0).Gap(5))
        {
            Text($"{phase.ThroughputMbps:N1} MB/s").Lead().Bold().Font(FontId.Monospace);
            Progress((float)(phase.ThroughputMbps / peak), color: color).Height(5).Radius(3).Label(phase.Label);
            using (Row().FillWidth().Justify(Justify.SpaceBetween))
            {
                Text($"{phase.Iops:N0} IOPS").Caption().Muted();
                Text($"{phase.DurationMs:N0} ms").Caption().Muted();
            }
        }
    }

    [Command]
    private void RefreshDrives() => BeginRefreshDrives();

    private async void BeginRefreshDrives()
    {
        if (_drivesLoading)
        {
            return;
        }

        _drivesLoading = true;
        try
        {
            List<DriveSummary> drives = await StorageService.LoadDrivesAsync();
            _storage.ApplyDrives(drives);
            if (string.IsNullOrEmpty(_scanPathEditor.Value) && drives.Count > 0)
            {
                _scanPathEditor.Value = drives[0].RootPath;
            }
        }
        finally
        {
            _drivesLoading = false;
        }
    }

    [Command]
    private void SetStorageMode(int mode) => _storageMode = mode;

    [Command]
    private void ToggleStorageMode() => _storageMode = _storageMode == 0 ? 1 : 0;

    [Command]
    private void PickDrive(int index)
    {
        if (index >= 0 && index < _storage.Drives.Count)
        {
            string root = _storage.Drives[index].RootPath;
            _scanPathEditor.Value = root;
            _benchPathEditor.Value = root;
        }
    }

    [Command]
    private void ToggleScanHidden()
    {
        _scanIncludeHidden = !_scanIncludeHidden;
        _settings.ScanIncludeHidden = _scanIncludeHidden;
        _settings.Save();
    }

    [Command]
    private async void BrowseScanFolder()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog { Kind = FileDialogKind.Folder });
        if (!string.IsNullOrEmpty(pick.Path))
        {
            _scanPathEditor.Value = pick.Path;
        }
    }

    [Command]
    private async void BrowseBenchFolder()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog { Kind = FileDialogKind.Folder });
        if (!string.IsNullOrEmpty(pick.Path))
        {
            _benchPathEditor.Value = pick.Path;
        }
    }

    [Command]
    private void RevealCurrentDiskNode()
    {
        if (_currentDiskNode != null && !SystemSampler.TryRevealInExplorer(_currentDiskNode.FullPath, out string? error))
        {
            _toasts.Show(error ?? "Unable to reveal folder", NoticeKind.Error);
        }
    }

    [Command]
    private async void StartScan()
    {
        if (_scanning)
        {
            return;
        }

        string path = _scanPathEditor.Value.Trim().Trim('"');
        if (string.IsNullOrEmpty(path))
        {
            _toasts.Show("Enter a valid existing directory path.", NoticeKind.Error);
            return;
        }

        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanning = true;
        _scanFiles = 0;
        _scanBytes = 0;

        try
        {
            DiskNode root = await StorageService.ScanDirectoryAsync(
                path,
                maxDepth: 5,
                includeHidden: _scanIncludeHidden,
                onProgress: (files, bytes) =>
                {
                    _scanFiles = files;
                    _scanBytes = bytes;
                    Post(ScanProgressTickCommand);
                },
                token: cts.Token);

            cts.Token.ThrowIfCancellationRequested();
            _scanRoot = root;
            _currentDiskNode = root;
            _toasts.Show($"Scan complete: {root.FileCount:N0} files", NoticeKind.Success);
        }
        catch (OperationCanceledException)
        {
            _toasts.Show("Scan cancelled", NoticeKind.Warning);
        }
        catch (Exception ex)
        {
            _toasts.Show(ex.Message, NoticeKind.Error);
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanning = false;
                _scanCts = null;
            }

            cts.Dispose();
        }
    }

    [Command]
    private void ScanProgressTick()
    {
        // Trigger re-render for live scan counter updates.
    }

    [Command]
    private void CancelScan() => _scanCts?.Cancel();

    [Command]
    private void DiskGoUp()
    {
        if (_currentDiskNode?.Parent != null)
        {
            _currentDiskNode = _currentDiskNode.Parent;
        }
    }

    [Command]
    private void DiskResetRoot()
    {
        if (_scanRoot != null)
        {
            _currentDiskNode = _scanRoot;
        }
    }

    [Command]
    private void DrillIntoNode(string fullPath)
    {
        if (_currentDiskNode == null)
        {
            return;
        }

        foreach (DiskNode child in _currentDiskNode.Children)
        {
            if (child.IsDirectory && string.Equals(child.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                _currentDiskNode = child;
                return;
            }
        }
    }

    [Command]
    private void OpenDiskTileMenu(string fullPath)
    {
        if (_currentDiskNode == null)
        {
            return;
        }

        foreach (DiskNode child in _currentDiskNode.Children)
        {
            if (string.Equals(child.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                _diskContextNode = child;
                _showDiskContextMenu = true;
                return;
            }
        }
    }

    [Command]
    private void OpenDiskRowMenu()
    {
        if (_currentDiskNode == null)
        {
            return;
        }

        int row = _diskChildrenTable.MenuRow;
        if (row >= 0 && row < _currentDiskNode.Children.Count)
        {
            _diskContextNode = _currentDiskNode.Children[row];
            _showDiskContextMenu = true;
        }
    }

    [Command]
    private void CloseDiskContextMenu() => _showDiskContextMenu = false;

    [Command]
    private void DiskCtxDrillIn()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode?.IsDirectory == true)
        {
            _currentDiskNode = _diskContextNode;
        }
    }

    [Command]
    private void DiskCtxRescan()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode?.IsDirectory == true)
        {
            _scanPathEditor.Value = _diskContextNode.FullPath;
            StartScan();
        }
    }

    [Command]
    private void DiskCtxReveal()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode != null && !SystemSampler.TryRevealInExplorer(_diskContextNode.FullPath, out string? error))
        {
            _toasts.Show(error ?? "Unable to reveal path", NoticeKind.Error);
        }
    }

    [Command]
    private void DiskCtxCopyPath()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode != null)
        {
            SetClipboard(_diskContextNode.FullPath);
            _toasts.Show("Copied path", NoticeKind.Success);
        }
    }

    [Command]
    private void DiskCtxCopySize()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode != null)
        {
            string text = FormatBytesString(_diskContextNode.SizeBytes);
            SetClipboard(text);
            _toasts.Show($"Copied size ({text})", NoticeKind.Success);
        }
    }

    [Command]
    private void DiskCtxFindLocks()
    {
        _showDiskContextMenu = false;
        if (_diskContextNode != null)
        {
            _activeTab = TabProcesses;
            _showLockFinder = true;
            _lockPathEditor.Value = _diskContextNode.FullPath;
            RunLockLookup();
        }
    }

    [Command]
    private async void StartBenchmark()
    {
        if (_benchmarking)
        {
            return;
        }

        string path = _benchPathEditor.Value.Trim().Trim('"');
        if (string.IsNullOrEmpty(path))
        {
            _toasts.Show("Enter a valid existing target folder.", NoticeKind.Error);
            return;
        }

        int sizeMb = BenchSizeValues[Math.Clamp(_benchSizeSelect.Selected, 0, BenchSizeValues.Length - 1)];
        var cts = new CancellationTokenSource();
        _benchCts = cts;
        _benchmarking = true;
        _benchStatus = "Starting benchmark…";
        _benchProgress = 0.02f;

        try
        {
            List<BenchmarkPhaseRow> results = await StorageService.RunBenchmarkAsync(
                path,
                sizeMb,
                onProgress: (status, pct) =>
                {
                    _benchStatus = status;
                    _benchProgress = pct;
                    Post(BenchProgressTickCommand);
                },
                token: cts.Token);

            cts.Token.ThrowIfCancellationRequested();
            SetBenchmarkResults(results);
            _resultPath = path;
            _resultSizeMb = sizeMb;
            _benchStatus = "";
            _benchProgress = 1f;
            _toasts.Show("Disk benchmark complete", NoticeKind.Success);
        }
        catch (OperationCanceledException)
        {
            _benchStatus = "Benchmark cancelled";
            _toasts.Show("Benchmark cancelled", NoticeKind.Warning);
        }
        catch (IOException ex) when (StorageService.IsSharingViolation(ex))
        {
            _benchStatus = "The benchmark file is locked. Wait a moment and retry, or choose another folder.";
        }
        catch (Exception ex)
        {
            _benchStatus = $"Benchmark failed. {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_benchCts, cts))
            {
                _benchmarking = false;
                _benchCts = null;
            }

            cts.Dispose();
        }
    }

    [Command]
    private void BenchProgressTick()
    {
        // Trigger re-render for live benchmark progress.
    }

    [Command]
    private void CancelBenchmark() => _benchCts?.Cancel();
}
