using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Iris.Cushty;

public sealed class ProcessRow
{
    public const int SparkLength = 18;

    public int Pid { get; set; }
    public int ParentPid { get; set; }
    public int TreeDepth { get; set; }
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Running";
    public float CpuPercent { get; set; }
    public float GpuPercent { get; set; }
    public ulong MemoryBytes { get; set; }
    public ulong DiskBytesPerSec { get; set; }
    public string? ExePath { get; set; }
    public string? DisplayName { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? CommandLine { get; set; }
    public string? UserName { get; set; }
    public bool? IsElevated { get; set; }
    public DateTime? StartTime { get; set; }
    public bool DetailLoaded { get; set; }
    public int ThreadCount { get; set; }
    public int HandleCount { get; set; }
    public PlotSeries CpuSpark { get; } = new(SparkLength);
    public PlotSeries MemSpark { get; } = new(SparkLength);

    public ProcessRow()
    {
        // Let Plot auto-scale per process so small CPU/memory changes remain visible as real trends.
    }
}

public sealed class SystemTelemetry
{
    public float CpuPercent { get; set; }
    public float? GpuPercent { get; set; }
    public float RamPercent { get; set; }
    public float CommitPercent { get; set; }
    public ulong RamUsed { get; set; }
    public ulong RamTotal { get; set; }
    public ulong CommitUsed { get; set; }
    public ulong CommitTotal { get; set; }
    public ulong TotalDiskBytesPerSec { get; set; }
    public int CpuCores { get; set; } = Environment.ProcessorCount;
    public ulong UptimeSeconds { get; set; }
    public int ProcessCount { get; set; }
    public int? BatteryPercent { get; set; }
    public bool BatteryCharging { get; set; }
}

/// <summary>
/// Pure C# live system &amp; process sampler using BCL + Win32 kernel32 P/Invokes (AOT-safe, zero native NuGet deps).
/// </summary>
public sealed class SystemSampler : IDisposable
{
    private const int SystemHistoryLength = 60;

    private readonly object _sampleGate = new();
    private readonly Dictionary<int, ProcessRow> _rowsByPid = new();
    private readonly Dictionary<int, (TimeSpan Cpu, long TimeMs)> _prevCpuByPid = new();
    private readonly Dictionary<int, (ulong IoBytes, long TimeMs)> _prevIoByPid = new();
    private readonly Dictionary<int, (int ParentPid, int Threads)> _toolhelpMap = new();
    private readonly Dictionary<int, string> _prevNamesByPid = new();
    private readonly HashSet<int> _hungPids = new();
    private readonly HashSet<int> _seenPids = new();
    private readonly HashSet<int> _uiLivePids = new();
    private readonly List<int> _uiStalePids = [];
    private readonly List<int> _stalePids = [];
    private readonly List<ProcessSample> _nextSamples = [];
    private readonly List<NtProcessEntry> _ntEntries = [];
    private byte[] _ntProcBuffer = new byte[512 * 1024];
    private readonly GpuSampler _gpuSampler = new();
    private SampleSnapshot? _pendingSnapshot;
    private Dictionary<int, string> _namesSnapshot = new();
    private bool _disposed;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private bool _skipFirstGpuSample = true;

    public PlotSeries CpuHistory { get; } = new(SystemHistoryLength);
    public PlotSeries RamHistory { get; } = new(SystemHistoryLength);
    public PlotSeries GpuHistory { get; } = new(SystemHistoryLength);
    public PlotSeries DiskHistory { get; } = new(SystemHistoryLength);

    public SystemTelemetry Telemetry { get; } = new();
    private ProcessRow[] _processes = [];
    public IReadOnlyList<ProcessRow> Processes => _processes;

    private readonly record struct ProcessSample(
        int Pid,
        int ParentPid,
        string Name,
        float CpuPercent,
        float GpuPercent,
        ulong MemoryBytes,
        float MemFraction,
        ulong DiskBytesPerSec,
        int HandleCount,
        int ThreadCount,
        string Status);

    private sealed record SampleSnapshot(
        ProcessSample[] Rows,
        float CpuPercent,
        float? GpuPercent,
        float RamPercent,
        float CommitPercent,
        ulong RamUsed,
        ulong RamTotal,
        ulong CommitUsed,
        ulong CommitTotal,
        ulong TotalDiskBytesPerSec,
        int CpuCores,
        ulong UptimeSeconds,
        int? BatteryPercent,
        bool BatteryCharging);

