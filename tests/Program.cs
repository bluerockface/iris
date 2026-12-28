// Run with: dotnet run --project tests/Iris.Checks.csproj
using System.Diagnostics;
using System.Globalization;
using System.Net;
using Iris.Cushty;

int passed = 0;
int failed = 0;
string? currentSection = null;
var totalWatch = Stopwatch.StartNew();

void Section(string name)
{
    currentSection = name;
    Console.WriteLine($"[{name}]");
}

void Check(bool condition, string message)
{
    if (condition)
    {
        passed++;
        return;
    }

    failed++;
    Console.Error.WriteLine($"  FAIL ({currentSection}): {message}");
}

void RunTest(string name, Action test)
{
    try
    {
        test();
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"  ERROR ({currentSection} / {name}): {ex.GetType().Name}: {ex.Message}");
    }
}

async Task RunTestAsync(string name, Func<Task> test)
{
    try
    {
        await test();
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"  ERROR ({currentSection} / {name}): {ex.GetType().Name}: {ex.Message}");
    }
}

// ---------------------------------------------------------------------------
// 1. ProcessFilter
// ---------------------------------------------------------------------------
Section("ProcessFilter");
RunTest("Matching and thresholds", () =>
{
    var row = new ProcessRow
    {
        Pid = 1234, Name = "Example", CpuPercent = 15, GpuPercent = 4, MemoryBytes = 2UL << 20, Status = "Running",
    };
    var hungRow = new ProcessRow
    {
        Pid = 5678, Name = "FrozenApp", CpuPercent = 0.5f, GpuPercent = 0f, MemoryBytes = 512UL, Status = "Not responding",
    };

    foreach (string query in new[] { "", "   ", " EXAM  23 ", "CPU>10 gpu>3 MEM>1MB status:RUN pid:1234", "cpu> mem> pid: status:", "1234", "23" })
    {
        Check(new ProcessFilter(query).Matches(row), $"Expected match for '{query}'");
    }

    foreach (string query in new[] { "cpu>15", "gpu>4", "mem>2048kb", "mem>1gb", "mem>2097152", "pid:123", "example missing", "status:not" })
    {
        Check(!new ProcessFilter(query).Matches(row), $"Unexpected match for '{query}'");
    }

    Check(new ProcessFilter("status:not").Matches(hungRow), "Status filter matches 'Not responding'");
    Check(new ProcessFilter("mem>511").Matches(hungRow), "Raw byte memory filter lower bound");
    Check(!new ProcessFilter("mem>512").Matches(hungRow), "Raw byte memory filter strict inequality");
    Check(new ProcessFilter("cpu>0.4 gpu>-1").Matches(hungRow), "Decimal and negative thresholds");
    Check(new ProcessFilter("pid:abc cpu>xyz mem>bad").Matches(row), "Invalid numeric tokens ignored while typing");
});

RunTest("Locale-independent parsing", () =>
{
    var row = new ProcessRow { Pid = 1234, Name = "Example", CpuPercent = 15, GpuPercent = 4, MemoryBytes = 2UL << 20 };
    CultureInfo original = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        Check(new ProcessFilter("cpu>14.5 gpu>3.5 mem>1.5mb").Matches(row), "Invariant decimals under de-DE");
        Check(!new ProcessFilter("cpu>15.5").Matches(row), "Invariant upper bound under de-DE");
        Check(new ProcessFilter("cpu>NaN gpu>Infinity mem>Infinity").Matches(row), "Ignore non-finite thresholds");
        Check(new ProcessFilter("cpu>-Infinity mem>NaN").Matches(row), "Ignore -Infinity/NaN thresholds");
    }
    finally
    {
        CultureInfo.CurrentCulture = original;
    }
});

RunTest("Filter throughput (10,000 rows)", () =>
{
    var rows = new ProcessRow[10_000];
    for (int i = 0; i < rows.Length; i++)
    {
        rows[i] = new ProcessRow
        {
            Pid = i + 1,
            Name = i % 5 == 0 ? "chrome" : "svchost",
            CpuPercent = (i % 100) * 0.5f,
            GpuPercent = (i % 20) * 0.5f,
            MemoryBytes = (ulong)(i % 512) << 20,
            Status = i % 99 == 0 ? "Not responding" : "Running",
        };
    }

    var filter = new ProcessFilter("chrome cpu>10 mem>100mb status:running");
    // Warm up JIT.
    int count = 0;
    foreach (ProcessRow r in rows)
    {
        if (filter.Matches(r)) count++;
    }

    var sw = Stopwatch.StartNew();
    for (int iter = 0; iter < 5; iter++)
    {
        count = 0;
        foreach (ProcessRow r in rows)
        {
            if (filter.Matches(r)) count++;
        }
    }
    sw.Stop();
    Check(count > 0, $"Expected matching rows, got {count}");
    Check(sw.ElapsedMilliseconds < 250, $"5x10k filter scan too slow: {sw.ElapsedMilliseconds} ms");
});

