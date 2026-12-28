using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Iris.Cushty;

public sealed class NetConnectionRow
{
    public string Protocol { get; init; } = "";
    public string LocalAddr { get; init; } = "";
    public string RemoteAddr { get; init; } = "";
    public string? RemoteHost { get; set; }
    public string State { get; init; } = "";
    public int Pid { get; init; }
    public string ProcessName { get; init; } = "-";
}

public sealed class NetProcessSummary
{
    public int Pid { get; init; }
    public string ProcessName { get; init; } = "-";
    public int TotalConnections { get; set; }
    public int EstablishedCount { get; set; }
    public int ListeningCount { get; set; }
    public int UdpCount { get; set; }
}

/// <summary>
/// Pure C# AOT-safe network interface counter &amp; TCP/UDP (IPv4 + IPv6) connection sampler using Win32 iphlpapi.
/// </summary>
public sealed class NetworkService
{
    private const int HistoryLength = 60;
    private const int MaxDnsCacheEntries = 512;
    private const uint MaxIphlpBufferBytes = 16 * 1024 * 1024;
    private const uint ErrorInsufficientBuffer = 122;
    private readonly Dictionary<string, (string Host, DateTimeOffset ExpiresAt)> _dnsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dnsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _dnsGate = new();

    private long _prevRx;
    private long _prevTx;
    private long _prevTimeMs;
    private bool _hasBaseline;
    private readonly Queue<float> _rxSamples = new(HistoryLength);
    private readonly Queue<float> _txSamples = new(HistoryLength);
    private readonly object _sampleGate = new();
    private byte[] _tableBuffer = new byte[64 * 1024];
    private NetworkSnapshot? _pendingSnapshot;

    private sealed record NetworkSnapshot(
        double RxBytesPerSec,
        double TxBytesPerSec,
        float? RxKbps,
        float? TxKbps,
        NetConnectionRow[] Connections,
        NetProcessSummary[] ByProcess);

    public double RxBytesPerSec { get; private set; }
    public double TxBytesPerSec { get; private set; }
    public PlotSeries RxHistory { get; } = new(HistoryLength);
    public PlotSeries TxHistory { get; } = new(HistoryLength);
    private NetConnectionRow[] _connections = [];
    private NetProcessSummary[] _byProcess = [];
    public IReadOnlyList<NetConnectionRow> Connections => _connections;
    public IReadOnlyList<NetProcessSummary> ByProcess => _byProcess;

    public NetworkService()
    {
        RxHistory.SetRange(0, 100);
        TxHistory.SetRange(0, 100);
    }

    public void Sample(IReadOnlyDictionary<int, string> processNames, bool resolveHosts)
    {
        lock (_sampleGate)
        {
            SampleCore(processNames, resolveHosts);
        }
    }

    private void SampleCore(IReadOnlyDictionary<int, string> processNames, bool resolveHosts)
    {
        (double rxBps, double txBps, float? rxKbps, float? txKbps) = SampleRates();

        var nextConns = new List<NetConnectionRow>(256);
        if (OperatingSystem.IsWindows())
        {
            ReadTcpV4(processNames, nextConns);
            ReadTcpV6(processNames, nextConns);
            ReadUdpV4(processNames, nextConns);
            ReadUdpV6(processNames, nextConns);
        }

        if (resolveHosts)
        {
            ResolveHosts(nextConns);
        }

        var map = new Dictionary<int, NetProcessSummary>();
        foreach (NetConnectionRow conn in nextConns)
        {
            if (!map.TryGetValue(conn.Pid, out NetProcessSummary? summary))
            {
                summary = new NetProcessSummary
                {
                    Pid = conn.Pid,
                    ProcessName = conn.ProcessName,
                };
                map[conn.Pid] = summary;
            }

            summary.TotalConnections++;
            if (conn.Protocol.StartsWith("UDP", StringComparison.Ordinal))
            {
                summary.UdpCount++;
            }
            else if (conn.State == "ESTABLISHED")
            {
                summary.EstablishedCount++;
            }
            else if (conn.State == "LISTEN")
            {
                summary.ListeningCount++;
            }
        }

        var nextByProc = new List<NetProcessSummary>(map.Values);
        nextByProc.Sort((a, b) => b.TotalConnections.CompareTo(a.TotalConnections));

        Volatile.Write(ref _pendingSnapshot, new NetworkSnapshot(
            rxBps,
            txBps,
            rxKbps,
            txKbps,
            nextConns.ToArray(),
            nextByProc.ToArray()));
    }

