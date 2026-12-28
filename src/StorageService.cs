using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Iris.Cushty;

public sealed class DriveSummary
{
    public string Name { get; init; } = "";
    public string RootPath { get; init; } = "";
    public string Label { get; init; } = "";
    public ulong TotalBytes { get; init; }
    public ulong FreeBytes { get; init; }
    public ulong UsedBytes => TotalBytes >= FreeBytes ? TotalBytes - FreeBytes : 0;
    public float UsedFraction => TotalBytes > 0 ? Math.Clamp((float)((double)UsedBytes / TotalBytes), 0f, 1f) : 0f;
}

public sealed class DiskNode
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public bool IsDirectory { get; init; }
    public ulong SizeBytes { get; set; }
    public ulong FileCount { get; set; }
    public DiskNode? Parent { get; set; }
    public List<DiskNode> Children { get; } = [];
}

public readonly record struct TreemapTile(
    DiskNode Node,
    float X,
    float Y,
    float Width,
    float Height,
    int ColorIndex);

public sealed class BenchmarkPhaseRow
{
    public string Label { get; init; } = "";
    public string Pattern { get; init; } = "";
    public int BlockSize { get; init; }
    public bool IsWrite { get; init; }
    public double ThroughputMbps { get; init; }
    public double Iops { get; init; }
    public long DurationMs { get; init; }
    public bool Unbuffered { get; init; }
}

/// <summary>
/// Pure C# AOT-safe parallel disk space analyzer, squarified treemap layout, and unbuffered benchmark engine.
/// </summary>
public sealed class StorageService
{
    private const int MaxParallelScanWorkers = 8;
    private const int LargeBlockSize = 1024 * 1024; // 1 MB
    private const int SmallBlockSize = 4 * 1024;    // 4 KB
    private const int SectorAlignment = 4096;
    private const FileOptions FileFlagNoBuffering = (FileOptions)0x20000000;

    public List<DriveSummary> Drives { get; } = [];