// ---------------------------------------------------------------------------
// 2. SystemSampler pure helpers
// ---------------------------------------------------------------------------
Section("SystemSampler Helpers");
RunTest("NormalizeProcessName", () =>
{
    Check(SystemSampler.NormalizeProcessName("") == "Unknown", "Empty image name");
    Check(SystemSampler.NormalizeProcessName("explorer.exe") == "explorer", "Strip lowercase .exe");
    Check(SystemSampler.NormalizeProcessName("NOTEPAD.EXE") == "NOTEPAD", "Strip uppercase .EXE");
    Check(SystemSampler.NormalizeProcessName(".exe") == ".exe", "Do not strip lone .exe");
    Check(SystemSampler.NormalizeProcessName("System") == "System", "Preserve name without extension");
    Check(SystemSampler.NormalizeProcessName("my.exe.host.exe") == "my.exe.host", "Strip only trailing .exe");
    Check(SystemSampler.NormalizeProcessName("my.exe.host") == "my.exe.host", "Keep internal .exe");
});

RunTest("ComputeCpuPercent", () =>
{
    Check(SystemSampler.ComputeCpuPercent(10_000_000, 0, 50, 4) == 0f, "Ignore <= 50ms interval");
    Check(SystemSampler.ComputeCpuPercent(10_000_000, 0, 0, 4) == 0f, "Ignore 0ms interval");
    Check(SystemSampler.ComputeCpuPercent(10_000_000, 0, -100, 4) == 0f, "Ignore negative interval");
    Check(SystemSampler.ComputeCpuPercent(100, 200, 1000, 4) == 0f, "Guard negative CPU delta");
    Check(SystemSampler.ComputeCpuPercent(10_000_000, 0, 1000, 0) == 0f, "Guard zero cores");
    float oneFullCoreOfFour = SystemSampler.ComputeCpuPercent(10_000_000, 0, 1000, 4);
    Check(MathF.Abs(oneFullCoreOfFour - 25f) < 0.01f, $"Expected 25%, got {oneFullCoreOfFour}");
    Check(SystemSampler.ComputeCpuPercent(100_000_000, 0, 1000, 1) == 100f, "Clamp CPU% to 100");
});

RunTest("ComputeIoBytesPerSec", () =>
{
    Check(SystemSampler.ComputeIoBytesPerSec(1024, 0, 50) == 0, "Ignore <= 50ms interval");
    Check(SystemSampler.ComputeIoBytesPerSec(100, 200, 1000) == 0, "Guard counter rollback");
    Check(SystemSampler.ComputeIoBytesPerSec(5000, 1000, 2000) == 2000, "Exact rate calculation");
});

RunTest("SplitCommandLine", () =>
{
    Check(SystemSampler.SplitCommandLine("  notepad.exe  ") == ("notepad.exe", ""), "Simple executable");
    Check(SystemSampler.SplitCommandLine("cmd.exe /c echo hi") == ("cmd.exe", "/c echo hi"), "Executable with args");
    Check(SystemSampler.SplitCommandLine("cmd.exe\t/c echo") == ("cmd.exe", "/c echo"), "Executable with tab separator");
    Check(SystemSampler.SplitCommandLine("\"C:\\Program Files\\App\\app.exe\" --flag 1") ==
        ("C:\\Program Files\\App\\app.exe", "--flag 1"), "Quoted executable with args");
    Check(SystemSampler.SplitCommandLine("\"C:\\Program Files\\App\\app.exe\"") ==
        ("C:\\Program Files\\App\\app.exe", ""), "Quoted executable without args");
    Check(SystemSampler.SplitCommandLine("\"unclosed.exe") == ("unclosed.exe", ""), "Unclosed quote handled");
    Check(SystemSampler.SplitCommandLine("   ") == ("", ""), "Blank command line");
});