    public SystemSampler()
    {
        CpuHistory.SetRange(0, 100);
        RamHistory.SetRange(0, 100);
        GpuHistory.SetRange(0, 100);
        // Do NOT sample synchronously in the constructor so first paint happens immediately.
    }

    public void Sample()
    {
        lock (_sampleGate)
        {
            SampleCore();
        }
    }

    private void SampleCore()
    {
        long nowMs = Environment.TickCount64;
        float totalCpu = SampleSystemCpu();
        // Defer slow PDH GPU wildcard init (~500 ms) until after the first live process list is already shown.
        if (_skipFirstGpuSample)
        {
            _skipFirstGpuSample = false;
        }
        else
        {
            // Closing the window can race a background poll. Only serialize
            // native query access so shutdown never waits for a process walk.
            lock (_gpuSampler)
            {
                if (_disposed)
                {
                    return;
                }

                _gpuSampler.Sample();
            }
        }

        SampleMemory(out ulong ramUsed, out ulong ramTotal, out ulong commitUsed, out ulong commitTotal);

        int coreCount = Math.Max(1, Environment.ProcessorCount);
        _hungPids.Clear();
        if (OperatingSystem.IsWindows())
        {
            ReadHungWindowPids(_hungPids);
        }

        _seenPids.Clear();
        _nextSamples.Clear();
        ulong totalDiskBps = 0;

        if (OperatingSystem.IsWindows() && IntPtr.Size == 8 && TryReadSystemProcesses(ref _ntProcBuffer, _ntEntries))
        {
            foreach (NtProcessEntry entry in _ntEntries)
            {
                int pid = entry.Pid;
                if (pid == 0)
                {
                    continue;
                }

                _seenPids.Add(pid);
                string currentName = entry.Name;

                // Guard against PID reuse by resetting CPU/IO baselines when process name changed.
                if (_prevNamesByPid.TryGetValue(pid, out string? prevName) &&
                    !string.Equals(prevName, currentName, StringComparison.OrdinalIgnoreCase))
                {
                    _prevCpuByPid.Remove(pid);
                    _prevIoByPid.Remove(pid);
                }

                _prevNamesByPid[pid] = currentName;

                TimeSpan cpuTime = TimeSpan.FromTicks(entry.CpuTicks);
                float cpuPct = 0;
                if (_prevCpuByPid.TryGetValue(pid, out var prev))
                {
                    cpuPct = ComputeCpuPercent(cpuTime.Ticks, prev.Cpu.Ticks, nowMs - prev.TimeMs, coreCount);
                }

                _prevCpuByPid[pid] = (cpuTime, nowMs);

                ulong diskBps = 0;
                if (_prevIoByPid.TryGetValue(pid, out var prevIo))
                {
                    diskBps = ComputeIoBytesPerSec(entry.IoBytes, prevIo.IoBytes, nowMs - prevIo.TimeMs);
                }

                _prevIoByPid[pid] = (entry.IoBytes, nowMs);

                float gpuPct = _gpuSampler.ByPid.TryGetValue(pid, out float sampledGpu) ? sampledGpu : 0f;
                float memFraction = ramTotal > 0 ? Math.Clamp((float)entry.WorkingSetBytes / ramTotal, 0f, 1f) : 0f;
                string status = _hungPids.Contains(pid) ? "Not responding" : "Running";

                totalDiskBps += diskBps;
                _nextSamples.Add(new ProcessSample(
                    pid,
                    entry.ParentPid,
                    currentName,
                    cpuPct,
                    gpuPct,
                    entry.WorkingSetBytes,
                    memFraction,
                    diskBps,
                    entry.HandleCount,
                    entry.ThreadCount,
                    status));
            }
        }
        else
        {
            Process[] raw;
            try
            {
                raw = Process.GetProcesses();
            }
            catch
            {
                return;
            }

            _toolhelpMap.Clear();
            if (OperatingSystem.IsWindows())
            {
                ReadToolhelpMeta(_toolhelpMap);
            }

            foreach (Process proc in raw)
            {
                using (proc)
                {
                    int pid = proc.Id;
                    if (pid == 0)
                    {
                        continue;
                    }

                    _seenPids.Add(pid);
                    string currentName = SafeGetName(proc);

                    // Guard against PID reuse by resetting CPU/IO baselines when process name changed.
                    if (_prevNamesByPid.TryGetValue(pid, out string? prevName) &&
                        !string.Equals(prevName, currentName, StringComparison.OrdinalIgnoreCase))
                    {
                        _prevCpuByPid.Remove(pid);
                        _prevIoByPid.Remove(pid);
                    }

                    _prevNamesByPid[pid] = currentName;

                    ulong memBytes = 0;
                    int handles = 0;
                    bool responding = true;

                    try
                    {
                        memBytes = (ulong)Math.Max(0, proc.WorkingSet64);
                        handles = proc.HandleCount;
                        // Single EnumWindows + IsHungAppWindow pass per sample (avoids 300+ EnumWindows calls and blocking SendMessageTimeout probes).
                        responding = !_hungPids.Contains(pid);
                    }
                    catch
                    {
                        // Protected system process.
                    }

                    float cpuPct = 0;
                    try
                    {
                        TimeSpan cpuTime = proc.TotalProcessorTime;
                        if (_prevCpuByPid.TryGetValue(pid, out var prev))
                        {
                            cpuPct = ComputeCpuPercent(cpuTime.Ticks, prev.Cpu.Ticks, nowMs - prev.TimeMs, coreCount);
                        }

                        _prevCpuByPid[pid] = (cpuTime, nowMs);
                    }
                    catch
                    {
                        // Protected system process.
                    }

                    ulong diskBps = 0;
                    if (OperatingSystem.IsWindows() && TryGetProcessIoBytes(proc, out ulong ioBytes))
                    {
                        if (_prevIoByPid.TryGetValue(pid, out var prevIo))
                        {
                            diskBps = ComputeIoBytesPerSec(ioBytes, prevIo.IoBytes, nowMs - prevIo.TimeMs);
                        }

                        _prevIoByPid[pid] = (ioBytes, nowMs);
                    }

                    int parentPid = 0;
                    int threadCount = 0;
                    if (_toolhelpMap.TryGetValue(pid, out var meta))
                    {
                        parentPid = meta.ParentPid;
                        threadCount = meta.Threads;
                    }

                    float gpuPct = _gpuSampler.ByPid.TryGetValue(pid, out float sampledGpu) ? sampledGpu : 0f;
                    float memFraction = ramTotal > 0 ? Math.Clamp((float)memBytes / ramTotal, 0f, 1f) : 0f;
                    string status = responding ? "Running" : "Not responding";

                    totalDiskBps += diskBps;
                    _nextSamples.Add(new ProcessSample(
                        pid,
                        parentPid,
                        currentName,
                        cpuPct,
                        gpuPct,
                        memBytes,
                        memFraction,
                        diskBps,
                        handles,
                        threadCount,
                        status));
                }
            }
        }

        // Prune exited processes.
        if (_prevNamesByPid.Count > _seenPids.Count)
        {
            _stalePids.Clear();
            foreach (int pid in _prevNamesByPid.Keys)
            {
                if (!_seenPids.Contains(pid))
                {
                    _stalePids.Add(pid);
                }
            }

            foreach (int pid in _stalePids)
            {
                _prevNamesByPid.Remove(pid);
                _prevCpuByPid.Remove(pid);
                _prevIoByPid.Remove(pid);
            }
        }

        float ramPct = ramTotal > 0 ? (float)((double)ramUsed / ramTotal * 100.0) : 0f;
        float commitPct = commitTotal > 0 ? (float)((double)commitUsed / commitTotal * 100.0) : 0f;

        int? batteryPct = null;
        bool charging = false;
        if (OperatingSystem.IsWindows())
        {
            SampleBattery(out batteryPct, out charging);
        }

        var names = new Dictionary<int, string>(_nextSamples.Count);
        foreach (ProcessSample s in _nextSamples)
        {
            names[s.Pid] = s.Name;
        }

        Volatile.Write(ref _namesSnapshot, names);
        Volatile.Write(ref _pendingSnapshot, new SampleSnapshot(
            _nextSamples.ToArray(),
            totalCpu,
            _gpuSampler.TotalPercent,
            ramPct,
            commitPct,
            ramUsed,
            ramTotal,
            commitUsed,
            commitTotal,
            totalDiskBps,
            coreCount,
            (ulong)(Environment.TickCount64 / 1000),
            batteryPct,
            charging));
    }

