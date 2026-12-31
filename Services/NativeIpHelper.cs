using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace NetModeChange.Services;

internal sealed record NativeIfInfo(
    int InterfaceIndex,
    Guid InterfaceGuid,
    int InterfaceType,
    bool HardwareInterface,
    bool ConnectorPresent,
    uint OperStatus);

internal sealed record NativeIpInterfaceInfo(
    int InterfaceIndex,
    bool UseAutomaticMetric,
    int Metric);

internal sealed record NativeDefaultRouteInfo(
    int InterfaceIndex,
    IPAddress NextHop,
    int RouteMetric);

internal sealed record NativeNeighborResult(
    bool Found,
    string StateName,
    bool IsReachable);

internal sealed record NativePingResult(
    bool Success,
    int RoundTripMs,
    uint StatusCode,
    string StatusMessage);

internal static class NativeIpHelper
{
    private const ushort AfInet = 2;
    private const ushort AfInet6 = 23;
    private const uint NoError = 0;

    // MIB_IF_ROW2 layout (Windows SDK netioapi.h, x64/x86 natural alignment):
    //   0: InterfaceLuid (8)
    //   8: InterfaceIndex (4)
    //  12: InterfaceGuid (16)
    //  28: Alias (257 * 2 = 514)
    // 542: Description (257 * 2 = 514)
    //1056: PhysicalAddressLength (4)
    //1060: PhysicalAddress (32)
    //1092: PermanentPhysicalAddress (32)
    //1124: Mtu (4)
    //1128: Type (4)
    //1152: InterfaceAndOperStatusFlags (1) [bit0=HardwareInterface, bit2=ConnectorPresent]
    //1156: OperStatus (4)
    // Total row size = 1352 bytes; MIB_IF_TABLE2 Table[0] starts at offset 8.
    private const int MibIfRow2Size = 1352;
    private const int MibIfRow2OffsetIndex = 8;
    private const int MibIfRow2OffsetGuid = 12;
    private const int MibIfRow2OffsetType = 1128;
    private const int MibIfRow2OffsetFlags = 1152;
    private const int MibIfRow2OffsetOperStatus = 1156;

    // MIB_IPINTERFACE_ROW layout (Windows SDK netioapi.h):
    //   0: Family (2) + 6 pad
    //   8: InterfaceLuid (8)
    //  16: InterfaceIndex (4)
    //  44: UseAutomaticMetric (1)
    // 148: Metric (4)
    // Total row size = 168 bytes; MIB_IPINTERFACE_TABLE Table[0] starts at offset 8.
    private const int MibIpInterfaceRowSize = 168;
    private const int MibIpInterfaceOffsetIndex = 16;
    private const int MibIpInterfaceOffsetAutoMetric = 44;
    private const int MibIpInterfaceOffsetMetric = 148;

    // MIB_IPFORWARD_ROW2 layout (Windows SDK netioapi.h):
    //   0: InterfaceLuid (8)
    //   8: InterfaceIndex (4)
    //  12: DestinationPrefix.Prefix (SOCKADDR_INET, 28 bytes)
    //  40: DestinationPrefix.PrefixLength (1 byte) + 3 pad
    //  44: NextHop (SOCKADDR_INET, 28 bytes; IPv4 addr at +4, IPv6 addr at +8)
    //  84: Metric (4)
    // Total row size = 104 bytes; MIB_IPFORWARD_TABLE2 Table[0] starts at offset 8.
    private const int MibIpForwardRow2Size = 104;
    private const int MibIpForwardOffsetIndex = 8;
    private const int MibIpForwardOffsetPrefixFamily = 12;
    private const int MibIpForwardOffsetPrefixLen = 40;
    private const int MibIpForwardOffsetNextHop = 44;
    private const int MibIpForwardOffsetMetric = 84;

    // MIB_IPNET_ROW2 layout (Windows SDK netioapi.h):
    //   0: Address (SOCKADDR_INET, 28 bytes)
    //  28: InterfaceIndex (4)
    //  32: InterfaceLuid (8)
    //  40: PhysicalAddress (32)
    //  72: PhysicalAddressLength (4)
    //  76: State (NL_NEIGHBOR_STATE, 4)
    //  80: Flags (1) + 3 pad
    //  84: ReachabilityTime (4)
    // Total size = 88 bytes.
    private const int MibIpNetRow2Size = 88;
    private const int MibIpNetOffsetIndex = 28;
    private const int MibIpNetOffsetState = 76;

