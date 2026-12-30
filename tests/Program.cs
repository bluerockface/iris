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
        Check(def.IsDark && def.AccentIndex == 0 && def.ActiveTab == 0 && def.RefreshIntervalIndex == 2, "Default theme/accent/tab/interval");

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
        Check(loaded.ActiveTab == 4, "ActiveTab clamped");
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

// ---------------------------------------------------------------------------
// 9. HardwareService parsers, formatters & live smoke test
// ---------------------------------------------------------------------------
Section("HardwareService");
RunTest("CPU signature & brand helpers", () =>
{
    // Intel Core family 6, model 0xB7 (183), stepping 1 -> EAX = 0x000B0671
    var intel = HardwareService.DecodeCpuSignature(0x000B0671);
    Check(intel.Family == 6 && intel.Model == 0xB7 && intel.Stepping == 1, $"Intel F/M/S mismatch: {intel}");

    // AMD Zen 4 family 0x19 (base 0xF + ext 0xA), model 0x61 (base 1 + ext 6<<4), stepping 2 -> EAX = 0x00A60F12
    var amd = HardwareService.DecodeCpuSignature(0x00A60F12);
    Check(amd.Family == 0x19 && amd.Model == 0x61 && amd.Stepping == 2, $"AMD Zen 4 F/M/S mismatch: {amd}");

    // Basic family 5 (no extended model/family merge) -> EAX = 0x00000543
    var p5 = HardwareService.DecodeCpuSignature(0x00000543);
    Check(p5.Family == 5 && p5.Model == 4 && p5.Stepping == 3, $"Basic family 5 F/M/S mismatch: {p5}");

    Check(HardwareService.NormalizeCpuBrand("  Intel(R)   Core(TM)\t i9-14900K\0junk") == "Intel(R) Core(TM) i9-14900K",
        "NormalizeCpuBrand collapses whitespace and stops at NUL");
    Check(HardwareService.NormalizeCpuBrand("   ") == "", "Blank CPU brand normalized to empty");

    Check(HardwareService.ResolvePciVendor(0x10DE) == "NVIDIA", "NVIDIA vendor");
    Check(HardwareService.ResolvePciVendor(0x1002) == "AMD", "AMD vendor");
    Check(HardwareService.ResolvePciVendor(0x8086) == "Intel", "Intel vendor");
    Check(HardwareService.ResolvePciVendor(0x1414) == "Microsoft", "Microsoft vendor");
    Check(HardwareService.ResolvePciVendor(0x5143) == "Qualcomm", "Qualcomm PCI vendor");
    Check(HardwareService.ResolvePciVendor(0x4D4F4351) == "Qualcomm", "Qualcomm ACPI QCOM vendor");
    Check(HardwareService.ResolvePciVendor(0x80EE) == "VirtualBox", "VirtualBox vendor");
    Check(HardwareService.ResolvePciVendor(0x1A03) == "ASPEED", "ASPEED server vendor");
    Check(HardwareService.ResolvePciVendor(0x102B) == "Matrox", "Matrox vendor");
    Check(HardwareService.ResolvePciVendor(0x15AD) == "VMware", "VMware vendor");
    Check(HardwareService.ResolvePciVendor(0x1234) == "QEMU", "QEMU vendor");
    Check(HardwareService.ResolvePciVendor(0xABCD) == "0xABCD", "Unknown PCI vendor hex");

    Check(HardwareService.FormatCacheSize(32 * 1024) == "32 KB", "32 KB cache");
    Check(HardwareService.FormatCacheSize(1536 * 1024) == "1.5 MB", "1.5 MB cache");
    Check(HardwareService.FormatCacheSize(32 * 1024 * 1024) == "32 MB", "32 MB cache");
    Check(HardwareService.FormatRamSize(0) == "—", "Zero RAM formats to dash");
    Check(HardwareService.FormatRamSize(32UL * 1024 * 1024 * 1024) == "32 GB", "32 GB RAM");
    Check(HardwareService.FormatUptime(90061) == "1d 1h 1m", "Uptime days/hours/minutes");
    Check(HardwareService.FormatUptime(3725) == "1h 2m", "Uptime hours/minutes");
    Check(HardwareService.FormatUptime(125) == "2m 5s", "Uptime minutes/seconds");
    Check(HardwareService.FormatUptime(ulong.MaxValue).EndsWith("m", StringComparison.Ordinal), "Extreme uptime clamped without OverflowException");

    CultureInfo prevCulture = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        Check(HardwareService.FormatCacheSize(1536 * 1024) == "1.5 MB", "Invariant cache size under de-DE");
        Check(HardwareService.FormatRamSize(15_600UL * 1024 * 1024) == "15.2 GB", "Invariant RAM size under de-DE");
        Check(HardwareService.FormatFrequency(2976) == "2.98 GHz (2976 MHz)", "Invariant frequency under de-DE");
    }
    finally
    {
        CultureInfo.CurrentCulture = prevCulture;
    }

    Check(HardwareService.CleanSmbiosString("???") == "", "Punctuation-only OEM string stripped");
    Check(HardwareService.CleanSmbiosString("Not Present") == "", "Not Present stripped");
    Check(HardwareService.CleanSmbiosString("Empty") == "", "Empty stripped");
    Check(HardwareService.CleanSmbiosString("ThinkPad X1") == "ThinkPad X1", "Real model preserved");
    Check(HardwareService.DecodeMemoryType(0x0F) == "SDRAM", "Legacy SDRAM decoded");
    Check(HardwareService.DecodeMemoryType(0x10) == "RDRAM", "Legacy RDRAM decoded");
    Check(HardwareService.DecodeMemoryType(0x19) == "FB-DIMM DDR2", "Legacy FB-DIMM DDR2 decoded");
});

