using System.Globalization;
using System.Runtime.InteropServices;

namespace Iris.Cushty;

/// <summary>
/// Pure C# AOT-safe Windows PDH GPU sampler using "\GPU Engine(*engtype_3D)\Utilization Percentage".
/// Computes both total system GPU % and per-process GPU % in a single query.
/// Safely degrades to null/empty on Cloud PCs or VMs without GPU counters.
/// </summary>
public sealed class GpuSampler : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    private bool _initialized;
    private bool _available;
    private bool _primed;
    private nint _query;
    private nint _counter;
    private byte[] _buffer = new byte[16 * 1024];

    public float? TotalPercent { get; private set; }
    public Dictionary<int, float> ByPid { get; } = new();

    internal readonly record struct DxgiAdapterInfo(
        string Description,
        uint VendorId,
        uint DeviceId,
        uint SubSysId,
        uint Revision,
        ulong DedicatedVideoMemory,
        ulong DedicatedSystemMemory,
        ulong SharedSystemMemory,
        long AdapterLuid,
        uint Flags,
        bool IsSoftware);

    /// <summary>
    /// Detects whether the primary D3D/DXGI adapter is a software rasterizer (e.g. Microsoft Basic Render Driver / WARP on Windows 365 Cloud PCs).
    /// </summary>
    public static bool IsSoftwareAdapter()
    {
        List<DxgiAdapterInfo> adapters = EnumerateAdapters(maxAdapters: 1);
        return adapters.Count > 0 && adapters[0].IsSoftware;
    }

    /// <summary>
    /// Enumerates DXGI graphics adapters (AOT-safe COM vtable calls, no WMI/SetupAPI).
    /// </summary>
    internal static List<DxgiAdapterInfo> EnumerateAdapters(uint maxAdapters = 64)
    {
        var result = new List<DxgiAdapterInfo>();
        if (!OperatingSystem.IsWindows() || maxAdapters == 0)
        {
            return result;
        }

        try
        {
            Guid iidFactory = new("770AAE78-F26F-4DBA-A829-253C83D1B387"); // IDXGIFactory1
            if (CreateDXGIFactory1(ref iidFactory, out nint factory) != 0 || factory == 0)
            {
                return result;
            }

            try
            {
                // IDXGIFactory1::EnumAdapters1 is vtable slot 12.
                unsafe
                {
                    nint* vtbl = *(nint**)factory;
                    var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)vtbl[12];
                    for (uint index = 0; index < maxAdapters; index++)
                    {
                        if (enumAdapters1(factory, index, out nint adapter) != 0 || adapter == 0)
                        {
                            break;
                        }

                        try
                        {
                            // IDXGIAdapter1::GetDesc1 is vtable slot 10.
                            nint* adapterVtbl = *(nint**)adapter;
                            var getDesc1 = (delegate* unmanaged[Stdcall]<nint, out DxgiAdapterDesc1, int>)adapterVtbl[10];
                            if (getDesc1(adapter, out DxgiAdapterDesc1 desc) == 0)
                            {
                                const uint DxgiAdapterFlagSoftware = 2;
                                // Microsoft Basic Render Driver: VendorId 0x1414, DeviceId 0x008C, or DXGI_ADAPTER_FLAG_SOFTWARE.
                                bool isSoftware = (desc.Flags & DxgiAdapterFlagSoftware) != 0 ||
                                                  (desc.VendorId == 0x1414 && desc.DeviceId == 0x008C);

                                ReadOnlySpan<char> descSpan = MemoryMarshal.CreateReadOnlySpan(ref desc.Description[0], 128);
                                int nullIdx = descSpan.IndexOf('\0');
                                string name = (nullIdx >= 0 ? descSpan[..nullIdx] : descSpan).Trim().ToString();

                                result.Add(new DxgiAdapterInfo(
                                    name,
                                    desc.VendorId,
                                    desc.DeviceId,
                                    desc.SubSysId,
                                    desc.Revision,
                                    desc.DedicatedVideoMemory,
                                    desc.DedicatedSystemMemory,
                                    desc.SharedSystemMemory,
                                    desc.AdapterLuid,
                                    desc.Flags,
                                    isSoftware));
                            }
                        }
                        finally
                        {
                            nint* adapterVtbl = *(nint**)adapter;
                            var release = (delegate* unmanaged[Stdcall]<nint, uint>)adapterVtbl[2];
                            _ = release(adapter);
                        }
                    }
                }
            }
            finally
            {
                unsafe
                {
                    nint* vtbl = *(nint**)factory;
                    var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
                    _ = release(factory);
                }
            }
        }
        catch
        {
            // Fall back safely if DXGI enumeration fails.
        }

        return result;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    public void Sample()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (!_initialized)
        {
            _initialized = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Initialize();
            sw.Stop();
            StartupMetrics.GpuPdhInitMs = sw.ElapsedMilliseconds;
        }

        if (!_available)
        {
            return;
        }

        ByPid.Clear();

        try
        {
            if (PdhCollectQueryData(_query) != 0)
            {
                return;
            }

            if (!_primed)
            {
                _primed = true;
                return;
            }

            uint bufferSize = (uint)_buffer.Length;
            uint itemCount = 0;
            uint status;

            unsafe
            {
                fixed (byte* ptr = _buffer)
                {
                    status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, out itemCount, (nint)ptr);
                }

                if (status == PdhMoreData && bufferSize > 0 && bufferSize <= 16 * 1024 * 1024)
                {
                    _buffer = new byte[bufferSize + 4096];
                    bufferSize = (uint)_buffer.Length;
                    fixed (byte* ptr = _buffer)
                    {
                        status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, out itemCount, (nint)ptr);
                    }
                }

                if (status != 0 || itemCount == 0)
                {
                    TotalPercent = 0f;
                    return;
                }

                uint maxItems = bufferSize / (uint)sizeof(PdhFmtCounterValueItemW);
                uint safeCount = Math.Min(itemCount, maxItems);

                double total = 0;
                fixed (byte* ptr = _buffer)
                {
                    var items = (PdhFmtCounterValueItemW*)ptr;
                    for (uint i = 0; i < safeCount; i++)
                    {
                        PdhFmtCounterValueItemW item = items[i];
                        if (item.FmtValue.CStatus != 0)
                        {
                            continue;
                        }

                        double pct = item.FmtValue.DoubleValue;
                        if (pct <= 0 || double.IsNaN(pct) || double.IsInfinity(pct))
                        {
                            continue;
                        }

                        total += pct;

                        if (item.SzName != 0)
                        {
                            ReadOnlySpan<char> name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)item.SzName);
                            int pid = ParsePid(name);
                            if (pid > 0)
                            {
                                ByPid.TryGetValue(pid, out float existing);
                                ByPid[pid] = Math.Clamp(existing + (float)pct, 0f, 100f);
                            }
                        }
                    }
                }

                TotalPercent = (float)Math.Clamp(total, 0.0, 100.0);
            }
        }
        catch
        {
            // Keep running cleanly without GPU stats if PDH errors transiently.
        }
    }

    private void Initialize()
    {
        try
        {
            if (PdhOpenQueryW(null, 0, out _query) != 0)
            {
                return;
            }

            if (PdhAddEnglishCounterW(_query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", 0, out _counter) == 0)
            {
                _available = true;
            }
            else
            {
                _ = PdhCloseQuery(_query);
                _query = 0;
            }
        }
        catch
        {
            if (_query != 0)
            {
                try
                {
                    _ = PdhCloseQuery(_query);
                }
                catch
                {
                    // Ignore.
                }

                _query = 0;
            }

            _available = false;
        }
    }

    /// <summary>Extracts PID from PDH instance name "pid_12345_luid_..." with zero allocations.</summary>
    internal static int ParsePid(ReadOnlySpan<char> instanceName)
    {
        const string prefix = "pid_";
        if (!instanceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        ReadOnlySpan<char> rest = instanceName[prefix.Length..];
        int underscore = rest.IndexOf('_');
        ReadOnlySpan<char> pidSpan = underscore > 0 ? rest[..underscore] : rest;
        return int.TryParse(pidSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) ? pid : 0;
    }

    public void Dispose()
    {
        if (_query != 0)
        {
            try
            {
                _ = PdhCloseQuery(_query);
            }
            catch
            {
                // Ignore.
            }

            _query = 0;
            _available = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueDouble
    {
        public uint CStatus;
        public uint Padding;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItemW
    {
        public nint SzName;
        public PdhFmtCounterValueDouble FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(
        nint hCounter, uint dwFormat, ref uint lpdwBufferSize, out uint lpdwItemCount, nint itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint hQuery);
}
