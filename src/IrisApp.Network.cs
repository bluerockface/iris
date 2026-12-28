using System.Text;

namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private static readonly SelectOption[] NetStateOptions = ["All states", "ESTABLISHED", "LISTEN", "TIME_WAIT", "CLOSE_WAIT", "UDP"];
    private static readonly string[] NetStateValues = ["", "ESTABLISHED", "LISTEN", "TIME_WAIT", "CLOSE_WAIT", "UDP"];

    private readonly List<NetConnectionRow> _netFiltered = [];
    private readonly List<NetProcessSummary> _netProcFiltered = [];
    private readonly TextEditor _netFilterEditor = new(64) { KeepsUndo = false };
    private readonly SelectState _netStateSelect = new() { Selected = 0 };
    private readonly SelectState _netIntervalSelect = new() { Selected = 2 }; // 2s
    private readonly TableState _netConnTable = new(
        new TableColumn("Protocol", 74, 58),
        new TableColumn("Process", 160, 110, Share: 1),
        new TableColumn("PID", 70, 56, Align: TextAlign.End),
        new TableColumn("Local Address", 170, 120),
        new TableColumn("Remote Address", 210, 140, Share: 1),
        new TableColumn("State", 136, 108))
    {
        RowHeight = 34,
        Striped = true,
        Density = TableDensity.Compact,
        ScrollSideways = true,
    };

    private readonly TableState _netProcTable = new(
        new TableColumn("Process", 220, 140, Share: 1),
        new TableColumn("PID", 76, 60, Align: TextAlign.End),
        new TableColumn("Total", 82, 60, Align: TextAlign.End),
        new TableColumn("Established", 104, 72, Align: TextAlign.End),
        new TableColumn("Listening", 96, 72, Align: TextAlign.End),
        new TableColumn("UDP", 80, 56, Align: TextAlign.End))
    {
        RowHeight = 30,
        Striped = true,
        Density = TableDensity.Compact,
    };

    private bool _netInitialized;
    private bool _netFocusPending;
    private bool _isPollingNetwork;
    private bool _resolveDuringPoll;
    private double _lastNetworkPoll = double.NegativeInfinity;
    private int _netMode; // 0 = Connections, 1 = By Process
    private bool _netResolveHosts;
    private string _netFilterText = "";
    private double _netNextPoll = double.PositiveInfinity;

    private void RenderNetworkView(IrisColors palette)
    {
        double interval = IntervalSeconds[Math.Clamp(_netIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        if (interval > 0)
        {
            At(_netNextPoll, PollNetworkCommand);
        }

        bool compact = Below(960);

        // Header with live Rx/Tx graphs
        using (Column(id: "network-header", role: Role.Region, label: "Network traffic")
            .FillWidth()
            .PadX(16)
            .PadY(12)
            .Gap(12)
            .Fill(Colors.Surface)
            .BorderBottom(1, Colors.Border))
        {
            using (Row().FillWidth().ItemsCenter().Justify(Justify.SpaceBetween).Gap(12).Wrap())
            {
                using (Column().Gap(1))
                {
                    Text("LIVE TRAFFIC").Caption().Muted().Bold();
                    Text("Network Inspector").Heading().Bold();
                }

                using (Row().Gap(10).ItemsCenter())
                {
                    using (Row().Gap(6).ItemsCenter().PadX(10).PadY(5).Radius(14).Fill(Colors.Well))
                    {
                        Text($"{_netFiltered.Count} connections").Caption().Muted();
                    }
                }
            }

            using (Row().FillWidth().Gap(12).Direction(compact ? Axis.Column : Axis.Row))
            {
                using (Column()
                    .Share(!compact)
                    .FillWidth(compact)
                    .PadX(12)
                    .PadY(8)
                    .Gap(4)
                    .Radius(8)
                    .Fill(Colors.Background)
                    .Border(1, Colors.Border)
                    .Clip())
                {
                    using (Row().FillWidth().ItemsBaseline().Justify(Justify.SpaceBetween))
                    {
                        Text("Download (Rx)").Caption().Muted().Bold();
                        FormatRateText(_network.RxBytesPerSec, palette.GaugeLow);
                    }

                    Plot(_network.RxHistory, 1.5f, _isSoftwareGpu ? 0f : 0.16f, label: "Network download rate")
                        .FillWidth()
                        .Height(48)
                        .TextColor(palette.GaugeLow)
                        .Clip()
                        .Snap();
                }

                using (Column()
                    .Share(!compact)
                    .FillWidth(compact)
                    .PadX(12)
                    .PadY(8)
                    .Gap(4)
                    .Radius(8)
                    .Fill(Colors.Background)
                    .Border(1, Colors.Border)
                    .Clip())
                {
                    using (Row().FillWidth().ItemsBaseline().Justify(Justify.SpaceBetween))
                    {
                        Text("Upload (Tx)").Caption().Muted().Bold();
                        FormatRateText(_network.TxBytesPerSec, palette.SparkMem);
                    }

                    Plot(_network.TxHistory, 1.5f, _isSoftwareGpu ? 0f : 0.16f, label: "Network upload rate")
                        .FillWidth()
                        .Height(48)
                        .TextColor(palette.SparkMem)
                        .Clip()
                        .Snap();
                }
            }
        }

        // Toolbar
        using (Row(id: "network-toolbar")
            .FillWidth()
            .PadX(16)
            .PadY(8)
            .Gap(6)
            .ItemsCenter()
            .Fill(Colors.Background)
            .BorderBottom(1, Colors.Border)
            .Wrap())
        {
            TextField(_netFilterEditor, "Filter by process, PID, IP, port, state…  (Ctrl+F)", id: "network-filter", label: "Filter network connections")
                .Grow()
                .MinWidth(180)
                .Small()
                .PadY(4)
                .OnChange(NetFilterChangedCommand)
                .OnKey(Keys.Down, JumpToNetTableCommand)
                .OnKey(Keys.Enter, JumpToNetTableCommand);

            using (Row().Gap(4))
            {
                ProButton("Connections", SetNetModeCommand(0), _netMode == 0 ? ButtonKind.Primary : ButtonKind.Standard);
                ProButton("By Process", SetNetModeCommand(1), _netMode == 1 ? ButtonKind.Primary : ButtonKind.Standard);
            }

            if (_netMode == 0)
            {
                Select(_netStateSelect, NetStateOptions, NetFilterChangedCommand, label: "Connection state")
                    .Width(114)
                    .Small();
            }

            Switch("Resolve hosts", _netResolveHosts, ToggleNetResolveCommand).Small();

            Select(_netIntervalSelect, IntervalLabels, NetIntervalChangedCommand, label: "Network refresh interval")
                .Width(82)
                .Small();

            ProButton("Export", ExportNetworkCsvCommand, ButtonKind.Standard, label: "Export network CSV");
            ProButton("Refresh", RefreshNetworkCommand, ButtonKind.Standard, label: "Refresh network connections");
        }

        // Table
        using (Column().Grow().FillWidth().MinHeight(0).Pad(12))
        {
            using (Card().Grow().FillWidth().Pad(0).Clip())
            {
                if (_netMode == 0)
                {
                    using (Container<Command> table = Table(_netConnTable, _netFiltered.Count, id: "net-conn-table")
                        .Grow()
                        .FillWidth())
                    {
                        foreach (int i in table.RowsOnScreen)
                        {
                            if (i < 0 || i >= _netFiltered.Count)
                            {
                                continue;
                            }

                            NetConnectionRow conn = _netFiltered[i];
                            NoticeKind stateKind = conn.State switch
                            {
                                "ESTABLISHED" => NoticeKind.Success,
                                "LISTEN" => NoticeKind.Info,
                                "UDP" => NoticeKind.Neutral,
                                _ => NoticeKind.Warning,
                            };

                            using (TableRow(_netConnTable, i, id: i).Snap())
                            {
                                Text(conn.Protocol).Small().Bold().Font(FontId.Monospace);
                                Button(conn.ProcessName, JumpFromNetworkToProcessCommand(conn.Pid), ButtonKind.Link)
                                    .Small()
                                    .MinHeight(24)
                                    .Shrink()
                                    .Ellipsis()
                                    .Label(Format($"Open {conn.ProcessName} in Processes"));
                                Text($"{conn.Pid}").Small().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
                                Text(conn.LocalAddr).Small().Font(FontId.Monospace).Ellipsis();
                                if (!string.IsNullOrEmpty(conn.RemoteHost))
                                {
                                    Text($"{conn.RemoteHost} ({conn.RemoteAddr})").Small().Font(FontId.Monospace).Ellipsis();
                                }
                                else
                                {
                                    Text(conn.RemoteAddr).Small().Font(FontId.Monospace).Ellipsis();
                                }

                                Badge(conn.State, stateKind);
                            }
                        }
                    }
                }
                else
                {
                    using (Container<Command> table = Table(_netProcTable, _netProcFiltered.Count, id: "net-proc-table")
                        .Grow()
                        .FillWidth())
                    {
                        foreach (int i in table.RowsOnScreen)
                        {
                            if (i < 0 || i >= _netProcFiltered.Count)
                            {
                                continue;
                            }

                            NetProcessSummary proc = _netProcFiltered[i];
                            using (TableRow(_netProcTable, i, id: proc.Pid).Snap())
                            {
                                Text(proc.ProcessName).Small().Bold().Ellipsis();
                                Text($"{proc.Pid}").Small().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
                                Text($"{proc.TotalConnections}").Small().Bold().Font(FontId.Monospace).TextAlign(TextAlign.End);
                                Text($"{proc.EstablishedCount}").Small().Font(FontId.Monospace).TextAlign(TextAlign.End);
                                Text($"{proc.ListeningCount}").Small().Font(FontId.Monospace).TextAlign(TextAlign.End);
                                Text($"{proc.UdpCount}").Small().Muted().Font(FontId.Monospace).TextAlign(TextAlign.End);
                            }
                        }
                    }
                }
            }
        }
    }

    private void RefreshNetworkData(bool forDrawer = false)
    {
        double interval = IntervalSeconds[Math.Clamp(_netIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _netNextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;

        // Wait for the initial process names, including when polling is paused.
        if (!_initialSampleDone || _isPollingNetwork)
        {
            return;
        }

        _isPollingNetwork = true;
        bool resolve = !forDrawer && _netResolveHosts;
        _resolveDuringPoll = resolve;

        _ = Task.Run(() =>
        {
            try
            {
                _network.Sample(_sampler.BuildNameMap(), resolve);
            }
            finally
            {
                Post(NetworkPolledCommand);
            }
        });
    }

    [Command]
    private void NetworkPolled()
    {
        _isPollingNetwork = false;
        _netInitialized = true;
        _lastNetworkPoll = Now;
        _network.ApplyPendingSample();
        UpdateSelectedConnections();
        ApplyNetFilter();
        if (_netFocusPending && _activeTab == TabNetwork)
        {
            int rowCount = _netMode == 0 ? _netFiltered.Count : _netProcFiltered.Count;
            if (rowCount > 0)
            {
                _netFocusPending = false;
                Focus(_netMode == 0 ? "net-conn-table" : "net-proc-table", 0);
            }
        }

        if (_activeTab == TabNetwork && _resolveDuringPoll != _netResolveHosts)
        {
            RefreshNetworkData();
        }
    }

    private void ApplyNetFilter()
    {
        string q = _netFilterText.Trim();
        string stateFilter = NetStateValues[Math.Clamp(_netStateSelect.Selected, 0, NetStateValues.Length - 1)];

        _netFiltered.Clear();
        foreach (NetConnectionRow c in _network.Connections)
        {
            if (stateFilter.Length > 0 && !string.Equals(c.State, stateFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (q.Length > 0 &&
                !c.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !c.LocalAddr.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !c.RemoteAddr.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !(c.RemoteHost?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) &&
                !c.State.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !c.Pid.ToString().Contains(q, StringComparison.Ordinal))
            {
                continue;
            }

            _netFiltered.Add(c);
        }

        _netProcFiltered.Clear();
        foreach (NetProcessSummary p in _network.ByProcess)
        {
            if (q.Length > 0 &&
                !p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !p.Pid.ToString().Contains(q, StringComparison.Ordinal))
            {
                continue;
            }

            _netProcFiltered.Add(p);
        }
    }

    [Command]
    private void PollNetwork()
    {
        if (Window.State == WindowState.Minimized)
        {
            double interval = IntervalSeconds[Math.Clamp(_netIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
            _netNextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
            return;
        }

        RefreshNetworkData();
    }

    [Command]
    private void RefreshNetwork() => RefreshNetworkData();

    [Command]
    private void NetFilterChanged()
    {
        _netFilterText = _netFilterEditor.Value;
        ApplyNetFilter();
    }

    [Command]
    private void SetNetMode(int mode) => _netMode = mode;

    [Command]
    private void JumpFromNetworkToProcess(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        _activeTab = TabProcesses;
        _selectedPid = pid;
        ProcessRow? row = FindProcessByPid(pid);
        if (row != null)
        {
            BeginPopulateDetail(row);
            RefreshSelectedProcessConnections();
        }

        ApplyFilterAndSort();
    }

    [Command]
    private void ToggleNetMode() => _netMode = _netMode == 0 ? 1 : 0;

    [Command]
    private void JumpToNetTable()
    {
        Focus(_netMode == 0 ? "net-conn-table" : "net-proc-table", 0);
    }

    [Command]
    private void ToggleNetResolve()
    {
        _netResolveHosts = !_netResolveHosts;
        _settings.NetResolveHosts = _netResolveHosts;
        _settings.Save();
        RefreshNetworkData();
    }

    [Command]
    private void NetIntervalChanged()
    {
        double interval = IntervalSeconds[Math.Clamp(_netIntervalSelect.Selected, 0, IntervalSeconds.Length - 1)];
        _netNextPoll = interval > 0 ? Now + interval : double.PositiveInfinity;
        _settings.NetIntervalIndex = _netIntervalSelect.Selected;
        _settings.Save();
    }

    [Command]
    private async void ExportNetworkCsv()
    {
        FileDialogResult pick = await ShowFileDialog(new FileDialog
        {
            Kind = FileDialogKind.Save,
            FileName = "iris-network.csv",
        });

        if (string.IsNullOrEmpty(pick.Path))
        {
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("Protocol,Process,PID,LocalAddress,RemoteAddress,RemoteHost,State");
        foreach (NetConnectionRow c in _netFiltered)
        {
            sb.AppendLine($"{SystemSampler.EscapeCsv(c.Protocol)},{SystemSampler.EscapeCsv(c.ProcessName)},{c.Pid},{SystemSampler.EscapeCsv(c.LocalAddr)},{SystemSampler.EscapeCsv(c.RemoteAddr)},{SystemSampler.EscapeCsv(c.RemoteHost)},{SystemSampler.EscapeCsv(c.State)}");
        }

        try
        {
            await File.WriteAllTextAsync(pick.Path, sb.ToString());
            _toasts.Show($"Exported {_netFiltered.Count} connections to CSV", NoticeKind.Success);
        }
        catch (Exception ex)
        {
            _toasts.Show($"Export failed: {ex.Message}", NoticeKind.Error);
        }
    }
}