RunTest("EscapeCsv", () =>
{
    Check(SystemSampler.EscapeCsv(null) == "\"\"", "Null CSV field");
    Check(SystemSampler.EscapeCsv("") == "\"\"", "Empty CSV field");
    Check(SystemSampler.EscapeCsv("plain") == "\"plain\"", "Plain CSV field");
    Check(SystemSampler.EscapeCsv("a\"b,c") == "\"a\"\"b,c\"", "Quoted CSV field with comma");
    Check(SystemSampler.EscapeCsv("=CMD|'/C calc'!A0") == "\"'=CMD|'/C calc'!A0\"", "Leading = neutralized");
    Check(SystemSampler.EscapeCsv("+123") == "\"'+123\"", "Leading + neutralized");
    Check(SystemSampler.EscapeCsv("-123") == "\"'-123\"", "Leading - neutralized");
    Check(SystemSampler.EscapeCsv("@SUM(A1)") == "\"'@SUM(A1)\"", "Leading @ neutralized");
    Check(SystemSampler.EscapeCsv("\tcell") == "\"'\tcell\"", "Leading tab neutralized");
    Check(SystemSampler.EscapeCsv("\rcell") == "\"'\rcell\"", "Leading CR neutralized");
});

// ---------------------------------------------------------------------------
// 3. SystemSampler live Windows smoke & perf regression tests
// ---------------------------------------------------------------------------
Section("SystemSampler Live");
if (OperatingSystem.IsWindows())
{
    RunTest("NtQuerySystemInformation matches current process", () =>
    {
        var buffer = new byte[512 * 1024];
        var entries = new List<SystemSampler.NtProcessEntry>();
        Check(SystemSampler.TryReadSystemProcesses(ref buffer, entries), "TryReadSystemProcesses succeeded");
        Check(entries.Count > 5, $"Expected multiple running processes, got {entries.Count}");

        int myPid = Environment.ProcessId;
        var me = entries.SingleOrDefault(e => e.Pid == myPid);
        Check(me.Pid == myPid, "Current process found in NT snapshot");
        Check(!string.IsNullOrWhiteSpace(me.Name) && !me.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
            $"Normalized name '{me.Name}'");
        Check(me.ThreadCount > 0, $"ThreadCount > 0 (got {me.ThreadCount})");
        Check(me.HandleCount > 0, $"HandleCount > 0 (got {me.HandleCount})");
        Check(me.WorkingSetBytes > 0, $"WorkingSetBytes > 0 (got {me.WorkingSetBytes})");
        Check(me.ParentPid >= 0, $"ParentPid >= 0 (got {me.ParentPid})");

        // Second pass reuses buffer and stays fast.
        var sw = Stopwatch.StartNew();
        Check(SystemSampler.TryReadSystemProcesses(ref buffer, entries), "Second TryReadSystemProcesses succeeded");
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 250, $"NT process query too slow: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  NT snapshot: {entries.Count} processes in {sw.Elapsed.TotalMilliseconds:0.00} ms");
    });

    RunTest("ReadHungWindowPids is fast and non-blocking", () =>
    {
        var hung = new HashSet<int>();
        SystemSampler.ReadHungWindowPids(hung); // warm up
        var sw = Stopwatch.StartNew();
        SystemSampler.ReadHungWindowPids(hung);
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 500, $"ReadHungWindowPids too slow: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  EnumWindows+IsHungAppWindow: {hung.Count} hung in {sw.Elapsed.TotalMilliseconds:0.00} ms");
    });

    RunTest("Sample + ApplyPendingSample end-to-end", () =>
    {
        using var sampler = new SystemSampler();
        // First sample skips PDH init and establishes CPU/IO baselines.
        var sw = Stopwatch.StartNew();
        sampler.Sample();
        sw.Stop();
        sampler.ApplyPendingSample();
        Check(sampler.Processes.Count > 5, $"Expected processes after first sample, got {sampler.Processes.Count}");
        Check(sampler.Telemetry.RamTotal > 0, "RamTotal > 0");
        Check(sampler.Telemetry.CpuCores > 0, "CpuCores > 0");
        Check(sampler.Telemetry.ProcessCount == sampler.Processes.Count, "Telemetry.ProcessCount matches row count");
        Check(sampler.Processes.Any(p => p.Pid == Environment.ProcessId), "Current process present in Processes");

        IReadOnlyDictionary<int, string> map1 = sampler.BuildNameMap();
        IReadOnlyDictionary<int, string> map2 = sampler.BuildNameMap();
        Check(ReferenceEquals(map1, map2), "BuildNameMap returns immutable snapshot without copying");
        Check(map1.ContainsKey(Environment.ProcessId), "Name map contains current PID");

        Check(sw.ElapsedMilliseconds < 500, $"First process sample too slow: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  First SystemSampler.Sample(): {sampler.Processes.Count} procs in {sw.Elapsed.TotalMilliseconds:0.00} ms");

        // Second sample runs with steady-state warm buffer and checks CPU baseline delta path.
        Thread.Sleep(75);
        sw.Restart();
        sampler.Sample();
        sw.Stop();
        sampler.ApplyPendingSample();
        Check(sampler.Processes.Count > 5, "Processes populated after second sample");
        Check(sampler.CpuHistory.Count == 2 && sampler.CpuHistory.Slots == 2, "CpuHistory fills width from sample 2");
        Check(sampler.RamHistory.Count == 2 && sampler.RamHistory.Slots == 2, "RamHistory fills width from sample 2");
        Check(sampler.DiskHistory.Count == 2 && sampler.DiskHistory.Slots == 2, "DiskHistory fills width from sample 2");
        Check(sampler.GpuHistory.Bottom == 0f && sampler.GpuHistory.Top == 100f, "GpuHistory range fixed to 0-100");
        // Map published by second sample is a new snapshot, leaving map1 immutable.
        IReadOnlyDictionary<int, string> map3 = sampler.BuildNameMap();
        Check(!ReferenceEquals(map1, map3), "Second sample publishes new name snapshot");
        Console.WriteLine($"  Second SystemSampler.Sample() (incl. PDH init): {sw.Elapsed.TotalMilliseconds:0.00} ms");
    });
}
else
{
    Console.WriteLine("  (skipped Windows-only live sampler tests)");
}