RunTest("Legacy SMBIOS 2.x quirks and bogus sentinel handling", () =>
{
    static void AppendLegacyStruct(List<byte> buf, byte type, byte[] formatted, params string[] strings)
    {
        byte[] full = new byte[formatted.Length];
        Array.Copy(formatted, full, formatted.Length);
        full[0] = type;
        full[1] = (byte)full.Length;
        buf.AddRange(full);
        if (strings.Length == 0) { buf.Add(0); buf.Add(0); return; }
        foreach (string s in strings) { buf.AddRange(System.Text.Encoding.ASCII.GetBytes(s)); buf.Add(0); }
        buf.Add(0);
    }

    var table = new List<byte>();

    // Old SMBIOS 2.1 BIOS (short struct, missing Release Date at 0x08)
    var t0 = new byte[0x06];
    t0[0x04] = 1;
    t0[0x05] = 2;
    AppendLegacyStruct(table, 0, t0, "Award BIOS", "v4.51PG");

    // Quirky Type 4 with Status=0x00, bogus speed 0xFFFF, and CoreCount=0xFF without SMBIOS 3.0 extended fields
    var t4 = new byte[0x26];
    t4[0x04] = 1;
    t4[0x10] = 2;
    t4[0x14] = 0xFF; t4[0x15] = 0xFF; // bogus max speed
    t4[0x16] = 0x20; t4[0x17] = 0x03; // 800 MHz current speed
    t4[0x18] = 0x00; // VM/old BIOS forgot populated bit
    t4[0x23] = 0xFF; // sentinel without extended field -> must become 0, NOT 255
    t4[0x25] = 0xFF;
    AppendLegacyStruct(table, 4, t4, "Socket 370", "Legacy CPU");

    // Type 16 with bogus slot count 0xFFFF
    var t16 = new byte[0x0F];
    t16[0x05] = 0x03;
    t16[0x0D] = 0xFF; t16[0x0E] = 0xFF;
    AppendLegacyStruct(table, 16, t16);

    // Type 17: short 0x15 struct with KB-unit bit 15 set (512 KB) and SDRAM
    var t17Kb = new byte[0x15];
    t17Kb[0x0C] = 0x00; t17Kb[0x0D] = 0x82; // 0x8200 -> 512 KB
    t17Kb[0x0E] = 0x09; // DIMM
    t17Kb[0x10] = 1;
    t17Kb[0x12] = 0x0F; // SDRAM
    AppendLegacyStruct(table, 17, t17Kb, "A0");

    // Type 17: unknown size 0xFFFF -> skipped
    var t17Unk = new byte[0x15];
    t17Unk[0x0C] = 0xFF; t17Unk[0x0D] = 0xFF;
    AppendLegacyStruct(table, 17, t17Unk);

    // Type 17: extended sentinel 0x7FFF in short struct (< 0x20) -> skipped safely
    var t17BadExt = new byte[0x15];
    t17BadExt[0x0C] = 0xFF; t17BadExt[0x0D] = 0x7F;
    AppendLegacyStruct(table, 17, t17BadExt);

    var raw = new byte[8 + table.Count];
    raw[1] = 2; raw[2] = 1;
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), (uint)table.Count);
    table.CopyTo(raw, 8);

    var parsed = HardwareService.ParseSmbios(raw);
    Check(parsed.Bios.Vendor == "Award BIOS" && parsed.Bios.Version == "v4.51PG" && parsed.Bios.ReleaseDate == "",
        "Short SMBIOS 2.1 Type 0 handled cleanly");
    Check(parsed.Processor.Version == "Legacy CPU" && parsed.Processor.Socket == "Socket 370",
        "Fallback CPU promoted when old BIOS/VM forgets populated bit");
    Check(parsed.Processor.MaxSpeedMhz == 0 && parsed.Processor.CurrentSpeedMhz == 800,
        "Bogus 0xFFFF speed filtered while valid speed preserved");
    Check(parsed.Processor.CoreCount == 0 && parsed.Processor.ThreadCount == 0,
        "CoreCount/ThreadCount 0xFF without extended fields becomes 0 (not 255)");
    Check(parsed.TotalMemorySlots == 0, "Bogus 0xFFFF slot count ignored");
    Check(parsed.MemoryModules.Count == 1 && parsed.MemoryModules[0].CapacityBytes == 512UL * 1024 && parsed.MemoryModules[0].MemoryType == "SDRAM",
        "KB-unit legacy SDRAM DIMM parsed while 0xFFFF and truncated 0x7FFF skipped");
});

