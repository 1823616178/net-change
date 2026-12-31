namespace NetModeChange.Models;

public enum UsbNetMode
{
    Unknown = -1,
    Rmnet = 0,
    Ecm = 1,
    Mbim = 2,
    Rndis = 3,
    Ncm = 5,
}

public static class UsbNetModeExtensions
{
    public static string GetShortName(this UsbNetMode mode) => mode switch
    {
        UsbNetMode.Ecm => "ECM (1)",
        UsbNetMode.Rndis => "RNDIS (3)",
        UsbNetMode.Rmnet => "RMNET (0)",
        UsbNetMode.Mbim => "MBIM (2)",
        UsbNetMode.Ncm => "NCM (5)",
        _ => "未知",
    };

    public static string GetDisplayLabel(this UsbNetMode mode) => mode switch
    {
        UsbNetMode.Ecm => "ECM 模式 (usbnet=1)",
        UsbNetMode.Rndis => "RNDIS 模式 (usbnet=3)",
        UsbNetMode.Rmnet => "RMNET 模式 (usbnet=0)",
        UsbNetMode.Mbim => "MBIM 模式 (usbnet=2)",
        UsbNetMode.Ncm => "NCM 模式 (usbnet=5)",
        _ => "未识别",
    };

    public static UsbNetMode FromInt(int value) => value switch
    {
        0 => UsbNetMode.Rmnet,
        1 => UsbNetMode.Ecm,
        2 => UsbNetMode.Mbim,
        3 => UsbNetMode.Rndis,
        5 => UsbNetMode.Ncm,
        _ => UsbNetMode.Unknown,
    };
}

public sealed record SerialPortInfo(
    string PortName,
    string FriendlyName,
    string InstanceId,
    string HardwareId,
    bool IsQuectel,
    bool IsQuectelAtPort)
{
    public string DisplayText => string.IsNullOrWhiteSpace(FriendlyName)
        ? PortName
        : FriendlyName.Contains(PortName, StringComparison.OrdinalIgnoreCase)
            ? FriendlyName
            : $"{FriendlyName} ({PortName})";

    public override string ToString() => DisplayText;
}

public sealed record UsbInterfaceStatus(
    string FriendlyName,
    string ClassName,
    string InstanceId,
    string HardwareId,
    bool HasProblem,
    uint ProblemCode,
    string? AdapterName,
    string? OperationalStatus,
    string? IPv4Address)
{
    public string InterfaceTag
    {
        get
        {
            var idx = InstanceId.IndexOf("MI_", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && idx + 5 <= InstanceId.Length)
            {
                return InstanceId.Substring(idx, 5).ToUpperInvariant();
            }
            return "USB";
        }
    }

    public string StatusText
    {
        get
        {
            if (HasProblem)
            {
                return ProblemCode == 28 ? "未装驱动 (Code 28)" : $"异常 (Code {ProblemCode})";
            }

            if (!string.IsNullOrWhiteSpace(IPv4Address))
            {
                return $"正常 · {IPv4Address}";
            }

            if (!string.IsNullOrWhiteSpace(OperationalStatus))
            {
                return $"正常 · {OperationalStatus}";
            }

            return "正常";
        }
    }
}

public sealed record NetDevStatus(
    int Operation,
    int Cid,
    int UrcEnable,
    int State)
{
    public string Description => (Operation, State) switch
    {
        (_, 1) => $"已拨号在线 (CID {Cid}, op={Operation})",
        (3, _) => $"自动拨号已开启 (CID {Cid}, 等待注网)",
        (1, _) => $"已触发拨号 (CID {Cid}, 等待注网)",
        _ => "未拨号 (0)",
    };
}

public sealed record ModemInfo(
    string PortName,
    string Manufacturer,
    string Model,
    string Revision,
    UsbNetMode CurrentMode,
    IReadOnlyList<int> SupportedModes,
    NetDevStatus? NetDevStatus,
    string SimStatus,
    int? RawUsbNetValue);

public sealed record AtCommandResult(
    string Command,
    string RawResponse,
    IReadOnlyList<string> Lines,
    bool IsOk,
    bool IsError,
    string? ErrorMessage);
