using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NetModeChange.Models;

namespace NetModeChange.Services;

public static partial class UsbDeviceDiscovery
{
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_ALLCLASSES = 0x00000004;

    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_HARDWAREID = 0x00000001;
    private const uint SPDRP_CLASS = 0x00000007;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;

    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DEV = 0x00000001;
    private const uint DIREG_DRV = 0x00000002;
    private const uint KEY_READ = 0x20019;

    private const uint DN_HAS_PROBLEM = 0x00000400;
    private const int CR_SUCCESS = 0;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    private const string QuectelVid = "VID_2C7C";

    private static readonly Guid GuidDevClassPorts = new("4d36e978-e325-11ce-bfc1-08002be10318");
    private static readonly Guid GuidDevClassModem = new("4d36e96d-e325-11ce-bfc1-08002be10318");

    public static IReadOnlyList<SerialPortInfo> GetSerialPorts()
    {
        var portMap = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);

        // 1. Read PnP Ports & Modem classes for rich FriendlyName + InstanceId + HardwareId
        EnumerateSerialClass(GuidDevClassPorts, portMap);
        EnumerateSerialClass(GuidDevClassModem, portMap);

        // 2. Fallback/supplement from SERIALCOMM registry (covers virtual ports not listed under Ports/Modem)
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key is not null)
            {
                foreach (var valueName in key.GetValueNames())
                {
                    var portName = (key.GetValue(valueName) as string)?.Trim().ToUpperInvariant();
                    if (string.IsNullOrWhiteSpace(portName) || portMap.ContainsKey(portName))
                    {
                        continue;
                    }

                    bool isQuectel = valueName.Contains("QCUSB", StringComparison.OrdinalIgnoreCase);
                    var friendly = isQuectel ? $"Quectel USB Serial/Modem ({portName})" : portName;
                    portMap[portName] = new SerialPortInfo(portName, friendly, valueName, string.Empty, isQuectel, false);
                }
            }
        }
        catch
        {
            // Ignore registry access failures gracefully
        }

        return portMap.Values
            .OrderByDescending(p => p.IsQuectelAtPort)
            .ThenByDescending(p => p.IsQuectel && !p.FriendlyName.Contains("DIAG", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => p.IsQuectel)
            .ThenBy(p => ExtractComNumber(p.PortName))
            .ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void EnumerateSerialClass(Guid classGuid, Dictionary<string, SerialPortInfo> portMap)
    {
        var devInfoSet = SetupDiGetClassDevsW(in classGuid, null, IntPtr.Zero, DIGCF_PRESENT);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            return;
        }

        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfoData); index++)
            {
                var friendly = GetDeviceRegistryString(devInfoSet, ref devInfoData, SPDRP_FRIENDLYNAME);
                var desc = GetDeviceRegistryString(devInfoSet, ref devInfoData, SPDRP_DEVICEDESC);
                var display = !string.IsNullOrWhiteSpace(friendly) ? friendly : desc;
                var instanceId = GetDeviceInstanceId(devInfoSet, ref devInfoData);
                var hardwareId = GetDeviceRegistryMultiStringFirst(devInfoSet, ref devInfoData, SPDRP_HARDWAREID);

                string? portName = null;
                var portMatch = ComPortRegex().Match(display);
                if (portMatch.Success)
                {
                    portName = portMatch.Groups[1].Value.ToUpperInvariant();
                }
                else
                {
                    // Modem-class devices often store their COM port in Device Parameters -> PortName / AttachedTo
                    var regPort = ReadDeviceRegString(devInfoSet, ref devInfoData, DIREG_DEV, "PortName")
                                  ?? ReadDeviceRegString(devInfoSet, ref devInfoData, DIREG_DRV, "AttachedTo");
                    if (!string.IsNullOrWhiteSpace(regPort) && ComNumRegex().IsMatch(regPort.Trim()))
                    {
                        portName = regPort.Trim().ToUpperInvariant();
                    }
                }

                if (string.IsNullOrWhiteSpace(portName) || portMap.ContainsKey(portName))
                {
                    continue;
                }

                bool isQuectel = instanceId.Contains(QuectelVid, StringComparison.OrdinalIgnoreCase)
                                 || hardwareId.Contains(QuectelVid, StringComparison.OrdinalIgnoreCase)
                                 || display.Contains("Quectel", StringComparison.OrdinalIgnoreCase);
                bool isAtPort = isQuectel && (
                    display.Contains("AT Port", StringComparison.OrdinalIgnoreCase)
                    || display.Contains("AT Interface", StringComparison.OrdinalIgnoreCase)
                    || instanceId.Contains("PID_6005&MI_03", StringComparison.OrdinalIgnoreCase));

                portMap[portName] = new SerialPortInfo(
                    portName,
                    display,
                    instanceId,
                    hardwareId,
                    isQuectel,
                    isAtPort);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }
    }

    public static IReadOnlyList<UsbInterfaceStatus> GetQuectelUsbInterfaces()
    {
        var results = new List<UsbInterfaceStatus>();
        var allNics = SafeGetNetworkInterfaces();

        var devInfoSet = SetupDiGetClassDevsByEnumeratorW(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
        if (devInfoSet == IntPtr.Zero || devInfoSet == new IntPtr(-1))
        {
            return results;
        }

        try
        {
            var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfoData); index++)
            {
                var instanceId = GetDeviceInstanceId(devInfoSet, ref devInfoData);
                if (!instanceId.Contains(QuectelVid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Skip composite parent node (keep actual MI_xx function interfaces)
                if (!instanceId.Contains("&MI_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var friendly = GetDeviceRegistryString(devInfoSet, ref devInfoData, SPDRP_FRIENDLYNAME);
                var desc = GetDeviceRegistryString(devInfoSet, ref devInfoData, SPDRP_DEVICEDESC);
                var display = !string.IsNullOrWhiteSpace(friendly) ? friendly : desc;
                var className = GetDeviceRegistryString(devInfoSet, ref devInfoData, SPDRP_CLASS);
                var hardwareId = GetDeviceRegistryMultiStringFirst(devInfoSet, ref devInfoData, SPDRP_HARDWAREID);

                bool hasProblem = false;
                uint problemCode = 0;
                if (CM_Get_DevNode_Status(out uint devStatus, out uint probNum, devInfoData.DevInst, 0) == CR_SUCCESS)
                {
                    hasProblem = (devStatus & DN_HAS_PROBLEM) != 0 || probNum != 0;
                    problemCode = probNum;
                }

                string? adapterName = null;
                string? opStatus = null;
                string? ipv4 = null;

                bool looksLikeNet = className.Equals("Net", StringComparison.OrdinalIgnoreCase)
                                    || instanceId.Contains("&MI_00", StringComparison.OrdinalIgnoreCase);

                if (looksLikeNet && !hasProblem)
                {
                    // Exact match via driver registry NetCfgInstanceId GUID first (avoids matching unrelated RNDIS NICs)
                    var netCfgGuid = ReadDeviceRegString(devInfoSet, ref devInfoData, DIREG_DRV, "NetCfgInstanceId");
                    var matchedNic = MatchNetworkInterface(allNics, netCfgGuid, display);
                    if (matchedNic is not null)
                    {
                        adapterName = matchedNic.Name;
                        opStatus = matchedNic.OperationalStatus switch
                        {
                            OperationalStatus.Up => "已连接",
                            OperationalStatus.Down => "未连接",
                            OperationalStatus.Dormant => "待机",
                            _ => matchedNic.OperationalStatus.ToString(),
                        };
                        ipv4 = GetPreferredIPv4(matchedNic);
                    }
                }

                results.Add(new UsbInterfaceStatus(
                    string.IsNullOrWhiteSpace(display) ? "未知 Quectel 接口" : display,
                    string.IsNullOrWhiteSpace(className) ? "Unknown" : className,
                    instanceId,
                    hardwareId,
                    hasProblem,
                    problemCode,
                    adapterName,
                    opStatus,
                    ipv4));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        return results
            .OrderBy(i => i.InterfaceTag, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static NetworkInterface[] SafeGetNetworkInterfaces()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return [];
        }
    }

    private static NetworkInterface? MatchNetworkInterface(
        NetworkInterface[] nics,
        string? netCfgInstanceId,
        string deviceDisplayName)
    {
        if (nics.Length == 0)
        {
            return null;
        }

        // 1. Exact GUID match against driver's NetCfgInstanceId (100% deterministic)
        if (!string.IsNullOrWhiteSpace(netCfgInstanceId))
        {
            var byGuid = nics.FirstOrDefault(n =>
                n.Id.Equals(netCfgInstanceId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byGuid is not null)
            {
                return byGuid;
            }
        }

        // 2. Fallback: exact description match only (avoids grabbing an unrelated tethered phone or USB LAN dongle)
        if (!string.IsNullOrWhiteSpace(deviceDisplayName))
        {
            return nics.FirstOrDefault(n =>
                n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                && n.Description.Equals(deviceDisplayName, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    private static string? GetPreferredIPv4(NetworkInterface nic)
    {
        try
        {
            var addrs = nic.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .ToList();
            return addrs.FirstOrDefault(a => !a.StartsWith("169.254.", StringComparison.Ordinal))
                   ?? addrs.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static int ExtractComNumber(string portName)
    {
        var m = ComNumRegex().Match(portName);
        return m.Success && int.TryParse(m.Groups[1].Value, out int num) ? num : int.MaxValue;
    }

    private static string GetDeviceInstanceId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData)
    {
        var sb = new StringBuilder(512);
        return SetupDiGetDeviceInstanceIdW(devInfoSet, ref devInfoData, sb, sb.Capacity, out _)
            ? sb.ToString()
            : string.Empty;
    }

    private static string GetDeviceRegistryString(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, uint property)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, property, out _, buf, (uint)buf.Length, out uint required))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_INSUFFICIENT_BUFFER || required == 0 || required > 65536)
            {
                return string.Empty;
            }

            buf = new byte[required];
            if (!SetupDiGetDeviceRegistryPropertyW(devInfoSet, ref devInfoData, property, out _, buf, (uint)buf.Length, out required))
            {
                return string.Empty;
            }
        }

        int len = (int)Math.Min(required, buf.Length);
        return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
    }

    private static string GetDeviceRegistryMultiStringFirst(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, uint property)
    {
        var raw = GetDeviceRegistryString(devInfoSet, ref devInfoData, property);
        var nulIdx = raw.IndexOf('\0');
        return nulIdx >= 0 ? raw[..nulIdx] : raw;
    }

    private static string? ReadDeviceRegString(
        IntPtr devInfoSet,
        ref SP_DEVINFO_DATA devInfoData,
        uint keyType,
        string valueName)
    {
        IntPtr hKey = SetupDiOpenDevRegKey(devInfoSet, ref devInfoData, DICS_FLAG_GLOBAL, 0, keyType, KEY_READ);
        if (hKey == IntPtr.Zero || hKey == new IntPtr(-1))
        {
            return null;
        }

        try
        {
            uint size = 512;
            var buf = new byte[size];
            int rc = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out uint regType, buf, ref size);
            if (rc == 234 /* ERROR_MORE_DATA */ && size > 0 && size <= 8192)
            {
                buf = new byte[size];
                rc = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out regType, buf, ref size);
            }

            if (rc != 0 || (regType != 1 /* REG_SZ */ && regType != 2 /* REG_EXPAND_SZ */))
            {
                return null;
            }

            int len = (int)Math.Min(size, buf.Length);
            return Encoding.Unicode.GetString(buf, 0, len).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    [GeneratedRegex(@"\((COM\d+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex ComPortRegex();

    [GeneratedRegex(@"^COM(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ComNumRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsW(
        in Guid classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetupDiGetClassDevsByEnumeratorW(
        IntPtr classGuid,
        string? enumerator,
        IntPtr hwndParent,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr deviceInfoSet,
        uint memberIndex,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        [Out] byte[] propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        StringBuilder deviceInstanceId,
        int deviceInstanceIdSize,
        out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint scope,
        uint hwProfile,
        uint keyType,
        uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        [Out] byte[] lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint dnDevInst,
        uint ulFlags);
}
