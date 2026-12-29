using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Arm = System.Runtime.Intrinsics.Arm;

namespace Iris.Cushty;

public sealed record HardwareCacheEntry(
    string Label,
    int Level,
    int Type,
    uint InstanceBytes,
    int InstanceCount,
    ulong TotalBytes,
    ushort LineSize,
    byte Associativity);

public sealed record CpuHardwareInfo(
    string Brand,
    string Vendor,
    string Architecture,
    string Socket,
    int? Family,
    int? Model,
    int? Stepping,
    int Packages,
    int PhysicalCores,
    int LogicalProcessors,
    int? PerformanceCores,
    int? EfficiencyCores,
    uint BaseClockMhz,
    uint MaxClockMhz,
    uint CurrentClockMhz,
    uint ExternalClockMhz,
    IReadOnlyList<HardwareCacheEntry> Caches,
    IReadOnlyList<string> Features);

public sealed record MemoryModuleInfo(
    string Slot,
    string Bank,
    ulong CapacityBytes,
    string MemoryType,
    uint ConfiguredSpeedMts,
    uint RatedSpeedMts,
    string FormFactor,
    string Manufacturer,
    string PartNumber);

public sealed record MemoryHardwareInfo(
    ulong InstalledBytes,
    ulong UsableBytes,
    ulong MaxCapacityBytes,
    int TotalSlots,
    int UsedSlots,
    IReadOnlyList<MemoryModuleInfo> Modules);

public sealed record GpuHardwareInfo(
    string Name,
    string Vendor,
    uint VendorId,
    uint DeviceId,
    uint SubSysId,
    uint Revision,
    ulong DedicatedVramBytes,
    ulong DedicatedSystemBytes,
    ulong SharedSystemBytes,
    bool IsSoftware,
    string DriverVersion);

public sealed record BoardHardwareInfo(
    string Manufacturer,
    string Product,
    string Version);

public sealed record BiosHardwareInfo(
    string Vendor,
    string Version,
    string ReleaseDate,
    string FirmwareMode);

public sealed record SystemHardwareInfo(
    string Manufacturer,
    string Model,
    string Family,
    string Sku,
    string OsDescription,
    string ComputerName,
    string ProcessArchitecture,
    ulong UptimeSeconds);

public sealed record HardwareSnapshot(
    CpuHardwareInfo Cpu,
    MemoryHardwareInfo Memory,
    IReadOnlyList<GpuHardwareInfo> Gpus,
    BoardHardwareInfo Board,
    BiosHardwareInfo Bios,
    SystemHardwareInfo System,
    DateTimeOffset CapturedAt,
    bool SmbiosAvailable);

/// <summary>
/// Pure C# NativeAOT-safe hardware identification service (CPUID, SMBIOS, GetLogicalProcessorInformationEx, DXGI, Registry).
/// Zero WMI, zero reflection, zero extra dependencies, and no admin privileges required.
/// Serial numbers and SMBIOS UUIDs are intentionally omitted for privacy.
/// </summary>
public static class HardwareService
{
    private const uint SmbiosProviderSignature = 0x52534D42; // 'RSMB'
    private const uint MaxFirmwareTableBytes = 16 * 1024 * 1024;
    private const uint MaxProcessorInfoBytes = 16 * 1024 * 1024;
    private const string DisplayClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string CentralProcessorKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

    internal readonly record struct CpuSignature(int Family, int Model, int Stepping, int BaseFamily, int BaseModel, int ExtFamily, int ExtModel);

    internal sealed record SmbiosBiosData(string Vendor, string Version, string ReleaseDate);
    internal sealed record SmbiosSystemData(string Manufacturer, string Product, string Version, string Sku, string Family);
    internal sealed record SmbiosBoardData(string Manufacturer, string Product, string Version);
    internal sealed record SmbiosProcessorData(
        string Socket,
        string Manufacturer,
        string Version,
        uint ExternalClockMhz,
        uint MaxSpeedMhz,
        uint CurrentSpeedMhz,
        int CoreCount,
        int ThreadCount);

    internal sealed record SmbiosParsedData(
        int MajorVersion,
        int MinorVersion,
        SmbiosBiosData Bios,
        SmbiosSystemData System,
        SmbiosBoardData Board,
        SmbiosProcessorData Processor,
        ulong MaxMemoryCapacityBytes,
        int TotalMemorySlots,
        List<MemoryModuleInfo> MemoryModules);

    public static HardwareSnapshot Read()
    {
        SmbiosParsedData? smbios = null;
        if (OperatingSystem.IsWindows())
        {
            byte[]? rawSmbios = TryReadRawSmbios();
            if (rawSmbios is { Length: >= 8 })
            {
                smbios = ParseSmbios(rawSmbios);
            }
        }

        CpuHardwareInfo cpu = ReadCpuInfo(smbios?.Processor);
        MemoryHardwareInfo memory = ReadMemoryInfo(smbios);
        List<GpuHardwareInfo> gpus = ReadGpuInfo();
        BoardHardwareInfo board = new(
            smbios?.Board.Manufacturer ?? "",
            smbios?.Board.Product ?? "",
            smbios?.Board.Version ?? "");

        string firmwareMode = OperatingSystem.IsWindows() ? ReadFirmwareMode() : "Unknown";
        BiosHardwareInfo bios = new(
            smbios?.Bios.Vendor ?? "",
            smbios?.Bios.Version ?? "",
            smbios?.Bios.ReleaseDate ?? "",
            firmwareMode);

        string computerName = "";
        try
        {
            computerName = Environment.MachineName;
        }
        catch
        {
            // Ignore restricted environments.
        }

        SystemHardwareInfo system = new(
            smbios?.System.Manufacturer ?? "",
            smbios?.System.Product ?? "",
            smbios?.System.Family ?? "",
            smbios?.System.Sku ?? "",
            RuntimeInformation.OSDescription,
            computerName,
            RuntimeInformation.OSArchitecture.ToString(),
            (ulong)Math.Max(0, Environment.TickCount64 / 1000));

        return new HardwareSnapshot(
            cpu,
            memory,
            gpus,
            board,
            bios,
            system,
            DateTimeOffset.Now,
            smbios != null);
    }