RunTest("SMBIOS parsing, extended fields, privacy & bounds hardening", () =>
{
    static void AppendStruct(List<byte> buf, byte type, byte[] formatted, params string[] strings)
    {
        byte[] full = new byte[formatted.Length];
        Array.Copy(formatted, full, formatted.Length);
        full[0] = type;
        full[1] = (byte)full.Length;
        buf.AddRange(full);
        if (strings.Length == 0)
        {
            buf.Add(0);
            buf.Add(0);
            return;
        }

        foreach (string s in strings)
        {
            buf.AddRange(System.Text.Encoding.ASCII.GetBytes(s));
            buf.Add(0);
        }

        buf.Add(0);
    }

    var table = new List<byte>();

    // Type 0: BIOS
    var t0 = new byte[0x12];
    t0[0x04] = 1; // Vendor
    t0[0x05] = 2; // Version
    t0[0x08] = 3; // Release Date
    AppendStruct(table, 0, t0, "American Megatrends", "F12", "04/15/2026");

    // Type 1: System (with OEM placeholder SKU and fake serial/UUID that must never leak)
    var t1 = new byte[0x1B];
    t1[0x04] = 1;
    t1[0x05] = 2;
    t1[0x07] = 3; // serial (ignored)
    t1[0x19] = 4; // SKU placeholder
    t1[0x1A] = 5; // Family
    AppendStruct(table, 1, t1, "Contoso", "Workstation X", "TOP-SECRET-SERIAL", "To Be Filled By O.E.M.", "Pro");

    // Type 2: Baseboard
    var t2 = new byte[0x08];
    t2[0x04] = 1;
    t2[0x05] = 2;
    t2[0x06] = 3;
    t2[0x07] = 4; // serial (ignored)
    AppendStruct(table, 2, t2, "ASUS", "ROG Z790", "Rev 1.xx", "BOARD-SECRET-SERIAL");

    // Type 4: Unpopulated CPU socket (must be skipped)
    var t4Empty = new byte[0x26];
    t4Empty[0x04] = 1;
    t4Empty[0x18] = 0x00; // bit 6 == 0
    AppendStruct(table, 4, t4Empty, "EMPTY-SOCKET");

    // Type 4: Populated CPU with extended core/thread counts
    var t4 = new byte[0x30];
    t4[0x04] = 1;
    t4[0x07] = 2;
    t4[0x10] = 3;
    t4[0x12] = 100; // ext clock
    t4[0x14] = 0x74; t4[0x15] = 0x0E; // 3700 MHz max
    t4[0x16] = 0x80; t4[0x17] = 0x0C; // 3200 MHz current
    t4[0x18] = 0x41; // populated & enabled
    t4[0x23] = 0xFF; // use extended
    t4[0x25] = 0xFF; // use extended
    t4[0x2A] = 16;   // 16 cores
    t4[0x2E] = 32;   // 32 threads
    AppendStruct(table, 4, t4, "AM5", "AMD", "Ryzen 9 Test");

    // Type 16: Physical memory array (Use=3, 4 slots, 128 GB extended max)
    var t16 = new byte[0x17];
    t16[0x05] = 0x03; // System memory
    t16[0x07] = 0x00; t16[0x08] = 0x00; t16[0x09] = 0x00; t16[0x0A] = 0x80; // 0x80000000 -> extended
    t16[0x0D] = 4; // 4 slots
    System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(t16.AsSpan(0x0F, 8), 128UL << 30);
    AppendStruct(table, 16, t16);

    // Type 17: Empty slot (must be skipped)
    var t17Empty = new byte[0x22];
    t17Empty[0x0C] = 0; t17Empty[0x0D] = 0;
    AppendStruct(table, 17, t17Empty);

    // Type 17: 32 GB DDR5 DIMM (extended size 0x7FFF -> 32768 MB)
    var t17 = new byte[0x5C];
    t17[0x0C] = 0xFF; t17[0x0D] = 0x7F; // 0x7FFF -> extended size at 0x1C
    t17[0x0E] = 0x09; // DIMM
    t17[0x10] = 1; // Slot
    t17[0x11] = 2; // Bank
    t17[0x12] = 0x22; // DDR5
    t17[0x15] = 0xFF; t17[0x16] = 0xFF; // extended rated speed
    t17[0x17] = 3; // Mfg
    t17[0x18] = 4; // Serial (ignored)
    t17[0x1A] = 5; // Part
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(t17.AsSpan(0x1C, 4), 32768);
    t17[0x20] = 0xFF; t17[0x21] = 0xFF; // extended configured speed
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(t17.AsSpan(0x54, 4), 6000);
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(t17.AsSpan(0x58, 4), 5600);
    AppendStruct(table, 17, t17, "DIMM_A2", "BANK 0", "G.Skill", "DIMM-SECRET-SERIAL", "F5-6000J3038F32G");

    // Type 127: End of table
    AppendStruct(table, 127, new byte[4]);

    var raw = new byte[8 + table.Count];
    raw[1] = 3; // Major
    raw[2] = 4; // Minor
    System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(4, 4), (uint)table.Count);
    table.CopyTo(raw, 8);

    var parsed = HardwareService.ParseSmbios(raw);
    Check(parsed.Bios.Vendor == "American Megatrends" && parsed.Bios.Version == "F12" && parsed.Bios.ReleaseDate == "04/15/2026",
        "Type 0 BIOS parsed");
    Check(parsed.System.Manufacturer == "Contoso" && parsed.System.Product == "Workstation X" && parsed.System.Sku == "" && parsed.System.Family == "Pro",
        "Type 1 System parsed & OEM placeholder cleaned");
    Check(parsed.Board.Manufacturer == "ASUS" && parsed.Board.Product == "ROG Z790" && parsed.Board.Version == "Rev 1.xx",
        "Type 2 Baseboard parsed");
    Check(parsed.Processor.Socket == "AM5" && parsed.Processor.CoreCount == 16 && parsed.Processor.ThreadCount == 32 &&
          parsed.Processor.MaxSpeedMhz == 3700 && parsed.Processor.CurrentSpeedMhz == 3200,
        "Type 4 Processor parsed (skipped unpopulated socket, read extended counts)");
    Check(parsed.TotalMemorySlots == 4 && parsed.MaxMemoryCapacityBytes == (128UL << 30),
        "Type 16 Memory Array parsed with extended max capacity");
    Check(parsed.MemoryModules.Count == 1, $"Expected 1 populated DIMM, got {parsed.MemoryModules.Count}");
    var dimm = parsed.MemoryModules[0];
    Check(dimm.Slot == "DIMM_A2" && dimm.CapacityBytes == (32UL << 30) && dimm.MemoryType == "DDR5" &&
          dimm.RatedSpeedMts == 6000 && dimm.ConfiguredSpeedMts == 5600 && dimm.FormFactor == "DIMM" &&
          dimm.Manufacturer == "G.Skill" && dimm.PartNumber == "F5-6000J3038F32G",
        "Type 17 DDR5 DIMM parsed with extended size & speeds");

    // FormatSummary includes core sections and never includes skipped serial numbers.
    var snap = new HardwareSnapshot(
        new CpuHardwareInfo("Ryzen 9 Test", "AuthenticAMD", "X64", parsed.Processor.Socket, 25, 97, 2, 1, 16, 32, null, null, 3200, 3700, 3200, 100,
            [new HardwareCacheEntry("L1 Data", 1, 2, 32768, 16, 524288, 64, 8)], ["AVX2", "AES"]),
        new MemoryHardwareInfo(32UL << 30, 31UL << 30, parsed.MaxMemoryCapacityBytes, parsed.TotalMemorySlots, 1, parsed.MemoryModules),
        [new GpuHardwareInfo("RTX Test", "NVIDIA", 0x10DE, 0x2684, 0, 0xA1, 24UL << 30, 0, 16UL << 30, false, "32.0.15.6000")],
        new BoardHardwareInfo(parsed.Board.Manufacturer, parsed.Board.Product, parsed.Board.Version),
        new BiosHardwareInfo(parsed.Bios.Vendor, parsed.Bios.Version, parsed.Bios.ReleaseDate, "UEFI"),
        new SystemHardwareInfo(parsed.System.Manufacturer, parsed.System.Product, parsed.System.Family, parsed.System.Sku, "Windows 11", "HOST", "X64", 3600),
        DateTimeOffset.Now,
        true);
    string summary = HardwareService.FormatSummary(snap);
    Check(summary.Contains("Ryzen 9 Test") && summary.Contains("F5-6000J3038F32G") && summary.Contains("RTX Test"),
        "FormatSummary includes key hardware details");
    Check(!summary.Contains("SECRET-SERIAL"), "FormatSummary omits serial numbers");

    // Malformed / truncated / empty SMBIOS inputs never throw.
    Check(HardwareService.ParseSmbios([]).MemoryModules.Count == 0, "Empty SMBIOS buffer");
    Check(HardwareService.ParseSmbios([0, 3, 2, 0, 99, 0, 0, 0, 17, 10]).MemoryModules.Count == 0, "Truncated SMBIOS struct");
    Check(HardwareService.ParseSmbios([0, 3, 2, 0, 4, 0, 0, 0, 0, 1, 0, 0]).MemoryModules.Count == 0, "Invalid structLen < 4");
    Check(HardwareService.ParseSmbios([0, 3, 2, 0, 6, 0, 0, 0, 0, 4, 0, 0, 65, 66]).Bios.Vendor == "", "Missing double-null terminator");
    Check(HardwareService.GetSmbiosString(ReadOnlySpan<byte>.Empty, 1) == "", "Empty string section lookup");
    Check(HardwareService.GetSmbiosString("A\0B\0"u8, 0) == "", "String index 0 returns empty");
    Check(HardwareService.GetSmbiosString("A\0B\0"u8, 2) == "B", "String index 2");
    Check(HardwareService.GetSmbiosString("\0B\0"u8, 1) == "" && HardwareService.GetSmbiosString("\0B\0"u8, 2) == "B", "Empty first SMBIOS string");
    Check(HardwareService.GetSmbiosString("A\0B\0"u8, 9) == "", "Out-of-range string index");
});