    public static Dictionary<int, NativeIfInfo> GetInterfaces()
    {
        var result = new Dictionary<int, NativeIfInfo>();
        uint rc = GetIfTable2(out IntPtr tablePtr);
        if (rc != NoError || tablePtr == IntPtr.Zero)
        {
            throw new Win32Exception((int)rc, $"GetIfTable2 失败 (错误码 {rc})。");
        }

        try
        {
            uint count = unchecked((uint)Marshal.ReadInt32(tablePtr, 0));
            IntPtr rowPtr = IntPtr.Add(tablePtr, 8);
            byte[] guidBytes = new byte[16];

            for (uint i = 0; i < count; i++)
            {
                int ifIndex = Marshal.ReadInt32(rowPtr, MibIfRow2OffsetIndex);
                Marshal.Copy(IntPtr.Add(rowPtr, MibIfRow2OffsetGuid), guidBytes, 0, 16);
                var guid = new Guid(guidBytes);
                int ifType = Marshal.ReadInt32(rowPtr, MibIfRow2OffsetType);
                byte flags = Marshal.ReadByte(rowPtr, MibIfRow2OffsetFlags);
                uint operStatus = unchecked((uint)Marshal.ReadInt32(rowPtr, MibIfRow2OffsetOperStatus));

                bool hardware = (flags & 0x01) != 0;
                bool connectorPresent = (flags & 0x04) != 0;

                result[ifIndex] = new NativeIfInfo(ifIndex, guid, ifType, hardware, connectorPresent, operStatus);
                rowPtr = IntPtr.Add(rowPtr, MibIfRow2Size);
            }
        }
        finally
        {
            FreeMibTable(tablePtr);
        }

        return result;
    }

    public static Dictionary<int, NativeIpInterfaceInfo> GetIpInterfaces(bool ipv6)
    {
        var result = new Dictionary<int, NativeIpInterfaceInfo>();
        uint rc = GetIpInterfaceTable(ipv6 ? AfInet6 : AfInet, out IntPtr tablePtr);
        if (rc != NoError || tablePtr == IntPtr.Zero)
        {
            if (ipv6)
            {
                return result;
            }
            throw new Win32Exception((int)rc, $"GetIpInterfaceTable 失败 (错误码 {rc})。");
        }

        try
        {
            uint count = unchecked((uint)Marshal.ReadInt32(tablePtr, 0));
            IntPtr rowPtr = IntPtr.Add(tablePtr, 8);

            for (uint i = 0; i < count; i++)
            {
                int ifIndex = Marshal.ReadInt32(rowPtr, MibIpInterfaceOffsetIndex);
                bool autoMetric = Marshal.ReadByte(rowPtr, MibIpInterfaceOffsetAutoMetric) != 0;
                int metric = Marshal.ReadInt32(rowPtr, MibIpInterfaceOffsetMetric);

                result[ifIndex] = new NativeIpInterfaceInfo(ifIndex, autoMetric, metric);
                rowPtr = IntPtr.Add(rowPtr, MibIpInterfaceRowSize);
            }
        }
        finally
        {
            FreeMibTable(tablePtr);
        }

        return result;
    }

    public static List<NativeDefaultRouteInfo> GetDefaultRoutes(bool ipv6)
    {
        var result = new List<NativeDefaultRouteInfo>();
        ushort targetFamily = ipv6 ? AfInet6 : AfInet;
        uint rc = GetIpForwardTable2(targetFamily, out IntPtr tablePtr);
        if (rc != NoError || tablePtr == IntPtr.Zero)
        {
            if (ipv6)
            {
                return result;
            }
            throw new Win32Exception((int)rc, $"GetIpForwardTable2 失败 (错误码 {rc})。");
        }

        try
        {
            uint count = unchecked((uint)Marshal.ReadInt32(tablePtr, 0));
            IntPtr rowPtr = IntPtr.Add(tablePtr, 8);

            for (uint i = 0; i < count; i++)
            {
                ushort prefixFamily = unchecked((ushort)Marshal.ReadInt16(rowPtr, MibIpForwardOffsetPrefixFamily));
                byte prefixLen = Marshal.ReadByte(rowPtr, MibIpForwardOffsetPrefixLen);

                if (prefixFamily == targetFamily && prefixLen == 0)
                {
                    int ifIndex = Marshal.ReadInt32(rowPtr, MibIpForwardOffsetIndex);
                    int routeMetric = Marshal.ReadInt32(rowPtr, MibIpForwardOffsetMetric);
                    var nextHop = ReadSockAddrIp(IntPtr.Add(rowPtr, MibIpForwardOffsetNextHop), targetFamily);
                    if (nextHop is not null)
                    {
                        result.Add(new NativeDefaultRouteInfo(ifIndex, nextHop, routeMetric));
                    }
                }

                rowPtr = IntPtr.Add(rowPtr, MibIpForwardRow2Size);
            }
        }
        finally
        {
            FreeMibTable(tablePtr);
        }

        return result;
    }