    /// <summary>
    /// Applies the most recently sampled network snapshot to UI-owned rates, tables, and PlotSeries on the UI thread.
    /// </summary>
    public void ApplyPendingSample()
    {
        NetworkSnapshot? snap = Interlocked.Exchange(ref _pendingSnapshot, null);
        if (snap == null)
        {
            return;
        }

        if (snap.RxKbps is float rxKbps && snap.TxKbps is float txKbps)
        {
            RxBytesPerSec = snap.RxBytesPerSec;
            TxBytesPerSec = snap.TxBytesPerSec;
            RxHistory.Add(rxKbps);
            RxHistory.Slots = Math.Max(2, RxHistory.Count);
            TxHistory.Add(txKbps);
            TxHistory.Slots = Math.Max(2, TxHistory.Count);

            PushSample(_rxSamples, rxKbps);
            PushSample(_txSamples, txKbps);

            // Scale ceiling to the TRUE max of all visible samples (with 64 KB/s floor + headroom)
            // so older spikes never shoot above the top of the plot.
            RxHistory.SetRange(0, ComputeCeiling(_rxSamples));
            TxHistory.SetRange(0, ComputeCeiling(_txSamples));
        }

        _connections = snap.Connections;
        _byProcess = snap.ByProcess;
    }

    private (double RxBps, double TxBps, float? RxKbps, float? TxKbps) SampleRates()
    {
        long totalRx = 0;
        long totalTx = 0;

        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                IPInterfaceStatistics stats = nic.GetIPStatistics();
                totalRx += stats.BytesReceived;
                totalTx += stats.BytesSent;
            }
        }
        catch
        {
            return (0, 0, null, null);
        }

        long nowMs = Environment.TickCount64;
        if (!_hasBaseline)
        {
            _prevRx = totalRx;
            _prevTx = totalTx;
            _prevTimeMs = nowMs;
            _hasBaseline = true;
            return (0, 0, null, null);
        }

        long elapsedMs = nowMs - _prevTimeMs;
        if (elapsedMs > 50)
        {
            double rxBps = Math.Max(0, (totalRx - _prevRx) * (1000.0 / elapsedMs));
            double txBps = Math.Max(0, (totalTx - _prevTx) * (1000.0 / elapsedMs));
            _prevRx = totalRx;
            _prevTx = totalTx;
            _prevTimeMs = nowMs;
            return (rxBps, txBps, (float)(rxBps / 1024.0), (float)(txBps / 1024.0));
        }

        return (0, 0, null, null);
    }

    private static void PushSample(Queue<float> window, float value)
    {
        if (window.Count >= HistoryLength)
        {
            window.Dequeue();
        }

        window.Enqueue(float.IsFinite(value) && value >= 0 ? value : 0f);
    }

    internal static float ComputeCeiling(Queue<float> window)
    {
        float max = 0f;
        foreach (float sample in window)
        {
            if (sample > max)
            {
                max = sample;
            }
        }

        return Math.Max(64f, max * 1.15f);
    }

    private void ResolveHosts(List<NetConnectionRow> rows)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var missing = new List<string>();

        lock (_dnsGate)
        {
            // Bound DNS cache size for multi-day sessions.
            if (_dnsCache.Count >= MaxDnsCacheEntries)
            {
                var expired = new List<string>();
                foreach (var kv in _dnsCache)
                {
                    if (kv.Value.ExpiresAt <= now)
                    {
                        expired.Add(kv.Key);
                    }
                }

                foreach (string key in expired)
                {
                    _dnsCache.Remove(key);
                }

                if (_dnsCache.Count >= MaxDnsCacheEntries)
                {
                    _dnsCache.Clear();
                }
            }

            foreach (NetConnectionRow row in rows)
            {
                ReadOnlySpan<char> ipSpan = ExtractIp(row.RemoteAddr.AsSpan());
                if (!IsPublicIp(ipSpan))
                {
                    continue;
                }

                string ip = ipSpan.ToString();
                if (_dnsCache.TryGetValue(ip, out var cached) && cached.ExpiresAt > now)
                {
                    row.RemoteHost = string.Equals(cached.Host, ip, StringComparison.OrdinalIgnoreCase) ? null : cached.Host;
                }
                else if (_dnsInFlight.Add(ip))
                {
                    missing.Add(ip);
                }
            }
        }

        if (missing.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                using var gate = new SemaphoreSlim(6, 6);
                var tasks = missing.Select(async ip =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        IPHostEntry entry = await Dns.GetHostEntryAsync(ip).ConfigureAwait(false);
                        lock (_dnsGate)
                        {
                            _dnsCache[ip] = (entry.HostName, DateTimeOffset.UtcNow.AddMinutes(5));
                        }
                    }
                    catch
                    {
                        lock (_dnsGate)
                        {
                            _dnsCache[ip] = (ip, DateTimeOffset.UtcNow.AddMinutes(2));
                        }
                    }
                    finally
                    {
                        lock (_dnsGate)
                        {
                            _dnsInFlight.Remove(ip);
                        }

                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            });
        }
    }

    internal static ReadOnlySpan<char> ExtractIp(ReadOnlySpan<char> addr)
    {
        if (addr.StartsWith('['))
        {
            int end = addr.IndexOf(']');
            return end > 1 ? addr[1..end] : addr;
        }

        int idx = addr.LastIndexOf(':');
        return idx > 0 ? addr[..idx] : addr;
    }

    internal static bool IsPublicIp(ReadOnlySpan<char> ipText)
    {
        if (!IPAddress.TryParse(ipText, out IPAddress? ip))
        {
            return false;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        Span<byte> b = stackalloc byte[16];
        if (!ip.TryWriteBytes(b, out _))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (b[0] is 0 or 10 or 127 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                (b[0] == 169 && b[1] == 254) ||
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                b[0] >= 224)
            {
                return false;
            }
        }
        else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return false;
            }

            // Unique Local Address (fc00::/7)
            if ((b[0] & 0xFE) == 0xFC)
            {
                return false;
            }
        }

        return true;
    }

    private unsafe bool TryQueryTable(bool isTcp, uint af, int tableClass, out uint validBytes)
    {
        validBytes = 0;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint size = (uint)_tableBuffer.Length;
            uint status;
            fixed (byte* ptr = _tableBuffer)
            {
                status = isTcp
                    ? GetExtendedTcpTable((IntPtr)ptr, ref size, true, af, tableClass, 0)
                    : GetExtendedUdpTable((IntPtr)ptr, ref size, true, af, tableClass, 0);
            }

            if (status == ErrorInsufficientBuffer)
            {
                if (size == 0 || size > MaxIphlpBufferBytes)
                {
                    return false;
                }

                uint nextSize = Math.Min(MaxIphlpBufferBytes, Math.Max((uint)_tableBuffer.Length * 2, size + 4096));
                _tableBuffer = new byte[nextSize];
                continue;
            }

            if (status != 0 || size < sizeof(uint))
            {
                return false;
            }

            validBytes = Math.Min(size, (uint)_tableBuffer.Length);
            return true;
        }

        return false;
    }

    private unsafe void ReadTcpV4(IReadOnlyDictionary<int, string> processNames, List<NetConnectionRow> target)
    {
        if (!TryQueryTable(isTcp: true, AfInet, TcpTableOwnerPidAll, out uint size))
        {
            return;
        }

        fixed (byte* buffer = _tableBuffer)
        {
            uint count = *(uint*)buffer;
            uint maxCount = (size - sizeof(uint)) / (uint)sizeof(TcpRowOwnerPid);
            uint safeCount = Math.Min(count, maxCount);
            TcpRowOwnerPid* rowPtr = (TcpRowOwnerPid*)(buffer + sizeof(uint));

            for (uint i = 0; i < safeCount; i++)
            {
                TcpRowOwnerPid r = rowPtr[i];
                int pid = (int)r.OwningPid;
                target.Add(new NetConnectionRow
                {
                    Protocol = "TCP",
                    LocalAddr = $"{FormatIpv4(r.LocalAddr)}:{NetworkToHostPort(r.LocalPort)}",
                    RemoteAddr = $"{FormatIpv4(r.RemoteAddr)}:{NetworkToHostPort(r.RemotePort)}",
                    State = TcpStateName(r.State),
                    Pid = pid,
                    ProcessName = ResolveProcessName(pid, processNames),
                });
            }
        }
    }

    private unsafe void ReadTcpV6(IReadOnlyDictionary<int, string> processNames, List<NetConnectionRow> target)
    {
        if (!TryQueryTable(isTcp: true, AfInet6, TcpTableOwnerPidAll, out uint size))
        {
            return;
        }

        fixed (byte* buffer = _tableBuffer)
        {
            uint count = *(uint*)buffer;
            uint maxCount = (size - sizeof(uint)) / (uint)sizeof(Tcp6RowOwnerPid);
            uint safeCount = Math.Min(count, maxCount);
            Tcp6RowOwnerPid* rowPtr = (Tcp6RowOwnerPid*)(buffer + sizeof(uint));

            for (uint i = 0; i < safeCount; i++)
            {
                Tcp6RowOwnerPid r = rowPtr[i];
                int pid = (int)r.OwningPid;
                var localIp = new IPAddress(new ReadOnlySpan<byte>(r.LocalAddr, 16));
                var remoteIp = new IPAddress(new ReadOnlySpan<byte>(r.RemoteAddr, 16));
                target.Add(new NetConnectionRow
                {
                    Protocol = "TCP6",
                    LocalAddr = $"[{localIp}]:{NetworkToHostPort(r.LocalPort)}",
                    RemoteAddr = $"[{remoteIp}]:{NetworkToHostPort(r.RemotePort)}",
                    State = TcpStateName(r.State),
                    Pid = pid,
                    ProcessName = ResolveProcessName(pid, processNames),
                });
            }
        }
    }

    private unsafe void ReadUdpV4(IReadOnlyDictionary<int, string> processNames, List<NetConnectionRow> target)
    {
        if (!TryQueryTable(isTcp: false, AfInet, UdpTableOwnerPid, out uint size))
        {
            return;
        }

        fixed (byte* buffer = _tableBuffer)
        {
            uint count = *(uint*)buffer;
            uint maxCount = (size - sizeof(uint)) / (uint)sizeof(UdpRowOwnerPid);
            uint safeCount = Math.Min(count, maxCount);
            UdpRowOwnerPid* rowPtr = (UdpRowOwnerPid*)(buffer + sizeof(uint));

            for (uint i = 0; i < safeCount; i++)
            {
                UdpRowOwnerPid r = rowPtr[i];
                int pid = (int)r.OwningPid;
                target.Add(new NetConnectionRow
                {
                    Protocol = "UDP",
                    LocalAddr = $"{FormatIpv4(r.LocalAddr)}:{NetworkToHostPort(r.LocalPort)}",
                    RemoteAddr = "*:*",
                    State = "UDP",
                    Pid = pid,
                    ProcessName = ResolveProcessName(pid, processNames),
                });
            }
        }
    }

    private unsafe void ReadUdpV6(IReadOnlyDictionary<int, string> processNames, List<NetConnectionRow> target)
    {
        if (!TryQueryTable(isTcp: false, AfInet6, UdpTableOwnerPid, out uint size))
        {
            return;
        }

        fixed (byte* buffer = _tableBuffer)
        {
            uint count = *(uint*)buffer;
            uint maxCount = (size - sizeof(uint)) / (uint)sizeof(Udp6RowOwnerPid);
            uint safeCount = Math.Min(count, maxCount);
            Udp6RowOwnerPid* rowPtr = (Udp6RowOwnerPid*)(buffer + sizeof(uint));

            for (uint i = 0; i < safeCount; i++)
            {
                Udp6RowOwnerPid r = rowPtr[i];
                int pid = (int)r.OwningPid;
                var localIp = new IPAddress(new ReadOnlySpan<byte>(r.LocalAddr, 16));
                target.Add(new NetConnectionRow
                {
                    Protocol = "UDP6",
                    LocalAddr = $"[{localIp}]:{NetworkToHostPort(r.LocalPort)}",
                    RemoteAddr = "*:*",
                    State = "UDP",
                    Pid = pid,
                    ProcessName = ResolveProcessName(pid, processNames),
                });
            }
        }
    }

    private static string ResolveProcessName(int pid, IReadOnlyDictionary<int, string> processNames)
    {
        if (pid == 0)
        {
            return "System Idle";
        }

        if (pid == 4)
        {
            return "System";
        }

        return processNames.TryGetValue(pid, out string? name) ? name : $"PID {pid}";
    }

    internal static string FormatIpv4(uint addr)
    {
        return $"{addr & 0xFF}.{(addr >> 8) & 0xFF}.{(addr >> 16) & 0xFF}.{(addr >> 24) & 0xFF}";
    }

    internal static int NetworkToHostPort(uint portField)
    {
        return ((int)(portField & 0xFF) << 8) | (int)((portField >> 8) & 0xFF);
    }

    internal static string TcpStateName(uint state) => state switch
    {
        1 => "CLOSED",
        2 => "LISTEN",
        3 => "SYN_SENT",
        4 => "SYN_RCVD",
        5 => "ESTABLISHED",
        6 => "FIN_WAIT1",
        7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT",
        9 => "CLOSING",
        10 => "LAST_ACK",
        11 => "TIME_WAIT",
        12 => "DELETE_TCB",
        _ => "UNKNOWN",
    };

    private const uint AfInet = 2;
    private const uint AfInet6 = 23;
    private const int TcpTableOwnerPidAll = 5;
    private const int UdpTableOwnerPid = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Tcp6RowOwnerPid
    {
        public fixed byte LocalAddr[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public fixed byte RemoteAddr[16];
        public uint RemoteScopeId;
        public uint RemotePort;
        public uint State;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UdpRowOwnerPid
    {
        public uint LocalAddr;
        public uint LocalPort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Udp6RowOwnerPid
    {
        public fixed byte LocalAddr[16];
        public uint LocalScopeId;
        public uint LocalPort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable, ref uint pdwSize, bool bOrder, uint ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr udpTable, ref uint pdwSize, bool bOrder, uint ulAf, int tableClass, uint reserved);
}
