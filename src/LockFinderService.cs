using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Iris.Cushty;

public sealed class LockOwnerInfo
{
    public int Pid { get; init; }
    public string AppName { get; set; } = "";
    public string AppType { get; set; } = "Unknown";
    public string? ServiceName { get; set; }
    public List<string> LockedFiles { get; } = [];
}

public sealed record LockLookupResult(
    List<LockOwnerInfo> Owners,
    int Scanned,
    bool Truncated,
    int HandlesInspected,
    int AccessDeniedProcesses);

/// <summary>
/// Pure C# AOT-safe Windows lock finder combining:
/// 1) NtQueryInformationFile(FileProcessIdsUsingFileInformation) on the target path itself (fast, catches exact folder/CWD/elevated handles),
/// 2) NtQuerySystemInformation(SystemExtendedHandleInformation) with timeout-guarded path resolution (catches deep files, subdirectories, watchers, and CWDs with no file-count cap),
/// 3) Windows Restart Manager (enriches app/service metadata and catches mapped binaries/services).
/// </summary>
public static class LockFinderService
{
    private const int MaxFolderFiles = 512;
    private const int MaxLockedFilesPerOwner = 8;
    private const int RmBatchSize = 32;
    private const int ErrorMoreData = 234;
    private const int ErrorAccessDenied = 5;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    private const int SystemExtendedHandleInformation = 64;
    private const int FileProcessIdsUsingFileInformation = 47;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);

    private const uint ProcessDupHandle = 0x0040;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint DuplicateSameAccess = 0x0002;
    private const uint FileTypeDisk = 1;
    private const uint VolumeNameDos = 0x0;
    private const uint FileShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private const int HandleQueryTimeoutMs = 50;
    private const int MaxAbandonedWorkers = 4;

    public static Task<LockLookupResult> FindLockersAsync(
        string rawPath,
        CancellationToken token)
    {
        return Task.Run(() => FindLockersCore(rawPath, token, includeSelf: false, includeRestartManager: true), token);
    }

    internal static LockLookupResult FindLockersCore(
        string rawPath,
        CancellationToken token,
        bool includeSelf = false,
        bool includeRestartManager = true)
    {
        var ownersByPid = new Dictionary<int, LockOwnerInfo>();
        int scanned = 0;
        bool truncated = false;
        int handlesInspected = 0;
        int accessDeniedProcesses = 0;

        if (!OperatingSystem.IsWindows())
        {
            return new LockLookupResult([], 0, false, 0, 0);
        }

        string fullPath = Path.GetFullPath(rawPath.Trim().Trim('"').Trim());
        bool isFile = File.Exists(fullPath);
        bool isDirectory = !isFile && Directory.Exists(fullPath);
        if (!isFile && !isDirectory)
        {
            throw new FileNotFoundException("File or folder not found.", fullPath);
        }

        int selfPid = Environment.ProcessId;
        var matchTargets = new List<string>(2) { NormalizePathForComparison(fullPath) };

        // 1. Open target handle (no read/write access needed) for canonical path normalization,
        //    FileProcessIdsUsingFileInformation (catches exact folder/file & elevated CWD locks),
        //    and identifying the OS ObjectTypeIndex for kernel "File" objects.
        IntPtr targetHandle = CreateFileW(
            fullPath,
            0,
            FileShareReadWriteDelete,
            IntPtr.Zero,
            OpenExisting,
            isDirectory ? FileFlagBackupSemantics : 0,
            IntPtr.Zero);

        bool targetValid = targetHandle != IntPtr.Zero && targetHandle != new IntPtr(-1);
        try
        {
            if (targetValid)
            {
                string? finalTarget = QueryFinalPath(targetHandle);
                if (!string.IsNullOrEmpty(finalTarget))
                {
                    string normalizedFinal = NormalizePathForComparison(finalTarget);
                    if (!matchTargets.Contains(normalizedFinal, StringComparer.OrdinalIgnoreCase))
                    {
                        matchTargets.Add(normalizedFinal);
                    }
                }

                // Fast exact-object PID query (works even on elevated/protected processes holding this exact file/dir).
                foreach (int pid in QueryProcessIdsUsingFile(targetHandle))
                {
                    if (pid <= 0 || (!includeSelf && pid == selfPid))
                    {
                        continue;
                    }

                    LockOwnerInfo owner = GetOrAddOwner(ownersByPid, pid);
                    AddLockedFile(owner, matchTargets[^1]);
                }
            }

            // 2. Full OS handle table scan — catches deep files past 512, subdirectories, watchers, and CWDs inside folders.
            if (targetValid)
            {
                (handlesInspected, accessDeniedProcesses) = ScanSystemHandles(
                    targetHandle,
                    selfPid,
                    includeSelf,
                    matchTargets,
                    ownersByPid,
                    token);
            }
        }
        finally
        {
            if (targetValid)
            {
                _ = CloseHandle(targetHandle);
            }
        }

        // 3. Windows Restart Manager — enriches friendly app/service names and catches mapped DLLs/EXEs/services.
        if (includeRestartManager)
        {
            var files = new List<string>();
            if (isFile)
            {
                files.Add(fullPath);
            }
            else
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = FileAttributes.Offline | FileAttributes.ReparsePoint,
                };

                try
                {
                    foreach (string file in Directory.EnumerateFiles(fullPath, "*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        if (files.Count >= MaxFolderFiles)
                        {
                            truncated = true;
                            break;
                        }

                        files.Add(file);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Keep whatever we collected before any I/O error.
                }
            }

            for (int offset = 0; offset < files.Count; offset += RmBatchSize)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(RmBatchSize, files.Count - offset);
                string[] batch = files.GetRange(offset, count).ToArray();
                scanned += count;
                List<int> batchOwners = QueryRmBatch(batch, ownersByPid, includeSelf ? -1 : selfPid);

                if (batchOwners.Count > 0)
                {
                    if (batch.Length == 1)
                    {
                        foreach (int pid in batchOwners)
                        {
                            if (ownersByPid.TryGetValue(pid, out LockOwnerInfo? owner))
                            {
                                AddLockedFile(owner, batch[0]);
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < batch.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            string single = batch[i];
                            foreach (int pid in QueryRmBatch([single], ownersByPid, includeSelf ? -1 : selfPid))
                            {
                                if (ownersByPid.TryGetValue(pid, out LockOwnerInfo? owner))
                                {
                                    AddLockedFile(owner, single);
                                }
                            }
                        }
                    }
                }
            }
        }

        // Fill in names for any PIDs discovered solely via handle scan / FileProcessIdsUsingFileInformation.
        foreach (LockOwnerInfo owner in ownersByPid.Values)
        {
            if (owner.AppName.Length == 0)
            {
                PopulateProcessMetadata(owner);
            }
        }

        List<LockOwnerInfo> list = ownersByPid.Values
            .OrderBy(static o => o.AppName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static o => o.Pid)
            .ToList();

        // Only report folder truncation if the handle scan didn't cover the system handle table.
        bool effectiveTruncated = truncated && handlesInspected == 0;
        return new LockLookupResult(list, scanned, effectiveTruncated, handlesInspected, accessDeniedProcesses);
    }

    internal static string NormalizePathForComparison(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "";
        }

        string p = path.Trim();
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            p = @"\\" + p[8..];
        }
        else if (p.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            p = p[4..];
        }

        p = p.Replace('/', '\\');

        // Trim trailing backslashes except for drive roots like "C:\".
        while (p.Length > 3 && p[^1] == '\\')
        {
            p = p[..^1];
        }

        return p;
    }

    internal static bool PathMatchesTarget(string candidatePath, string normalizedTarget)
    {
        if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(normalizedTarget))
        {
            return false;
        }

        string candidate = NormalizePathForComparison(candidatePath);
        if (string.Equals(candidate, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalizedTarget.EndsWith('\\'))
        {
            return candidate.StartsWith(normalizedTarget, StringComparison.OrdinalIgnoreCase);
        }

        return candidate.Length > normalizedTarget.Length &&
               candidate[normalizedTarget.Length] == '\\' &&
               candidate.StartsWith(normalizedTarget, StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathMatchesAny(string candidatePath, List<string> targets)
    {
        for (int i = 0; i < targets.Count; i++)
        {
            if (PathMatchesTarget(candidatePath, targets[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static LockOwnerInfo GetOrAddOwner(Dictionary<int, LockOwnerInfo> ownersByPid, int pid)
    {
        if (!ownersByPid.TryGetValue(pid, out LockOwnerInfo? owner))
        {
            owner = new LockOwnerInfo
            {
                Pid = pid,
                AppName = "",
                AppType = "Process",
            };
            ownersByPid[pid] = owner;
        }

        return owner;
    }

    private static void AddLockedFile(LockOwnerInfo owner, string filePath)
    {
        string cleaned = NormalizePathForComparison(filePath);
        if (cleaned.Length == 0 || owner.LockedFiles.Count >= MaxLockedFilesPerOwner)
        {
            return;
        }

        if (!owner.LockedFiles.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
        {
            owner.LockedFiles.Add(cleaned);
        }
    }

    private static unsafe (int HandlesInspected, int AccessDeniedProcesses) ScanSystemHandles(
        IntPtr targetHandle,
        int selfPid,
        bool includeSelf,
        List<string> matchTargets,
        Dictionary<int, LockOwnerInfo> ownersByPid,
        CancellationToken token)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            uint bufferSize = 4 * 1024 * 1024;
            const uint maxBufferSize = 64 * 1024 * 1024;
            uint returnLength = 0;
            int status;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                buffer = Marshal.AllocHGlobal((int)bufferSize);
                status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, bufferSize, out returnLength);
                if (status == 0)
                {
                    break;
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (status != StatusInfoLengthMismatch || bufferSize >= maxBufferSize)
                {
                    return (0, 0);
                }

                uint next = returnLength > bufferSize ? returnLength + (1024 * 1024) : bufferSize * 2;
                bufferSize = Math.Min(next, maxBufferSize);
            }

            long handleCountLong = nint.Size == 8 ? Marshal.ReadInt64(buffer) : Marshal.ReadInt32(buffer);
            if (handleCountLong <= 0)
            {
                return (0, 0);
            }

            int entryOffset = nint.Size * 2; // NumberOfHandles + Reserved
            int entrySize = sizeof(SystemHandleTableEntryInfoEx);
            long maxEntries = ((long)bufferSize - entryOffset) / entrySize;
            int count = (int)Math.Min(handleCountLong, maxEntries);
            byte* entriesBase = (byte*)buffer + entryOffset;

            // Find the kernel ObjectTypeIndex for "File" objects by matching our own open targetHandle.
            int fileTypeIndex = -1;
            ulong targetHandleValue = (ulong)targetHandle.ToInt64();
            ulong selfPidUlong = (ulong)selfPid;

            for (int i = 0; i < count; i++)
            {
                SystemHandleTableEntryInfoEx* entry = (SystemHandleTableEntryInfoEx*)(entriesBase + (i * entrySize));
                if ((ulong)entry->UniqueProcessId == selfPidUlong && (ulong)entry->HandleValue == targetHandleValue)
                {
                    fileTypeIndex = entry->ObjectTypeIndex;
                    break;
                }
            }

            if (fileTypeIndex < 0)
            {
                return (0, 0);
            }

            // Group File handles by PID so we OpenProcess each target only once.
            var handlesByPid = new Dictionary<int, List<IntPtr>>();
            for (int i = 0; i < count; i++)
            {
                SystemHandleTableEntryInfoEx* entry = (SystemHandleTableEntryInfoEx*)(entriesBase + (i * entrySize));
                if (entry->ObjectTypeIndex != fileTypeIndex)
                {
                    continue;
                }

                long pidLong = (long)(ulong)entry->UniqueProcessId;
                if (pidLong <= 0 || pidLong > int.MaxValue)
                {
                    continue;
                }

                int pid = (int)pidLong;
                if (!includeSelf && pid == selfPid)
                {
                    continue;
                }

                // Skip our own targetHandle if includeSelf is enabled.
                if (pid == selfPid && (ulong)entry->HandleValue == targetHandleValue)
                {
                    continue;
                }

                if (!handlesByPid.TryGetValue(pid, out List<IntPtr>? list))
                {
                    list = [];
                    handlesByPid[pid] = list;
                }

                list.Add((IntPtr)(long)(ulong)entry->HandleValue);
            }

            // Free the large handle snapshot before looping over processes.
            Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;

            int inspected = 0;
            int accessDenied = 0;
            IntPtr currentProcess = GetCurrentProcess();
            using var queryWorker = new PathQueryWorker();

            foreach ((int pid, List<IntPtr> handles) in handlesByPid)
            {
                token.ThrowIfCancellationRequested();

                IntPtr procHandle = pid == selfPid
                    ? currentProcess
                    : OpenProcess(ProcessDupHandle | ProcessQueryLimitedInformation, false, (uint)pid);

                bool closeProcHandle = pid != selfPid;
                if (procHandle == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    // Retry with minimal DUP_HANDLE right in case QUERY_LIMITED wasn't granted.
                    procHandle = OpenProcess(ProcessDupHandle, false, (uint)pid);
                    if (procHandle == IntPtr.Zero)
                    {
                        if (err == ErrorAccessDenied || Marshal.GetLastWin32Error() == ErrorAccessDenied)
                        {
                            accessDenied++;
                        }

                        continue;
                    }
                }

                try
                {
                    foreach (IntPtr remoteHandle in handles)
                    {
                        token.ThrowIfCancellationRequested();

                        if (!DuplicateHandle(
                            procHandle,
                            remoteHandle,
                            currentProcess,
                            out IntPtr dupHandle,
                            0,
                            false,
                            DuplicateSameAccess))
                        {
                            continue;
                        }

                        inspected++;
                        bool abandoned = false;
                        try
                        {
                            string? resolved = queryWorker.TryQueryDiskPath(dupHandle, HandleQueryTimeoutMs, out abandoned);
                            if (resolved != null && PathMatchesAny(resolved, matchTargets))
                            {
                                LockOwnerInfo owner = GetOrAddOwner(ownersByPid, pid);
                                AddLockedFile(owner, resolved);
                                if (owner.AppName.Length == 0)
                                {
                                    PopulateProcessMetadataFromHandle(owner, procHandle);
                                }
                            }
                        }
                        finally
                        {
                            if (!abandoned)
                            {
                                _ = CloseHandle(dupHandle);
                            }
                        }
                    }
                }
                finally
                {
                    if (closeProcHandle)
                    {
                        _ = CloseHandle(procHandle);
                    }
                }
            }

            return (inspected, accessDenied);
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static unsafe List<int> QueryProcessIdsUsingFile(IntPtr fileHandle)
    {
        var pids = new List<int>();
        int bufferSize = 4096;
        const int maxBufferSize = 1024 * 1024;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            while (bufferSize <= maxBufferSize)
            {
                buffer = Marshal.AllocHGlobal(bufferSize);
                IoStatusBlock iosb = default;
                int status = NtQueryInformationFile(
                    fileHandle,
                    ref iosb,
                    buffer,
                    (uint)bufferSize,
                    FileProcessIdsUsingFileInformation);

                if (status == 0)
                {
                    int pidCount = Marshal.ReadInt32(buffer);
                    int headerSize = nint.Size; // ULONG + padding to ULONG_PTR alignment
                    int maxCount = (bufferSize - headerSize) / nint.Size;
                    int safeCount = Math.Clamp(pidCount, 0, maxCount);

                    byte* listPtr = (byte*)buffer + headerSize;
                    for (int i = 0; i < safeCount; i++)
                    {
                        long pidLong = nint.Size == 8
                            ? Marshal.ReadInt64((IntPtr)(listPtr + (i * 8)))
                            : Marshal.ReadInt32((IntPtr)(listPtr + (i * 4)));
                        if (pidLong > 0 && pidLong <= int.MaxValue)
                        {
                            pids.Add((int)pidLong);
                        }
                    }

                    break;
                }

                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;

                if (status != StatusInfoLengthMismatch && status != StatusBufferOverflow)
                {
                    break;
                }

                bufferSize *= 2;
            }
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return pids;
    }

    private static string? QueryFinalPath(IntPtr handle)
    {
        uint len = GetFinalPathNameByHandleW(handle, null, 0, VolumeNameDos);
        if (len == 0 || len > 32768)
        {
            return null;
        }

        char[] buf = new char[len + 1];
        uint written = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, VolumeNameDos);
        if (written == 0 || written >= buf.Length)
        {
            return null;
        }

        return new string(buf, 0, (int)written);
    }

    private static void PopulateProcessMetadata(LockOwnerInfo owner)
    {
        IntPtr procHandle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)owner.Pid);
        if (procHandle != IntPtr.Zero)
        {
            try
            {
                PopulateProcessMetadataFromHandle(owner, procHandle);
                if (owner.AppName.Length > 0)
                {
                    return;
                }
            }
            finally
            {
                _ = CloseHandle(procHandle);
            }
        }

        try
        {
            using var proc = Process.GetProcessById(owner.Pid);
            owner.AppName = string.IsNullOrWhiteSpace(proc.ProcessName) ? $"PID {owner.Pid}" : proc.ProcessName;
        }
        catch
        {
            owner.AppName = $"PID {owner.Pid}";
        }
    }

    private static void PopulateProcessMetadataFromHandle(LockOwnerInfo owner, IntPtr procHandle)
    {
        char[] buf = new char[512];
        uint size = (uint)buf.Length;
        if (QueryFullProcessImageNameW(procHandle, 0, buf, ref size) && size > 0)
        {
            string exePath = new string(buf, 0, (int)size);
            string fileName = Path.GetFileName(exePath);
            owner.AppName = SystemSampler.NormalizeProcessName(fileName);
        }
    }

    private static List<int> QueryRmBatch(string[] files, Dictionary<int, LockOwnerInfo> ownersByPid, int excludePid)
    {
        var hitPids = new List<int>();
        string sessionKey = Guid.NewGuid().ToString("N");
        if (RmStartSession(out uint sessionHandle, 0, sessionKey) != 0)
        {
            return hitPids;
        }

        try
        {
            if (RmRegisterResources(sessionHandle, (uint)files.Length, files, 0, null, 0, null) != 0)
            {
                return hitPids;
            }

            uint needed = 0;
            uint count = 0;
            uint reasons = 0;
            int rc = RmGetList(sessionHandle, out needed, ref count, null, ref reasons);
            if (rc != ErrorMoreData || needed == 0)
            {
                return hitPids;
            }

            var processInfo = new RmProcessInfo[needed];
            count = needed;
            rc = RmGetList(sessionHandle, out needed, ref count, processInfo, ref reasons);
            if (rc != 0)
            {
                return hitPids;
            }

            for (int i = 0; i < count && i < processInfo.Length; i++)
            {
                RmProcessInfo info = processInfo[i];
                int pid = info.Process.DwProcessId;
                if (pid <= 0 || pid == excludePid)
                {
                    continue;
                }

                hitPids.Add(pid);
                LockOwnerInfo owner = GetOrAddOwner(ownersByPid, pid);
                if (!string.IsNullOrWhiteSpace(info.StrAppName))
                {
                    owner.AppName = info.StrAppName;
                }

                owner.AppType = info.ApplicationType switch
                {
                    1 => "Main Window",
                    2 => "Window App",
                    3 => "Service",
                    4 => "Explorer",
                    5 => "Console",
                    1000 => "Critical",
                    _ => "Process",
                };

                if (!string.IsNullOrWhiteSpace(info.StrServiceShortName))
                {
                    owner.ServiceName = info.StrServiceShortName;
                }
            }
        }
        finally
        {
            _ = RmEndSession(sessionHandle);
        }

        return hitPids;
    }

    /// <summary>
    /// Runs potentially blocking handle queries (GetFileType + GetFinalPathNameByHandleW) on a reusable
    /// background thread so synchronous named pipes or stalled drivers cannot hang the scan.
    /// </summary>
    private sealed class PathQueryWorker : IDisposable
    {
        private WorkerSlot? _slot;
        private int _abandonedCount;

        public string? TryQueryDiskPath(IntPtr handle, int timeoutMs, out bool abandoned)
        {
            abandoned = false;
            WorkerSlot? slot = _slot;
            if (slot == null)
            {
                if (_abandonedCount >= MaxAbandonedWorkers)
                {
                    return null;
                }

                slot = new WorkerSlot();
                _slot = slot;
            }

            slot.Done.Reset();
            slot.Handle = handle;
            slot.Result = null;
            slot.Request.Set();

            if (slot.Done.Wait(timeoutMs))
            {
                return slot.Result;
            }

            // Worker is stuck inside a blocking kernel call (e.g. synchronous named pipe).
            // Abandon both the worker slot and the handle rather than blocking on CloseHandle.
            abandoned = true;
            _slot = null;
            _abandonedCount++;
            return null;
        }

        public void Dispose()
        {
            WorkerSlot? slot = _slot;
            _slot = null;
            slot?.Stop();
        }

        private sealed class WorkerSlot
        {
            public readonly AutoResetEvent Request = new(false);
            public readonly ManualResetEventSlim Done = new(false);
            private volatile bool _stop;
            public IntPtr Handle;
            public string? Result;

            public WorkerSlot()
            {
                var thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "Iris.LockPathQuery",
                };
                thread.Start();
            }

            private void Run()
            {
                while (true)
                {
                    Request.WaitOne();
                    if (_stop)
                    {
                        Done.Set();
                        return;
                    }

                    IntPtr h = Handle;
                    string? path = null;
                    try
                    {
                        if (GetFileType(h) == FileTypeDisk)
                        {
                            path = QueryFinalPath(h);
                        }
                    }
                    catch
                    {
                        path = null;
                    }

                    Result = path;
                    Done.Set();
                }
            }

            public void Stop()
            {
                _stop = true;
                Request.Set();
                // Do not block Dispose indefinitely if a worker was somehow hung.
                _ = Done.Wait(20);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleTableEntryInfoEx
    {
        public IntPtr Object;
        public UIntPtr UniqueProcessId;
        public UIntPtr HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmFileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int DwProcessId;
        public RmFileTime ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
        public string StrAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
        public string StrServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        uint systemInformationLength,
        out uint returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(
        IntPtr fileHandle,
        ref IoStatusBlock ioStatusBlock,
        IntPtr fileInformation,
        uint length,
        int fileInformationClass);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr hSourceProcessHandle,
        IntPtr hSourceHandle,
        IntPtr hTargetProcessHandle,
        out IntPtr lpTargetHandle,
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwOptions);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        IntPtr hFile,
        [Out] char[]? lpszFilePath,
        uint cchFilePath,
        uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFileNames,
        uint nApplications,
        IntPtr[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RmProcessInfo[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);
}