if (OperatingSystem.IsWindows())
{
    RunTest("HardwareService.Read live smoke & perf", () =>
    {
        var sw = Stopwatch.StartNew();
        HardwareSnapshot hw = HardwareService.Read();
        sw.Stop();

        Check(!string.IsNullOrWhiteSpace(hw.Cpu.Brand), $"CPU brand populated: '{hw.Cpu.Brand}'");
        Check(hw.Cpu.PhysicalCores > 0 && hw.Cpu.LogicalProcessors > 0, "CPU core/thread counts > 0");
        Check(hw.Memory.UsableBytes > 0 && hw.Memory.InstalledBytes > 0, "Memory bytes > 0");
        Check(!string.IsNullOrWhiteSpace(hw.System.OsDescription), "OS description populated");
        Check(sw.ElapsedMilliseconds < 2000, $"HardwareService.Read too slow: {sw.ElapsedMilliseconds} ms");
        Console.WriteLine($"  HardwareService.Read(): '{hw.Cpu.Brand}' ({HardwareService.FormatCoreSummary(hw.Cpu)}), {HardwareService.FormatRamSize(hw.Memory.InstalledBytes)}, {hw.Gpus.Count} GPU(s) in {sw.Elapsed.TotalMilliseconds:0.00} ms");
    });
}