    /// <summary>
    /// Applies the most recently sampled snapshot to UI-owned rows, telemetry, and PlotSeries on the UI thread.
    /// </summary>
    public void ApplyPendingSample()
    {
        SampleSnapshot? snap = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (snap == null)
        {
            return;
        }

        _uiLivePids.Clear();
        var nextRows = new ProcessRow[snap.Rows.Length];

        for (int i = 0; i < snap.Rows.Length; i++)
        {
            ProcessSample s = snap.Rows[i];
            _uiLivePids.Add(s.Pid);

            if (!_rowsByPid.TryGetValue(s.Pid, out ProcessRow? row) ||
                !string.Equals(row.Name, s.Name, StringComparison.OrdinalIgnoreCase))
            {
                // Fresh row on new process or PID reuse so sparklines and cached details never leak across processes.
                row = new ProcessRow
                {
                    Pid = s.Pid,
                    Name = s.Name,
                };
                _rowsByPid[s.Pid] = row;
            }

            row.ParentPid = s.ParentPid;
            row.CpuPercent = s.CpuPercent;
            row.GpuPercent = s.GpuPercent;
            row.MemoryBytes = s.MemoryBytes;
            row.DiskBytesPerSec = s.DiskBytesPerSec;
            row.HandleCount = s.HandleCount;
            row.ThreadCount = s.ThreadCount;
            row.Status = s.Status;
            row.CpuSpark.Add(s.CpuPercent);
            row.MemSpark.Add(s.MemFraction);
            nextRows[i] = row;
        }

        if (_rowsByPid.Count > _uiLivePids.Count)
        {
            _uiStalePids.Clear();
            foreach (int pid in _rowsByPid.Keys)
            {
                if (!_uiLivePids.Contains(pid))
                {
                    _uiStalePids.Add(pid);
                }
            }

            foreach (int pid in _uiStalePids)
            {
                _rowsByPid.Remove(pid);
            }
        }

        Telemetry.CpuPercent = snap.CpuPercent;
        Telemetry.GpuPercent = snap.GpuPercent;
        Telemetry.RamPercent = snap.RamPercent;
        Telemetry.CommitPercent = snap.CommitPercent;
        Telemetry.RamUsed = snap.RamUsed;
        Telemetry.RamTotal = snap.RamTotal;
        Telemetry.CommitUsed = snap.CommitUsed;
        Telemetry.CommitTotal = snap.CommitTotal;
        Telemetry.TotalDiskBytesPerSec = snap.TotalDiskBytesPerSec;
        Telemetry.CpuCores = snap.CpuCores;
        Telemetry.UptimeSeconds = snap.UptimeSeconds;
        Telemetry.ProcessCount = nextRows.Length;
        Telemetry.BatteryPercent = snap.BatteryPercent;
        Telemetry.BatteryCharging = snap.BatteryCharging;

        CpuHistory.Add(snap.CpuPercent);
        CpuHistory.Slots = Math.Max(2, CpuHistory.Count);
        RamHistory.Add(snap.RamPercent);
        RamHistory.Slots = Math.Max(2, RamHistory.Count);
        if (snap.GpuPercent is float gpuPct)
        {
            GpuHistory.Add(gpuPct);
            GpuHistory.Slots = Math.Max(2, GpuHistory.Count);
        }

        DiskHistory.Add(snap.TotalDiskBytesPerSec / (1024f * 1024f)); // MB/s
        DiskHistory.Slots = Math.Max(2, DiskHistory.Count);
        _processes = nextRows;
    }