// ---------------------------------------------------------------------------
// 4. GpuSampler.ParsePid
// ---------------------------------------------------------------------------
Section("GpuSampler");
RunTest("ParsePid", () =>
{
    Check(GpuSampler.ParsePid("pid_12345_luid_0x00000000_0x00012345_phys_0_eng_0_engtype_3D") == 12345, "Standard PDH instance");
    Check(GpuSampler.ParsePid("PID_42_engtype_3D") == 42, "Case-insensitive prefix");
    Check(GpuSampler.ParsePid("pid_777") == 777, "No trailing underscore");
    Check(GpuSampler.ParsePid("pid_0_eng") == 0, "Zero PID");
    Check(GpuSampler.ParsePid("pid_-5_eng") == 0, "Negative PID rejected");
    Check(GpuSampler.ParsePid("pid_abc_eng") == 0, "Non-numeric PID rejected");
    Check(GpuSampler.ParsePid("pid_99999999999999_eng") == 0, "Overflow PID rejected");
    Check(GpuSampler.ParsePid("") == 0, "Empty string rejected");
    Check(GpuSampler.ParsePid("other_123_eng") == 0, "Wrong prefix rejected");
});

// ---------------------------------------------------------------------------
// 5. NetworkService pure helpers & live smoke
// ---------------------------------------------------------------------------
Section("NetworkService");
RunTest("ExtractIp", () =>
{
    Check(NetworkService.ExtractIp("192.168.1.1:443").SequenceEqual("192.168.1.1"), "IPv4:port");
    Check(NetworkService.ExtractIp("[2001:4860:4860::8888]:443").SequenceEqual("2001:4860:4860::8888"), "Bracketed IPv6:port");
    Check(NetworkService.ExtractIp("*:*").SequenceEqual("*"), "Wildcard address");
    Check(NetworkService.ExtractIp("8.8.8.8").SequenceEqual("8.8.8.8"), "Bare IPv4");
    Check(NetworkService.ExtractIp("[").SequenceEqual("["), "Malformed bracket");
});