    private static CpuHardwareInfo ReadCpuInfo(SmbiosProcessorData? smbiosCpu)
    {
        string brand = "";
        string vendor = "";
        int? family = null;
        int? model = null;
        int? stepping = null;
        uint regBaseMhz = 0;
        var features = new List<string>(16);

        if (X86Base.IsSupported)
        {
            try
            {
                ReadCpuId(out brand, out vendor, out CpuSignature sig, features);
                family = sig.Family;
                model = sig.Model;
                stepping = sig.Stepping;
            }
            catch
            {
                // Keep empty and fall back to registry/SMBIOS.
            }
        }
        else if (Arm.ArmBase.IsSupported)
        {
            try
            {
                ReadArmFeatures(features);
            }
            catch
            {
                // Ignore unsupported ARM intrinsic queries on older/emulated environments.
            }
        }

        if (OperatingSystem.IsWindows())
        {
            ReadCentralProcessorRegistry(out string regBrand, out string regVendor, out regBaseMhz);
            if (brand.Length == 0) brand = regBrand;
            if (vendor.Length == 0) vendor = regVendor;
        }

        if (brand.Length == 0 && smbiosCpu != null) brand = smbiosCpu.Version;
        if (vendor.Length == 0 && smbiosCpu != null) vendor = smbiosCpu.Manufacturer;

        brand = NormalizeCpuBrand(brand);
        if (brand.Length == 0)
        {
            brand = "Unknown Processor";
        }

        int packages = 1;
        int physicalCores = 0;
        int? pCores = null;
        int? eCores = null;
        List<HardwareCacheEntry> caches = [];

        if (OperatingSystem.IsWindows())
        {
            TryReadProcessorTopology(out packages, out physicalCores, out pCores, out eCores, caches);
        }

        if (physicalCores <= 0)
        {
            int logicalCount = Math.Max(1, Environment.ProcessorCount);
            physicalCores = smbiosCpu is { CoreCount: > 0 } && smbiosCpu.CoreCount <= logicalCount
                ? smbiosCpu.CoreCount
                : logicalCount;
        }

        uint baseMhz = regBaseMhz > 0 ? regBaseMhz : (smbiosCpu?.CurrentSpeedMhz ?? 0);
        uint maxMhz = smbiosCpu?.MaxSpeedMhz ?? 0;
        uint curMhz = smbiosCpu?.CurrentSpeedMhz ?? 0;
        uint extMhz = smbiosCpu?.ExternalClockMhz ?? 0;

        return new CpuHardwareInfo(
            Brand: brand,
            Vendor: vendor,
            Architecture: RuntimeInformation.OSArchitecture.ToString(),
            Socket: smbiosCpu?.Socket ?? "",
            Family: family,
            Model: model,
            Stepping: stepping,
            Packages: Math.Max(1, packages),
            PhysicalCores: physicalCores,
            LogicalProcessors: Environment.ProcessorCount,
            PerformanceCores: pCores,
            EfficiencyCores: eCores,
            BaseClockMhz: baseMhz,
            MaxClockMhz: maxMhz,
            CurrentClockMhz: curMhz,
            ExternalClockMhz: extMhz,
            Caches: caches,
            Features: features);
    }

    private static void ReadCpuId(out string brand, out string vendor, out CpuSignature signature, List<string> features)
    {
        var (maxBasicRaw, ebx0, ecx0, edx0) = X86Base.CpuId(0, 0);
        uint maxBasic = unchecked((uint)maxBasicRaw);
        Span<byte> vendorBytes = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(vendorBytes[0..4], ebx0);
        BinaryPrimitives.WriteInt32LittleEndian(vendorBytes[4..8], edx0);
        BinaryPrimitives.WriteInt32LittleEndian(vendorBytes[8..12], ecx0);
        vendor = DecodeAscii(vendorBytes);

        signature = default;
        if (maxBasic >= 1 && maxBasic <= 0x1000)
        {
            var (eax1, _, ecx1, edx1) = X86Base.CpuId(1, 0);
            signature = DecodeCpuSignature(eax1);

            if ((edx1 & (1 << 23)) != 0) features.Add("MMX");
            if ((edx1 & (1 << 25)) != 0) features.Add("SSE");
            if ((edx1 & (1 << 26)) != 0) features.Add("SSE2");
            if ((ecx1 & (1 << 0)) != 0) features.Add("SSE3");
            if ((ecx1 & (1 << 9)) != 0) features.Add("SSSE3");
            if ((ecx1 & (1 << 19)) != 0) features.Add("SSE4.1");
            if ((ecx1 & (1 << 20)) != 0) features.Add("SSE4.2");
            if ((ecx1 & (1 << 12)) != 0) features.Add("FMA");
            if ((ecx1 & (1 << 25)) != 0) features.Add("AES");
            if ((ecx1 & (1 << 28)) != 0) features.Add("AVX");
            if ((ecx1 & (1 << 29)) != 0) features.Add("F16C");
        }

        if (maxBasic >= 7 && maxBasic <= 0x1000)
        {
            var (_, ebx7, _, _) = X86Base.CpuId(7, 0);
            if ((ebx7 & (1 << 3)) != 0) features.Add("BMI1");
            if ((ebx7 & (1 << 5)) != 0) features.Add("AVX2");
            if ((ebx7 & (1 << 8)) != 0) features.Add("BMI2");
            if ((ebx7 & (1 << 16)) != 0) features.Add("AVX-512F");
            if ((ebx7 & (1 << 29)) != 0) features.Add("SHA");
        }

        brand = "";
        var (extMaxRaw, _, _, _) = X86Base.CpuId(unchecked((int)0x80000000), 0);
        uint extMax = unchecked((uint)extMaxRaw);

        if (extMax >= 0x80000001)
        {
            var (_, _, extEcx, _) = X86Base.CpuId(unchecked((int)0x80000001), 0);
            if ((extEcx & (1 << 6)) != 0) features.Add("SSE4a");
            if ((extEcx & (1 << 5)) != 0) features.Add("LZCNT");
        }

        if (extMax >= 0x80000004)
        {
            Span<byte> brandBytes = stackalloc byte[48];
            for (int i = 0; i < 3; i++)
            {
                var (eax, ebx, ecx, edx) = X86Base.CpuId(unchecked((int)(0x80000002u + (uint)i)), 0);
                int offset = i * 16;
                BinaryPrimitives.WriteInt32LittleEndian(brandBytes.Slice(offset, 4), eax);
                BinaryPrimitives.WriteInt32LittleEndian(brandBytes.Slice(offset + 4, 4), ebx);
                BinaryPrimitives.WriteInt32LittleEndian(brandBytes.Slice(offset + 8, 4), ecx);
                BinaryPrimitives.WriteInt32LittleEndian(brandBytes.Slice(offset + 12, 4), edx);
            }

            brand = NormalizeCpuBrand(DecodeAscii(brandBytes));
        }
    }