    public static NativeNeighborResult GetNeighborState(int interfaceIndex, IPAddress ipAddress)
    {
        if (ipAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            return new NativeNeighborResult(false, string.Empty, false);
        }

        byte[] row = new byte[MibIpNetRow2Size];
        // SOCKADDR_IN at offset 0: sin_family = AF_INET (2), sin_port = 0, sin_addr at offset 4
        BitConverter.TryWriteBytes(row.AsSpan(0, 2), AfInet);
        ipAddress.TryWriteBytes(row.AsSpan(4, 4), out _);
        BitConverter.TryWriteBytes(row.AsSpan(MibIpNetOffsetIndex, 4), (uint)interfaceIndex);

        uint rc = GetIpNetEntry2(row);
        if (rc != NoError)
        {
            return new NativeNeighborResult(false, string.Empty, false);
        }

        int state = BitConverter.ToInt32(row, MibIpNetOffsetState);
        return state switch
        {
            2 => new NativeNeighborResult(true, "Probe", true),
            3 => new NativeNeighborResult(true, "Delay", true),
            4 => new NativeNeighborResult(true, "Stale", true),
            5 => new NativeNeighborResult(true, "Reachable", true),
            6 => new NativeNeighborResult(true, "Permanent", true),
            1 => new NativeNeighborResult(true, "Incomplete", false),
            0 => new NativeNeighborResult(true, "Unreachable", false),
            _ => new NativeNeighborResult(true, state.ToString(), false),
        };
    }

    public static NativePingResult SendIcmpEcho(IPAddress source, IPAddress destination, int timeoutMs = 2500)
    {
        if (source.AddressFamily != AddressFamily.InterNetwork || destination.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("仅支持 IPv4 ICMP Echo 测试。");
        }

        IntPtr icmpHandle = IcmpCreateFile();
        if (icmpHandle == IntPtr.Zero || icmpHandle == new IntPtr(-1))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"无法创建 ICMP 句柄 (错误码 {err})。");
        }

        try
        {
            Span<byte> srcBytes = stackalloc byte[4];
            Span<byte> dstBytes = stackalloc byte[4];
            source.TryWriteBytes(srcBytes, out _);
            destination.TryWriteBytes(dstBytes, out _);
            uint srcAddr = BitConverter.ToUInt32(srcBytes);
            uint dstAddr = BitConverter.ToUInt32(dstBytes);

            byte[] payload = "NetModeChange-ICMP-Test"u8.ToArray();
            // Reply buffer must hold ICMP_ECHO_REPLY (40 bytes on x64 / 28 on x86) + payload + 8 bytes ICMP error
            byte[] replyBuffer = new byte[Math.Max(256, 64 + payload.Length)];

            uint replyCount = IcmpSendEcho2Ex(
                icmpHandle,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                srcAddr,
                dstAddr,
                payload,
                (ushort)payload.Length,
                IntPtr.Zero,
                replyBuffer,
                (uint)replyBuffer.Length,
                (uint)Math.Clamp(timeoutMs, 200, 15000));

            if (replyCount == 0)
            {
                uint err = unchecked((uint)Marshal.GetLastWin32Error());
                return new NativePingResult(false, 0, err, DescribeIpStatus(err));
            }

            // ICMP_ECHO_REPLY / ICMP_ECHO_REPLY32 first 3 fields are always:
            //   0: ULONG Address (4 bytes)
            //   4: ULONG Status (4 bytes)
            //   8: ULONG RoundTripTime (4 bytes)
            uint status = BitConverter.ToUInt32(replyBuffer, 4);
            int rtt = (int)BitConverter.ToUInt32(replyBuffer, 8);
            if (status == 0)
            {
                return new NativePingResult(true, rtt, status, "OK");
            }

            return new NativePingResult(false, rtt, status, DescribeIpStatus(status));
        }
        finally
        {
            IcmpCloseHandle(icmpHandle);
        }
    }

    private static IPAddress? ReadSockAddrIp(IntPtr sockAddrPtr, ushort expectedFamily)
    {
        ushort family = unchecked((ushort)Marshal.ReadInt16(sockAddrPtr, 0));
        if (family != expectedFamily)
        {
            return null;
        }

        if (family == AfInet)
        {
            byte[] bytes = new byte[4];
            Marshal.Copy(IntPtr.Add(sockAddrPtr, 4), bytes, 0, 4);
            return new IPAddress(bytes);
        }

        if (family == AfInet6)
        {
            byte[] bytes = new byte[16];
            Marshal.Copy(IntPtr.Add(sockAddrPtr, 8), bytes, 0, 16);
            return new IPAddress(bytes);
        }

        return null;
    }

    private static string DescribeIpStatus(uint status) => status switch
    {
        0 => "成功",
        11002 => "目标网络不可达",
        11003 => "目标主机不可达",
        11004 => "目标协议不可达",
        11005 => "目标端口不可达",
        11010 => "请求超时",
        11013 => "传输中 TTL 过期",
        11050 => "一般故障（可能路由不可达或接口已断开）",
        _ => $"ICMP 错误码 {status}",
    };

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIfTable2(out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpInterfaceTable(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpNetEntry2([In, Out] byte[] row);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IcmpCloseHandle(IntPtr icmpHandle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint IcmpSendEcho2Ex(
        IntPtr icmpHandle,
        IntPtr @event,
        IntPtr apcRoutine,
        IntPtr apcContext,
        uint sourceAddress,
        uint destinationAddress,
        byte[] requestData,
        ushort requestSize,
        IntPtr requestOptions,
        [Out] byte[] replyBuffer,
        uint replySize,
        uint timeout);
}