RunTest("IsPublicIp", () =>
{
    Check(NetworkService.IsPublicIp("8.8.8.8"), "Public IPv4");
    Check(NetworkService.IsPublicIp("1.1.1.1"), "Public IPv4 1.1.1.1");
    Check(NetworkService.IsPublicIp("2001:4860:4860::8888"), "Public IPv6");
    Check(NetworkService.IsPublicIp("::ffff:8.8.8.8"), "IPv4-mapped public IPv6");
    Check(!NetworkService.IsPublicIp("0.0.0.0"), "Unspecified IPv4");
    Check(!NetworkService.IsPublicIp("::"), "Unspecified IPv6");
    Check(!NetworkService.IsPublicIp("127.0.0.1"), "Loopback IPv4");
    Check(!NetworkService.IsPublicIp("::1"), "Loopback IPv6");
    Check(!NetworkService.IsPublicIp("10.0.0.5"), "Private 10/8");
    Check(!NetworkService.IsPublicIp("100.64.0.1"), "CGNAT 100.64/10");
    Check(!NetworkService.IsPublicIp("169.254.1.1"), "Link-local IPv4");
    Check(!NetworkService.IsPublicIp("172.16.5.1"), "Private 172.16/12");
    Check(!NetworkService.IsPublicIp("172.31.255.255"), "Private 172.31 edge");
    Check(NetworkService.IsPublicIp("172.32.0.1"), "Public 172.32 edge");
    Check(!NetworkService.IsPublicIp("192.168.1.10"), "Private 192.168/16");
    Check(!NetworkService.IsPublicIp("224.0.0.1"), "Multicast IPv4");
    Check(!NetworkService.IsPublicIp("fe80::1"), "IPv6 link-local");
    Check(!NetworkService.IsPublicIp("ff02::1"), "IPv6 multicast");
    Check(!NetworkService.IsPublicIp("fc00::1"), "IPv6 ULA fc");
    Check(!NetworkService.IsPublicIp("fd12:3456::1"), "IPv6 ULA fd");
    Check(!NetworkService.IsPublicIp("::ffff:192.168.1.1"), "IPv4-mapped private IPv6");
    Check(!NetworkService.IsPublicIp("*"), "Wildcard rejected");
    Check(!NetworkService.IsPublicIp("not-an-ip"), "Invalid string rejected");
});

RunTest("Formatting & state helpers", () =>
{
    uint ip = BitConverter.ToUInt32(IPAddress.Parse("127.0.0.1").GetAddressBytes(), 0);
    Check(NetworkService.FormatIpv4(ip) == "127.0.0.1", "FormatIpv4 loopback");
    Check(NetworkService.NetworkToHostPort(0xBB01u) == 443, "NetworkToHostPort 443");
    Check(NetworkService.NetworkToHostPort(0x5000u) == 80, "NetworkToHostPort 80");
    Check(NetworkService.TcpStateName(2) == "LISTEN", "TCP state LISTEN");
    Check(NetworkService.TcpStateName(5) == "ESTABLISHED", "TCP state ESTABLISHED");
    Check(NetworkService.TcpStateName(11) == "TIME_WAIT", "TCP state TIME_WAIT");
    Check(NetworkService.TcpStateName(99) == "UNKNOWN", "TCP unknown state");

    var win = new Queue<float>();
    Check(NetworkService.ComputeCeiling(win) == 64f, "Empty ceiling hits 64 KB/s floor");
    win.Enqueue(10f);
    Check(NetworkService.ComputeCeiling(win) == 64f, "Small sample ceiling hits 64 KB/s floor");
    win.Enqueue(1000f);
    Check(MathF.Abs(NetworkService.ComputeCeiling(win) - 1150f) < 0.01f, "Ceiling adds 15% headroom");
});

if (OperatingSystem.IsWindows())
{
    RunTest("Sample + ApplyPendingSample invariants", () =>
    {
        var net = new NetworkService();
        var names = new Dictionary<int, string> { [Environment.ProcessId] = "Iris.Checks" };

        net.Sample(names, resolveHosts: false);
        net.ApplyPendingSample();
        int firstCount = net.Connections.Count;

        // Second poll reuses the single internal IP helper buffer.
        Thread.Sleep(75);
        var sw = Stopwatch.StartNew();
        net.Sample(names, resolveHosts: false);
        sw.Stop();
        net.ApplyPendingSample();

        Check(net.Connections.Count > 0 || firstCount == 0, "Connection enumeration succeeded");
        Check(net.ByProcess.Sum(p => p.TotalConnections) == net.Connections.Count,
            "ByProcess totals equal connection count");

        for (int i = 1; i < net.ByProcess.Count; i++)
        {
            Check(net.ByProcess[i - 1].TotalConnections >= net.ByProcess[i].TotalConnections,
                "ByProcess sorted descending by TotalConnections");
        }

        foreach (NetProcessSummary p in net.ByProcess)
        {
            Check(p.EstablishedCount + p.ListeningCount + p.UdpCount <= p.TotalConnections,
                $"Sub-counts <= TotalConnections for PID {p.Pid}");
        }

        Check(sw.ElapsedMilliseconds < 500, $"NetworkService.Sample too slow: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  NetworkService.Sample(): {net.Connections.Count} conns, {net.ByProcess.Count} procs in {sw.Elapsed.TotalMilliseconds:0.00} ms");
    });
}