    public void Dispose()
    {
        lock (_gpuSampler)
        {
            _disposed = true;
            _gpuSampler.Dispose();
        }
    }

    public sealed record ProcessDetail(
        string? ExePath,
        string? DisplayName,
        string? WorkingDirectory,
        string? CommandLine,
        string? UserName,
        bool? IsElevated,
        DateTime? StartTime);

    public static ProcessDetail ReadDetail(int pid)
    {
        string? exePath = null;
        string? displayName = null;
        string? workingDirectory = null;
        string? commandLine = null;
        string? userName = null;
        bool? isElevated = null;
        DateTime? startTime = null;

        try
        {
            using Process proc = Process.GetProcessById(pid);
            try
            {
                exePath = proc.MainModule?.FileName;
            }
            catch
            {
                // Protected system process.
            }

            try
            {
                startTime = proc.StartTime;
            }
            catch
            {
                // Protected system process.
            }

            if (OperatingSystem.IsWindows())
            {
                TryPopulateWindowsMeta(pid, out isElevated, out userName, out commandLine, out workingDirectory);
            }

            if (!string.IsNullOrEmpty(exePath))
            {
                try
                {
                    string? desc = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        displayName = desc.Trim();
                    }
                }
                catch
                {
                    // Ignore missing version info.
                }
            }
        }
        catch
        {
            // Access denied or exited.
        }