// ---------------------------------------------------------------------------
// 10. ThermalService helpers & live smoke test
// ---------------------------------------------------------------------------
Section("ThermalService");
RunTest("Temperature normalization & bounds", () =>
{
    Check(ThermalService.IsValidTempC(55), "55C is valid");
    Check(ThermalService.IsValidGpuTempC(55), "55C is valid GPU temp");
    Check(!ThermalService.IsValidGpuTempC(0), "0C rejected for GPU driver sensors");
    Check(!ThermalService.IsValidTempC(double.NaN), "NaN rejected");
    Check(!ThermalService.IsValidTempC(double.PositiveInfinity), "Infinity rejected");
    Check(!ThermalService.IsValidTempC(200), "200C rejected");
    Check(!ThermalService.IsValidTempC(-50), "-50C rejected");

    float? kelvin = ThermalService.NormalizeThermalZoneTemp(318.15);
    Check(kelvin.HasValue && MathF.Abs(kelvin.Value - 45f) < 0.1f, $"Kelvin 318.15 -> 45C, got {kelvin}");
    float? celsius = ThermalService.NormalizeThermalZoneTemp(52);
    Check(celsius.HasValue && MathF.Abs(celsius.Value - 52f) < 0.1f, $"Celsius 52 -> 52C, got {celsius}");
    Check(ThermalService.NormalizeThermalZoneTemp(0) == null, "Zero thermal zone rejected");

    (float lo1, float hi1) = ThermalService.ComputeChartBounds(54, 58);
    Check(lo1 <= 54 && hi1 >= 58 && hi1 - lo1 >= 25, $"Bounds wrap 54..58 nicely: {lo1}..{hi1}");
    (float lo2, float hi2) = ThermalService.ComputeChartBounds(40, 92);
    Check(lo2 <= 40 && hi2 >= 92 && hi2 <= 115, $"Bounds expand for peak 92: {lo2}..{hi2}");

    Check(IrisApp.ShortenBoardName("Micro-Star International Co., Ltd.", "MAG B550 TOMAHAWK (MS-7C91)") == "MAG B550 TOMAHAWK (MS-7C91)",
        "ShortenBoardName trims verbose MSI prefix");
    Check(IrisApp.ShortenBoardName("ASUSTeK COMPUTER INC.", "PRIME B650-PLUS") == "ASUS PRIME B650-PLUS",
        "ShortenBoardName shortens ASUS manufacturer");
    Check(IrisApp.ShortenBoardName("Vendor", "") == "Vendor", "ShortenBoardName falls back to manufacturer");

    // Intel IGCL ABI struct sizes & telemetry decoding
    var igclSizes = ThermalService.GetIgclStructSizes();
    Check(igclSizes.InitArgs == 36, $"CtlInitArgs size expected 36, got {igclSizes.InitArgs}");
    Check(igclSizes.AdapterProps == 320, $"CtlDeviceAdapterProperties size expected 320, got {igclSizes.AdapterProps}");
    Check(igclSizes.TempProps == 24, $"CtlTempProperties size expected 24, got {igclSizes.TempProps}");
    Check(igclSizes.TelemetryItem == 24, $"CtlOcTelemetryItem size expected 24, got {igclSizes.TelemetryItem}");
    Check(igclSizes.PsuInfo == 56, $"CtlPsuInfo size expected 56, got {igclSizes.PsuInfo}");
    Check(igclSizes.PowerTelemetry == 1024, $"CtlPowerTelemetry size expected 1024, got {igclSizes.PowerTelemetry}");

    ulong doubleBits = (ulong)BitConverter.DoubleToInt64Bits(63.5);
    Check(ThermalService.ReadIgclTelemetryValue(9, doubleBits) is 63.5, "IGCL double decode");
    Check(ThermalService.ReadIgclTelemetryValue(5, 42) is 42.0, "IGCL uint32 decode");
    Check(ThermalService.ReadIgclTelemetryValue(0x4800FFFF, 0) == null, "IGCL unknown data type returns null");

    float? watts = ThermalService.ComputeEnergyPowerWatts(100.0, 10.0, 190.0, 12.0);
    Check(watts.HasValue && MathF.Abs(watts.Value - 45f) < 0.01f, $"Energy delta -> 45W, got {watts}");
    Check(ThermalService.ComputeEnergyPowerWatts(100.0, 10.0, 90.0, 12.0) == null, "Negative energy delta rejected");
    Check(ThermalService.ComputeEnergyPowerWatts(100.0, 10.0, 101.0, 10.01) == null, "Too-short time delta rejected");
});