    private static void ReadArmFeatures(List<string> features)
    {
        if (Arm.AdvSimd.IsSupported) features.Add("NEON");
        if (Arm.Aes.IsSupported) features.Add("AES");
        if (Arm.Sha1.IsSupported) features.Add("SHA1");
        if (Arm.Sha256.IsSupported) features.Add("SHA256");
        if (Arm.Crc32.IsSupported) features.Add("CRC32");
        if (Arm.Dp.IsSupported) features.Add("DotProd");
        if (Arm.Rdm.IsSupported) features.Add("RDM");
        if (Arm.AdvSimd.Arm64.IsSupported) features.Add("ASIMD");
    }

    internal static CpuSignature DecodeCpuSignature(int eax)
    {
        uint v = unchecked((uint)eax);
        int stepping = (int)(v & 0x0F);
        int baseModel = (int)((v >> 4) & 0x0F);
        int baseFamily = (int)((v >> 8) & 0x0F);
        int extModel = (int)((v >> 16) & 0x0F);
        int extFamily = (int)((v >> 20) & 0xFF);

        int family = baseFamily == 0x0F ? baseFamily + extFamily : baseFamily;
        int model = baseFamily is 0x06 or 0x0F ? ((extModel << 4) | baseModel) : baseModel;
        return new CpuSignature(family, model, stepping, baseFamily, baseModel, extFamily, extModel);
    }