        return new ProcessDetail(exePath, displayName, workingDirectory, commandLine, userName, isElevated, startTime);
    }

    public static void ApplyDetail(ProcessRow row, ProcessDetail detail)
    {
        row.ExePath ??= detail.ExePath;
        row.DisplayName ??= detail.DisplayName;
        row.WorkingDirectory ??= detail.WorkingDirectory;
        row.CommandLine ??= detail.CommandLine;
        row.UserName ??= detail.UserName;
        row.IsElevated ??= detail.IsElevated;
        row.StartTime ??= detail.StartTime;
        row.DetailLoaded = true;
    }

    private static void TryPopulateWindowsMeta(
        int pid, out bool? isElevated, out string? userName, out string? commandLine, out string? workingDirectory)
    {
        isElevated = null;
        userName = null;
        commandLine = null;
        workingDirectory = null;

        IntPtr hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            return;
        }

        try
        {
            // Token elevation + user name
            if (OpenProcessToken(hProc, TokenQuery, out IntPtr hToken))
            {
                try
                {
                    if (GetTokenInformation(hToken, TokenElevationClass, out uint elevation, sizeof(uint), out _))
                    {
                        isElevated = elevation != 0;
                    }

                    GetTokenInformation(hToken, TokenUserClass, IntPtr.Zero, 0, out uint needed);
                    if (needed >= (uint)IntPtr.Size && needed <= 16384)
                    {
                        IntPtr tokenUserBuf = Marshal.AllocHGlobal((int)needed);
                        try
                        {
                            if (GetTokenInformation(hToken, TokenUserClass, tokenUserBuf, needed, out _))
                            {
                                IntPtr sidPtr = Marshal.ReadIntPtr(tokenUserBuf);
                                int nameLen = 256;
                                int domainLen = 256;
                                var nameChars = new char[nameLen];
                                var domainChars = new char[domainLen];
                                if (LookupAccountSidW(null, sidPtr, nameChars, ref nameLen, domainChars, ref domainLen, out _))
                                {
                                    string name = new(nameChars, 0, nameLen);
                                    string domain = new(domainChars, 0, domainLen);
                                    userName = string.IsNullOrEmpty(domain) ? name : $"{domain}\\{name}";
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(tokenUserBuf);
                        }
                    }
                }
                finally
                {
                    CloseHandle(hToken);
                }
            }

            // Full command line (Windows 8.1+ ProcessCommandLineInformation = 60, AOT-safe, no WMI)
            int status = NtQueryInformationProcess(hProc, ProcessCommandLineInformation, IntPtr.Zero, 0, out int cmdNeeded);
            if (cmdNeeded > 0 && cmdNeeded <= 65536 && (status == StatusInfoLengthMismatch || status == StatusBufferTooSmall || status == 0))
            {
                IntPtr cmdBuf = Marshal.AllocHGlobal(cmdNeeded);
                try
                {
                    if (NtQueryInformationProcess(hProc, ProcessCommandLineInformation, cmdBuf, cmdNeeded, out _) == 0)
                    {
                        UnicodeString ustr = Marshal.PtrToStructure<UnicodeString>(cmdBuf);
                        long bufStart = cmdBuf.ToInt64();
                        long bufEnd = bufStart + cmdNeeded;
                        long strStart = ustr.Buffer.ToInt64();
                        if (ustr.Buffer != IntPtr.Zero && ustr.Length > 0 &&
                            strStart >= bufStart && strStart + ustr.Length <= bufEnd)
                        {
                            commandLine = Marshal.PtrToStringUni(ustr.Buffer, ustr.Length / 2);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(cmdBuf);
                }
            }

            // Working directory best-effort from PEB (64-bit Windows, AOT-safe)
            workingDirectory = TryReadProcessWorkingDirectory(hProc);
        }
        catch
        {
            // Protected process or unsupported OS.
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static string? TryReadProcessWorkingDirectory(IntPtr hProc)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
        {
            return null;
        }

        try
        {
            var pbi = new ProcessBasicInformation();
            if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0 ||
                pbi.PebBaseAddress == IntPtr.Zero)
            {
                return null;
            }

            // On 64-bit Windows: PEB + 0x20 = ProcessParameters pointer; RTL_USER_PROCESS_PARAMETERS + 0x38 = CurrentDirectory.DosPath (UNICODE_STRING)
            if (!ReadPtr(hProc, pbi.PebBaseAddress + 0x20, out IntPtr procParams) || procParams == IntPtr.Zero)
            {
                return null;
            }

            var dosPath = new UnicodeString();
            if (!ReadProcessMemory(hProc, procParams + 0x38, ref dosPath, Marshal.SizeOf<UnicodeString>(), out _) ||
                dosPath.Buffer == IntPtr.Zero || dosPath.Length == 0 || dosPath.Length > 4096)
            {
                return null;
            }

            byte[] strBytes = new byte[dosPath.Length];
            if (!ReadProcessMemory(hProc, dosPath.Buffer, strBytes, strBytes.Length, out nint read) || read < dosPath.Length)
            {
                return null;
            }

            return System.Text.Encoding.Unicode.GetString(strBytes).TrimEnd('\0');
        }
        catch
        {
            return null;
        }
    }

    private static bool ReadPtr(IntPtr hProc, IntPtr address, out IntPtr value)
    {
        value = IntPtr.Zero;
        return ReadProcessMemory(hProc, address, out value, IntPtr.Size, out _);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass, ref ProcessBasicInformation info, int infoLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess, IntPtr lpBaseAddress, out IntPtr lpBuffer, int dwSize, out nint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess, IntPtr lpBaseAddress, ref UnicodeString lpBuffer, int dwSize, out nint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out nint lpNumberOfBytesRead);

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;
    private const int TokenUserClass = 1;
    private const int TokenElevationClass = 20;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, out uint tokenInformation, int tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupAccountSidW(
        string? lpSystemName, IntPtr sid, char[] lpName, ref int cchName, char[] lpReferencedDomainName, ref int cchReferencedDomainName, out int peUse);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass, IntPtr processInformation, int processInformationLength, out int returnLength);

    public static bool TryKill(int pid, out string? error)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: false);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static string SafeGetName(Process proc)
    {
        try
        {
            return proc.ProcessName;
        }
        catch
        {
            return "Unknown";
        }
    }

    private float SampleSystemCpu()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0f;
        }