if (OperatingSystem.IsWindows())
{
    RunTest("ThermalService.Read live smoke & dispose", () =>
    {
        using var thermal = new ThermalService();
        var sw = Stopwatch.StartNew();
        IReadOnlyList<ThermalReading> readings = thermal.Read();
        sw.Stop();
        Check(sw.ElapsedMilliseconds < 2000, $"ThermalService.Read too slow: {sw.ElapsedMilliseconds} ms");
        foreach (ThermalReading r in readings)
        {
            Check(ThermalService.IsValidTempC(r.TempC), $"Invalid temp from {r.Id}: {r.TempC}");
            Console.WriteLine($"  Thermal [{r.Source}] {r.Name}: {r.TempC:0.0}C (match={r.MatchVendorId:X4}:{r.MatchDeviceId:X4}, pwr={r.PowerWatts:0.0}W, fan={r.FanPercent:0}%, util={r.UtilPercent:0}%, sec={r.SecondaryLabel}:{r.SecondaryTempC})");
        }

        if (readings.Count == 0)
        {
            Console.WriteLine("  ThermalService.Read(): no OS sensors available on this host.");
        }
    });
}

// ---------------------------------------------------------------------------
// LockFinderService
// ---------------------------------------------------------------------------
Section("LockFinderService");
RunTest("Path normalization & prefix matching", () =>
{
    Check(LockFinderService.NormalizePathForComparison(@"\\?\X:\projects\rookfall\") == @"X:\projects\rookfall", "Strip \\\\?\\ and trailing slash");
    Check(LockFinderService.NormalizePathForComparison(@"\\?\UNC\server\share\dir\") == @"\\server\share\dir", "Normalize \\\\?\\UNC\\");
    Check(LockFinderService.NormalizePathForComparison(@"C:\") == @"C:\", "Preserve drive root slash");
    Check(LockFinderService.NormalizePathForComparison(@"X:/projects/rookfall/") == @"X:\projects\rookfall", "Normalize forward slashes");

    Check(LockFinderService.PathMatchesTarget(@"\\?\X:\projects\rookfall", @"X:\projects\rookfall"), "Exact folder match");
    Check(LockFinderService.PathMatchesTarget(@"X:\projects\rookfall\sub\file.txt", @"X:\projects\rookfall"), "Child file match");
    Check(LockFinderService.PathMatchesTarget(@"X:\PROJECTS\ROOKFALL\sub", @"X:\projects\rookfall"), "Case-insensitive match");
    Check(!LockFinderService.PathMatchesTarget(@"X:\projects\rookfall-roblox\file.txt", @"X:\projects\rookfall"), "Sibling prefix must not match");
    Check(!LockFinderService.PathMatchesTarget(@"X:\projects\rookfall-archive", @"X:\projects\rookfall"), "Sibling folder must not match");
    Check(LockFinderService.PathMatchesTarget(@"C:\temp\a.txt", @"C:\"), "Drive root matches child");
});

if (OperatingSystem.IsWindows())
{
    RunTest("Detects cross-process CWD directory lock and deep nested file lock", () =>
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"iris-lock-test-{Guid.NewGuid():N}");
        string targetDir = Path.Combine(tempRoot, "rookfall");
        string siblingDir = Path.Combine(tempRoot, "rookfall-roblox");
        string deepDir = Path.Combine(targetDir, "nested", "deep");
        Directory.CreateDirectory(deepDir);
        Directory.CreateDirectory(siblingDir);

        string deepFile = Path.Combine(deepDir, "locked.bin");
        string siblingFile = Path.Combine(siblingDir, "other.bin");
        File.WriteAllText(deepFile, "test");
        File.WriteAllText(siblingFile, "other");

        Process? child = null;
        try
        {
            child = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c pause >nul",
                WorkingDirectory = targetDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            });
            Check(child != null, "Spawned child cmd.exe holding CWD handle");
            Thread.Sleep(150);

            LockLookupResult cwdResult = LockFinderService.FindLockersCore(
                targetDir,
                CancellationToken.None,
                includeSelf: false,
                includeRestartManager: false);

            Check(cwdResult.HandlesInspected > 0, $"Expected handles inspected > 0, got {cwdResult.HandlesInspected}");
            Check(cwdResult.Owners.Any(o => o.Pid == child!.Id),
                $"Expected child PID {child!.Id} holding CWD on {targetDir}, found: {string.Join(", ", cwdResult.Owners.Select(o => $"{o.AppName}({o.Pid})"))}");

            using var heldFile = new FileStream(deepFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var siblingHandle = new FileStream(siblingFile, FileMode.Open, FileAccess.Read, FileShare.Read);

            LockLookupResult fileResult = LockFinderService.FindLockersCore(
                targetDir,
                CancellationToken.None,
                includeSelf: true,
                includeRestartManager: false);

            LockOwnerInfo? selfOwner = fileResult.Owners.FirstOrDefault(o => o.Pid == Environment.ProcessId);
            Check(selfOwner != null, "Expected self PID to be detected holding nested file");
            Check(selfOwner != null && selfOwner.LockedFiles.Any(f => f.EndsWith("locked.bin", StringComparison.OrdinalIgnoreCase)),
                "Expected nested locked.bin attributed to self PID");
            Check(selfOwner == null || !selfOwner.LockedFiles.Any(f => f.EndsWith("other.bin", StringComparison.OrdinalIgnoreCase)),
                "Sibling rookfall-roblox file must not be attributed");
        }
        finally
        {
            if (child != null)
            {
                try { child.Kill(entireProcessTree: true); child.WaitForExit(2000); } catch { }
                child.Dispose();
            }

            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    });
}

totalWatch.Stop();
Console.WriteLine($"\nResults: {passed} passed, {failed} failed ({totalWatch.ElapsedMilliseconds} ms)");
if (failed > 0)
{
    Environment.Exit(1);
}