// ---------------------------------------------------------------------------
// 6. Startup path extraction
// ---------------------------------------------------------------------------
Section("Startup");
RunTest("ExtractExecutablePath", () =>
{
    Check(IrisApp.ExtractExecutablePath("\"C:\\My App\\app.exe\" --autostart") == "C:\\My App\\app.exe", "Quoted startup path");
    Check(IrisApp.ExtractExecutablePath("\"C:\\My App\\unclosed.exe") == "C:\\My App\\unclosed.exe", "Unclosed quote");
    Check(IrisApp.ExtractExecutablePath("C:\\Program Files\\My.exe.dir\\tool.exe /silent") ==
        "C:\\Program Files\\My.exe.dir\\tool.exe", ".exe inside folder name");
    Check(IrisApp.ExtractExecutablePath("C:\\Tools\\launcher.exe --child other.exe") ==
        "C:\\Tools\\launcher.exe", "First standalone .exe token wins");
    Check(IrisApp.ExtractExecutablePath("  C:\\Tools\\app.exe  ") == "C:\\Tools\\app.exe", "Trim whitespace");
    Check(IrisApp.ExtractExecutablePath("C:\\Tools\\script.cmd arg1") == "C:\\Tools\\script.cmd arg1", "No .exe fallback");
    if (OperatingSystem.IsWindows())
    {
        Check(IrisApp.ExtractExecutablePath("%SystemRoot%\\System32\\cmd.exe /k") ==
            Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? "", "System32\\cmd.exe"),
            "Expands environment variables");
    }
});

