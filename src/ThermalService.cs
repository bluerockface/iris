using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Iris.Cushty;

public enum ThermalSensorKind
{
    Gpu,
    Apu,
    ThermalZone,
}

public sealed record ThermalReading(
    string Id,
    string Name,
    string Source,
    ThermalSensorKind Kind,
    float TempC,
    uint? MatchVendorId = null,
    uint? MatchDeviceId = null,
    float? PowerWatts = null,
    float? FanPercent = null,
    float? UtilPercent = null,
    float? SecondaryTempC = null,
    string? SecondaryLabel = null);

/// <summary>
/// Pure C# NativeAOT-safe live thermal sensor service.
/// Queries non-admin OS/driver APIs directly (NVIDIA NVML, AMD ADL2, Intel IGCL, Windows PDH ACPI Thermal Zones).
/// Zero WMI, zero subprocess spawns, zero reflection, and gracefully degrades to an empty list when unsupported.
/// </summary>
public sealed class ThermalService : IDisposable
{
    private readonly object _gate = new();
    private bool _initialized;
    private bool _disposed;

    private NvmlProvider? _nvml;
    private AdlProvider? _adl;
    private IgclProvider? _igcl;
    private PdhThermalProvider? _pdh;

    public IReadOnlyList<ThermalReading> Read()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return [];
            }

            if (!_initialized)
            {
                _initialized = true;
                _nvml = NvmlProvider.TryCreate();
                _adl = AdlProvider.TryCreate();
                _igcl = IgclProvider.TryCreate();
                _pdh = PdhThermalProvider.TryCreate();
            }

            List<ThermalReading>? results = null;
            _nvml?.Read(ref results);
            _adl?.Read(ref results);
            _igcl?.Read(ref results);
            _pdh?.Read(ref results);
            return results is { Count: > 0 } ? results : [];
        }
    }

    public bool HasProviders
    {
        get
        {
            lock (_gate)
            {
                return _nvml != null || _adl != null || _igcl != null || _pdh != null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _nvml?.Dispose();
            _nvml = null;
            _adl?.Dispose();
            _adl = null;
            _igcl?.Dispose();
            _igcl = null;
            _pdh?.Dispose();
            _pdh = null;
        }
    }

    internal static bool IsValidTempC(double tempC)
        => !double.IsNaN(tempC) && !double.IsInfinity(tempC) && tempC is > -20.0 and < 150.0;

    internal static bool IsValidGpuTempC(double tempC)
        => !double.IsNaN(tempC) && !double.IsInfinity(tempC) && tempC is > 0.0 and < 150.0;

    internal static float? NormalizeThermalZoneTemp(double rawValue)
    {
        if (double.IsNaN(rawValue) || double.IsInfinity(rawValue) || rawValue <= 0)
        {
            return null;
        }

        // Windows Thermal Zone Information reports Kelvin (typically ~273-400).
        double celsius = rawValue > 200.0 ? rawValue - 273.15 : rawValue;
        return IsValidTempC(celsius) ? (float)celsius : null;
    }

    internal static (float Min, float Max) ComputeChartBounds(float low, float high)
    {
        // Keep a clean, readable Celsius window so gentle drift doesn't visually look like a cliff.
        float lo = MathF.Floor((low - 6f) / 5f) * 5f;
        float hi = MathF.Ceiling((high + 6f) / 5f) * 5f;
        lo = Math.Clamp(lo, 0f, 70f);
        hi = Math.Clamp(hi, Math.Max(lo + 20f, 75f), 115f);
        if (hi - lo < 30f)
        {
            float mid = (lo + hi) * 0.5f;
            lo = MathF.Floor((mid - 15f) / 5f) * 5f;
            hi = lo + 30f;
            if (lo < 0f)
            {
                lo = 0f;
                hi = 30f;
            }
        }

        return (lo, hi);
    }

    private static string DecodeNullTerminatedAscii(ReadOnlySpan<byte> bytes)
    {
        int len = bytes.IndexOf((byte)0);
        ReadOnlySpan<byte> slice = len >= 0 ? bytes[..len] : bytes;
        if (slice.IsEmpty)
        {
            return "";
        }

        return Encoding.ASCII.GetString(slice).Trim();
    }

    private static uint? TryParseHexAfter(string source, string token)
    {
        int idx = source.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        ReadOnlySpan<char> rest = source.AsSpan(idx + token.Length);
        if (rest.Length < 4)
        {
            return null;
        }

        return uint.TryParse(rest[..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value)
            ? value
            : null;
    }

    // -----------------------------------------------------------------------
    // Provider 1: NVIDIA NVML (nvml.dll) - non-admin, direct driver API
    // -----------------------------------------------------------------------
    private sealed unsafe class NvmlProvider : IDisposable
    {
        private const int NvmlTempGpu = 0;

        private readonly nint _lib;
        private readonly delegate* unmanaged[Cdecl]<int> _shutdown;
        private readonly delegate* unmanaged[Cdecl]<out uint, int> _getCount;
        private readonly delegate* unmanaged[Cdecl]<uint, out nint, int> _getHandle;
        private readonly delegate* unmanaged[Cdecl]<nint, byte*, uint, int> _getName;
        private readonly delegate* unmanaged[Cdecl]<nint, int, out uint, int> _getTemp;
        private readonly delegate* unmanaged[Cdecl]<nint, out uint, int> _getPower;
        private readonly delegate* unmanaged[Cdecl]<nint, out uint, int> _getFan;
        private readonly delegate* unmanaged[Cdecl]<nint, out NvmlUtilization, int> _getUtil;
        private readonly delegate* unmanaged[Cdecl]<nint, out NvmlPciInfo, int> _getPci;

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlUtilization
        {
            public uint Gpu;
            public uint Memory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvmlPciInfo
        {
            public fixed byte BusIdLegacy[16];
            public uint Domain;
            public uint Bus;
            public uint Device;
            public uint PciDeviceId;
            public uint PciSubSystemId;
            public fixed byte BusId[32];
        }

        private NvmlProvider(
            nint lib,
            delegate* unmanaged[Cdecl]<int> shutdown,
            delegate* unmanaged[Cdecl]<out uint, int> getCount,
            delegate* unmanaged[Cdecl]<uint, out nint, int> getHandle,
            delegate* unmanaged[Cdecl]<nint, byte*, uint, int> getName,
            delegate* unmanaged[Cdecl]<nint, int, out uint, int> getTemp,
            delegate* unmanaged[Cdecl]<nint, out uint, int> getPower,
            delegate* unmanaged[Cdecl]<nint, out uint, int> getFan,
            delegate* unmanaged[Cdecl]<nint, out NvmlUtilization, int> getUtil,
            delegate* unmanaged[Cdecl]<nint, out NvmlPciInfo, int> getPci)
        {
            _lib = lib;
            _shutdown = shutdown;
            _getCount = getCount;
            _getHandle = getHandle;
            _getName = getName;
            _getTemp = getTemp;
            _getPower = getPower;
            _getFan = getFan;
            _getUtil = getUtil;
            _getPci = getPci;
        }

        public static NvmlProvider? TryCreate()
        {
            if (!NativeLibrary.TryLoad("nvml.dll", out nint lib))
            {
                return null;
            }

            try
            {
                if (!NativeLibrary.TryGetExport(lib, "nvmlInit_v2", out nint pInit) ||
                    !NativeLibrary.TryGetExport(lib, "nvmlShutdown", out nint pShutdown) ||
                    !NativeLibrary.TryGetExport(lib, "nvmlDeviceGetCount_v2", out nint pCount) ||
                    !NativeLibrary.TryGetExport(lib, "nvmlDeviceGetHandleByIndex_v2", out nint pHandle) ||
                    !NativeLibrary.TryGetExport(lib, "nvmlDeviceGetName", out nint pName) ||
                    !NativeLibrary.TryGetExport(lib, "nvmlDeviceGetTemperature", out nint pTemp))
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var init = (delegate* unmanaged[Cdecl]<int>)pInit;
                if (init() != 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                NativeLibrary.TryGetExport(lib, "nvmlDeviceGetPowerUsage", out nint pPower);
                NativeLibrary.TryGetExport(lib, "nvmlDeviceGetFanSpeed", out nint pFan);
                NativeLibrary.TryGetExport(lib, "nvmlDeviceGetUtilizationRates", out nint pUtil);
                NativeLibrary.TryGetExport(lib, "nvmlDeviceGetPciInfo_v3", out nint pPci);

                return new NvmlProvider(
                    lib,
                    (delegate* unmanaged[Cdecl]<int>)pShutdown,
                    (delegate* unmanaged[Cdecl]<out uint, int>)pCount,
                    (delegate* unmanaged[Cdecl]<uint, out nint, int>)pHandle,
                    (delegate* unmanaged[Cdecl]<nint, byte*, uint, int>)pName,
                    (delegate* unmanaged[Cdecl]<nint, int, out uint, int>)pTemp,
                    (delegate* unmanaged[Cdecl]<nint, out uint, int>)pPower,
                    (delegate* unmanaged[Cdecl]<nint, out uint, int>)pFan,
                    (delegate* unmanaged[Cdecl]<nint, out NvmlUtilization, int>)pUtil,
                    (delegate* unmanaged[Cdecl]<nint, out NvmlPciInfo, int>)pPci);
            }
            catch
            {
                NativeLibrary.Free(lib);
                return null;
            }
        }

        public void Read(ref List<ThermalReading>? results)
        {
            try
            {
                if (_getCount(out uint count) != 0 || count == 0)
                {
                    return;
                }

                uint safeCount = Math.Min(count, 16u);
                byte* nameBuf = stackalloc byte[96];
                for (uint i = 0; i < safeCount; i++)
                {
                    if (_getHandle(i, out nint dev) != 0 || dev == 0)
                    {
                        continue;
                    }

                    if (_getTemp(dev, NvmlTempGpu, out uint tempRaw) != 0 || !IsValidGpuTempC(tempRaw))
                    {
                        continue;
                    }

                    string name = _getName(dev, nameBuf, 96) == 0
                        ? DecodeNullTerminatedAscii(new ReadOnlySpan<byte>(nameBuf, 96))
                        : $"NVIDIA GPU {i}";
                    if (name.Length == 0)
                    {
                        name = $"NVIDIA GPU {i}";
                    }

                    uint? matchVendor = 0x10DE;
                    uint? matchDevice = null;
                    if (_getPci != null && _getPci(dev, out NvmlPciInfo pci) == 0 && pci.PciDeviceId != 0)
                    {
                        matchVendor = pci.PciDeviceId & 0xFFFF;
                        matchDevice = (pci.PciDeviceId >> 16) & 0xFFFF;
                    }

                    float? powerW = _getPower != null && _getPower(dev, out uint powerMw) == 0 && powerMw < 2_000_000
                        ? powerMw / 1000f
                        : null;
                    float? fanPct = _getFan != null && _getFan(dev, out uint fan) == 0 && fan <= 100
                        ? fan
                        : null;
                    float? utilPct = _getUtil != null && _getUtil(dev, out NvmlUtilization util) == 0 && util.Gpu <= 100
                        ? util.Gpu
                        : null;

                    results ??= new List<ThermalReading>(4);
                    results.Add(new ThermalReading(
                        Id: $"nvml:{i}",
                        Name: name,
                        Source: "NVML",
                        Kind: ThermalSensorKind.Gpu,
                        TempC: tempRaw,
                        MatchVendorId: matchVendor,
                        MatchDeviceId: matchDevice,
                        PowerWatts: powerW,
                        FanPercent: fanPct,
                        UtilPercent: utilPct));
                }
            }
            catch
            {
                // Keep polling other providers safely.
            }
        }

        public void Dispose()
        {
            try
            {
                _ = _shutdown();
            }
            catch
            {
                // Ignore shutdown failures.
            }

            try
            {
                NativeLibrary.Free(_lib);
            }
            catch
            {
                // Ignore library free failures.
            }
        }
    }

    // -----------------------------------------------------------------------
    // Provider 2: AMD ADL2 (atiadlxx.dll) - non-admin, direct driver API
    // -----------------------------------------------------------------------
    private sealed unsafe class AdlProvider : IDisposable
    {
        private const int PmLogTempEdge = 8;
        private const int PmLogActivityGfx = 17;
        private const int PmLogAsicPower = 23;
        private const int PmLogTempHotspot = 27;
        private const int PmLogTempGfx = 28;
        private const int PmLogTempSoc = 29;
        private const int OverdriveNTempEdge = 1;

        private readonly nint _lib;
        private readonly nint _context;
        private readonly delegate* unmanaged[Cdecl]<nint, int> _destroy;
        private readonly delegate* unmanaged[Cdecl]<nint, int, ref AdlPmLogDataOutput, int> _queryPmLog;
        private readonly delegate* unmanaged[Cdecl]<nint, int, int, out int, int> _getOdnTemp;
        private readonly delegate* unmanaged[Cdecl]<nint, int, int, ref AdlTemperature, int> _getOd5Temp;
        private readonly List<AdlDeviceEntry> _devices;

        private readonly record struct AdlDeviceEntry(int AdapterIndex, string Key, string Name, uint? DeviceId);

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlAdapterInfo
        {
            public int Size;
            public int AdapterIndex;
            public fixed byte Udid[256];
            public int BusNumber;
            public int DeviceNumber;
            public int FunctionNumber;
            public int VendorId;
            public fixed byte AdapterName[256];
            public fixed byte DisplayName[256];
            public int Present;
            public int Exist;
            public fixed byte DriverPath[256];
            public fixed byte DriverPathExt[256];
            public fixed byte PnpString[256];
            public int OsDisplayIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlTemperature
        {
            public int Size;
            public int Temperature;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlPmLogDataOutput
        {
            public int Size;
            public fixed int Sensors[256 * 2];
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static nint AdlMalloc(int size)
            => size > 0 ? Marshal.AllocHGlobal(size) : 0;

        private AdlProvider(
            nint lib,
            nint context,
            delegate* unmanaged[Cdecl]<nint, int> destroy,
            delegate* unmanaged[Cdecl]<nint, int, ref AdlPmLogDataOutput, int> queryPmLog,
            delegate* unmanaged[Cdecl]<nint, int, int, out int, int> getOdnTemp,
            delegate* unmanaged[Cdecl]<nint, int, int, ref AdlTemperature, int> getOd5Temp,
            List<AdlDeviceEntry> devices)
        {
            _lib = lib;
            _context = context;
            _destroy = destroy;
            _queryPmLog = queryPmLog;
            _getOdnTemp = getOdnTemp;
            _getOd5Temp = getOd5Temp;
            _devices = devices;
        }

        public static AdlProvider? TryCreate()
        {
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out nint lib))
            {
                return null;
            }

            nint ctx = 0;
            delegate* unmanaged[Cdecl]<nint, int> destroy = null;
            try
            {
                if (!NativeLibrary.TryGetExport(lib, "ADL2_Main_Control_Create", out nint pCreate) ||
                    !NativeLibrary.TryGetExport(lib, "ADL2_Main_Control_Destroy", out nint pDestroy) ||
                    !NativeLibrary.TryGetExport(lib, "ADL2_Adapter_NumberOfAdapters_Get", out nint pCount) ||
                    !NativeLibrary.TryGetExport(lib, "ADL2_Adapter_AdapterInfo_Get", out nint pInfo))
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var create = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Stdcall]<int, nint>, int, out nint, int>)pCreate;
                destroy = (delegate* unmanaged[Cdecl]<nint, int>)pDestroy;
                if (create(&AdlMalloc, 1, out ctx) != 0 || ctx == 0)
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var getCount = (delegate* unmanaged[Cdecl]<nint, out int, int>)pCount;
                var getInfo = (delegate* unmanaged[Cdecl]<nint, nint, int, int>)pInfo;
                if (getCount(ctx, out int count) != 0 || count <= 0)
                {
                    _ = destroy(ctx);
                    NativeLibrary.Free(lib);
                    return null;
                }

                int safeCount = Math.Min(count, 64);
                int structSize = sizeof(AdlAdapterInfo);
                int allocBytes = structSize * safeCount;
                nint buffer = Marshal.AllocHGlobal(allocBytes);
                var devices = new List<AdlDeviceEntry>(2);
                try
                {
                    if (getInfo(ctx, buffer, allocBytes) == 0)
                    {
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var infos = (AdlAdapterInfo*)buffer;
                        for (int i = 0; i < safeCount; i++)
                        {
                            ref AdlAdapterInfo info = ref infos[i];
                            if (info.Present == 0)
                            {
                                continue;
                            }

                            string udid;
                            string name;
                            fixed (byte* uPtr = info.Udid)
                            {
                                udid = DecodeNullTerminatedAscii(new ReadOnlySpan<byte>(uPtr, 256));
                            }

                            bool isAmd = info.VendorId == 1002 ||
                                         info.VendorId == 0x1002 ||
                                         udid.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase);
                            if (!isAmd)
                            {
                                continue;
                            }

                            string busKey = $"{info.BusNumber}:{info.DeviceNumber}.{info.FunctionNumber}";
                            if (!seen.Add(busKey))
                            {
                                continue;
                            }

                            fixed (byte* nPtr = info.AdapterName)
                            {
                                name = DecodeNullTerminatedAscii(new ReadOnlySpan<byte>(nPtr, 256));
                            }

                            if (name.Length == 0)
                            {
                                name = "AMD Radeon Graphics";
                            }

                            uint? deviceId = TryParseHexAfter(udid, "DEV_");
                            devices.Add(new AdlDeviceEntry(info.AdapterIndex, busKey, name, deviceId));
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                if (devices.Count == 0)
                {
                    _ = destroy(ctx);
                    NativeLibrary.Free(lib);
                    return null;
                }

                NativeLibrary.TryGetExport(lib, "ADL2_New_QueryPMLogData_Get", out nint pPmLog);
                NativeLibrary.TryGetExport(lib, "ADL2_OverdriveN_Temperature_Get", out nint pOdn);
                NativeLibrary.TryGetExport(lib, "ADL2_Overdrive5_Temperature_Get", out nint pOd5);

                return new AdlProvider(
                    lib,
                    ctx,
                    destroy,
                    (delegate* unmanaged[Cdecl]<nint, int, ref AdlPmLogDataOutput, int>)pPmLog,
                    (delegate* unmanaged[Cdecl]<nint, int, int, out int, int>)pOdn,
                    (delegate* unmanaged[Cdecl]<nint, int, int, ref AdlTemperature, int>)pOd5,
                    devices);
            }
            catch
            {
                if (ctx != 0 && destroy != null)
                {
                    try { _ = destroy(ctx); } catch { }
                }

                NativeLibrary.Free(lib);
                return null;
            }
        }

        public void Read(ref List<ThermalReading>? results)
        {
            foreach (AdlDeviceEntry dev in _devices)
            {
                try
                {
                    float? tempC = null;
                    float? powerW = null;
                    float? utilPct = null;
                    float? secondaryTempC = null;
                    string? secondaryLabel = null;

                    if (_queryPmLog != null)
                    {
                        AdlPmLogDataOutput pm = default;
                        pm.Size = sizeof(AdlPmLogDataOutput);
                        if (_queryPmLog(_context, dev.AdapterIndex, ref pm) == 0)
                        {
                            if (TryReadPmSensor(ref pm, PmLogTempEdge, out int edge) && IsValidGpuTempC(edge))
                            {
                                tempC = edge;
                            }
                            else if (TryReadPmSensor(ref pm, PmLogTempGfx, out int gfx) && IsValidGpuTempC(gfx))
                            {
                                tempC = gfx;
                            }

                            if (TryReadPmSensor(ref pm, PmLogTempHotspot, out int hotspot) && IsValidGpuTempC(hotspot))
                            {
                                secondaryTempC = hotspot;
                                secondaryLabel = "Hotspot";
                            }
                            else if (TryReadPmSensor(ref pm, PmLogTempSoc, out int soc) && IsValidGpuTempC(soc))
                            {
                                secondaryTempC = soc;
                                secondaryLabel = "SoC";
                            }

                            if (TryReadPmSensor(ref pm, PmLogAsicPower, out int power) && power is >= 0 and < 1500)
                            {
                                powerW = power;
                            }

                            if (TryReadPmSensor(ref pm, PmLogActivityGfx, out int gfxUtil) && gfxUtil is >= 0 and <= 100)
                            {
                                utilPct = gfxUtil;
                            }
                        }
                    }

                    if (!tempC.HasValue && _getOdnTemp != null && _getOdnTemp(_context, dev.AdapterIndex, OverdriveNTempEdge, out int odnRaw) == 0)
                    {
                        double odnC = odnRaw / 1000.0;
                        if (IsValidGpuTempC(odnC))
                        {
                            tempC = (float)odnC;
                        }
                    }

                    if (!tempC.HasValue && _getOd5Temp != null)
                    {
                        AdlTemperature od5 = new() { Size = sizeof(AdlTemperature) };
                        if (_getOd5Temp(_context, dev.AdapterIndex, 0, ref od5) == 0)
                        {
                            double od5C = od5.Temperature / 1000.0;
                            if (IsValidGpuTempC(od5C))
                            {
                                tempC = (float)od5C;
                            }
                        }
                    }

                    if (!tempC.HasValue)
                    {
                        continue;
                    }

                    results ??= new List<ThermalReading>(4);
                    ThermalSensorKind kind = secondaryLabel == "SoC" ? ThermalSensorKind.Apu : ThermalSensorKind.Gpu;
                    results.Add(new ThermalReading(
                        Id: $"adl:{dev.Key}",
                        Name: dev.Name,
                        Source: "ADL",
                        Kind: kind,
                        TempC: tempC.Value,
                        MatchVendorId: 0x1002,
                        MatchDeviceId: dev.DeviceId,
                        PowerWatts: powerW,
                        UtilPercent: utilPct,
                        SecondaryTempC: secondaryTempC,
                        SecondaryLabel: secondaryLabel));
                }
                catch
                {
                    // Keep polling other adapters safely.
                }
            }
        }

        private static bool TryReadPmSensor(ref AdlPmLogDataOutput pm, int sensorIndex, out int value)
        {
            int offset = sensorIndex * 2;
            if (pm.Sensors[offset] != 0)
            {
                value = pm.Sensors[offset + 1];
                return true;
            }

            value = 0;
            return false;
        }

        public void Dispose()
        {
            try
            {
                _ = _destroy(_context);
            }
            catch
            {
                // Ignore destroy failures.
            }

            try
            {
                NativeLibrary.Free(_lib);
            }
            catch
            {
                // Ignore library free failures.
            }
        }
    }

    // -----------------------------------------------------------------------
    // Provider 3: Intel IGCL (ControlLib.dll) - non-admin, direct driver API
    // -----------------------------------------------------------------------
    internal static double? ReadIgclTelemetryValue(int dataType, ulong rawBits) => dataType switch
    {
        0 => (sbyte)rawBits,                          // CTL_DATA_TYPE_INT8
        1 => (byte)rawBits,                           // CTL_DATA_TYPE_UINT8
        2 => (short)rawBits,                          // CTL_DATA_TYPE_INT16
        3 => (ushort)rawBits,                         // CTL_DATA_TYPE_UINT16
        4 => (int)rawBits,                            // CTL_DATA_TYPE_INT32
        5 => (uint)rawBits,                           // CTL_DATA_TYPE_UINT32
        6 => (long)rawBits,                           // CTL_DATA_TYPE_INT64
        7 => rawBits,                                 // CTL_DATA_TYPE_UINT64
        8 => BitConverter.Int32BitsToSingle((int)rawBits), // CTL_DATA_TYPE_FLOAT
        9 => BitConverter.Int64BitsToDouble((long)rawBits), // CTL_DATA_TYPE_DOUBLE
        _ => null,
    };

    internal static float? ComputeEnergyPowerWatts(
        double prevEnergyJ,
        double prevTimeSec,
        double currEnergyJ,
        double currTimeSec)
    {
        double dt = currTimeSec - prevTimeSec;
        double dE = currEnergyJ - prevEnergyJ;
        if (double.IsNaN(dt) || double.IsInfinity(dt) || double.IsNaN(dE) || double.IsInfinity(dE))
        {
            return null;
        }

        if (dt < 0.05 || dE < 0)
        {
            return null;
        }

        double watts = dE / dt;
        return watts is >= 0 and < 1500 ? (float)watts : null;
    }

    internal static unsafe (int InitArgs, int AdapterProps, int TempProps, int TelemetryItem, int PsuInfo, int PowerTelemetry) GetIgclStructSizes()
        => (sizeof(IgclProvider.CtlInitArgs),
            sizeof(IgclProvider.CtlDeviceAdapterProperties),
            sizeof(IgclProvider.CtlTempProperties),
            sizeof(IgclProvider.CtlOcTelemetryItem),
            sizeof(IgclProvider.CtlPsuInfo),
            sizeof(IgclProvider.CtlPowerTelemetry));

    private sealed unsafe class IgclProvider : IDisposable
    {
        private const uint CtlImplVersion = (1u << 16) | 1u; // CTL_MAKE_VERSION(1, 1)
        private const uint CtlInitFlagUseLevelZero = 1u;
        private const uint CtlAdapterFlagIntegrated = 1u;
        private const uint IntelVendorId = 0x8086;

        private const int CtlTempSensorGlobal = 0;
        private const int CtlTempSensorGpu = 1;
        private const int CtlTempSensorMemory = 2;

        private readonly nint _lib;
        private readonly nint _apiHandle;
        private readonly delegate* unmanaged[Cdecl]<nint, int> _close;
        private readonly delegate* unmanaged[Cdecl]<nint, out double, int> _tempGetState;
        private readonly delegate* unmanaged[Cdecl]<nint, ref CtlPowerTelemetry, int> _powerTelemetryGet;
        private readonly List<IgclDeviceEntry> _devices;

        private sealed class IgclDeviceEntry
        {
            public required nint AdapterHandle { get; init; }
            public required string Id { get; init; }
            public required string Name { get; init; }
            public required uint DeviceId { get; init; }
            public required bool IsIntegrated { get; init; }
            public nint PrimaryTempHandle { get; init; }
            public nint MemoryTempHandle { get; init; }
            public byte PrevEnergyKind { get; set; } // 0 = none, 1 = total card, 2 = gpu chip
            public double PrevEnergyJ { get; set; }
            public double PrevTimeSec { get; set; }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlApplicationId
        {
            public uint Data1;
            public ushort Data2;
            public ushort Data3;
            public fixed byte Data4[8];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlInitArgs
        {
            public uint Size;
            public byte Version;
            public uint AppVersion;
            public uint Flags;
            public uint SupportedVersion;
            public CtlApplicationId ApplicationUid;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlFirmwareVersion
        {
            public ulong MajorVersion;
            public ulong MinorVersion;
            public ulong BuildNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlDeviceAdapterProperties
        {
            public uint Size;
            public byte Version;
            public nint DeviceIdPtr;
            public uint DeviceIdSize;
            public int DeviceType;
            public uint SupportedSubfunctionFlags;
            public ulong DriverVersion;
            public CtlFirmwareVersion FirmwareVersion;
            public uint PciVendorId;
            public uint PciDeviceId;
            public uint RevId;
            public uint NumEusPerSubSlice;
            public uint NumSubSlicesPerSlice;
            public uint NumSlices;
            public fixed byte Name[100];
            public uint GraphicsAdapterProperties;
            public uint Frequency;
            public ushort PciSubSysId;
            public ushort PciSubSysVendorId;
            public byte Bus;
            public byte Device;
            public byte Function;
            public uint NumXeCores;
            public fixed byte Reserved[108];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlTempProperties
        {
            public uint Size;
            public byte Version;
            public int Type;
            public double MaxTemperature;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlOcTelemetryItem
        {
            public byte Supported;
            public int Units;
            public int DataType;
            public ulong RawValue;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlPsuInfo
        {
            public byte Supported;
            public int PsuType;
            public CtlOcTelemetryItem EnergyCounter;
            public CtlOcTelemetryItem Voltage;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CtlPowerTelemetry
        {
            public uint Size;
            public byte Version;
            public CtlOcTelemetryItem TimeStamp;
            public CtlOcTelemetryItem GpuEnergyCounter;
            public CtlOcTelemetryItem GpuVoltage;
            public CtlOcTelemetryItem GpuCurrentClockFrequency;
            public CtlOcTelemetryItem GpuCurrentTemperature;
            public CtlOcTelemetryItem GlobalActivityCounter;
            public CtlOcTelemetryItem RenderComputeActivityCounter;
            public CtlOcTelemetryItem MediaActivityCounter;
            public byte GpuPowerLimited;
            public byte GpuTemperatureLimited;
            public byte GpuCurrentLimited;
            public byte GpuVoltageLimited;
            public byte GpuUtilizationLimited;
            public CtlOcTelemetryItem VramEnergyCounter;
            public CtlOcTelemetryItem VramVoltage;
            public CtlOcTelemetryItem VramCurrentClockFrequency;
            public CtlOcTelemetryItem VramCurrentEffectiveFrequency;
            public CtlOcTelemetryItem VramReadBandwidthCounter;
            public CtlOcTelemetryItem VramWriteBandwidthCounter;
            public CtlOcTelemetryItem VramCurrentTemperature;
            public byte VramPowerLimited;
            public byte VramTemperatureLimited;
            public byte VramCurrentLimited;
            public byte VramVoltageLimited;
            public byte VramUtilizationLimited;
            public CtlOcTelemetryItem TotalCardEnergyCounter;
            public CtlPsuInfo Psu0;
            public CtlPsuInfo Psu1;
            public CtlPsuInfo Psu2;
            public CtlPsuInfo Psu3;
            public CtlPsuInfo Psu4;
            public CtlOcTelemetryItem FanSpeed0;
            public CtlOcTelemetryItem FanSpeed1;
            public CtlOcTelemetryItem FanSpeed2;
            public CtlOcTelemetryItem FanSpeed3;
            public CtlOcTelemetryItem FanSpeed4;
            public CtlOcTelemetryItem GpuVrTemp;
            public CtlOcTelemetryItem VramVrTemp;
            public CtlOcTelemetryItem SaVrTemp;
            public CtlOcTelemetryItem GpuEffectiveClock;
            public CtlOcTelemetryItem GpuOverVoltagePercent;
            public CtlOcTelemetryItem GpuPowerPercent;
            public CtlOcTelemetryItem GpuTemperaturePercent;
            public CtlOcTelemetryItem VramReadBandwidth;
            public CtlOcTelemetryItem VramWriteBandwidth;
        }

        private IgclProvider(
            nint lib,
            nint apiHandle,
            delegate* unmanaged[Cdecl]<nint, int> close,
            delegate* unmanaged[Cdecl]<nint, out double, int> tempGetState,
            delegate* unmanaged[Cdecl]<nint, ref CtlPowerTelemetry, int> powerTelemetryGet,
            List<IgclDeviceEntry> devices)
        {
            _lib = lib;
            _apiHandle = apiHandle;
            _close = close;
            _tempGetState = tempGetState;
            _powerTelemetryGet = powerTelemetryGet;
            _devices = devices;
        }

        public static IgclProvider? TryCreate()
        {
            if (!NativeLibrary.TryLoad("ControlLib.dll", out nint lib))
            {
                return null;
            }

            nint apiHandle = 0;
            delegate* unmanaged[Cdecl]<nint, int> close = null;
            try
            {
                if (!NativeLibrary.TryGetExport(lib, "ctlInit", out nint pInit) ||
                    !NativeLibrary.TryGetExport(lib, "ctlClose", out nint pClose) ||
                    !NativeLibrary.TryGetExport(lib, "ctlEnumerateDevices", out nint pEnumDevs) ||
                    !NativeLibrary.TryGetExport(lib, "ctlGetDeviceProperties", out nint pGetProps))
                {
                    NativeLibrary.Free(lib);
                    return null;
                }

                var init = (delegate* unmanaged[Cdecl]<ref CtlInitArgs, out nint, int>)pInit;
                close = (delegate* unmanaged[Cdecl]<nint, int>)pClose;

                CtlInitArgs initArgs = new()
                {
                    Size = (uint)sizeof(CtlInitArgs),
                    Version = 0,
                    AppVersion = CtlImplVersion,
                    Flags = CtlInitFlagUseLevelZero,
                };

                if (init(ref initArgs, out apiHandle) != 0 || apiHandle == 0)
                {
                    // Fall back without Level Zero for older integrated drivers.
                    initArgs.Flags = 0;
                    initArgs.SupportedVersion = 0;
                    if (init(ref initArgs, out apiHandle) != 0 || apiHandle == 0)
                    {
                        NativeLibrary.Free(lib);
                        return null;
                    }
                }

                var enumDevs = (delegate* unmanaged[Cdecl]<nint, ref uint, nint*, int>)pEnumDevs;
                uint devCount = 0;
                if (enumDevs(apiHandle, ref devCount, null) != 0 || devCount == 0)
                {
                    _ = close(apiHandle);
                    NativeLibrary.Free(lib);
                    return null;
                }

                uint safeCount = Math.Min(devCount, 16u);
                nint* devHandles = stackalloc nint[(int)safeCount];
                if (enumDevs(apiHandle, ref safeCount, devHandles) != 0 || safeCount == 0)
                {
                    _ = close(apiHandle);
                    NativeLibrary.Free(lib);
                    return null;
                }

                NativeLibrary.TryGetExport(lib, "ctlEnumTemperatureSensors", out nint pEnumTemps);
                NativeLibrary.TryGetExport(lib, "ctlTemperatureGetProperties", out nint pTempProps);
                NativeLibrary.TryGetExport(lib, "ctlTemperatureGetState", out nint pTempState);
                NativeLibrary.TryGetExport(lib, "ctlPowerTelemetryGet", out nint pPowerTelem);

                var getProps = (delegate* unmanaged[Cdecl]<nint, ref CtlDeviceAdapterProperties, int>)pGetProps;
                var enumTemps = (delegate* unmanaged[Cdecl]<nint, ref uint, nint*, int>)pEnumTemps;
                var getTempProps = (delegate* unmanaged[Cdecl]<nint, ref CtlTempProperties, int>)pTempProps;
                var tempState = (delegate* unmanaged[Cdecl]<nint, out double, int>)pTempState;
                var powerTelem = (delegate* unmanaged[Cdecl]<nint, ref CtlPowerTelemetry, int>)pPowerTelem;

                nint* tHandles = stackalloc nint[16];
                var devices = new List<IgclDeviceEntry>(2);
                for (uint i = 0; i < safeCount; i++)
                {
                    nint dev = devHandles[i];
                    if (dev == 0)
                    {
                        continue;
                    }

                    CtlDeviceAdapterProperties props = new()
                    {
                        Size = (uint)sizeof(CtlDeviceAdapterProperties),
                        Version = 1,
                    };

                    if (getProps(dev, ref props) != 0 || props.PciVendorId != IntelVendorId)
                    {
                        continue;
                    }

                    string name = DecodeNullTerminatedAscii(new ReadOnlySpan<byte>(props.Name, 100));
                    if (name.Length == 0)
                    {
                        name = $"Intel Graphics {i}";
                    }

                    nint primaryTemp = 0;
                    nint globalTemp = 0;
                    nint memTemp = 0;
                    if (enumTemps != null && getTempProps != null && tempState != null)
                    {
                        uint tCount = 0;
                        if (enumTemps(dev, ref tCount, null) == 0 && tCount > 0)
                        {
                            uint safeTCount = Math.Min(tCount, 16u);
                            if (enumTemps(dev, ref safeTCount, tHandles) == 0)
                            {
                                for (uint t = 0; t < safeTCount; t++)
                                {
                                    CtlTempProperties tp = new()
                                    {
                                        Size = (uint)sizeof(CtlTempProperties),
                                        Version = 0,
                                    };

                                    if (getTempProps(tHandles[t], ref tp) != 0)
                                    {
                                        continue;
                                    }

                                    if (tp.Type == CtlTempSensorGpu && primaryTemp == 0)
                                    {
                                        primaryTemp = tHandles[t];
                                    }
                                    else if (tp.Type == CtlTempSensorGlobal && globalTemp == 0)
                                    {
                                        globalTemp = tHandles[t];
                                    }
                                    else if (tp.Type == CtlTempSensorMemory && memTemp == 0)
                                    {
                                        memTemp = tHandles[t];
                                    }
                                }
                            }
                        }
                    }

                    if (primaryTemp == 0)
                    {
                        primaryTemp = globalTemp;
                    }

                    if (primaryTemp == 0 && powerTelem == null)
                    {
                        continue;
                    }

                    devices.Add(new IgclDeviceEntry
                    {
                        AdapterHandle = dev,
                        Id = $"igcl:{i}",
                        Name = name,
                        DeviceId = props.PciDeviceId,
                        IsIntegrated = (props.GraphicsAdapterProperties & CtlAdapterFlagIntegrated) != 0,
                        PrimaryTempHandle = primaryTemp,
                        MemoryTempHandle = memTemp,
                    });
                }

                if (devices.Count == 0)
                {
                    _ = close(apiHandle);
                    NativeLibrary.Free(lib);
                    return null;
                }

                return new IgclProvider(lib, apiHandle, close, tempState, powerTelem, devices);
            }
            catch
            {
                if (apiHandle != 0 && close != null)
                {
                    try { _ = close(apiHandle); } catch { }
                }

                NativeLibrary.Free(lib);
                return null;
            }
        }

        public void Read(ref List<ThermalReading>? results)
        {
            foreach (IgclDeviceEntry dev in _devices)
            {
                try
                {
                    float? tempC = null;
                    float? secondaryTempC = null;
                    string? secondaryLabel = null;
                    float? powerW = null;

                    if (dev.PrimaryTempHandle != 0 && _tempGetState != null &&
                        _tempGetState(dev.PrimaryTempHandle, out double primaryRaw) == 0 &&
                        IsValidGpuTempC(primaryRaw))
                    {
                        tempC = (float)primaryRaw;
                    }

                    if (dev.MemoryTempHandle != 0 && _tempGetState != null &&
                        _tempGetState(dev.MemoryTempHandle, out double memRaw) == 0 &&
                        IsValidGpuTempC(memRaw))
                    {
                        secondaryTempC = (float)memRaw;
                        secondaryLabel = "VRAM";
                    }

                    if (_powerTelemetryGet != null)
                    {
                        CtlPowerTelemetry pt = new()
                        {
                            Size = (uint)sizeof(CtlPowerTelemetry),
                            Version = 0,
                        };

                        if (_powerTelemetryGet(dev.AdapterHandle, ref pt) == 0)
                        {
                            if (!tempC.HasValue && TryReadDouble(pt.GpuCurrentTemperature, out double ptTemp) && IsValidGpuTempC(ptTemp))
                            {
                                tempC = (float)ptTemp;
                            }

                            if (!secondaryTempC.HasValue && TryReadDouble(pt.VramCurrentTemperature, out double ptVram) && IsValidGpuTempC(ptVram))
                            {
                                secondaryTempC = (float)ptVram;
                                secondaryLabel = "VRAM";
                            }

                            // Prefer total card energy counter on discrete Arc GPUs, else GPU chip energy counter.
                            byte energyKind = 0;
                            double energyJ = 0;
                            if (TryReadDouble(pt.TotalCardEnergyCounter, out double cardEnergyJ))
                            {
                                energyKind = 1;
                                energyJ = cardEnergyJ;
                            }
                            else if (TryReadDouble(pt.GpuEnergyCounter, out double gpuEnergyJ))
                            {
                                energyKind = 2;
                                energyJ = gpuEnergyJ;
                            }

                            if (energyKind != 0 && TryReadDouble(pt.TimeStamp, out double timeSec))
                            {
                                if (dev.PrevEnergyKind == energyKind)
                                {
                                    powerW = ComputeEnergyPowerWatts(dev.PrevEnergyJ, dev.PrevTimeSec, energyJ, timeSec);
                                }

                                dev.PrevEnergyKind = energyKind;
                                dev.PrevEnergyJ = energyJ;
                                dev.PrevTimeSec = timeSec;
                            }
                        }
                    }

                    if (!tempC.HasValue)
                    {
                        continue;
                    }

                    results ??= new List<ThermalReading>(4);
                    results.Add(new ThermalReading(
                        Id: dev.Id,
                        Name: dev.Name,
                        Source: "IGCL",
                        Kind: dev.IsIntegrated ? ThermalSensorKind.Apu : ThermalSensorKind.Gpu,
                        TempC: tempC.Value,
                        MatchVendorId: IntelVendorId,
                        MatchDeviceId: dev.DeviceId != 0 ? dev.DeviceId : null,
                        PowerWatts: powerW,
                        SecondaryTempC: secondaryTempC,
                        SecondaryLabel: secondaryLabel));
                }
                catch
                {
                    // Keep polling other adapters safely.
                }
            }
        }

        private static bool TryReadDouble(in CtlOcTelemetryItem item, out double value)
        {
            if (item.Supported != 0 && ReadIgclTelemetryValue(item.DataType, item.RawValue) is double v &&
                !double.IsNaN(v) && !double.IsInfinity(v))
            {
                value = v;
                return true;
            }

            value = 0;
            return false;
        }

        public void Dispose()
        {
            try
            {
                _ = _close(_apiHandle);
            }
            catch
            {
                // Ignore close failures.
            }

            try
            {
                NativeLibrary.Free(_lib);
            }
            catch
            {
                // Ignore library free failures.
            }
        }
    }

    // -----------------------------------------------------------------------
    // Provider 4: Windows PDH ACPI Thermal Zones (non-admin fallback)
    // -----------------------------------------------------------------------
    private sealed class PdhThermalProvider : IDisposable
    {
        private const uint PdhFmtDouble = 0x00000200;
        private const uint PdhMoreData = 0x800007D2;

        private readonly nint _query;
        private readonly nint _counter;
        private byte[] _buffer = new byte[8 * 1024];

        private PdhThermalProvider(nint query, nint counter)
        {
            _query = query;
            _counter = counter;
        }

        public static PdhThermalProvider? TryCreate()
        {
            nint query = 0;
            try
            {
                if (PdhOpenQueryW(null, 0, out query) != 0)
                {
                    return null;
                }

                if (PdhAddEnglishCounterW(query, @"\Thermal Zone Information(*)\Temperature", 0, out nint counter) == 0)
                {
                    return new PdhThermalProvider(query, counter);
                }

                _ = PdhCloseQuery(query);
                return null;
            }
            catch
            {
                if (query != 0)
                {
                    try { _ = PdhCloseQuery(query); } catch { }
                }

                return null;
            }
        }

        public void Read(ref List<ThermalReading>? results)
        {
            try
            {
                if (PdhCollectQueryData(_query) != 0)
                {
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

                    if (status == PdhMoreData && bufferSize > 0 && bufferSize <= 2 * 1024 * 1024)
                    {
                        _buffer = new byte[bufferSize + 2048];
                        bufferSize = (uint)_buffer.Length;
                        fixed (byte* ptr = _buffer)
                        {
                            status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref bufferSize, out itemCount, (nint)ptr);
                        }
                    }

                    if (status != 0 || itemCount == 0)
                    {
                        return;
                    }

                    uint maxItems = bufferSize / (uint)sizeof(PdhFmtCounterValueItemW);
                    uint safeCount = Math.Min(itemCount, maxItems);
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

                            if (NormalizeThermalZoneTemp(item.FmtValue.DoubleValue) is not float tempC)
                            {
                                continue;
                            }

                            string instName = item.SzName != 0
                                ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)item.SzName).ToString().Trim()
                                : $"Zone {i}";
                            if (instName.Length == 0)
                            {
                                instName = $"Zone {i}";
                            }

                            // Clean up noisy ACPI prefixes like "\_TZ.TZ00" -> "TZ00".
                            string displayName = instName.StartsWith(@"\_TZ.", StringComparison.OrdinalIgnoreCase)
                                ? instName[5..]
                                : instName;

                            results ??= new List<ThermalReading>(4);
                            results.Add(new ThermalReading(
                                Id: $"acpi:{instName}",
                                Name: $"Thermal Zone {displayName}",
                                Source: "ACPI",
                                Kind: ThermalSensorKind.ThermalZone,
                                TempC: tempC));
                        }
                    }
                }
            }
            catch
            {
                // Ignore transient PDH failures.
            }
        }

        public void Dispose()
        {
            try
            {
                _ = PdhCloseQuery(_query);
            }
            catch
            {
                // Ignore.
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
}
