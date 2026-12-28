using System.Runtime.InteropServices;

namespace Iris.Cushty;

public sealed class LockOwnerInfo
{
    public int Pid { get; init; }
    public string AppName { get; init; } = "";
    public string AppType { get; init; } = "Unknown";
    public string? ServiceName { get; init; }
    public List<string> LockedFiles { get; } = [];
}

/// <summary>
/// Pure C# AOT-safe Windows Restart Manager wrapper to identify processes locking a file or folder,
/// including per-owner locked file attribution.
/// </summary>
public static class LockFinderService
{
    private const int MaxFolderFiles = 512;
    private const int MaxLockedFilesPerOwner = 8;
    private const int RmBatchSize = 32;
    private const int ErrorMoreData = 234;
    private const int CchRmMaxAppName = 255;
    private const int CchRmMaxSvcName = 63;

    public static Task<(List<LockOwnerInfo> Owners, int Scanned, bool Truncated)> FindLockersAsync(
        string rawPath,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            var ownersByPid = new Dictionary<int, LockOwnerInfo>();
            int scanned = 0;
            bool truncated = false;

            if (!OperatingSystem.IsWindows())
            {
                return (new List<LockOwnerInfo>(), 0, false);
            }

            string path = Path.GetFullPath(rawPath.Trim().Trim('"').Trim());
            var files = new List<string>();

            if (File.Exists(path))
            {
                files.Add(path);
            }
            else if (Directory.Exists(path))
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
                    foreach (string file in Directory.EnumerateFiles(path, "*", options))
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
                    // Return whatever we collected before any I/O error.
                }
            }
            else
            {
                throw new FileNotFoundException("File or folder not found.", path);
            }

            for (int offset = 0; offset < files.Count; offset += RmBatchSize)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(RmBatchSize, files.Count - offset);
                string[] batch = files.GetRange(offset, count).ToArray();
                scanned += count;
                var batchOwners = QueryBatch(batch, ownersByPid);

                // Attribute individual locked files when a batch finds owners.
                if (batchOwners.Count > 0)
                {
                    if (batch.Length == 1)
                    {
                        foreach (int pid in batchOwners)
                        {
                            AddLockedFile(ownersByPid, pid, batch[0]);
                        }
                    }
                    else
                    {
                        int probes = Math.Min(batch.Length, 24);
                        for (int i = 0; i < probes; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            string single = batch[i];
                            foreach (int pid in QueryBatch([single], ownersByPid))
                            {
                                AddLockedFile(ownersByPid, pid, single);
                            }
                        }
                    }
                }
            }

            var list = ownersByPid.Values.OrderBy(static o => o.AppName, StringComparer.OrdinalIgnoreCase).ToList();
            return (list, scanned, truncated);
        }, token);
    }

    private static void AddLockedFile(Dictionary<int, LockOwnerInfo> ownersByPid, int pid, string filePath)
    {
        if (ownersByPid.TryGetValue(pid, out LockOwnerInfo? owner) &&
            owner.LockedFiles.Count < MaxLockedFilesPerOwner &&
            !owner.LockedFiles.Contains(filePath, StringComparer.OrdinalIgnoreCase))
        {
            owner.LockedFiles.Add(filePath);
        }
    }

    private static List<int> QueryBatch(string[] files, Dictionary<int, LockOwnerInfo> ownersByPid)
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
                if (pid <= 0)
                {
                    continue;
                }

                hitPids.Add(pid);
                if (!ownersByPid.ContainsKey(pid))
                {
                    ownersByPid[pid] = new LockOwnerInfo
                    {
                        Pid = pid,
                        AppName = string.IsNullOrWhiteSpace(info.StrAppName) ? $"PID {pid}" : info.StrAppName,
                        AppType = info.ApplicationType switch
                        {
                            1 => "Main Window",
                            2 => "Window App",
                            3 => "Service",
                            4 => "Explorer",
                            5 => "Console",
                            1000 => "Critical",
                            _ => "Process",
                        },
                        ServiceName = string.IsNullOrWhiteSpace(info.StrServiceShortName) ? null : info.StrServiceShortName,
                    };
                }
            }
        }
        finally
        {
            _ = RmEndSession(sessionHandle);
        }

        return hitPids;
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