    public static Task<List<DriveSummary>> LoadDrivesAsync(bool includeNetworkDrives = true)
    {
        return Task.Run(() =>
        {
            DriveInfo[] all;
            try
            {
                all = DriveInfo.GetDrives();
            }
            catch
            {
                return new List<DriveSummary>();
            }

            var results = new DriveSummary?[all.Length];
            var tasks = new Task[all.Length];

            for (int i = 0; i < all.Length; i++)
            {
                int index = i;
                DriveInfo info = all[i];
                tasks[i] = Task.Run(() =>
                {
                    try
                    {
                        DriveType type = info.DriveType;
                        if (type == DriveType.Network && !includeNetworkDrives)
                        {
                            return;
                        }

                        if (!info.IsReady)
                        {
                            return;
                        }

                        string label = "";
                        try
                        {
                            label = info.VolumeLabel;
                        }
                        catch
                        {
                            // Ignore.
                        }

                        ulong total = (ulong)Math.Max(0, info.TotalSize);
                        ulong free = (ulong)Math.Max(0, info.AvailableFreeSpace);

                        results[index] = new DriveSummary
                        {
                            Name = info.Name.TrimEnd('\\'),
                            RootPath = info.RootDirectory.FullName,
                            Label = string.IsNullOrWhiteSpace(label) ? type.ToString() : label,
                            TotalBytes = total,
                            FreeBytes = free,
                        };
                    }
                    catch
                    {
                        // Offline or inaccessible drive; skip cleanly.
                    }
                });
            }

            try
            {
                Task.WaitAll(tasks, TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Keep whatever drives completed in time.
            }

            var list = new List<DriveSummary>(all.Length);
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] is DriveSummary summary)
                {
                    list.Add(summary);
                }
            }

            return list;
        });
    }

    public void ApplyDrives(List<DriveSummary> drives)
    {
        Drives.Clear();
        Drives.AddRange(drives);
    }

    public static async Task<DiskNode> ScanDirectoryAsync(
        string rootPath,
        int maxDepth,
        bool includeHidden,
        Action<long, long> onProgress,
        CancellationToken token)
    {
        long filesScanned = 0;
        long bytesScanned = 0;
        long lastReportMs = Environment.TickCount64;
        int workers = Math.Clamp(Environment.ProcessorCount, 2, MaxParallelScanWorkers);
        using var gate = new SemaphoreSlim(workers - 1, workers - 1);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | (includeHidden
                ? FileAttributes.None
                : (FileAttributes.Hidden | FileAttributes.System)),
        };

        async Task<DiskNode> ScanAsync(string path, int depth, DiskNode? parent)
        {
            token.ThrowIfCancellationRequested();
            var di = new DirectoryInfo(path);
            var node = new DiskNode
            {
                Name = di.Name.Length == 0 ? di.FullName : di.Name,
                FullPath = di.FullName,
                IsDirectory = true,
                Parent = parent,
            };

            const int maxChildren = 120;
            var largest = new PriorityQueue<DiskNode, ulong>();
            List<Task<DiskNode>>? pending = null;

            bool Fits(ulong size) => size > 0 &&
                (largest.Count < maxChildren || size > largest.Peek().SizeBytes);

            void Include(DiskNode child)
            {
                // Counts cover the whole scan, even for zero-byte or omitted children.
                node.SizeBytes += child.SizeBytes;
                node.FileCount += child.FileCount;
                if (Fits(child.SizeBytes))
                {
                    if (largest.Count == maxChildren)
                    {
                        largest.Dequeue();
                    }

                    largest.Enqueue(child, child.SizeBytes);
                }
            }

            async Task<DiskNode> ScanWorkerAsync(string subPath)
            {
                try
                {
                    return await ScanAsync(subPath, depth + 1, node).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }

            try
            {
                foreach (FileSystemInfo entry in di.EnumerateFileSystemInfos("*", options))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry is DirectoryInfo subDir)
                    {
                        if (depth >= maxDepth)
                        {
                            continue;
                        }

                        // Reserve before scheduling. A worker must never wait for a
                        // descendant that needs its slot to start.
                        if (depth <= 1 && gate.Wait(0))
                        {
                            pending ??= [];
                            pending.Add(Task.Run(() => ScanWorkerAsync(subDir.FullName)));
                            if (pending.Count >= workers)
                            {
                                Task<DiskNode> done = await Task.WhenAny(pending).ConfigureAwait(false);
                                pending.Remove(done);
                                Include(await done.ConfigureAwait(false));
                            }
                        }
                        else
                        {
                            Include(await ScanAsync(subDir.FullName, depth + 1, node).ConfigureAwait(false));
                        }

                        continue;
                    }

                    if (entry is not FileInfo file)
                    {
                        continue;
                    }

                    ulong len;
                    try
                    {
                        len = (ulong)Math.Max(0, file.Length);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    if (depth <= 2 && Fits(len))
                    {
                        Include(new DiskNode
                        {
                            Name = file.Name,
                            FullPath = file.FullName,
                            SizeBytes = len,
                            FileCount = 1,
                            Parent = node,
                        });
                    }
                    else
                    {
                        node.SizeBytes += len;
                        node.FileCount++;
                    }

                    Interlocked.Increment(ref filesScanned);
                    Interlocked.Add(ref bytesScanned, (long)len);
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastReportMs);
                    if (now - prev >= 120 && Interlocked.CompareExchange(ref lastReportMs, now, prev) == prev)
                    {
                        onProgress(Volatile.Read(ref filesScanned), Volatile.Read(ref bytesScanned));
                    }
                }
            }
            catch (Exception ex) when (depth > 0 && (ex is IOException or UnauthorizedAccessException))
            {
                // A subdirectory can disappear while it is being enumerated.
            }
            finally
            {
                // Join even on cancellation so no worker outlives the gate or reports late progress.
                if (pending != null)
                {
                    foreach (DiskNode child in await Task.WhenAll(pending).ConfigureAwait(false))
                    {
                        Include(child);
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            while (largest.TryDequeue(out DiskNode? child, out _))
            {
                node.Children.Add(child);
            }

            node.Children.Reverse();
            return node;
        }

        DiskNode root = await Task.Run(() => ScanAsync(rootPath, 0, null), token).ConfigureAwait(false);
        onProgress(Volatile.Read(ref filesScanned), Volatile.Read(ref bytesScanned));
        return root;
    }

    public static List<TreemapTile> ComputeTreemap(DiskNode node, float width, float height, int maxTiles = 28)
    {
        var tiles = new List<TreemapTile>();
        if (node.Children.Count == 0 || width < 24 || height < 24)
        {
            return tiles;
        }

        var items = new List<DiskNode>();
        ulong totalSize = 0;
        for (int i = 0; i < node.Children.Count && items.Count < maxTiles; i++)
        {
            DiskNode child = node.Children[i];
            if (child.SizeBytes == 0)
            {
                continue;
            }

            items.Add(child);
            totalSize += child.SizeBytes;
        }

        if (items.Count == 0 || totalSize == 0)
        {
            return tiles;
        }

        LayoutSlice(items, 0, items.Count, 0f, 0f, width, height, totalSize, tiles);
        return tiles;
    }

    private static void LayoutSlice(
        List<DiskNode> items,
        int start,
        int end,
        float x,
        float y,
        float w,
        float h,
        ulong sum,
        List<TreemapTile> output)
    {
        int count = end - start;
        if (count <= 0 || sum == 0 || w <= 2 || h <= 2)
        {
            return;
        }

        if (count == 1)
        {
            output.Add(new TreemapTile(items[start], x, y, w, h, start));
            return;
        }

        ulong half = sum / 2;
        ulong leftSum = 0;
        int split = start;
        for (int i = start; i < end - 1; i++)
        {
            leftSum += items[i].SizeBytes;
            split = i + 1;
            if (leftSum >= half)
            {
                break;
            }
        }

        ulong rightSum = sum - leftSum;
        float ratio = Math.Clamp((float)((double)leftSum / sum), 0.05f, 0.95f);

        if (w >= h)
        {
            float leftW = w * ratio;
            LayoutSlice(items, start, split, x, y, leftW, h, leftSum, output);
            LayoutSlice(items, split, end, x + leftW, y, w - leftW, h, rightSum, output);
        }
        else
        {
            float topH = h * ratio;
            LayoutSlice(items, start, split, x, y, w, topH, leftSum, output);
            LayoutSlice(items, split, end, x, y + topH, w, h - topH, rightSum, output);
        }
    }

    public static unsafe Task<List<BenchmarkPhaseRow>> RunBenchmarkAsync(
        string folderPath,
        int sizeMb,
        Action<string, float> onProgress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            if (!Directory.Exists(folderPath))
            {
                throw new DirectoryNotFoundException("Enter a valid existing target folder.");
            }

            long largeTotal = (long)Math.Clamp(sizeMb, 32, 512) * 1024L * 1024L;
            long smallTotal = Math.Clamp(largeTotal / 16, 4L * 1024L * 1024L, 12L * 1024L * 1024L);

            // Need room for both tempFile and copyFile plus 64 MB safety headroom.
            EnsureFreeSpace(folderPath, (largeTotal * 2) + (64L * 1024L * 1024L));

            string tempFile = Path.Combine(folderPath, $".iris-bench-{Guid.NewGuid():N}.tmp");
            string copyFile = Path.Combine(folderPath, $".iris-bench-copy-{Guid.NewGuid():N}.tmp");
            bool createdSource = false;
            bool createdCopy = false;
            var results = new List<BenchmarkPhaseRow>(9);

            byte* alignedPtr = (byte*)NativeMemory.AlignedAlloc((nuint)LargeBlockSize, SectorAlignment);
            if (alignedPtr == null)
            {
                throw new OutOfMemoryException("Failed to allocate aligned benchmark buffer.");
            }

            try
            {
                var rng = new Random(42);
                new Span<byte>(alignedPtr, LargeBlockSize).Fill(0x5A);
                for (int i = 0; i < LargeBlockSize; i += 64)
                {
                    alignedPtr[i] = (byte)rng.Next(0, 256);
                }

                var specs = new (string Label, string Pattern, bool IsWrite, int BlockSize, long TotalBytes, int MaxMs)[]
                {
                    ("Seq Write (1 MB)",  "SEQ",  true,  LargeBlockSize, largeTotal, 15_000),
                    ("Seq Read (1 MB)",   "SEQ",  false, LargeBlockSize, largeTotal, 15_000),
                    ("Rand Write (1 MB)", "RAND", true,  LargeBlockSize, largeTotal, 15_000),
                    ("Rand Read (1 MB)",  "RAND", false, LargeBlockSize, largeTotal, 15_000),
                    ("Seq Write (4 KB)",  "SEQ",  true,  SmallBlockSize, smallTotal, 3_500),
                    ("Seq Read (4 KB)",   "SEQ",  false, SmallBlockSize, smallTotal, 3_500),
                    ("Rand Write (4 KB)", "RAND", true,  SmallBlockSize, smallTotal, 3_500),
                    ("Rand Read (4 KB)",  "RAND", false, SmallBlockSize, smallTotal, 3_500),
                };

                // Keep the same handle across phases. Reopening for exclusive writes can
                // race scanners or delayed handle release on a network share.
                using var source = OpenBenchmarkFile(tempFile, token, out bool direct);
                createdSource = true;
                for (int i = 0; i < specs.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var spec = specs[i];
                    float pct = (i + 0.1f) / (specs.Length + 1);
                    onProgress($"{spec.Label}…", pct);

                    BenchmarkPhaseRow row = RunPhase(
                        source, direct,
                        spec.Label,
                        spec.Pattern,
                        spec.IsWrite,
                        spec.BlockSize,
                        spec.TotalBytes,
                        largeTotal,
                        alignedPtr,
                        spec.MaxMs,
                        token);
                    results.Add(row);
                }

                // 9. Cancellable streaming file copy phase (checks CancellationToken every 1 MB chunk)
                token.ThrowIfCancellationRequested();
                onProgress("File Copy (same drive)…", 0.9f);
                source.Position = 0;
                var copySw = new Stopwatch();
                long copiedBytes = 0;
                long copyOps = 0;
                var copyBuf = new Span<byte>(alignedPtr, LargeBlockSize);
                using (var dst = new FileStream(copyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, LargeBlockSize, FileOptions.SequentialScan))
                {
                    createdCopy = true;
                    copySw.Start();
                    int read;
                    while ((read = source.Read(copyBuf)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        dst.Write(copyBuf[..read]);
                        copiedBytes += read;
                        copyOps++;
                    }

                    dst.Flush(true);
                }

                copySw.Stop();
                results.Add(MakePhase("File Copy (same drive)", "COPY", copiedBytes, Math.Max(1, copyOps), copySw.ElapsedMilliseconds, unbuffered: false));

                onProgress("Benchmark complete", 1f);
            }
            finally
            {
                NativeMemory.AlignedFree(alignedPtr);
                if (createdSource) TryDelete(tempFile);
                if (createdCopy) TryDelete(copyFile);
            }

            return results;
        }, token);
    }

    private static unsafe BenchmarkPhaseRow RunPhase(
        FileStream fs,
        bool unbuffered,
        string label,
        string pattern,
        bool isWrite,
        int blockSize,
        long totalBytes,
        long fileExtentBytes,
        byte* alignedBuffer,
        int maxDurationMs,
        CancellationToken token)
    {
        fs.Position = 0;
        long ops = Math.Max(1, totalBytes / blockSize);
        long maxOffsetBlocks = Math.Max(1, fileExtentBytes / blockSize);
        var rng = new Random(1337 + blockSize);
        var buffer = new Span<byte>(alignedBuffer, blockSize);
        var readBuffer = new ReadOnlySpan<byte>(alignedBuffer, blockSize);
        long bytesDone = 0;
        long opsDone = 0;

        var sw = Stopwatch.StartNew();
        for (long i = 0; i < ops; i++)
        {
            token.ThrowIfCancellationRequested();

            if (pattern == "RAND")
            {
                long pos = rng.NextInt64(0, maxOffsetBlocks) * blockSize;
                fs.Seek(pos, SeekOrigin.Begin);
            }

            if (isWrite)
            {
                fs.Write(readBuffer);
                bytesDone += blockSize;
            }
            else
            {
                int read = fs.Read(buffer);
                if (read <= 0)
                {
                    break;
                }

                bytesDone += read;
            }

            opsDone++;

            if (opsDone >= 16 && sw.ElapsedMilliseconds >= maxDurationMs)
            {
                break;
            }
        }

        if (isWrite)
        {
            fs.Flush(true);
        }

        sw.Stop();
        return MakePhase(label, pattern, bytesDone, opsDone, sw.ElapsedMilliseconds, unbuffered, blockSize, isWrite);
    }

    private static FileStream OpenBenchmarkFile(string path, CancellationToken token, out bool direct)
    {
        direct = OperatingSystem.IsWindows();
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var options = direct ? FileFlagNoBuffering | FileOptions.WriteThrough : FileOptions.None;
                // Disable managed buffering so 4 KB and 1 MB operations use the aligned buffer.
                return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1, options);
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                if (attempt >= 4)
                {
                    throw;
                }

                token.WaitHandle.WaitOne(100 << attempt);
            }
            catch (Exception ex) when (direct && (ex is ArgumentException or NotSupportedException ||
                ex is IOException && (ex.HResult & 0xffff) is 1 or 50 or 87))
            {
                direct = false;
            }
        }
    }

    internal static bool IsSharingViolation(IOException ex) =>
        OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33;

    private static BenchmarkPhaseRow MakePhase(string label, string pattern, long bytes, long ops, long elapsedMs, bool unbuffered, int blockSize = 0, bool isWrite = false)
    {
        double secs = Math.Max(0.001, elapsedMs / 1000.0);
        return new BenchmarkPhaseRow
        {
            Label = label,
            Pattern = pattern,
            BlockSize = blockSize,
            IsWrite = isWrite,
            ThroughputMbps = (bytes / (1024.0 * 1024.0)) / secs,
            Iops = ops / secs,
            DurationMs = elapsedMs,
            Unbuffered = unbuffered,
        };
    }

    private static void EnsureFreeSpace(string folderPath, long requiredBytes)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(folderPath));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
            {
                double needMb = requiredBytes / (1024.0 * 1024.0);
                double availMb = drive.AvailableFreeSpace / (1024.0 * 1024.0);
                throw new IOException($"Not enough free space on {drive.Name} (need {needMb:0} MB, have {availMb:0} MB).");
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore metadata failure on virtual/network paths and let file creation validate.
        }
    }

    private static void TryDelete(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException ex) when (IsSharingViolation(ex) && attempt < 3)
            {
                Thread.Sleep(50 << attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cleanup is best effort and must not mask the original error.
                return;
            }
        }
    }
}
