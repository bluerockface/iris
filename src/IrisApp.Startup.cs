namespace Iris.Cushty;

public sealed partial class IrisApp
{
    private static readonly SelectOption[] StartupScopeOptions = ["All", "Enabled", "Disabled", "User", "System"];

    private readonly List<StartupItemRow> _startupFiltered = [];
    private readonly TextEditor _startupFilterEditor = new(64) { KeepsUndo = false };
    private readonly SelectState _startupScopeSelect = new() { Selected = 0 };
    private readonly TableState _startupTable = new(
        new TableColumn("Name", 200, 140, Share: 1),
        new TableColumn("Status", 104, 80),
        new TableColumn("Location", 128, 96),
        new TableColumn("Command", 320, 180, Share: 2),
        new TableColumn("Action", 196, 168))
    {
        RowHeight = 36,
        Striped = true,
        ScrollSideways = true,
    };

    private bool _startupInitialized;
    private string _startupFilterText = "";

    private void RenderStartupView(IrisColors palette)
    {
        int total = _startup.Items.Count;
        int enabledCount = 0;
        foreach (StartupItemRow item in _startup.Items)
        {
            if (item.Enabled)
            {
                enabledCount++;
            }
        }

        int disabledCount = total - enabledCount;

        // Header with summary metrics
        using (Column(id: "startup-header", role: Role.Region, label: "Startup summary")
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
                    Text("BOOT MANAGER").Caption().Muted().Bold();
                    Text("Startup Apps").Heading().Bold();
                }

                using (Row().Gap(12).ItemsCenter())
                {
                    using (Row().Gap(8).ItemsCenter().PadX(12).PadY(6).Radius(8).Fill(Colors.Background).Border(1, Colors.Border))
                    {
                        Text("Total").Caption().Muted();
                        Text($"{total}").Small().Bold();
                    }

                    using (Row().Gap(8).ItemsCenter().PadX(12).PadY(6).Radius(8).Fill(Colors.Background).Border(1, Colors.Border))
                    {
                        Text("Enabled").Caption().Muted();
                        Text($"{enabledCount}").Small().Bold().TextColor(palette.GaugeLow);
                    }

                    using (Row().Gap(8).ItemsCenter().PadX(12).PadY(6).Radius(8).Fill(Colors.Background).Border(1, Colors.Border))
                    {
                        Text("Disabled").Caption().Muted();
                        Text($"{disabledCount}").Small().Bold().Muted();
                    }
                }
            }
        }

        // Toolbar
        using (Row(id: "startup-toolbar")
            .FillWidth()
            .PadX(16)
            .PadY(10)
            .Gap(8)
            .ItemsCenter()
            .Fill(Colors.Background)
            .BorderBottom(1, Colors.Border)
            .Wrap())
        {
            TextField(_startupFilterEditor, "Search startup apps or commands…  (Ctrl+F)", id: "startup-filter", label: "Filter startup items")
                .Grow()
                .MinWidth(200)
                .Small()
                .PadY(4)
                .OnChange(StartupFilterChangedCommand)
                .OnKey(Keys.Down, JumpToStartupTableCommand)
                .OnKey(Keys.Enter, JumpToStartupTableCommand);

            Select(_startupScopeSelect, StartupScopeOptions, StartupFilterChangedCommand, label: "Filter scope")
                .Width(108)
                .Small();

            ProButton("Refresh", RefreshStartupCommand, ButtonKind.Standard, label: "Refresh startup apps");
        }

        // Table
        using (Column().Grow().FillWidth().MinHeight(0).Pad(12)
            .OnKey(Keys.Space, ToggleFocusedStartupItemCommand)
            .OnKey(Keys.Enter, ToggleFocusedStartupItemCommand))
        {
            using (Card().Grow().FillWidth().Pad(0).Clip())
            {
                if (_startupFiltered.Count == 0)
                {
                    using (Column().Grow().FillWidth().ItemsCenter().JustifyCenter().Pad(24).Gap(6))
                    {
                        Text("No matching startup items").Heading().Bold();
                        Text("Adjust your filter or refresh to inspect Windows startup entries.").Muted();
                    }
                }
                else
                {
                    using (Container<Command> table = Table(_startupTable, _startupFiltered.Count, id: "startup-table")
                        .Grow()
                        .FillWidth())
                    {
                        foreach (int i in table.RowsOnScreen)
                        {
                            if (i < 0 || i >= _startupFiltered.Count)
                            {
                                continue;
                            }

                            StartupItemRow item = _startupFiltered[i];
                            using (TableRow(_startupTable, i, id: item.Id))
                            {
                                Text(item.Name).Small().Bold().Ellipsis();
                                Badge(item.Enabled ? "Enabled" : "Disabled", item.Enabled ? NoticeKind.Success : NoticeKind.Neutral);
                                Badge(item.Location, item.Scope == "system" ? NoticeKind.Warning : NoticeKind.Info);
                                Text(item.Command).Caption().Muted().Font(FontId.Monospace).Ellipsis();

                                if (item.ReadOnly)
                                {
                                    using (Row().Gap(4).ItemsCenter())
                                    {
                                        Text("System").Caption().Muted().Tooltip("Administrator privileges required to toggle system-wide startup entries.");
                                        MicroButton("Reveal", RevealStartupItemCommand(i), ButtonKind.Ghost)
                                            .Label(Format($"Reveal {item.Name}"));
                                    }
                                }
                                else
                                {
                                    using (Row().Gap(4).ItemsCenter())
                                    {
                                        Button(
                                            item.Enabled ? "Disable" : "Enable",
                                            ToggleStartupItemCommand(i),
                                            item.Enabled ? ButtonKind.Ghost : ButtonKind.Primary)
                                            .Small()
                                            .PadY(4)
                                            .PadX(10)
                                            .SelfStart()
                                            .Label(item.Enabled ? Format($"Disable {item.Name}") : Format($"Enable {item.Name}"));
                                        MicroButton("Reveal", RevealStartupItemCommand(i), ButtonKind.Ghost)
                                            .Label(Format($"Reveal {item.Name}"));
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private void ApplyStartupFilter()
    {
        string q = _startupFilterText.Trim();
        int scopeMode = _startupScopeSelect.Selected;

        _startupFiltered.Clear();
        foreach (StartupItemRow item in _startup.Items)
        {
            if (scopeMode == 1 && !item.Enabled)
            {
                continue;
            }

            if (scopeMode == 2 && item.Enabled)
            {
                continue;
            }

            if (scopeMode == 3 && item.Scope != "user")
            {
                continue;
            }

            if (scopeMode == 4 && item.Scope != "system")
            {
                continue;
            }

            if (q.Length > 0 &&
                !item.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Command.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !item.Location.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _startupFiltered.Add(item);
        }
    }

    [Command]
    private void StartupFilterChanged()
    {
        _startupFilterText = _startupFilterEditor.Value;
        ApplyStartupFilter();
    }

    [Command]
    private void RefreshStartup()
    {
        _startup.Refresh();
        ApplyStartupFilter();
    }

    [Command]
    private void JumpToStartupTable()
    {
        if (_startupFiltered.Count > 0)
        {
            Focus("startup-table", 0);
        }
    }

    [Command]
    private void ToggleFocusedStartupItem()
    {
        int focused = _startupTable.FocusRow;
        if (focused >= 0 && focused < _startupFiltered.Count)
        {
            ToggleStartupItem(focused);
        }
    }

    [Command]
    private void RevealStartupItem(int index)
    {
        if (index < 0 || index >= _startupFiltered.Count)
        {
            return;
        }

        StartupItemRow item = _startupFiltered[index];
        string path = ExtractExecutablePath(item.Command);
        if (!SystemSampler.TryRevealInExplorer(path, out string? error))
        {
            _toasts.Show(error ?? "Unable to reveal startup item", NoticeKind.Error);
        }
    }

    internal static string ExtractExecutablePath(string rawCommand)
    {
        string raw = Environment.ExpandEnvironmentVariables(rawCommand.Trim());
        if (raw.StartsWith('"'))
        {
            int endQuote = raw.IndexOf('"', 1);
            return endQuote > 1 ? raw[1..endQuote] : raw.Trim('"');
        }

        if (File.Exists(raw))
        {
            return raw;
        }

        int searchFrom = 0;
        while (searchFrom < raw.Length)
        {
            int exeIdx = raw.IndexOf(".exe", searchFrom, StringComparison.OrdinalIgnoreCase);
            if (exeIdx < 0)
            {
                break;
            }

            int end = exeIdx + 4;
            if (end == raw.Length || char.IsWhiteSpace(raw[end]))
            {
                return raw[..end];
            }

            searchFrom = end;
        }

        return raw;
    }

    [Command]
    private void ToggleStartupItem(int index)
    {
        if (index < 0 || index >= _startupFiltered.Count)
        {
            return;
        }

        StartupItemRow item = _startupFiltered[index];
        bool next = !item.Enabled;
        if (StartupService.TrySetEnabled(item, next, out string? error))
        {
            _toasts.Show($"{(next ? "Enabled" : "Disabled")} {item.Name}", NoticeKind.Success);
            ApplyStartupFilter();
        }
        else
        {
            _toasts.Show(error ?? "Failed to update startup item", NoticeKind.Error);
        }
    }
}