    internal static string NormalizeCpuBrand(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        var sb = new StringBuilder(raw.Length);
        bool prevSpace = true;
        foreach (char c in raw)
        {
            if (c == '\0')
            {
                break;
            }

            if (char.IsControl(c))
            {
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static MemoryHardwareInfo ReadMemoryInfo(SmbiosParsedData? smbios)
    {
        ulong usableBytes = 0;
        ulong installedBytes = 0;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                MemoryStatusEx status = new() { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    usableBytes = status.TotalPhys;
                }
            }
            catch
            {
                // Ignore on restricted or emulated environments.
            }

            try
            {
                if (GetPhysicallyInstalledSystemMemory(out ulong installedKb) && installedKb > 0)
                {
                    installedBytes = checkedMul(installedKb, 1024UL);
                }
            }
            catch
            {
                // Older BIOS/VMs often fail this call with ERROR_INVALID_DATA.
            }
        }

        List<MemoryModuleInfo> modules = smbios?.MemoryModules ?? [];
        ulong dimmSum = 0;
        foreach (MemoryModuleInfo m in modules)
        {
            dimmSum = checkedAdd(dimmSum, m.CapacityBytes);
        }

        // Guard against buggy old BIOSes returning a smaller installed total than usable OS RAM.
        if (installedBytes < usableBytes)
        {
            installedBytes = dimmSum >= usableBytes ? dimmSum : usableBytes;
        }

        if (installedBytes == 0)
        {
            installedBytes = dimmSum > 0 ? dimmSum : usableBytes;
        }

        if (usableBytes == 0)
        {
            usableBytes = installedBytes;
        }

        int totalSlots = smbios?.TotalMemorySlots ?? 0;
        if (totalSlots < modules.Count)
        {
            totalSlots = modules.Count;
        }

        return new MemoryHardwareInfo(
            InstalledBytes: installedBytes,
            UsableBytes: usableBytes,
            MaxCapacityBytes: smbios?.MaxMemoryCapacityBytes ?? 0,
            TotalSlots: totalSlots,
            UsedSlots: modules.Count,
            Modules: modules);

        static ulong checkedAdd(ulong a, ulong b) => ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
        static ulong checkedMul(ulong a, ulong b) => b != 0 && a > ulong.MaxValue / b ? ulong.MaxValue : a * b;
    }

    private static List<GpuHardwareInfo> ReadGpuInfo()
    {
        var gpus = new List<GpuHardwareInfo>();
        if (!OperatingSystem.IsWindows())
        {
            return gpus;
        }

        List<GpuSampler.DxgiAdapterInfo> adapters = GpuSampler.EnumerateAdapters();
        if (adapters.Count == 0)
        {
            return gpus;
        }

        List<(string Desc, string DriverVersion, string MatchingDeviceId)> regDrivers = ReadGpuDriverRegistryEntries();
        var seenLuids = new HashSet<long>();

        foreach (GpuSampler.DxgiAdapterInfo adapter in adapters)
        {
            if (adapter.AdapterLuid != 0 && !seenLuids.Add(adapter.AdapterLuid))
            {
                continue;
            }

            string driverVersion = MatchDriverVersion(adapter, regDrivers);
            string name = adapter.Description.Length > 0 ? adapter.Description : "Unknown Display Adapter";
            gpus.Add(new GpuHardwareInfo(
                Name: name,
                Vendor: ResolvePciVendor(adapter.VendorId),
                VendorId: adapter.VendorId,
                DeviceId: adapter.DeviceId,
                SubSysId: adapter.SubSysId,
                Revision: adapter.Revision,
                DedicatedVramBytes: adapter.DedicatedVideoMemory,
                DedicatedSystemBytes: adapter.DedicatedSystemMemory,
                SharedSystemBytes: adapter.SharedSystemMemory,
                IsSoftware: adapter.IsSoftware,
                DriverVersion: driverVersion));
        }

        return gpus;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadCentralProcessorRegistry(out string brand, out string vendor, out uint mhz)
    {
        brand = "";
        vendor = "";
        mhz = 0;

        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(CentralProcessorKey, writable: false);
            if (key == null)
            {
                return;
            }

            brand = key.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "";
            vendor = key.GetValue("VendorIdentifier")?.ToString()?.Trim() ?? "";
            object? rawMhz = key.GetValue("~MHz");
            if (rawMhz is int iMhz && iMhz > 0)
            {
                mhz = (uint)iMhz;
            }
            else if (rawMhz is uint uMhz)
            {
                mhz = uMhz;
            }
        }
        catch
        {
            // Ignore unreadable registry key.
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<(string Desc, string DriverVersion, string MatchingDeviceId)> ReadGpuDriverRegistryEntries()
    {
        var entries = new List<(string, string, string)>();
        try
        {
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(DisplayClassKey, writable: false);
            if (classKey == null)
            {
                return entries;
            }

            foreach (string subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !uint.TryParse(subName, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                try
                {
                    using RegistryKey? sub = classKey.OpenSubKey(subName, writable: false);
                    if (sub == null)
                    {
                        continue;
                    }

                    string desc = sub.GetValue("DriverDesc")?.ToString()?.Trim() ?? "";
                    string ver = sub.GetValue("DriverVersion")?.ToString()?.Trim() ?? "";
                    string matchId = sub.GetValue("MatchingDeviceId")?.ToString()?.Trim() ?? "";
                    if (ver.Length > 0 && (desc.Length > 0 || matchId.Length > 0))
                    {
                        entries.Add((desc, ver, matchId));
                    }
                }
                catch
                {
                    // Skip inaccessible subkey.
                }
            }
        }
        catch
        {
            // Ignore inaccessible class key.
        }

        return entries;
    }

    private static string MatchDriverVersion(
        GpuSampler.DxgiAdapterInfo adapter,
        List<(string Desc, string DriverVersion, string MatchingDeviceId)> regEntries)
    {
        if (regEntries.Count == 0)
        {
            return "";
        }

        // First try PCI VEN_XXXX&DEV_YYYY exact match for standard 16-bit PCI IDs.
        if (adapter.VendorId <= 0xFFFF && adapter.DeviceId <= 0xFFFF)
        {
            string venDev = $"VEN_{adapter.VendorId:X4}&DEV_{adapter.DeviceId:X4}";
            foreach (var entry in regEntries)
            {
                if (entry.MatchingDeviceId.Contains(venDev, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.DriverVersion;
                }
            }
        }

        // Fall back to exact description match.
        if (adapter.Description.Length > 0)
        {
            foreach (var entry in regEntries)
            {
                if (string.Equals(entry.Desc, adapter.Description, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.DriverVersion;
                }
            }
        }

        return "";
    }

    [SupportedOSPlatform("windows")]
    private static string ReadFirmwareMode()
    {
        try
        {
            if (GetFirmwareType(out uint fwType))
            {
                return fwType switch
                {
                    1 => "Legacy BIOS",
                    2 => "UEFI",
                    _ => "Unknown",
                };
            }
        }
        catch
        {
            // Ignore on older/restricted systems.
        }

        return "Unknown";
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? TryReadRawSmbios()
    {
        try
        {
            uint required = GetSystemFirmwareTable(SmbiosProviderSignature, 0, IntPtr.Zero, 0);
            if (required < 8 || required > MaxFirmwareTableBytes)
            {
                return null;
            }

            byte[] buffer = new byte[required];
            unsafe
            {
                fixed (byte* ptr = buffer)
                {
                    uint written = GetSystemFirmwareTable(SmbiosProviderSignature, 0, (IntPtr)ptr, required);
                    if (written < 8 || written > required)
                    {
                        return null;
                    }

                    if (written < required)
                    {
                        Array.Resize(ref buffer, (int)written);
                    }
                }
            }

            return buffer;
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool TryReadProcessorTopology(
        out int packages,
        out int physicalCores,
        out int? pCores,
        out int? eCores,
        List<HardwareCacheEntry> caches)
    {
        packages = 0;
        physicalCores = 0;
        pCores = null;
        eCores = null;
        caches.Clear();

        try
        {
            const int RelationAll = 0xFFFF;
            uint required = 0;
            _ = GetLogicalProcessorInformationEx(RelationAll, IntPtr.Zero, ref required);
            if (required < 8 || required > MaxProcessorInfoBytes)
            {
                return false;
            }

            byte[] buffer = new byte[required + 1024];
            uint bufLen = (uint)buffer.Length;
            bool ok;
            fixed (byte* ptr = buffer)
            {
                ok = GetLogicalProcessorInformationEx(RelationAll, (IntPtr)ptr, ref bufLen);
            }

            if (!ok || bufLen < 8)
            {
                return false;
            }

            int validBytes = (int)Math.Min(bufLen, (uint)buffer.Length);
            var effClassCounts = new Dictionary<byte, int>();
            var cacheGroups = new Dictionary<(int Level, int Type, uint Size, ushort LineSize, byte Assoc), int>();

            int offset = 0;
            while (offset >= 0 && offset + 8 <= validBytes)
            {
                int relationship = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset, 4));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 4, 4));
                if (size < 8 || (long)offset + size > validBytes)
                {
                    break;
                }

                if (relationship == 0 && size >= 0x0A) // RelationProcessorCore
                {
                    physicalCores++;
                    byte effClass = buffer[offset + 0x09];
                    effClassCounts.TryGetValue(effClass, out int count);
                    effClassCounts[effClass] = count + 1;
                }
                else if (relationship == 3) // RelationProcessorPackage
                {
                    packages++;
                }
                else if (relationship == 2 && size >= 0x14) // RelationCache
                {
                    byte level = buffer[offset + 0x08];
                    byte assoc = buffer[offset + 0x09];
                    ushort lineSize = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(offset + 0x0A, 2));
                    uint cacheSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 0x0C, 4));
                    int cacheType = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(offset + 0x10, 4));

                    // Skip trace cache (type 3) or invalid zero-size entries.
                    if (level is >= 1 and <= 4 && cacheSize > 0 && cacheType is >= 0 and <= 2)
                    {
                        var key = (level, cacheType, cacheSize, lineSize, assoc);
                        cacheGroups.TryGetValue(key, out int instCount);
                        cacheGroups[key] = instCount + 1;
                    }
                }

                offset += (int)size;
            }

            if (effClassCounts.Count >= 2)
            {
                byte maxClass = 0;
                foreach (byte c in effClassCounts.Keys)
                {
                    if (c > maxClass) maxClass = c;
                }

                int perf = effClassCounts[maxClass];
                int eff = 0;
                foreach (var kv in effClassCounts)
                {
                    if (kv.Key != maxClass) eff += kv.Value;
                }

                pCores = perf;
                eCores = eff;
            }

            foreach (var kv in cacheGroups)
            {
                (int level, int type, uint size, ushort lineSize, byte assoc) = kv.Key;
                int instCount = kv.Value;
                string label = (level, type) switch
                {
                    (1, 2) => "L1 Data",
                    (1, 1) => "L1 Instruction",
                    (1, 0) => "L1 Unified",
                    (2, 0) => "L2",
                    (2, 2) => "L2 Data",
                    (2, 1) => "L2 Instruction",
                    (3, 0) => "L3",
                    (4, 0) => "L4",
                    _ => $"L{level}",
                };

                caches.Add(new HardwareCacheEntry(
                    label,
                    level,
                    type,
                    size,
                    instCount,
                    (ulong)size * (ulong)instCount,
                    lineSize,
                    assoc));
            }

            caches.Sort(static (a, b) =>
            {
                int cmp = a.Level.CompareTo(b.Level);
                if (cmp != 0) return cmp;
                // Show L1 Data before L1 Instruction.
                return b.Type.CompareTo(a.Type);
            });

            return physicalCores > 0 || caches.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a Windows RawSMBIOSData buffer (8-byte header + SMBIOS structures) with strict bounds checks.
    /// Intentionally skips serial numbers and UUIDs for privacy.
    /// </summary>
    internal static SmbiosParsedData ParseSmbios(ReadOnlySpan<byte> raw)
    {
        var bios = new SmbiosBiosData("", "", "");
        var system = new SmbiosSystemData("", "", "", "", "");
        var board = new SmbiosBoardData("", "", "");
        var processor = new SmbiosProcessorData("", "", "", 0, 0, 0, 0, 0);
        ulong maxMemBytes = 0;
        int totalSlots = 0;
        var modules = new List<MemoryModuleInfo>();

        if (raw.Length < 8)
        {
            return new SmbiosParsedData(0, 0, bios, system, board, processor, 0, 0, modules);
        }

        int major = raw[1];
        int minor = raw[2];
        uint declaredLen = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        if (declaredLen == 0)
        {
            return new SmbiosParsedData(major, minor, bios, system, board, processor, 0, 0, modules);
        }

        int tableEnd = 8 + (int)Math.Min((long)declaredLen, raw.Length - 8);
        int pos = 8;
        bool hasBios = false;
        bool hasSystem = false;
        bool hasBoard = false;
        bool hasProcessor = false;
        SmbiosProcessorData? fallbackProcessor = null;

        while (pos + 4 <= tableEnd)
        {
            byte type = raw[pos];
            byte structLen = raw[pos + 1];
            if (structLen < 4 || pos + structLen > tableEnd)
            {
                break;
            }

            ReadOnlySpan<byte> s = raw.Slice(pos, structLen);
            int strStart = pos + structLen;
            int strEnd = strStart;
            bool foundTerminator = false;
            while (strEnd + 1 < tableEnd)
            {
                if (raw[strEnd] == 0 && raw[strEnd + 1] == 0)
                {
                    foundTerminator = true;
                    break;
                }

                strEnd++;
            }

            if (!foundTerminator)
            {
                break;
            }

            ReadOnlySpan<byte> strSection = strEnd > strStart ? raw.Slice(strStart, strEnd - strStart + 1) : ReadOnlySpan<byte>.Empty;
            int nextPos = strEnd + 2;

            switch (type)
            {
                case 0 when !hasBios:
                {
                    hasBios = true;
                    string vendor = structLen > 0x04 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x04])) : "";
                    string version = structLen > 0x05 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x05])) : "";
                    string date = structLen > 0x08 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x08])) : "";
                    bios = new SmbiosBiosData(vendor, version, date);
                    break;
                }

                case 1 when !hasSystem:
                {
                    hasSystem = true;
                    string mfg = structLen > 0x04 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x04])) : "";
                    string product = structLen > 0x05 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x05])) : "";
                    string version = structLen > 0x06 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x06])) : "";
                    string sku = structLen > 0x19 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x19])) : "";
                    string family = structLen > 0x1A ? CleanSmbiosString(GetSmbiosString(strSection, s[0x1A])) : "";
                    system = new SmbiosSystemData(mfg, product, version, sku, family);
                    break;
                }

                case 2 when !hasBoard:
                {
                    hasBoard = true;
                    string mfg = structLen > 0x04 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x04])) : "";
                    string product = structLen > 0x05 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x05])) : "";
                    string version = structLen > 0x06 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x06])) : "";
                    board = new SmbiosBoardData(mfg, product, version);
                    break;
                }

                case 4 when !hasProcessor:
                {
                    // Skip unpopulated CPU sockets (status byte at 0x18 bit 6 == 0),
                    // but keep the first plausible entry as fallback for quirky old BIOSes/VMs.
                    bool populated = structLen <= 0x18 || (s[0x18] & 0x40) != 0;

                    string socket = structLen > 0x04 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x04])) : "";
                    string mfg = structLen > 0x07 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x07])) : "";
                    string version = structLen > 0x10 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x10])) : "";
                    uint extClk = SanitizeClockMhz(structLen >= 0x14 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x12, 2)) : 0u);
                    uint maxSpd = SanitizeClockMhz(structLen >= 0x16 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x14, 2)) : 0u);
                    uint curSpd = SanitizeClockMhz(structLen >= 0x18 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x16, 2)) : 0u);

                    int cores = structLen > 0x23 ? s[0x23] : 0;
                    if (cores == 0xFF)
                    {
                        cores = structLen >= 0x2C ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x2A, 2)) : 0;
                    }

                    int threads = structLen > 0x25 ? s[0x25] : 0;
                    if (threads == 0xFF)
                    {
                        threads = structLen >= 0x30 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x2E, 2)) : 0;
                    }

                    var parsedCpu = new SmbiosProcessorData(socket, mfg, version, extClk, maxSpd, curSpd, cores, threads);
                    if (populated)
                    {
                        hasProcessor = true;
                        processor = parsedCpu;
                    }
                    else if (fallbackProcessor == null && (version.Length > 0 || maxSpd > 0 || curSpd > 0))
                    {
                        fallbackProcessor = parsedCpu;
                    }

                    break;
                }

                case 16:
                {
                    // Only count System Memory arrays (Use == 0x03).
                    byte use = structLen > 0x05 ? s[0x05] : (byte)0x03;
                    if (use != 0x03)
                    {
                        break;
                    }

                    if (structLen >= 0x0B)
                    {
                        uint maxKb = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(0x07, 4));
                        if (maxKb == 0x8000_0000u && structLen >= 0x17)
                        {
                            maxMemBytes = checkedAdd(maxMemBytes, BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(0x0F, 8)));
                        }
                        else if (maxKb > 0 && maxKb < 0x8000_0000u)
                        {
                            maxMemBytes = checkedAdd(maxMemBytes, (ulong)maxKb * 1024UL);
                        }
                    }

                    if (structLen >= 0x0F)
                    {
                        ushort slotCount = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x0D, 2));
                        if (slotCount > 0 && slotCount <= 1024)
                        {
                            totalSlots += slotCount;
                        }
                    }

                    break;
                }

                case 17:
                {
                    if (structLen < 0x0E)
                    {
                        break;
                    }

                    ushort rawSize = BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x0C, 2));
                    if (rawSize == 0 || rawSize == 0xFFFF)
                    {
                        break; // Empty or unknown slot.
                    }

                    ulong capBytes;
                    if (rawSize == 0x7FFF)
                    {
                        if (structLen < 0x20)
                        {
                            break;
                        }

                        uint extMb = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(0x1C, 4)) & 0x7FFF_FFFFu;
                        if (extMb == 0)
                        {
                            break;
                        }

                        capBytes = (ulong)extMb * 1024UL * 1024UL;
                    }
                    else if ((rawSize & 0x8000) != 0)
                    {
                        capBytes = (ulong)(rawSize & 0x7FFF) * 1024UL;
                    }
                    else
                    {
                        capBytes = (ulong)rawSize * 1024UL * 1024UL;
                    }

                    string formFactor = structLen > 0x0E ? DecodeMemoryFormFactor(s[0x0E]) : "Unknown";
                    string slot = structLen > 0x10 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x10])) : "";
                    string bank = structLen > 0x11 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x11])) : "";
                    string memType = structLen > 0x12 ? DecodeMemoryType(s[0x12]) : "Unknown";

                    uint ratedSpeed = structLen >= 0x17 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x15, 2)) : 0u;
                    if (ratedSpeed == 0xFFFF && structLen >= 0x58)
                    {
                        ratedSpeed = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(0x54, 4));
                    }
                    else if (ratedSpeed == 0xFFFF)
                    {
                        ratedSpeed = 0;
                    }

                    uint cfgSpeed = structLen >= 0x22 ? BinaryPrimitives.ReadUInt16LittleEndian(s.Slice(0x20, 2)) : 0u;
                    if (cfgSpeed == 0xFFFF && structLen >= 0x5C)
                    {
                        cfgSpeed = BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(0x58, 4));
                    }
                    else if (cfgSpeed == 0xFFFF)
                    {
                        cfgSpeed = 0;
                    }

                    string mfg = structLen > 0x17 ? CleanSmbiosString(GetSmbiosString(strSection, s[0x17])) : "";
                    string part = structLen > 0x1A ? CleanSmbiosString(GetSmbiosString(strSection, s[0x1A])) : "";

                    modules.Add(new MemoryModuleInfo(
                        Slot: slot.Length > 0 ? slot : $"Slot {modules.Count + 1}",
                        Bank: bank,
                        CapacityBytes: capBytes,
                        MemoryType: memType,
                        ConfiguredSpeedMts: cfgSpeed > 0 ? cfgSpeed : ratedSpeed,
                        RatedSpeedMts: ratedSpeed,
                        FormFactor: formFactor,
                        Manufacturer: mfg,
                        PartNumber: part));
                    break;
                }

                case 127:
                    if (!hasProcessor && fallbackProcessor != null)
                    {
                        processor = fallbackProcessor;
                    }

                    return new SmbiosParsedData(major, minor, bios, system, board, processor, maxMemBytes, totalSlots, modules);
            }

            pos = nextPos;
        }

        if (!hasProcessor && fallbackProcessor != null)
        {
            processor = fallbackProcessor;
        }

        return new SmbiosParsedData(major, minor, bios, system, board, processor, maxMemBytes, totalSlots, modules);

        static ulong checkedAdd(ulong a, ulong b) => ulong.MaxValue - a < b ? ulong.MaxValue : a + b;
        static uint SanitizeClockMhz(uint mhz) => mhz is > 0 and < 20000 ? mhz : 0u;
    }

    internal static string GetSmbiosString(ReadOnlySpan<byte> strSection, byte index)
    {
        if (index == 0 || strSection.IsEmpty)
        {
            return "";
        }

        int current = 1;
        int pos = 0;
        while (pos < strSection.Length)
        {
            int relZero = strSection[pos..].IndexOf((byte)0);
            int end = relZero >= 0 ? pos + relZero : strSection.Length;
            if (current == index)
            {
                return DecodeAscii(strSection.Slice(pos, end - pos));
            }

            if (relZero < 0)
            {
                break;
            }

            pos = end + 1;
            current++;
        }

        return "";
    }

    internal static string CleanSmbiosString(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return "";
        }

        if (trimmed.Equals("To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Filled By O.E.M.", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Default string", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Not Specified", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Not Applicable", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Not Available", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Not Present", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Empty", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("System Product Name", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("System Manufacturer", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("System Version", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Base Board Product Name", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Base Board Manufacturer", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Base Board Version", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Type1ProductConfigId", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("SKU", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("None", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("N/A", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        bool hasAlnum = false;
        foreach (char c in trimmed)
        {
            if (char.IsLetterOrDigit(c))
            {
                hasAlnum = true;
                break;
            }
        }

        return hasAlnum ? trimmed : "";
    }

    internal static string DecodeMemoryType(byte code) => code switch
    {
        0x03 => "DRAM",
        0x0F => "SDRAM",
        0x10 => "RDRAM",
        0x12 => "DDR",
        0x13 => "DDR2",
        0x14 => "DDR2 FB-DIMM",
        0x18 => "DDR3",
        0x19 => "FB-DIMM DDR2",
        0x1A => "DDR4",
        0x1B => "LPDDR",
        0x1C => "LPDDR2",
        0x1D => "LPDDR3",
        0x1E => "LPDDR4",
        0x20 => "HBM",
        0x21 => "HBM2",
        0x22 => "DDR5",
        0x23 => "LPDDR5",
        0x24 => "HBM3",
        _ => "Unknown",
    };

    internal static string DecodeMemoryFormFactor(byte code) => code switch
    {
        0x03 => "SIMM",
        0x04 => "SIP",
        0x05 => "Chip",
        0x06 => "DIP",
        0x07 => "ZIP",
        0x08 => "Proprietary",
        0x09 => "DIMM",
        0x0A => "TSOP",
        0x0B => "Row of chips",
        0x0C => "RIMM",
        0x0D => "SODIMM",
        0x0E => "SRIMM",
        0x0F => "FB-DIMM",
        0x10 => "Die",
        _ => "Unknown",
    };

    internal static string ResolvePciVendor(uint vendorId) => vendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x1414 => "Microsoft",
        0x5143 or 0x4D4F or 0x4D4F4351 => "Qualcomm",
        0x1AF4 => "Red Hat (VirtIO)",
        0x15AD => "VMware",
        0x80EE => "VirtualBox",
        0x1234 => "QEMU",
        0x1A03 => "ASPEED",
        0x102B => "Matrox",
        0x1106 => "VIA",
        0x1039 => "SiS",
        0x5333 => "S3 Graphics",
        0x121A => "3dfx",
        0x106B => "Apple",
        0x13B5 => "Arm",
        _ => vendorId > 0 ? $"0x{vendorId:X4}" : "Unknown",
    };

    internal static string FormatCacheSize(ulong bytes)
    {
        if (bytes >= 1024UL * 1024UL)
        {
            double mb = bytes / (1024.0 * 1024.0);
            return Math.Abs(mb - Math.Round(mb)) < 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"{mb:0} MB")
                : string.Create(CultureInfo.InvariantCulture, $"{mb:0.#} MB");
        }

        if (bytes >= 1024UL)
        {
            double kb = bytes / 1024.0;
            return Math.Abs(kb - Math.Round(kb)) < 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"{kb:0} KB")
                : string.Create(CultureInfo.InvariantCulture, $"{kb:0.#} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }

    internal static string FormatRamSize(ulong bytes)
    {
        if (bytes == 0)
        {
            return "—";
        }

        if (bytes >= 1024UL * 1024UL * 1024UL * 1024UL)
        {
            double tb = bytes / (1024.0 * 1024.0 * 1024.0 * 1024.0);
            return string.Create(CultureInfo.InvariantCulture, $"{tb:0.##} TB");
        }

        if (bytes >= 1024UL * 1024UL * 1024UL)
        {
            double gb = bytes / (1024.0 * 1024.0 * 1024.0);
            return Math.Abs(gb - Math.Round(gb)) < 0.05
                ? string.Create(CultureInfo.InvariantCulture, $"{gb:0} GB")
                : string.Create(CultureInfo.InvariantCulture, $"{gb:0.0} GB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB");
    }

    internal static string FormatSpeed(uint mts) => mts > 0 ? string.Create(CultureInfo.InvariantCulture, $"{mts} MT/s") : "—";

    internal static string FormatFrequency(uint mhz)
    {
        if (mhz == 0)
        {
            return "—";
        }

        return mhz >= 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{mhz / 1000.0:0.00} GHz ({mhz} MHz)")
            : string.Create(CultureInfo.InvariantCulture, $"{mhz} MHz");
    }

    internal static string FormatCoreSummary(CpuHardwareInfo cpu)
    {
        if (cpu.PerformanceCores is int p && cpu.EfficiencyCores is int e && (p > 0 || e > 0))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{cpu.PhysicalCores}C ({p}P + {e}E) / {cpu.LogicalProcessors}T");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{cpu.PhysicalCores}C / {cpu.LogicalProcessors}T");
    }

    internal static string FormatUptime(ulong seconds)
    {
        const ulong MaxSafeSeconds = 365_000_000UL; // ~1000 years, safely inside TimeSpan.MaxValue.
        TimeSpan ts = TimeSpan.FromSeconds(Math.Min(seconds, MaxSafeSeconds));
        if (ts.Days > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ts.Days}d {ts.Hours}h {ts.Minutes}m");
        }

        if (ts.Hours > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ts.Hours}h {ts.Minutes}m");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes}m {ts.Seconds}s");
    }

    public static string FormatSummary(HardwareSnapshot snap)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("Iris Hardware Summary");
        sb.AppendLine("=====================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Captured: {snap.CapturedAt:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine();

        sb.AppendLine("[System]");
        if (snap.System.ComputerName.Length > 0) sb.AppendLine($"Machine: {snap.System.ComputerName}");
        if (snap.System.Manufacturer.Length > 0 || snap.System.Model.Length > 0)
            sb.AppendLine($"Model: {JoinNonEmpty(snap.System.Manufacturer, snap.System.Model)}");
        sb.AppendLine($"OS: {snap.System.OsDescription} ({snap.System.ProcessArchitecture})");
        sb.AppendLine($"Uptime: {FormatUptime(snap.System.UptimeSeconds)}");
        sb.AppendLine();

        sb.AppendLine("[CPU]");
        sb.AppendLine($"Name: {snap.Cpu.Brand}");
        if (snap.Cpu.Vendor.Length > 0) sb.AppendLine($"Vendor: {snap.Cpu.Vendor}");
        if (snap.Cpu.Socket.Length > 0) sb.AppendLine($"Socket: {snap.Cpu.Socket}");
        sb.AppendLine($"Topology: {FormatCoreSummary(snap.Cpu)}");
        if (snap.Cpu.Family.HasValue && snap.Cpu.Model.HasValue && snap.Cpu.Stepping.HasValue)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Signature: Family {snap.Cpu.Family.Value} (0x{snap.Cpu.Family.Value:X}), Model {snap.Cpu.Model.Value} (0x{snap.Cpu.Model.Value:X}), Stepping {snap.Cpu.Stepping.Value}");
        if (snap.Cpu.BaseClockMhz > 0) sb.AppendLine($"Base Clock: {FormatFrequency(snap.Cpu.BaseClockMhz)}");
        if (snap.Cpu.MaxClockMhz > 0) sb.AppendLine($"Max Clock: {FormatFrequency(snap.Cpu.MaxClockMhz)}");
        foreach (HardwareCacheEntry c in snap.Cpu.Caches)
        {
            string detail = c.InstanceCount > 1
                ? $"{FormatCacheSize(c.TotalBytes)} ({c.InstanceCount}× {FormatCacheSize(c.InstanceBytes)})"
                : FormatCacheSize(c.TotalBytes);
            sb.AppendLine($"{c.Label} Cache: {detail}");
        }

        if (snap.Cpu.Features.Count > 0)
            sb.AppendLine($"Instructions: {string.Join(", ", snap.Cpu.Features)}");
        sb.AppendLine();

        sb.AppendLine("[Memory]");
        sb.AppendLine($"Installed: {FormatRamSize(snap.Memory.InstalledBytes)} (Usable: {FormatRamSize(snap.Memory.UsableBytes)})");
        if (snap.Memory.TotalSlots > 0)
            sb.AppendLine($"Slots: {snap.Memory.UsedSlots} / {snap.Memory.TotalSlots} used");
        if (snap.Memory.MaxCapacityBytes > 0)
            sb.AppendLine($"Max Capacity: {FormatRamSize(snap.Memory.MaxCapacityBytes)}");
        foreach (MemoryModuleInfo m in snap.Memory.Modules)
        {
            sb.AppendLine($"  - {m.Slot}: {FormatRamSize(m.CapacityBytes)} {m.MemoryType} @ {FormatSpeed(m.ConfiguredSpeedMts)} ({m.FormFactor}) {JoinNonEmpty(m.Manufacturer, m.PartNumber)}".TrimEnd());
        }

        sb.AppendLine();

        sb.AppendLine("[Graphics]");
        if (snap.Gpus.Count == 0)
        {
            sb.AppendLine("No display adapters detected.");
        }
        else
        {
            foreach (GpuHardwareInfo g in snap.Gpus)
            {
                string kind = g.IsSoftware ? " [Software]" : "";
                sb.AppendLine($"  - {g.Name}{kind}");
                string idLabel = g.VendorId <= 0xFFFF ? "PCI" : "ID";
                sb.AppendLine(CultureInfo.InvariantCulture, $"    Vendor: {g.Vendor} | {idLabel}: {g.VendorId:X4}:{g.DeviceId:X4} | Rev: {g.Revision:X2}");
                sb.AppendLine($"    VRAM: {FormatRamSize(g.DedicatedVramBytes)} dedicated, {FormatRamSize(g.SharedSystemBytes)} shared");
                if (g.DriverVersion.Length > 0)
                    sb.AppendLine($"    Driver: {g.DriverVersion}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("[Motherboard & BIOS]");
        string boardLine = JoinNonEmpty(snap.Board.Manufacturer, snap.Board.Product);
        if (boardLine.Length > 0)
            sb.AppendLine($"Board: {boardLine}{(snap.Board.Version.Length > 0 ? $" (Rev {snap.Board.Version})" : "")}");
        string biosLine = JoinNonEmpty(snap.Bios.Vendor, snap.Bios.Version);
        if (biosLine.Length > 0)
            sb.AppendLine($"BIOS: {biosLine}{(snap.Bios.ReleaseDate.Length > 0 ? $" ({snap.Bios.ReleaseDate})" : "")}");
        sb.AppendLine($"Firmware: {snap.Bios.FirmwareMode}");

        return sb.ToString();
    }

    internal static string JoinNonEmpty(string a, string b)
    {
        if (a.Length > 0 && b.Length > 0) return $"{a} {b}";
        return a.Length > 0 ? a : b;
    }

    private static string DecodeAscii(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return "";
        }

        var sb = new StringBuilder(bytes.Length);
        foreach (byte b in bytes)
        {
            if (b == 0)
            {
                break;
            }

            if (b is >= 0x20 and <= 0x7E)
            {
                sb.Append((char)b);
            }
            else if (b >= 0xA0)
            {
                sb.Append((char)b);
            }
        }

        return sb.ToString().Trim();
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableId, IntPtr pFirmwareTableBuffer, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);
}