// ---------------------------------------------------------------------------
// 7. IrisSettings persistence & clamping (isolated temp file)
// ---------------------------------------------------------------------------
Section("IrisSettings");
RunTest("Round-trip, clamping, sanitization, and culture independence", () =>
{
    var dir = Directory.CreateTempSubdirectory("iris-settings-");
    string ini = Path.Combine(dir.FullName, "settings.ini");
    CultureInfo original = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");

        // Missing file falls back to defaults.
        IrisSettings def = IrisSettings.LoadFrom(ini);
        Check(def.Width == IrisSettings.DefaultWidth && def.Height == IrisSettings.DefaultHeight, "Default geometry");
        Check(def.IsDark && def.AccentIndex == 1 && def.ActiveTab == 0 && def.RefreshIntervalIndex == 2, "Default theme/accent/tab/interval");

        // Out-of-range values are clamped and pinned entries sanitized.
        var dirty = new IrisSettings
        {
            Width = 99999,
            Height = 10,
            X = -1920,
            Y = -100,
            Maximized = true,
            AccentIndex = 99,
            IsDark = false,
            ActiveTab = 99,
            SortColumn = -5,
            SortDescending = false,
            RefreshIntervalIndex = 50,
            TreeView = true,
            TableSparklines = false,
            GroupByIndex = 9,
            ProcessFilter = "chrome\ncpu>5",
            NetIntervalIndex = -2,
            NetResolveHosts = true,
            ScanPath = "C:\\Data\r\nNext",
            ScanIncludeHidden = false,
        };
        dirty.PinnedProcesses.Add("explorer");
        dirty.PinnedProcesses.Add("bad|name\nline");
        dirty.PinnedProcesses.Add("EXPLORER"); // case-insensitive dup

        dirty.SaveTo(ini);
        Check(!File.Exists(ini + ".tmp"), "Atomic save removes .tmp file");

        IrisSettings loaded = IrisSettings.LoadFrom(ini);
        Check(loaded.Width == IrisSettings.MaxRestoredWidth, "Width clamped to max");
        Check(loaded.Height == IrisSettings.MinHeight, "Height clamped to min");
        Check(loaded.X == -1920 && loaded.Y == -100, "Multi-monitor negative coordinates preserved");
        Check(loaded.Maximized && !loaded.IsDark, "Bool flags round-trip");
        Check(loaded.AccentIndex == IrisTheme.AccentSwatches.Length - 1, "AccentIndex clamped");
        Check(loaded.ActiveTab == 3, "ActiveTab clamped");
        Check(loaded.SortColumn == 0 && !loaded.SortDescending, "Sort clamped and round-tripped");
        Check(loaded.RefreshIntervalIndex == 3, "RefreshIntervalIndex clamped");
        Check(loaded.TreeView && loaded.TableSparklines == false, "Tree and sparklines preserved");
        Check(loaded.GroupByIndex == 1, "GroupByIndex clamped");
        Check(!loaded.ProcessFilter.Contains('\n') && !loaded.ProcessFilter.Contains('\r'), "ProcessFilter newlines stripped");
        Check(loaded.NetIntervalIndex == 0 && loaded.NetResolveHosts, "Network settings clamped/preserved");
        Check(!loaded.ScanPath.Contains('\n') && !loaded.ScanPath.Contains('\r') && !loaded.ScanIncludeHidden, "Scan settings sanitized");
        Check(loaded.PinnedProcesses.Count == 2 && loaded.PinnedProcesses.Contains("explorer"), "Pinned deduplicated and sanitized");
        Check(loaded.PinnedProcesses.All(p => !p.Contains('|') && !p.Contains('\n')), "Pinned pipe/newline sanitized");

        // Malformed lines are skipped safely.
        File.WriteAllText(ini, "garbage\n=noKey\nwidth=notanint\nx=99999\ntab=2\n");
        IrisSettings partial = IrisSettings.LoadFrom(ini);
        Check(partial.Width == IrisSettings.DefaultWidth, "Invalid int falls back to default");
        Check(partial.X == null, "Out-of-range coordinate ignored");
        Check(partial.ActiveTab == 2, "Valid entry still parsed after bad lines");
    }
    finally
    {
        CultureInfo.CurrentCulture = original;
        dir.Delete(recursive: true);
    }
});

// ---------------------------------------------------------------------------
// 8. StorageService treemap invariants & directory scan
// ---------------------------------------------------------------------------
Section("StorageService");
RunTest("Treemap edge cases, invariants, and perf", () =>
{
    var emptyNode = new DiskNode { Name = "empty", FullPath = "empty", IsDirectory = true };
    Check(StorageService.ComputeTreemap(emptyNode, 400, 300).Count == 0, "Empty treemap");
    emptyNode.Children.Add(new DiskNode { Name = "zero", FullPath = "zero", SizeBytes = 0 });
    Check(StorageService.ComputeTreemap(emptyNode, 400, 300).Count == 0, "Zero-byte treemap");
    Check(StorageService.ComputeTreemap(emptyNode, 10, 10).Count == 0, "Too-small canvas returns empty");

    var single = new DiskNode { Name = "root", FullPath = "root", IsDirectory = true, SizeBytes = 500 };
    single.Children.Add(new DiskNode { Name = "only", FullPath = "only", SizeBytes = 500 });
    var oneTile = StorageService.ComputeTreemap(single, 400, 300);
    Check(oneTile.Count == 1 && oneTile[0].X == 0 && oneTile[0].Y == 0 &&
        MathF.Abs(oneTile[0].Width - 400f) < 0.01f && MathF.Abs(oneTile[0].Height - 300f) < 0.01f,
        "Single child fills canvas");

    var big = new DiskNode { Name = "big", FullPath = "big", IsDirectory = true };
    ulong sum = 0;
    for (int i = 120; i >= 1; i--)
    {
        ulong sz = (ulong)(i * 1000);
        big.Children.Add(new DiskNode { Name = $"d{i}", FullPath = $"d{i}", SizeBytes = sz });
        sum += sz;
    }
    big.SizeBytes = sum;

    const float w = 800f;
    const float h = 500f;
    var sw = Stopwatch.StartNew();
    List<TreemapTile> tiles = StorageService.ComputeTreemap(big, w, h, maxTiles: 28);
    sw.Stop();

    Check(tiles.Count == 28, $"Expected maxTiles=28, got {tiles.Count}");
    double areaSum = 0;
    foreach (TreemapTile t in tiles)
    {
        Check(t.Width > 0 && t.Height > 0, $"Positive tile size for {t.Node.Name}");
        Check(t.X >= -0.01f && t.Y >= -0.01f && t.X + t.Width <= w + 0.01f && t.Y + t.Height <= h + 0.01f,
            $"Tile {t.Node.Name} within bounds");
        areaSum += t.Width * t.Height;
    }
    Check(Math.Abs(areaSum - (w * h)) < 1.0, $"Total area {areaSum:0.0} matches canvas {w * h:0.0}");
    Check(sw.ElapsedMilliseconds < 50, $"ComputeTreemap too slow: {sw.ElapsedMilliseconds} ms");
});

