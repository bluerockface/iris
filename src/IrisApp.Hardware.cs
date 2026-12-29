namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private readonly TableState?[] _hwDimmTables = new TableState?[4];
    private HardwareSnapshot? _hardware;
    private HardwareSnapshot? _pendingHardware;
    private bool _hardwareLoaded;
    private bool _hardwareLoading;

    private TableState GetHwDimmTable(bool hasMfg, bool hasPart)
    {
        int key = (hasMfg ? 1 : 0) | (hasPart ? 2 : 0);
        if (_hwDimmTables[key] is TableState existing)
        {
            return existing;
        }

        var cols = new List<TableColumn>(7)
        {
            new("Slot", 150, 96, Share: hasMfg || hasPart ? 0 : 1),
            new("Capacity", 96, 72, Align: TextAlign.End),
            new("Type", 96, 70),
            new("Speed", 116, 82, Align: TextAlign.End),
            new("Form Factor", 128, 86, Share: hasMfg || hasPart ? 0 : 1),
        };

        if (hasMfg)
        {
            cols.Add(new TableColumn("Manufacturer", 150, 96, Share: 1));
        }

        if (hasPart)
        {
            cols.Add(new TableColumn("Part Number", 180, 110, Share: 1));
        }

        var table = new TableState(cols.ToArray())
        {
            RowHeight = 30,
            Striped = true,
            Density = TableDensity.Compact,
            ScrollSideways = true,
        };
        _hwDimmTables[key] = table;
        return table;
    }

    private void BeginRefreshHardware()
    {
        if (_hardwareLoading)
        {
            return;
        }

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
        bool compact = Below(960);
        HardwareSnapshot? hw = _hardware;

        // Header + summary strip
        using (Column(id: "hardware-header", role: Role.Region, label: "Hardware overview")
            .FillWidth()
            .PadX(16)
            .PadY(10)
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

                using (Row().Gap(8).ItemsCenter())
                {
                    if (_hardwareLoading)
                    {
                        Spinner().Size(14);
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
        using (Column(id: "hardware-body").Grow().FillWidth().MinHeight(0).ScrollY().Pad(10).Gap(10))
        {
            if (hw == null)
            {
                using (Column().Grow().FillWidth().ItemsCenter().JustifyCenter().Pad(32).Gap(10))
                {
                    if (_hardwareLoading)
                    {
                        Spinner().Size(22);
                        Text("Inspecting hardware…").Heading().Bold();
                        Text("Reading CPUID, caches, SMBIOS tables, and display adapters.").Small().Muted();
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

            // CPU + Board/BIOS/System row
            using (Row().FillWidth().Gap(10).Direction(compact ? Axis.Column : Axis.Row))
            {
                RenderCpuCard(hw.Cpu, compact, palette);
                RenderPlatformCard(hw, compact);
            }

            // Memory card (full width)
            RenderMemoryCard(hw.Memory, hw.SmbiosAvailable);

            // Graphics card (full width)
            RenderGraphicsCard(hw.Gpus);

            // Footer metadata / privacy note
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().PadX(4).PadBottom(2).Wrap().Gap(8))
            {
                Text("Serial numbers and SMBIOS UUIDs are omitted for privacy.").Caption().Muted();
                Text($"Captured {hw.CapturedAt:HH:mm:ss}").Caption().Muted().Font(FontId.Monospace);
            }
        }
    }

    private void RenderHardwareSummaryStrip(HardwareSnapshot hw, bool compact, IrisColors palette)
    {
        GpuHardwareInfo? primaryGpu = hw.Gpus.FirstOrDefault(static g => !g.IsSoftware) ?? hw.Gpus.FirstOrDefault();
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

        string boardModel = HardwareService.JoinNonEmpty(hw.Board.Manufacturer, hw.Board.Product);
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

        if (compact)
        {
            // 2×2 grid on narrow windows so the fixed header stays compact.
            using (Column(id: "hw-strip-compact").FillWidth().Gap(8))
            {
                using (Row(id: "hw-strip-row-1").FillWidth().Gap(8))
                {
                    HwSummaryTile("PROCESSOR", hw.Cpu.Brand, HardwareService.FormatCoreSummary(hw.Cpu), Colors.Accent);
                    HwSummaryTile("MEMORY", HardwareService.FormatRamSize(hw.Memory.InstalledBytes), memSub, palette.SparkMem);
                }

                using (Row(id: "hw-strip-row-2").FillWidth().Gap(8))
                {
                    HwSummaryTile("GRAPHICS", gpuValue, gpuSub, palette.GaugeLow);
                    HwSummaryTile("MOTHERBOARD", boardModel, biosSub, palette.SparkDisk);
                }
            }
        }
        else
        {
            using (Row(id: "hw-strip-wide").FillWidth().Gap(8))
            {
                HwSummaryTile("PROCESSOR", hw.Cpu.Brand, HardwareService.FormatCoreSummary(hw.Cpu), Colors.Accent);
                HwSummaryTile("MEMORY", HardwareService.FormatRamSize(hw.Memory.InstalledBytes), memSub, palette.SparkMem);
                HwSummaryTile("GRAPHICS", gpuValue, gpuSub, palette.GaugeLow);
                HwSummaryTile("MOTHERBOARD", boardModel, biosSub, palette.SparkDisk);
            }
        }
    }

    private void HwSummaryTile(string label, string value, string sub, ColorF accent)
    {
        using (Column(id: label)
            .Share()
            .MinWidth(0)
            .PadX(10)
            .PadY(6)
            .Gap(2)
            .Radius(8)
            .Fill(Colors.Background)
            .Border(1, Colors.Border))
        {
            using (Row().Gap(6).ItemsCenter())
            {
                Box().Size(6).Radius(3).Fill(accent);
                Text(label).Caption().Muted().Bold();
            }

            Text(value).Small().Bold().Ellipsis();
            Text(sub).Caption().Muted().Ellipsis();
        }
    }

    private void RenderCpuCard(CpuHardwareInfo cpu, bool compact, IrisColors palette)
    {
        using (Card().Share(!compact).FillWidth(compact).MinWidth(0).Pad(12).Gap(8))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                Text("Processor").Heading().Bold();
                HwTag(cpu.Architecture);
            }

            Text(cpu.Brand).Lead().Bold();

            using (Column().Gap(4))
            {
                HwKeyValue("Vendor", cpu.Vendor.Length > 0 ? cpu.Vendor : "—", mono: true);
                HwKeyValue("Socket", cpu.Socket.Length > 0 ? cpu.Socket : "—");
                HwKeyValue("Topology", HardwareService.FormatCoreSummary(cpu), mono: true);
                if (cpu.Packages > 1)
                {
                    HwKeyValue("Packages", $"{cpu.Packages}", mono: true);
                }

                if (cpu.Family.HasValue && cpu.Model.HasValue && cpu.Stepping.HasValue)
                {
                    HwKeyValue(
                        "Family / Model / Stepping",
                        $"F{cpu.Family.Value} (0x{cpu.Family.Value:X}) · M{cpu.Model.Value} (0x{cpu.Model.Value:X}) · S{cpu.Stepping.Value}",
                        mono: true);
                }

                if (cpu.BaseClockMhz > 0)
                {
                    HwKeyValue("Base Clock", HardwareService.FormatFrequency(cpu.BaseClockMhz), mono: true);
                }

                if (cpu.MaxClockMhz > 0 && cpu.MaxClockMhz != cpu.BaseClockMhz)
                {
                    HwKeyValue("Max Clock (SMBIOS)", HardwareService.FormatFrequency(cpu.MaxClockMhz), mono: true);
                }

                if (cpu.ExternalClockMhz > 0)
                {
                    HwKeyValue("Bus Clock", $"{cpu.ExternalClockMhz} MHz", mono: true);
                }
            }

            if (cpu.Caches.Count > 0)
            {
                Box().Height(1).Fill(Colors.Border);
                Text("CACHE HIERARCHY").Caption().Muted().Bold();
                using (Column().Gap(3))
                {
                    foreach (HardwareCacheEntry c in cpu.Caches)
                    {
                        string sizeText = c.InstanceCount > 1
                            ? $"{HardwareService.FormatCacheSize(c.TotalBytes)} ({c.InstanceCount}× {HardwareService.FormatCacheSize(c.InstanceBytes)})"
                            : HardwareService.FormatCacheSize(c.TotalBytes);
                        if (c.LineSize > 0)
                        {
                            sizeText += $" · {c.LineSize} B line";
                        }

                        HwKeyValue(c.Label, sizeText, mono: true, id: $"{c.Label}-{c.InstanceBytes}-{c.LineSize}");
                    }
                }
            }

            if (cpu.Features.Count > 0)
            {
                Box().Height(1).Fill(Colors.Border);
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

    private void RenderPlatformCard(HardwareSnapshot hw, bool compact)
    {
        using (Card().Share(!compact).FillWidth(compact).MinWidth(0).Pad(12).Gap(8))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                Text("Motherboard & BIOS").Heading().Bold();
                NoticeKind fwKind = hw.Bios.FirmwareMode == "UEFI"
                    ? NoticeKind.Success
                    : hw.Bios.FirmwareMode == "Legacy BIOS"
                        ? NoticeKind.Warning
                        : NoticeKind.Neutral;
                Badge(hw.Bios.FirmwareMode, fwKind);
            }

            using (Column().Gap(4))
            {
                Text("MOTHERBOARD").Caption().Muted().Bold();
                HwKeyValue("Manufacturer", hw.Board.Manufacturer.Length > 0 ? hw.Board.Manufacturer : "—");
                HwKeyValue("Product", hw.Board.Product.Length > 0 ? hw.Board.Product : "—");
                if (hw.Board.Version.Length > 0)
                {
                    HwKeyValue("Revision", hw.Board.Version, mono: true);
                }
            }

            Box().Height(1).Fill(Colors.Border);

            using (Column().Gap(4))
            {
                Text("BIOS / FIRMWARE").Caption().Muted().Bold();
                HwKeyValue("Vendor", hw.Bios.Vendor.Length > 0 ? hw.Bios.Vendor : "—");
                HwKeyValue("Version", hw.Bios.Version.Length > 0 ? hw.Bios.Version : "—", mono: true);
                HwKeyValue("Release Date", hw.Bios.ReleaseDate.Length > 0 ? hw.Bios.ReleaseDate : "—", mono: true);
            }

            Box().Height(1).Fill(Colors.Border);

            using (Column().Gap(4))
            {
                Text("SYSTEM").Caption().Muted().Bold();
                string sysModel = HardwareService.JoinNonEmpty(hw.System.Manufacturer, hw.System.Model);
                HwKeyValue("Model", sysModel.Length > 0 ? sysModel : "—");
                if (hw.System.Family.Length > 0)
                {
                    HwKeyValue("Family", hw.System.Family);
                }

                if (hw.System.Sku.Length > 0)
                {
                    HwKeyValue("SKU", hw.System.Sku, mono: true);
                }

                HwKeyValue("Operating System", hw.System.OsDescription);
                if (hw.System.ComputerName.Length > 0)
                {
                    HwKeyValue("Machine Name", hw.System.ComputerName, mono: true);
                }

                HwKeyValue("Uptime", HardwareService.FormatUptime(hw.System.UptimeSeconds), mono: true);
            }
        }
    }

    private void RenderMemoryCard(MemoryHardwareInfo mem, bool smbiosAvailable)
    {
        ulong reserved = mem.InstalledBytes > mem.UsableBytes ? mem.InstalledBytes - mem.UsableBytes : 0;

        using (Card().FillWidth().Pad(12).Gap(8))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                Text("Memory").Heading().Bold();
                using (Row().Gap(6).ItemsCenter().Wrap())
                {
                    HwTag($"{HardwareService.FormatRamSize(mem.InstalledBytes)} installed");
                    if (mem.TotalSlots > 0)
                    {
                        HwTag($"{mem.UsedSlots} / {mem.TotalSlots} slots");
                    }
                }
            }

            using (Row().FillWidth().Gap(24).Wrap())
            {
                HwInlineStat("Usable", HardwareService.FormatRamSize(mem.UsableBytes));
                if (reserved >= 16UL * 1024UL * 1024UL)
                {
                    HwInlineStat("Hardware Reserved", HardwareService.FormatRamSize(reserved));
                }

                if (mem.MaxCapacityBytes > 0)
                {
                    HwInlineStat("Max Supported", HardwareService.FormatRamSize(mem.MaxCapacityBytes));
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
            float tableHeight = Math.Min(300f, 34f + mem.Modules.Count * 30f);
            using (Column().FillWidth().Height(tableHeight).Radius(6).Border(1, Colors.Border).Clip())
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

    private void RenderGraphicsCard(IReadOnlyList<GpuHardwareInfo> gpus)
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

        using (Card().FillWidth().Pad(12).Gap(8))
        {
            using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
            {
                Text("Graphics").Heading().Bold();
                HwTag($"{gpus.Count} {(gpus.Count == 1 ? "adapter" : "adapters")}");
            }

            if (gpus.Count == 0)
            {
                Text("No DXGI display adapters reported.").Small().Muted();
                return;
            }

            using (Column().FillWidth().Gap(6))
            {
                for (int i = 0; i < gpus.Count; i++)
                {
                    GpuHardwareInfo gpu = gpus[i];
                    using (Column(id: i)
                        .FillWidth()
                        .PadX(12)
                        .PadY(9)
                        .Gap(5)
                        .Radius(8)
                        .Fill(Colors.Background)
                        .Border(1, Colors.Border))
                    {
                        using (Row().FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(8).Wrap())
                        {
                            Text(gpu.Name).Small().Bold().Ellipsis();
                            using (Row().Gap(6).ItemsCenter())
                            {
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

                        // Fixed min-widths align every stat column cleanly across multiple GPU cards.
                        using (Row().FillWidth().Gap(16).Wrap())
                        {
                            HwInlineStat(gpu.VendorId <= 0xFFFF ? "PCI ID" : "Adapter ID", $"{gpu.VendorId:X4}:{gpu.DeviceId:X4}", mono: true, minWidth: 152);
                            HwInlineStat("SubSys", $"{gpu.SubSysId:X8}", mono: true, minWidth: 88);
                            HwInlineStat("Rev", $"0x{gpu.Revision:X2}", mono: true, minWidth: 52);
                            HwInlineStat("Dedicated VRAM", gpu.DedicatedVramBytes > 0 ? HardwareService.FormatRamSize(gpu.DedicatedVramBytes) : "—", mono: true, minWidth: 108);
                            if (anyDedicatedSys)
                            {
                                HwInlineStat("Dedicated System", gpu.DedicatedSystemBytes > 0 ? HardwareService.FormatRamSize(gpu.DedicatedSystemBytes) : "—", mono: true, minWidth: 112);
                            }

                            HwInlineStat("Shared Memory", gpu.SharedSystemBytes > 0 ? HardwareService.FormatRamSize(gpu.SharedSystemBytes) : "—", mono: true, minWidth: 104);
                            HwInlineStat("Driver", gpu.DriverVersion.Length > 0 ? gpu.DriverVersion : "—", mono: true, minWidth: 88);
                        }
                    }
                }
            }
        }
    }

    private void HwTag(string text)
        => Text(text)
            .Caption()
            .Bold()
            .Font(FontId.Monospace)
            .TextColor(Colors.MutedText)
            .PadX(8)
            .PadY(2)
            .Radius(4)
            .Fill(Colors.Well);

    private void HwKeyValue(string label, string value, bool mono = false, string? id = null)
    {
        using (Row(id: id ?? label).FillWidth().Justify(Justify.SpaceBetween).ItemsCenter().Gap(12))
        {
            Text(label).Small().Muted();
            Element<Command> val = Text(value).Small().TextAlign(TextAlign.End).MinWidth(0).Ellipsis();
            if (mono)
            {
                val.Font(FontId.Monospace);
            }
        }
    }

    private void HwInlineStat(string label, string value, bool mono = false, float? minWidth = null)
    {
        Container<Command> col = Column(id: label).Gap(1);
        if (minWidth is float mw)
        {
            col.MinWidth(mw);
        }

        using (col)
        {
            Text(label).Caption().Muted();
            Element<Command> val = Text(value).Small().Bold();
            if (mono)
            {
                val.Font(FontId.Monospace);
            }
        }
    }
}
