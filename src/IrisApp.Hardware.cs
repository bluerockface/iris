namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private const int ThermalHistoryLength = 60;

    private static readonly VectorPath ThermometerIcon = new PathBuilder()
        .Path("M14 14.76V3.5a2.5 2.5 0 0 0-5 0v11.26a4.5 4.5 0 1 0 5 0z")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath BoardIcon = new PathBuilder()
        .Path("M4 5h16a1 1 0 0 1 1 1v12a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1zM7 9h4v4H7zM15 9h2M15 13h2M7 16h10")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath MemoryIcon = new PathBuilder()
        .Path("M3 8h18v7H3zM7 15v3M11 15v3M15 15v3M17 11h.01M7 11h2M12 11h2")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private static readonly VectorPath GraphicsIcon = new PathBuilder()
        .Path("M3 5h18v11H3zM8 20h8M12 16v4")
        .Build()
        .WithStroke(1.9f, LineCap.Round, LineJoin.Round);

    private sealed class ThermalTrack
    {
        public required string Id { get; init; }
        public required string PlotBoxId { get; init; }
        public ThermalReading Latest { get; set; } = null!;
        public PlotSeries History { get; } = new(ThermalHistoryLength);
        public float MinC { get; set; } = float.MaxValue;
        public float MaxC { get; set; } = float.MinValue;
        public double SumC { get; set; }
        public int SampleCount { get; set; }
        public float AvgC => SampleCount > 0 ? (float)(SumC / SampleCount) : Latest.TempC;

        public void Record(ThermalReading reading)
        {
            Latest = reading;
            History.Add(reading.TempC);
            if (reading.TempC < MinC) MinC = reading.TempC;
            if (reading.TempC > MaxC) MaxC = reading.TempC;
            SumC += reading.TempC;
            SampleCount++;
        }
    }

    private readonly ThermalService _thermal = new();
    private readonly List<ThermalTrack> _thermalTracks = [];
    private readonly Dictionary<string, ThermalTrack> _thermalTracksById = new(StringComparer.OrdinalIgnoreCase);
    private readonly SelectState _thermalIntervalSelect = new() { Selected = 2 }; // 2s default
    private readonly TableState?[] _hwDimmTables = new TableState?[4];

    private HardwareSnapshot? _hardware;
    private HardwareSnapshot? _pendingHardware;
    private IReadOnlyList<ThermalReading>? _pendingThermals;
    private bool _hardwareLoaded;
    private bool _hardwareLoading;
    private bool _thermalPolling;
    private bool _thermalFirstPollDone;
    private double _nextThermalPoll = double.PositiveInfinity;

    private TableState GetHwDimmTable(bool hasMfg, bool hasPart)
    {
        int key = (hasMfg ? 1 : 0) | (hasPart ? 2 : 0);
        if (_hwDimmTables[key] is TableState existing)
        {
            return existing;
        }

        // Balanced proportional shares keep DIMM columns evenly distributed on wide screens.
        var cols = new List<TableColumn>(7)
        {
            new("Slot", 120, 84, Share: 1.0f),
            new("Capacity", 96, 70, Align: TextAlign.End, Share: 0.7f),
            new("Type", 90, 64, Share: 0.65f),
            new("Speed", 116, 84, Align: TextAlign.End, Share: 0.9f),
            new("Form Factor", 112, 82, Share: 0.85f),
        };

        if (hasMfg)
        {
            cols.Add(new TableColumn("Manufacturer", 140, 96, Share: 1.15f));
        }

        if (hasPart)
        {
            cols.Add(new TableColumn("Part Number", 180, 120, Share: 1.55f));
        }

        var table = new TableState(cols.ToArray())
        {
            RowHeight = 32,
            Striped = true,
            Density = TableDensity.Compact,
            ScrollSideways = true,
        };
        _hwDimmTables[key] = table;
        return table;
    }

    private void BeginRefreshHardware()
    {
        if (!_hardwareLoading)
        {
            _hardwareLoading = true;
            _ = Task.Run(() =>
            {
                HardwareSnapshot? snap = null;
                try
                {
                    snap = HardwareService.Read();
                }
                catch
                {
                    // Keep previous snapshot or leave null; handled safely on UI thread.
                }
                finally
                {
                    Volatile.Write(ref _pendingHardware, snap);
                    Post(HardwareReadyCommand);
                }
            });
        }

        BeginPollThermals();
    }

    private void BeginPollThermals()
    {
        if (_thermalPolling)
        {
            return;
        }

        _thermalPolling = true;
        _ = Task.Run(() =>
        {
            IReadOnlyList<ThermalReading> readings = [];
            try
            {
                readings = _thermal.Read();
            }
            catch
            {
                readings = [];
            }
            finally
            {
                Volatile.Write(ref _pendingThermals, readings);
                Post(ThermalsReadyCommand);
            }
        });
    }

    [Command]
    private void HardwareReady()
    {
        _hardwareLoading = false;
        _hardwareLoaded = true;
        HardwareSnapshot? snapshot = Interlocked.Exchange(ref _pendingHardware, null);
        if (snapshot != null)
        {
            _hardware = snapshot;
        }
        else if (_hardware == null)
        {
            _toasts.Show("Unable to read hardware information", NoticeKind.Error);
        }
    }

    [Command]
    private void ThermalsReady()
    {
        _thermalPolling = false;
        _thermalFirstPollDone = true;
        IReadOnlyList<ThermalReading>? readings = Interlocked.Exchange(ref _pendingThermals, null);
        if (readings is { Count: > 0 })
        {
            foreach (ThermalReading reading in readings)
            {
                if (!_thermalTracksById.TryGetValue(reading.Id, out ThermalTrack? track))
                {
                    track = new ThermalTrack
                    {
                        Id = $"sensor-{reading.Id}",
                        PlotBoxId = $"plot-box-{reading.Id}",
                    };
                    _thermalTracksById[reading.Id] = track;
                    _thermalTracks.Add(track);
                }

                track.Record(reading);
            }
        }

        double interval = IntervalSeconds[Math.Clamp(_thermalIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _nextThermalPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
    }

    [Command]
    private void PollThermals()
    {
        if (Window.State == WindowState.Minimized)
        {
            double pausedInterval = IntervalSeconds[Math.Clamp(_thermalIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
            _nextThermalPoll = pausedInterval > 0 ? Now + pausedInterval : double.PositiveInfinity;
            return;
        }

        BeginPollThermals();
    }

    [Command]
    private void ThermalIntervalChanged()
    {
        double interval = IntervalSeconds[Math.Clamp(_thermalIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _nextThermalPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
        if (interval > 0 && !_thermalPolling)
        {
            BeginPollThermals();
        }
    }

    [Command]
    private void RefreshHardware() => BeginRefreshHardware();

    [Command]
    private void CopyHardwareSummary()
    {
        if (_hardware == null)
        {
            return;
        }

        SetClipboard(HardwareService.FormatSummary(_hardware));
        _toasts.Show("Copied hardware summary to clipboard", NoticeKind.Success);
    }

    private void RenderHardwareView(IrisColors palette)
    {
        double interval = IntervalSeconds[Math.Clamp(_thermalIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        if (interval > 0 && _thermalFirstPollDone)
        {
            At(_nextThermalPoll, PollThermalsCommand);
        }

        bool compact = Below(960);
        HardwareSnapshot? hw = _hardware;

        // Header + summary strip
        using (Column(id: "hardware-header", role: Role.Region, label: "Hardware overview")
            .FillWidth()
            .PadX(16)
            .PadY(12)
            .Gap(10)
            .Fill(Colors.Surface)
            .BorderBottom(1, Colors.Border))
        {
            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween).Gap(12).Wrap())
            {
                using (Column().Gap(1))
                {
                    Text("SYSTEM SPECS").Caption().Muted().Bold();
                    Text("Hardware").Heading().Bold();
                }

                using (Row().Gap(8).ItemsCenter().Wrap())
                {
                    if (_hardwareLoading)
                    {
                        Spinner().Size(14);
                    }

                    if (_thermalTracks.Count > 0)
                    {
                        bool live = interval > 0;
                        using (Row(id: "hw-live-pill")
                            .Gap(6)
                            .ItemsCenter()
                            .PadX(9)
                            .PadY(4)
                            .Radius(6)
                            .Fill(live ? Colors.Tint(palette.GaugeLow, 0.12f) : Colors.Well))
                        {
                            Box().Size(6).Radius(3).Fill(live ? palette.GaugeLow : Colors.MutedText);
                            Text(live ? "Live" : "Paused").Caption().Bold().TextColor(live ? palette.GaugeLow : Colors.MutedText);
                        }
                    }

                    using (Row().Width(84))
                    {
                        Select(_thermalIntervalSelect, IntervalLabels, ThermalIntervalChangedCommand, id: "hw-interval", label: "Sensor refresh interval")
                            .FillWidth();
                    }

                    if (hw != null)
                    {
                        ProButton("Copy Summary", CopyHardwareSummaryCommand, ButtonKind.Standard, label: "Copy hardware summary");
                    }

                    ProButton("Refresh", RefreshHardwareCommand, ButtonKind.Standard, label: "Refresh hardware info");
                }
            }

            if (hw != null)
            {
                RenderHardwareSummaryStrip(hw, compact, palette);
            }
        }

        // Scrollable content body
        using (Column(id: "hardware-body").Grow().FillWidth().MinHeight(0).ScrollY().Pad(12).Gap(12))
        {
            if (hw == null)
            {
                using (Column().Grow().FillWidth().ItemsCenter().JustifyCenter().Pad(32).Gap(10))
                {
                    if (_hardwareLoading)
                    {
                        Spinner().Size(22);
                        Text("Inspecting hardware…").Heading().Bold();
                        Text("Reading CPUID, caches, SMBIOS tables, display adapters, and thermal sensors.").Small().Muted();
                    }
                    else
                    {
                        Text("Hardware info unavailable").Heading().Bold();
                        Text("Try refreshing to re-query system firmware and adapters.").Small().Muted();
                        ProButton("Retry", RefreshHardwareCommand, ButtonKind.Primary);
                    }
                }

                return;
            }

            // Live temperature graph section (hero card)
            RenderThermalsCard(compact, palette);

            // CPU + Board/BIOS/System row
            using (Row().FillWidth().Gap(12).Direction(compact ? Axis.Column : Axis.Row))
            {
                RenderCpuCard(hw.Cpu, compact, palette);
                RenderPlatformCard(hw, compact, palette);
            }

            // Memory card (full width)
            RenderMemoryCard(hw.Memory, hw.SmbiosAvailable, palette);

            // Graphics card (full width)
            RenderGraphicsCard(hw.Gpus, palette);

            // Footer metadata
            using (Row().FillWidth().Justify(Justify.End).ItemsCenter().PadX(4).PadBottom(4))
            {
                Text($"Captured {hw.CapturedAt:HH:mm:ss}").Caption().Muted().Font(FontId.Monospace);
            }
        }
    }

    private void RenderHardwareSummaryStrip(HardwareSnapshot hw, bool compact, IrisColors palette)
    {
        GpuHardwareInfo? primaryGpu = hw.Gpus.FirstOrDefault(static g => !g.IsSoftware) ?? hw.Gpus.FirstOrDefault();
        ThermalTrack? primaryGpuThermal = primaryGpu != null ? FindThermalForGpu(primaryGpu) : null;

        string cpuSub = HardwareService.FormatCoreSummary(hw.Cpu);
        if (hw.Cpu.Socket.Length > 0)
        {
            cpuSub = $"{cpuSub} · {hw.Cpu.Socket}";
        }

        if (hw.Cpu.BaseClockMhz > 0)
        {
            cpuSub = $"{cpuSub} · {hw.Cpu.BaseClockMhz / 1000.0:0.00} GHz";
        }

        string memSub = hw.Memory.TotalSlots > 0
            ? $"{hw.Memory.UsedSlots}/{hw.Memory.TotalSlots} slots"
            : "System memory";
        if (hw.Memory.Modules.Count > 0)
        {
            MemoryModuleInfo first = hw.Memory.Modules[0];
            string typeSpeed = first.ConfiguredSpeedMts > 0
                ? $"{first.MemoryType} · {first.ConfiguredSpeedMts} MT/s"
                : first.MemoryType;
            if (first.MemoryType != "Unknown")
            {
                memSub = $"{typeSpeed} · {memSub}";
            }
        }

        string gpuValue = primaryGpu?.Name ?? "None detected";
        string gpuSub = primaryGpu == null
            ? "—"
            : primaryGpu.IsSoftware
                ? "Software adapter (WARP)"
                : primaryGpu.DedicatedVramBytes > 0
                    ? $"{HardwareService.FormatRamSize(primaryGpu.DedicatedVramBytes)} VRAM"
                    : $"{HardwareService.FormatRamSize(primaryGpu.SharedSystemBytes)} shared";
        if (primaryGpuThermal != null)
        {
            gpuSub = $"{gpuSub} · {MathF.Round(primaryGpuThermal.Latest.TempC):0} °C";
        }

        string boardModel = ShortenBoardName(hw.Board.Manufacturer, hw.Board.Product);
        if (boardModel.Length == 0)
        {
            boardModel = HardwareService.JoinNonEmpty(hw.System.Manufacturer, hw.System.Model);
        }

        if (boardModel.Length == 0)
        {
            boardModel = "Unknown Board";
        }

        string biosSub = hw.Bios.Version.Length > 0
            ? $"{hw.Bios.FirmwareMode} · BIOS {hw.Bios.Version}"
            : hw.Bios.FirmwareMode;

        ColorF gpuAccent = primaryGpuThermal != null
            ? TempColor(primaryGpuThermal.Latest.TempC, palette)
            : palette.GaugeLow;

        if (compact)
        {
            using (Column(id: "hw-strip-compact").FillWidth().Gap(8))
            {
                using (Row(id: "hw-strip-row-1").FillWidth().Gap(8))
                {
                    HwSummaryTile("PROCESSOR", hw.Cpu.Brand, cpuSub, Colors.Accent);
                    HwSummaryTile("MEMORY", HardwareService.FormatRamSize(hw.Memory.InstalledBytes), memSub, palette.SparkMem);
                }

                using (Row(id: "hw-strip-row-2").FillWidth().Gap(8))
                {
                    HwSummaryTile("GRAPHICS", gpuValue, gpuSub, gpuAccent);
                    HwSummaryTile("MOTHERBOARD", boardModel, biosSub, palette.SparkDisk);
                }
            }
        }
        else
        {
            using (Row(id: "hw-strip-wide").FillWidth().Gap(10))
            {
                HwSummaryTile("PROCESSOR", hw.Cpu.Brand, cpuSub, Colors.Accent);
                HwSummaryTile("MEMORY", HardwareService.FormatRamSize(hw.Memory.InstalledBytes), memSub, palette.SparkMem);
                HwSummaryTile("GRAPHICS", gpuValue, gpuSub, gpuAccent);
                HwSummaryTile("MOTHERBOARD", boardModel, biosSub, palette.SparkDisk);
            }
        }
    }

    private void HwSummaryTile(string label, string value, string sub, ColorF accent)
    {
        using (Row(id: label)
            .Share()
            .MinWidth(0)
            .Radius(8)
            .Fill(Colors.Background)
            .Border(1, Colors.Border)
            .Clip())
        {
            Box().Width(3).FillHeight().Fill(accent);
            using (Column().Grow().MinWidth(0).PadX(11).PadY(8).Gap(2))
            {
                Text(label).Caption().Muted().Bold();
                Text(value).Small().Bold().Ellipsis();
                Text(sub).Caption().Muted().Ellipsis();
            }
        }
    }

    private void RenderThermalsCard(bool compact, IrisColors palette)
    {
        using (Card().FillWidth().Pad(16).Gap(12))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                HwCardHeader(ThermometerIcon, "Live Thermals", palette.GaugeMid);
                using (Row().Gap(6).ItemsCenter().Wrap())
                {
                    if (_thermalTracks.Count > 0)
                    {
                        HwTag($"{_thermalTracks.Count} {(_thermalTracks.Count == 1 ? "sensor" : "sensors")}");
                        HwTag($"Last {ThermalHistoryLength} samples");
                    }
                    else if (_thermalFirstPollDone)
                    {
                        HwTag("No OS sensors");
                    }
                }
            }

            if (_thermalTracks.Count == 0)
            {
                using (Row(id: "hw-thermal-empty")
                    .FillWidth()
                    .PadX(12)
                    .PadY(10)
                    .Gap(10)
                    .Radius(8)
                    .Fill(Colors.Background)
                    .Border(1, Colors.Border)
                    .ItemsCenter())
                {
                    if (!_thermalFirstPollDone)
                    {
                        Spinner().Size(14);
                        Text("Probing GPU and ACPI thermal sensors…").Small().Muted();
                    }
                    else
                    {
                        Text("No non-admin thermal sensors reported by Windows or display drivers on this system.").Small().Muted();
                    }
                }

                return;
            }

            // Group into rows of 2 on wide screens (or 1 per row when compact) so graphs stay generous.
            int perRow = compact ? 1 : 2;
            for (int rowStart = 0; rowStart < _thermalTracks.Count; rowStart += perRow)
            {
                using (Row(id: rowStart).FillWidth().Gap(10).Direction(compact ? Axis.Column : Axis.Row))
                {
                    for (int col = 0; col < perRow; col++)
                    {
                        int idx = rowStart + col;
                        if (idx >= _thermalTracks.Count)
                        {
                            break;
                        }

                        RenderThermalSensorTile(_thermalTracks[idx], compact, palette);
                    }
                }
            }
        }
    }

    private void RenderThermalSensorTile(ThermalTrack track, bool compact, IrisColors palette)
    {
        ThermalReading r = track.Latest;
        ColorF tempColor = TempColor(r.TempC, palette);
        (float yMin, float yMax) = ThermalService.ComputeChartBounds(track.MinC, track.MaxC);
        track.History.SetRange(yMin, yMax);

        string kindLabel = r.Kind switch
        {
            ThermalSensorKind.Apu => "APU",
            ThermalSensorKind.ThermalZone => "ACPI",
            _ => "GPU",
        };

        using (Column(id: track.Id)
            .Share(!compact)
            .FillWidth(compact)
            .MinWidth(0)
            .Pad(14)
            .Gap(10)
            .Radius(8)
            .Fill(Colors.Background)
            .Border(1, Colors.Border))
        {
            // Header row: sensor name + tags on left, crisp current temperature on right
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(10))
            {
                using (Column().Gap(3).MinWidth(0).Grow())
                {
                    Text(r.Name).Small().Bold().Ellipsis();
                    using (Row().Gap(5).ItemsCenter().Wrap())
                    {
                        Text(kindLabel).Caption().Bold().Font(FontId.Monospace).TextColor(tempColor).PadX(6).PadY(1).Radius(4).Fill(Colors.Tint(tempColor, 0.14f));
                        Text(r.Source).Caption().Font(FontId.Monospace).Muted().PadX(6).PadY(1).Radius(4).Fill(Colors.Well);
                    }
                }

                using (Row().ItemsBaseline().Gap(2).KeepSize())
                {
                    Text($"{MathF.Round(r.TempC):0}").Title().Bold().Font(FontId.Monospace).TextColor(tempColor);
                    Text("°C").Small().Bold().TextColor(tempColor);
                }
            }

            // Temperature history plot with clean horizontal guide lines + right-side °C ticks
            const float chartHeight = 96f;
            using (Row().FillWidth().Height(chartHeight).Gap(8).ItemsCenter())
            {
                using (Column(id: track.PlotBoxId)
                    .Grow()
                    .FillHeight()
                    .MinWidth(0)
                    .Radius(6)
                    .Fill(Colors.Tint(tempColor, 0.04f))
                    .Border(1, Colors.Border)
                    .Clip())
                {
                    // Faint horizontal reference lines at 25%, 50%, 75% of plot height (clipped to box width)
                    ColorF gridColor = Colors.Border;
                    Line(0, chartHeight * 0.25f, 4000, chartHeight * 0.25f, gridColor, 1f);
                    Line(0, chartHeight * 0.50f, 4000, chartHeight * 0.50f, gridColor, 1f);
                    Line(0, chartHeight * 0.75f, 4000, chartHeight * 0.75f, gridColor, 1f);

                    Plot(track.History, 2.0f, _isSoftwareGpu ? 0f : 0.18f, label: $"{r.Name} temperature")
                        .Grow()
                        .FillWidth()
                        .FillHeight()
                        .TextColor(tempColor)
                        .Snap();
                }

                using (Column().Width(34).FillHeight().Justify(Justify.SpaceBetween).ItemsEnd().KeepSize())
                {
                    Text($"{yMax:0}°").Caption().Muted().Font(FontId.Monospace);
                    Text($"{(yMin + yMax) * 0.5f:0}°").Caption().Muted().Font(FontId.Monospace);
                    Text($"{yMin:0}°").Caption().Muted().Font(FontId.Monospace);
                }
            }

            // Stats & live secondary telemetry strip
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(12).Wrap())
            {
                using (Row().Gap(14).ItemsBaseline().Wrap())
                {
                    HwMiniMetric("Min", $"{MathF.Round(track.MinC):0}°");
                    HwMiniMetric("Avg", $"{track.AvgC:0.0}°");
                    HwMiniMetric("Max", $"{MathF.Round(track.MaxC):0}°");
                }

                using (Row().Gap(6).ItemsCenter().Wrap())
                {
                    if (r.SecondaryTempC is float sec && r.SecondaryLabel is string secLabel)
                    {
                        HwTag($"{secLabel} {MathF.Round(sec):0}°C", id: "sec");
                    }

                    if (r.PowerWatts is float w)
                    {
                        HwTag($"{w:0.0} W", id: "pwr");
                    }

                    if (r.FanPercent is float fan)
                    {
                        HwTag($"Fan {fan:0}%", id: "fan");
                    }

                    if (r.UtilPercent is float util)
                    {
                        HwTag($"Load {util:0}%", id: "load");
                    }
                }
            }
        }
    }

    private void RenderCpuCard(CpuHardwareInfo cpu, bool compact, IrisColors palette)
    {
        bool tightLabel = Below(520);
        float labelWidth = tightLabel ? 116f : 156f;

        using (Card().Share(!compact).FillWidth(compact).MinWidth(0).Pad(16).Gap(12))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                HwCardHeader(HardwareIcon, "Processor", Colors.Accent);
                using (Row().Gap(6).ItemsCenter())
                {
                    if (cpu.Socket.Length > 0)
                    {
                        HwTag(cpu.Socket);
                    }

                    HwTag(cpu.Architecture);
                }
            }

            Text(cpu.Brand).Lead().Bold();

            // Key headline metrics strip
            using (Row().FillWidth().Gap(8).Wrap())
            {
                HwMiniCard("CORES", HardwareService.FormatCoreSummary(cpu));
                if (cpu.BaseClockMhz > 0)
                {
                    HwMiniCard("BASE CLOCK", $"{cpu.BaseClockMhz / 1000.0:0.00} GHz");
                }

                if (cpu.MaxClockMhz > 0)
                {
                    HwMiniCard("MAX CLOCK", $"{cpu.MaxClockMhz / 1000.0:0.00} GHz");
                }
            }

            using (Column().Gap(5))
            {
                HwSpecRow("Vendor", cpu.Vendor.Length > 0 ? cpu.Vendor : "—", labelWidth, mono: true);
                if (cpu.Packages > 1)
                {
                    HwSpecRow("Packages", $"{cpu.Packages}", labelWidth, mono: true);
                }

                if (cpu.Family.HasValue && cpu.Model.HasValue && cpu.Stepping.HasValue)
                {
                    HwSpecRow(
                        "Family / Model / Step",
                        $"F{cpu.Family.Value} (0x{cpu.Family.Value:X}) · M{cpu.Model.Value} (0x{cpu.Model.Value:X}) · S{cpu.Stepping.Value}",
                        labelWidth,
                        mono: true);
                }

                if (cpu.BaseClockMhz > 0)
                {
                    HwSpecRow("Base Clock (MHz)", $"{cpu.BaseClockMhz} MHz", labelWidth, mono: true);
                }

                if (cpu.MaxClockMhz > 0 && cpu.MaxClockMhz != cpu.BaseClockMhz)
                {
                    HwSpecRow("Max Clock (SMBIOS)", $"{cpu.MaxClockMhz} MHz", labelWidth, mono: true);
                }

                if (cpu.ExternalClockMhz > 0)
                {
                    HwSpecRow("Bus Clock", $"{cpu.ExternalClockMhz} MHz", labelWidth, mono: true);
                }
            }

            if (cpu.Caches.Count > 0)
            {
                Box().Height(1).Fill(Colors.Border);
                using (Column().Gap(6))
                {
                    Text("CACHE HIERARCHY").Caption().Muted().Bold();
                    ulong maxCacheBytes = 1;
                    foreach (HardwareCacheEntry c in cpu.Caches)
                    {
                        if (c.TotalBytes > maxCacheBytes) maxCacheBytes = c.TotalBytes;
                    }

                    foreach (HardwareCacheEntry c in cpu.Caches)
                    {
                        string sizeText = c.InstanceCount > 1
                            ? $"{HardwareService.FormatCacheSize(c.TotalBytes)} ({c.InstanceCount}× {HardwareService.FormatCacheSize(c.InstanceBytes)})"
                            : HardwareService.FormatCacheSize(c.TotalBytes);
                        if (c.LineSize > 0)
                        {
                            sizeText += $" · {c.LineSize} B";
                        }

                        // Logarithmic scale keeps L1/L2 bars visibly distinct beside large L3 caches.
                        float ratio = (float)(Math.Log(c.TotalBytes + 1, 2) / Math.Log(maxCacheBytes + 1, 2));
                        using (Row(id: c.Label).FillWidth().ItemsCenter().Gap(10))
                        {
                            Text(c.Label).Small().Muted().Width(104).KeepSize();
                            using (Row().Width(72).Height(6).Radius(3).Fill(Colors.Well).Clip().KeepSize())
                            {
                                Progress(Math.Clamp(ratio, 0.08f, 1f), color: Colors.Accent).FillWidth().Height(6).Radius(3).Snap();
                            }

                            Text(sizeText).Small().Font(FontId.Monospace).Ellipsis().Grow().MinWidth(0);
                        }
                    }
                }
            }

            if (cpu.Features.Count > 0)
            {
                Box().Height(1).Fill(Colors.Border);
                using (Column().Gap(6))
                {
                    Text("INSTRUCTIONS").Caption().Muted().Bold();
                    using (Row().FillWidth().Wrap().Gap(5))
                    {
                        foreach (string flag in cpu.Features)
                        {
                            bool highlight = flag is "AVX2" or "AVX-512F" or "AVX" or "FMA" or "AES" or "SHA" or "SHA256" or "DotProd";
                            ColorF tint = highlight ? Colors.Tint(palette.GaugeLow, 0.16f) : Colors.Well;
                            ColorF fg = highlight ? palette.GaugeLow : Colors.MutedText;
                            Text(flag, id: flag).Caption().Bold().Font(FontId.Monospace).TextColor(fg).PadX(7).PadY(2).Radius(4).Fill(tint);
                        }
                    }
                }
            }
        }
    }

    private void RenderPlatformCard(HardwareSnapshot hw, bool compact, IrisColors palette)
    {
        bool tightLabel = Below(520);
        float labelWidth = tightLabel ? 108f : 132f;

        using (Card().Share(!compact).FillWidth(compact).MinWidth(0).Pad(16).Gap(12))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                HwCardHeader(BoardIcon, "Motherboard & BIOS", palette.SparkDisk);
                NoticeKind fwKind = hw.Bios.FirmwareMode == "UEFI"
                    ? NoticeKind.Success
                    : hw.Bios.FirmwareMode == "Legacy BIOS"
                        ? NoticeKind.Warning
                        : NoticeKind.Neutral;
                Badge(hw.Bios.FirmwareMode, fwKind);
            }

            using (Column().Gap(5))
            {
                Text("MOTHERBOARD").Caption().Muted().Bold();
                HwSpecRow("Manufacturer", hw.Board.Manufacturer.Length > 0 ? hw.Board.Manufacturer : "—", labelWidth);
                HwSpecRow("Product", hw.Board.Product.Length > 0 ? hw.Board.Product : "—", labelWidth);
                if (hw.Board.Version.Length > 0)
                {
                    HwSpecRow("Revision", hw.Board.Version, labelWidth, mono: true);
                }
            }

            Box().Height(1).Fill(Colors.Border);

            using (Column().Gap(5))
            {
                Text("BIOS / FIRMWARE").Caption().Muted().Bold();
                HwSpecRow("Vendor", hw.Bios.Vendor.Length > 0 ? hw.Bios.Vendor : "—", labelWidth);
                HwSpecRow("Version", hw.Bios.Version.Length > 0 ? hw.Bios.Version : "—", labelWidth, mono: true);
                HwSpecRow("Release Date", hw.Bios.ReleaseDate.Length > 0 ? hw.Bios.ReleaseDate : "—", labelWidth, mono: true);
            }

            Box().Height(1).Fill(Colors.Border);

            using (Column().Gap(5))
            {
                Text("SYSTEM").Caption().Muted().Bold();
                string sysModel = HardwareService.JoinNonEmpty(hw.System.Manufacturer, hw.System.Model);
                HwSpecRow("Model", sysModel.Length > 0 ? sysModel : "—", labelWidth);
                if (hw.System.Family.Length > 0)
                {
                    HwSpecRow("Family", hw.System.Family, labelWidth);
                }

                if (hw.System.Sku.Length > 0)
                {
                    HwSpecRow("SKU", hw.System.Sku, labelWidth, mono: true);
                }

                HwSpecRow("Operating System", hw.System.OsDescription, labelWidth);
                if (hw.System.ComputerName.Length > 0)
                {
                    HwSpecRow("Machine Name", hw.System.ComputerName, labelWidth, mono: true);
                }

                HwSpecRow("Uptime", HardwareService.FormatUptime(hw.System.UptimeSeconds), labelWidth, mono: true);
            }
        }
    }

    private void RenderMemoryCard(MemoryHardwareInfo mem, bool smbiosAvailable, IrisColors palette)
    {
        ulong reserved = mem.InstalledBytes > mem.UsableBytes ? mem.InstalledBytes - mem.UsableBytes : 0;

        using (Card().FillWidth().Pad(16).Gap(12))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                HwCardHeader(MemoryIcon, "Memory", palette.SparkMem);
                using (Row().Gap(6).ItemsCenter().Wrap())
                {
                    HwTag($"{HardwareService.FormatRamSize(mem.InstalledBytes)} installed");
                    if (mem.TotalSlots > 0)
                    {
                        HwTag($"{mem.UsedSlots} / {mem.TotalSlots} slots");
                    }
                }
            }

            // Capacity stats + visual breakdown bar
            using (Column().FillWidth().Gap(8))
            {
                using (Row().FillWidth().Gap(24).Wrap().ItemsBaseline())
                {
                    HwInlineStat("Usable", HardwareService.FormatRamSize(mem.UsableBytes), mono: true, dot: palette.SparkMem);
                    if (reserved >= 16UL * 1024UL * 1024UL)
                    {
                        HwInlineStat("Hardware Reserved", HardwareService.FormatRamSize(reserved), mono: true, dot: palette.GaugeMid);
                    }

                    if (mem.MaxCapacityBytes > 0)
                    {
                        HwInlineStat("Max Supported", HardwareService.FormatRamSize(mem.MaxCapacityBytes), mono: true);
                    }
                }

                if (mem.InstalledBytes > 0)
                {
                    float usableShare = Math.Clamp((float)((double)mem.UsableBytes / mem.InstalledBytes), 0f, 1f);
                    float reservedShare = Math.Clamp(1f - usableShare, 0f, 1f);

                    using (Row(id: "hw-mem-bar").FillWidth().Height(8).Radius(4).Fill(Colors.Well).Clip().Gap(2))
                    {
                        Box().Grow(usableShare).FillHeight().Fill(palette.SparkMem);
                        if (reservedShare > 0.005f)
                        {
                            Box().Grow(reservedShare).FillHeight().Fill(palette.GaugeMid);
                        }
                    }

                    if (mem.Modules.Count > 0)
                    {
                        using (Row().FillWidth().Gap(8).Wrap())
                        {
                            for (int i = 0; i < mem.Modules.Count; i++)
                            {
                                MemoryModuleInfo mod = mem.Modules[i];
                                using (Row(id: i)
                                    .Share()
                                    .MinWidth(130)
                                    .PadX(10)
                                    .PadY(6)
                                    .Radius(6)
                                    .Fill(Colors.Background)
                                    .Border(1, Colors.Border)
                                    .Justify(Justify.SpaceBetween)
                                    .ItemsCenter()
                                    .Gap(8))
                                {
                                    using (Row().Gap(6).ItemsCenter().MinWidth(0))
                                    {
                                        Box().Size(6).Radius(3).Fill(palette.SparkMem);
                                        Text(mod.Slot).Caption().Muted().Ellipsis();
                                    }

                                    Text(HardwareService.FormatRamSize(mod.CapacityBytes)).Caption().Bold().Font(FontId.Monospace);
                                }
                            }
                        }
                    }
                }
            }

            if (mem.Modules.Count == 0)
            {
                Text(smbiosAvailable
                        ? "Firmware did not report individual DIMM slot details."
                        : "SMBIOS firmware table unavailable on this system.")
                    .Small()
                    .Muted();
                return;
            }

            bool hasMfg = false;
            bool hasPart = false;
            foreach (MemoryModuleInfo m in mem.Modules)
            {
                if (m.Manufacturer.Length > 0) hasMfg = true;
                if (m.PartNumber.Length > 0) hasPart = true;
            }

            TableState dimmTable = GetHwDimmTable(hasMfg, hasPart);
            float tableHeight = Math.Min(320f, 34f + mem.Modules.Count * 32f);
            using (Column().FillWidth().Height(tableHeight).Radius(8).Border(1, Colors.Border).Clip())
            {
                using (Container<Command> table = Table(dimmTable, mem.Modules.Count, id: "hw-dimm-table")
                    .Grow()
                    .FillWidth())
                {
                    foreach (int i in table.RowsOnScreen)
                    {
                        if (i < 0 || i >= mem.Modules.Count)
                        {
                            continue;
                        }

                        MemoryModuleInfo mod = mem.Modules[i];
                        string speedText = mod.ConfiguredSpeedMts > 0
                            ? mod.RatedSpeedMts > 0 && mod.RatedSpeedMts != mod.ConfiguredSpeedMts
                                ? $"{mod.ConfiguredSpeedMts} / {mod.RatedSpeedMts}"
                                : HardwareService.FormatSpeed(mod.ConfiguredSpeedMts)
                            : "—";

                        using (TableRow(dimmTable, i, id: i))
                        {
                            Text(mod.Slot).Small().Bold().Ellipsis();
                            Text(HardwareService.FormatRamSize(mod.CapacityBytes)).Small().Font(FontId.Monospace).TextAlign(TextAlign.End);
                            Text(mod.MemoryType).Small().Ellipsis();
                            Text(speedText).Small().Font(FontId.Monospace).TextAlign(TextAlign.End);
                            Text(mod.FormFactor).Small().Muted().Ellipsis();
                            if (hasMfg)
                            {
                                Text(mod.Manufacturer.Length > 0 ? mod.Manufacturer : "—").Small().Ellipsis();
                            }

                            if (hasPart)
                            {
                                Text(mod.PartNumber.Length > 0 ? mod.PartNumber : "—").Small().Muted().Font(FontId.Monospace).Ellipsis();
                            }
                        }
                    }
                }
            }
        }
    }

    private void RenderGraphicsCard(IReadOnlyList<GpuHardwareInfo> gpus, IrisColors palette)
    {
        bool anyDedicatedSys = false;
        foreach (GpuHardwareInfo g in gpus)
        {
            if (g.DedicatedSystemBytes > 0)
            {
                anyDedicatedSys = true;
                break;
            }
        }

        using (Card().FillWidth().Pad(16).Gap(12))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                HwCardHeader(GraphicsIcon, "Graphics", palette.GaugeLow);
                HwTag($"{gpus.Count} {(gpus.Count == 1 ? "adapter" : "adapters")}");
            }

            if (gpus.Count == 0)
            {
                Text("No DXGI display adapters reported.").Small().Muted();
                return;
            }

            using (Column().FillWidth().Gap(8))
            {
                for (int i = 0; i < gpus.Count; i++)
                {
                    GpuHardwareInfo gpu = gpus[i];
                    ThermalTrack? thermal = FindThermalForGpu(gpu);
                    ColorF vendorAccent = GpuVendorAccent(gpu, palette);

                    using (Row(id: i)
                        .FillWidth()
                        .Radius(8)
                        .Fill(Colors.Background)
                        .Border(1, Colors.Border)
                        .Clip())
                    {
                        Box().Width(3).FillHeight().Fill(vendorAccent);
                        using (Column().Grow().MinWidth(0).PadX(14).PadY(11).Gap(8))
                        {
                            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
                            {
                                Text(gpu.Name).Small().Bold().Ellipsis();
                                using (Row().Gap(6).ItemsCenter().Wrap())
                                {
                                    if (thermal != null)
                                    {
                                        ColorF tc = TempColor(thermal.Latest.TempC, palette);
                                        string badgeText = thermal.Latest.PowerWatts is float pw
                                            ? $"{MathF.Round(thermal.Latest.TempC):0}°C · {pw:0.0} W"
                                            : $"{MathF.Round(thermal.Latest.TempC):0}°C";
                                        Text(badgeText).Caption().Bold().Font(FontId.Monospace).TextColor(tc).PadX(8).PadY(2).Radius(4).Fill(Colors.Tint(tc, 0.14f));
                                    }

                                    HwTag(gpu.Vendor);
                                    if (gpu.IsSoftware)
                                    {
                                        Badge("Software (WARP)", NoticeKind.Warning);
                                    }
                                    else if (gpu.DedicatedVramBytes > 0)
                                    {
                                        HwTag($"{HardwareService.FormatRamSize(gpu.DedicatedVramBytes)} VRAM");
                                    }
                                }
                            }

                            // Evenly shared stat columns eliminate the empty right-hand gap on wide screens.
                            using (Row().FillWidth().Gap(12).Wrap())
                            {
                                HwSharedStat(gpu.VendorId <= 0xFFFF ? "PCI ID" : "Adapter ID", $"{gpu.VendorId:X4}:{gpu.DeviceId:X4}");
                                HwSharedStat("SubSys", $"{gpu.SubSysId:X8}");
                                HwSharedStat("Rev", $"0x{gpu.Revision:X2}");
                                HwSharedStat("Dedicated VRAM", gpu.DedicatedVramBytes > 0 ? HardwareService.FormatRamSize(gpu.DedicatedVramBytes) : "—");
                                if (anyDedicatedSys)
                                {
                                    HwSharedStat("Dedicated System", gpu.DedicatedSystemBytes > 0 ? HardwareService.FormatRamSize(gpu.DedicatedSystemBytes) : "—");
                                }

                                HwSharedStat("Shared Memory", gpu.SharedSystemBytes > 0 ? HardwareService.FormatRamSize(gpu.SharedSystemBytes) : "—");
                                HwSharedStat("Driver", gpu.DriverVersion.Length > 0 ? gpu.DriverVersion : "—");
                            }
                        }
                    }
                }
            }
        }
    }

    private ThermalTrack? FindThermalForGpu(GpuHardwareInfo gpu)
    {
        for (int i = 0; i < _thermalTracks.Count; i++)
        {
            ThermalTrack t = _thermalTracks[i];
            if (t.Latest.MatchVendorId == gpu.VendorId &&
                t.Latest.MatchDeviceId.HasValue &&
                t.Latest.MatchDeviceId.Value == gpu.DeviceId)
            {
                return t;
            }
        }

        for (int i = 0; i < _thermalTracks.Count; i++)
        {
            ThermalTrack t = _thermalTracks[i];
            if (t.Latest.Kind == ThermalSensorKind.ThermalZone)
            {
                continue;
            }

            if (t.Latest.MatchVendorId == gpu.VendorId &&
                (gpu.Name.Contains(t.Latest.Name, StringComparison.OrdinalIgnoreCase) ||
                 t.Latest.Name.Contains(gpu.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return t;
            }
        }

        return null;
    }

    private static ColorF TempColor(float tempC, IrisColors palette)
    {
        if (tempC < 60f) return palette.GaugeLow;
        if (tempC < 80f) return palette.GaugeMid;
        return palette.GaugeHigh;
    }

    private static ColorF GpuVendorAccent(GpuHardwareInfo gpu, IrisColors palette)
    {
        if (gpu.IsSoftware) return palette.GaugeMid;
        return gpu.VendorId switch
        {
            0x10DE => ColorF.FromRgb(0x76B900), // NVIDIA green
            0x1002 => ColorF.FromRgb(0xED1C24), // AMD red
            0x8086 => ColorF.FromRgb(0x3B82F6), // Intel blue
            _ => palette.GaugeLow,
        };
    }

    internal static string ShortenBoardName(string manufacturer, string product)
    {
        string prod = product.Trim();
        string mfg = manufacturer.Trim();
        if (prod.Length > 0)
        {
            // Keep summary tile compact; full manufacturer name stays in the Motherboard & BIOS card.
            if (prod.Contains("TUF", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("ROG", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("MAG ", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("MPG ", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("MEG ", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("PRO ", StringComparison.OrdinalIgnoreCase) ||
                prod.Contains("AORUS", StringComparison.OrdinalIgnoreCase))
            {
                return prod;
            }

            string shortMfg = mfg
                .Replace("Micro-Star International Co., Ltd.", "MSI", StringComparison.OrdinalIgnoreCase)
                .Replace("ASUSTeK COMPUTER INC.", "ASUS", StringComparison.OrdinalIgnoreCase)
                .Replace("Gigabyte Technology Co., Ltd.", "Gigabyte", StringComparison.OrdinalIgnoreCase)
                .Replace("ASRock", "ASRock", StringComparison.OrdinalIgnoreCase)
                .Trim();

            return shortMfg.Length > 0 && !prod.StartsWith(shortMfg, StringComparison.OrdinalIgnoreCase)
                ? $"{shortMfg} {prod}"
                : prod;
        }

        return mfg;
    }

    private void HwCardHeader(VectorPath icon, string title, ColorF accent)
    {
        ColorF well = Colors.Tint(accent, 0.14f);
        ColorF iconColor = Colors.Readable(accent, well, Colors.Surface);
        using (Row().Gap(9).ItemsCenter())
        {
            using (Column()
                .Size(26)
                .Radius(6)
                .Fill(well)
                .ItemsCenter()
                .JustifyCenter()
                .KeepSize())
            {
                Icon(icon, 14, label: title).TextColor(iconColor);
            }

            Text(title).Heading().Bold();
        }
    }

    private void HwMiniCard(string label, string value)
    {
        using (Column(id: label)
            .Share()
            .MinWidth(100)
            .PadX(10)
            .PadY(7)
            .Gap(2)
            .Radius(6)
            .Fill(Colors.Background)
            .Border(1, Colors.Border))
        {
            Text(label).Caption().Muted().Bold();
            Text(value).Small().Bold().Font(FontId.Monospace).Ellipsis();
        }
    }

    private void HwMiniMetric(string label, string value)
    {
        using (Row(id: label).Gap(4).ItemsBaseline())
        {
            Text(label).Caption().Muted();
            Text(value).Caption().Bold().Font(FontId.Monospace);
        }
    }

    private void HwTag(string text, ElementId? id = null)
        => Text(text, id: id)
            .Caption()
            .Bold()
            .Font(FontId.Monospace)
            .TextColor(Colors.MutedText)
            .PadX(8)
            .PadY(2)
            .Radius(4)
            .Fill(Colors.Well);

    private void HwSpecRow(string label, string value, float labelWidth, bool mono = false, string? id = null)
    {
        using (Row(id: id ?? label).FillWidth().ItemsCenter().Gap(12))
        {
            Text(label).Small().Muted().Width(labelWidth).KeepSize().Ellipsis();
            Element<Command> val = Text(value).Small().MinWidth(0).Grow().Ellipsis();
            if (mono)
            {
                val.Font(FontId.Monospace);
            }
        }
    }

    private void HwInlineStat(string label, string value, bool mono = false, ColorF? dot = null)
    {
        using (Column(id: label).Gap(1))
        {
            using (Row().Gap(5).ItemsCenter())
            {
                if (dot is ColorF d)
                {
                    Box().Size(6).Radius(3).Fill(d);
                }

                Text(label).Caption().Muted();
            }

            Element<Command> val = Text(value).Small().Bold();
            if (mono)
            {
                val.Font(FontId.Monospace);
            }
        }
    }

    private void HwSharedStat(string label, string value)
    {
        using (Column(id: label).Share().MinWidth(90).Gap(2))
        {
            Text(label).Caption().Muted();
            Text(value).Small().Bold().Font(FontId.Monospace).Ellipsis();
        }
    }
}