await RunTestAsync("ScanDirectoryAsync totals, depth, hidden, cancel, missing, benchmark", async () =>
{
    var root = Directory.CreateTempSubdirectory("iris-checks-");
    try
    {
        for (int i = 1; i <= 150; i++)
        {
            File.WriteAllBytes(Path.Combine(root.FullName, $"{i}.bin"), new byte[i]);
        }

        for (int i = 0; i < 32; i++)
        {
            var branch = root.CreateSubdirectory($"branch-{i}");
            for (int j = 0; j < 8; j++)
            {
                var leaf = branch.CreateSubdirectory($"leaf-{j}");
                File.WriteAllBytes(Path.Combine(leaf.FullName, "file"), new byte[i % 2]);
            }
        }

        string hiddenPath = Path.Combine(root.FullName, ".hidden-test");
        File.WriteAllBytes(hiddenPath, new byte[77]);
        File.SetAttributes(hiddenPath, File.GetAttributes(hiddenPath) | FileAttributes.Hidden);

        (long Files, long Bytes) progress = default;
        long prevFiles = -1;
        bool monotonic = true;
        Task<DiskNode> Scan(int depth, bool includeHidden = true, CancellationToken token = default) =>
            StorageService.ScanDirectoryAsync(root.FullName, depth, includeHidden,
                (files, bytes) =>
                {
                    if (files < prevFiles) monotonic = false;
                    prevFiles = files;
                    progress = (files, bytes);
                }, token).WaitAsync(TimeSpan.FromSeconds(15));

        var shallow = await Scan(0, includeHidden: false);
        Check(shallow.FileCount == 150 && shallow.SizeBytes == 11325, "Depth cutoff excluding hidden");
        Check(shallow.Children.Count == 120 && shallow.Children[0].SizeBytes == 150 &&
            shallow.Children[^1].SizeBytes == 31, "Largest entries in descending order");

        prevFiles = -1;
        var shallowHidden = await Scan(0, includeHidden: true);
        Check(shallowHidden.FileCount == 151 && shallowHidden.SizeBytes == 11402, "Depth cutoff including hidden");

        prevFiles = -1;
        var full = await Scan(5, includeHidden: true);
        Check(full.FileCount == 407 && full.SizeBytes == 11530, "Nested totals including empty and hidden files");
        Check(progress == (407, 11530), "Final progress matches totals");
        Check(monotonic, "Progress file count is monotonic");
        Check(full.Children.All(child => child.Parent == full), "Parent links");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool cancelled = false;
        try
        {
            await Scan(5, true, cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            cancelled = true;
        }
        Check(cancelled, "Cancellation propagated");

        string missing = Path.Combine(root.FullName, "missing");
        bool missingScanThrew = false;
        try
        {
            await StorageService.ScanDirectoryAsync(missing, 5, true, (_, _) => { }, default);
        }
        catch (DirectoryNotFoundException)
        {
            missingScanThrew = true;
        }
        Check(missingScanThrew, "Missing scan root throws DirectoryNotFoundException");

        bool missingBenchThrew = false;
        try
        {
            await StorageService.RunBenchmarkAsync(missing, 32, (_, _) => { }, default);
        }
        catch (DirectoryNotFoundException)
        {
            missingBenchThrew = true;
        }
        Check(missingBenchThrew, "Missing benchmark target throws DirectoryNotFoundException");
    }
    finally
    {
        root.Delete(recursive: true);
    }
});

totalWatch.Stop();
Console.WriteLine($"\nResults: {passed} passed, {failed} failed ({totalWatch.ElapsedMilliseconds} ms)");
if (failed > 0)
{
    Environment.Exit(1);
}