        if (!GetSystemTimes(out FileTime idleFt, out FileTime kernelFt, out FileTime userFt))
        {
            return 0f;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasCpuBaseline)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuBaseline = true;
            return 0f;
        }

        if (idle < _prevIdle || kernel < _prevKernel || user < _prevUser)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            return 0f;
        }

        ulong dIdle = idle - _prevIdle;
        ulong dKernel = kernel - _prevKernel;
        ulong dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        ulong total = dKernel + dUser;
        if (total == 0 || dIdle >= total)
        {
            return 0f;
        }

        double busy = (double)(total - dIdle) / total * 100.0;
        return (float)Math.Clamp(busy, 0, 100);
    }

    private static void SampleMemory(out ulong ramUsed, out ulong ramTotal, out ulong commitUsed, out ulong commitTotal)
    {
        ramUsed = 0;
        ramTotal = 0;
        commitUsed = 0;
        commitTotal = 0;

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            ramTotal = status.TotalPhys;
            ramUsed = status.TotalPhys >= status.AvailPhys ? status.TotalPhys - status.AvailPhys : 0;
            commitTotal = status.TotalPageFile;
            commitUsed = status.TotalPageFile >= status.AvailPageFile ? status.TotalPageFile - status.AvailPageFile : 0;
        }
    }

    private static void SampleBattery(out int? percent, out bool charging)
    {
        percent = null;
        charging = false;

        if (!GetSystemPowerStatus(out SystemPowerStatus status))
        {
            return;
        }

        if (status.BatteryLifePercent <= 100)
        {
            percent = status.BatteryLifePercent;
            charging = (status.BatteryFlag & 8) != 0 || status.ACLineStatus == 1;
        }
    }

    private static bool TryGetProcessIoBytes(Process proc, out ulong totalBytes)
    {
        totalBytes = 0;
        try
        {
            if (GetProcessIoCounters(proc.Handle, out IoCounters counters))
            {
                totalBytes = counters.ReadTransferCount + counters.WriteTransferCount;
                return true;
            }
        }
        catch
        {
            // Protected system process.
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    public static bool TryKillTree(int pid, out string? error)
    {
        try
        {
            using Process proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryLaunch(string commandLine, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            error = "Enter a program path or name.";
            return false;
        }

        try
        {
            var (fileName, arguments) = SplitCommandLine(commandLine);
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    internal static (string FileName, string Arguments) SplitCommandLine(string input)
    {
        string trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            return ("", "");
        }

        if (trimmed[0] == '"')
        {
            int closing = trimmed.IndexOf('"', 1);
            if (closing > 1)
            {
                string file = trimmed[1..closing];
                string args = closing + 1 < trimmed.Length ? trimmed[(closing + 1)..].Trim() : "";
                return (file, args);
            }

            return (trimmed.Trim('"'), "");
        }

        if (File.Exists(trimmed) || Directory.Exists(trimmed))
        {
            return (trimmed, "");
        }

        int space = trimmed.IndexOfAny([' ', '\t']);
        if (space < 0)
        {
            return (trimmed, "");
        }

        return (trimmed[..space], trimmed[(space + 1)..].Trim());
    }

    public static bool TryRestartExplorer(out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindows())
        {
            error = "Explorer restart is supported on Windows only.";
            return false;
        }

        try
        {
            foreach (Process p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    p.Kill(entireProcessTree: false);
                }
            }

            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryRevealInExplorer(string path, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path is empty.";
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            error = "Show in Explorer is supported on Windows only.";
            return false;
        }

        try
        {
            string full = Path.GetFullPath(path.Trim().Trim('"'));
            string args = File.Exists(full) ? $"/select,\"{full}\"" : $"\"{full}\"";
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = args,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>RFC 4180 CSV field escaping with formula-injection neutralization.</summary>
    public static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        char first = value[0];
        string safe = first is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
        return "\"" + safe.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>Returns the latest immutable PID-to-name snapshot without copying.</summary>
    public IReadOnlyDictionary<int, string> BuildNameMap() => Volatile.Read(ref _namesSnapshot);

    internal readonly record struct NtProcessEntry(
        int Pid,
        int ParentPid,
        string Name,
        int ThreadCount,
        int HandleCount,
        ulong WorkingSetBytes,
        long CpuTicks,
        ulong IoBytes);

    internal static float ComputeCpuPercent(long curTicks, long prevTicks, long elapsedMs, int coreCount)
    {
        if (elapsedMs <= 50 || coreCount <= 0 || curTicks < prevTicks)
        {
            return 0f;
        }

        double deltaCpuMs = (curTicks - prevTicks) / (double)TimeSpan.TicksPerMillisecond;
        double pct = deltaCpuMs / (elapsedMs * coreCount) * 100.0;
        return (float)Math.Clamp(pct, 0, 100);
    }

    internal static ulong ComputeIoBytesPerSec(ulong curBytes, ulong prevBytes, long elapsedMs)
    {
        if (elapsedMs <= 50 || curBytes < prevBytes)
        {
            return 0;
        }

        return (ulong)((curBytes - prevBytes) * (1000.0 / elapsedMs));
    }

    internal static string NormalizeProcessName(ReadOnlySpan<char> imageName)
    {
        if (imageName.IsEmpty)
        {
            return "Unknown";
        }

        if (imageName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && imageName.Length > 4)
        {
            return imageName[..^4].ToString();
        }

        return imageName.ToString();
    }

    /// <summary>
    /// Reads all running processes (PID, ParentPID, Name, Threads, Handles, WorkingSet, CPU time, and I/O bytes)
    /// in a single NtQuerySystemInformation(SystemProcessInformation) syscall on 64-bit Windows with zero OpenProcess calls.
    /// </summary>
    internal static unsafe bool TryReadSystemProcesses(ref byte[] buffer, List<NtProcessEntry> output)
    {
        const int SystemProcessInformation = 5;
        const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        const int MaxBufferBytes = 64 * 1024 * 1024;
        const int EntryHeaderSize = 256;

        output.Clear();
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
        {
            return false;
        }

        try
        {
            uint retLen = 0;
            int status = -1;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                fixed (byte* ptr = buffer)
                {
                    status = NtQuerySystemInformation(SystemProcessInformation, (IntPtr)ptr, (uint)buffer.Length, out retLen);
                }

                if (status != StatusInfoLengthMismatch)
                {
                    break;
                }

                long nextSize = Math.Max((long)buffer.Length * 2, (long)retLen + 64 * 1024);
                if (nextSize > MaxBufferBytes)
                {
                    return false;
                }

                buffer = new byte[nextSize];
            }

            if (status != 0 || retLen < EntryHeaderSize)
            {
                return false;
            }

            int validBytes = (int)Math.Min(retLen, (uint)buffer.Length);
            fixed (byte* basePtr = buffer)
            {
                long bufStart = (long)basePtr;
                long bufEnd = bufStart + validBytes;
                int offset = 0;

                while (offset >= 0 && offset + EntryHeaderSize <= validBytes)
                {
                    byte* entry = basePtr + offset;
                    uint nextOffset = *(uint*)(entry + 0x00);
                    uint threads = *(uint*)(entry + 0x04);
                    long userTime = *(long*)(entry + 0x28);
                    long kernelTime = *(long*)(entry + 0x30);
                    ushort nameLen = *(ushort*)(entry + 0x38);
                    long namePtr = *(long*)(entry + 0x40);
                    int pid = (int)(*(long*)(entry + 0x50));
                    int ppid = (int)(*(long*)(entry + 0x58));
                    uint handles = *(uint*)(entry + 0x60);
                    ulong workingSet = *(ulong*)(entry + 0x90);
                    long readBytes = *(long*)(entry + 0xE8);
                    long writeBytes = *(long*)(entry + 0xF0);

                    string name;
                    if (pid == 0)
                    {
                        name = "System Idle Process";
                    }
                    else if (namePtr != 0 && nameLen >= 2 && (nameLen & 1) == 0 &&
                             namePtr >= bufStart && namePtr + nameLen <= bufEnd)
                    {
                        name = NormalizeProcessName(new ReadOnlySpan<char>((char*)namePtr, nameLen / 2));
                    }
                    else
                    {
                        name = $"PID {pid}";
                    }

                    long cpuTicks = Math.Max(0, userTime) + Math.Max(0, kernelTime);
                    ulong ioBytes = (ulong)Math.Max(0, readBytes) + (ulong)Math.Max(0, writeBytes);
                    output.Add(new NtProcessEntry(pid, ppid, name, (int)threads, (int)handles, workingSet, cpuTicks, ioBytes));

                    if (nextOffset == 0)
                    {
                        break;
                    }

                    long next = (long)offset + nextOffset;
                    if (next <= offset || next + EntryHeaderSize > validBytes)
                    {
                        break;
                    }

                    offset = (int)next;
                }
            }

            return output.Count > 0;
        }
        catch
        {
            output.Clear();
            return false;
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, uint systemInformationLength, out uint returnLength);

    /// <summary>Captures both Parent PID and Thread Count in a single Toolhelp snapshot (avoids allocating ProcessThreadCollection).</summary>
    private static void ReadToolhelpMeta(Dictionary<int, (int ParentPid, int Threads)> map)
    {
        IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            return;
        }

        try
        {
            ProcessEntry32W entry = new() { Size = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    map[(int)entry.ProcessId] = ((int)entry.ParentProcessId, (int)entry.Threads);
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private const uint Th32csSnapProcess = 0x00000002;
    private const uint GwOwner = 4;

    /// <summary>Finds PIDs of processes with a hung visible top-level window in a single EnumWindows pass.</summary>
    internal static unsafe void ReadHungWindowPids(HashSet<int> hungPids)
    {
        GCHandle handle = GCHandle.Alloc(hungPids);
        try
        {
            EnumWindows(&EnumHungWindowCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnumHungWindowCallback(IntPtr hWnd, IntPtr lParam)
    {
        if (IsWindowVisible(hWnd) && GetWindow(hWnd, GwOwner) == IntPtr.Zero && IsHungAppWindow(hWnd))
        {
            _ = GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid != 0 && GCHandle.FromIntPtr(lParam).Target is HashSet<int> hungPids)
            {
                hungPids.Add((int)pid);
            }
        }

        return 1;
    }

    [DllImport("user32.dll")]
    private static unsafe extern int EnumWindows(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out IoCounters ioCounters);
}
