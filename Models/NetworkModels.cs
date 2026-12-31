namespace NetModeChange.Models;

public enum WcmTrackingState
{
    NotApplicable = 0,
    Tracked = 1,
    Untracked = 2,
    ServiceStopped = 3,
}

public sealed record WcmHealthSnapshot(
    bool IsServiceRunning,
    int? ServiceWin32Error,
    IReadOnlyList<NetworkAdapterInfo> TrackedAdapters,
    IReadOnlyList<NetworkAdapterInfo> UntrackedAdapters)
{
    public bool IsServiceQueryError => !IsServiceRunning && ServiceWin32Error.HasValue;
    public bool HasAnomaly => !IsServiceRunning || UntrackedAdapters.Count > 0;
}

public sealed record NetworkAdapterInfo(
    int InterfaceIndex,
    string InterfaceGuid,
    string Name,
    string Description,
    string IPv4Address,
    string Gateway,
    IReadOnlyList<string> DnsServers,
    bool AutomaticMetric,
    int InterfaceMetric,
    int RouteMetric,
    bool IsDefault,
    int InterfaceType = 0,
    bool HardwareInterface = true,
    bool IsVirtual = false,
    bool HasIPv6 = false,
    bool IPv6AutomaticMetric = true,
    int IPv6InterfaceMetric = 0,
    WcmTrackingState WcmTracking = WcmTrackingState.NotApplicable,
    int IPv6RouteMetric = 0)
{
    public string DisplayText => $"{Name} · {IPv4Address}{(IsDefault ? "（当前默认）" : string.Empty)}";

    public string DetailText
    {
        get
        {
            var routePart = RouteMetric > 0 ? $"，路由+{RouteMetric}" : string.Empty;
            var v4Part = $"IPv4 跃点 {InterfaceMetric}{(AutomaticMetric ? "（自动" : "（手动")}{routePart}）";
            var v6Part = HasIPv6
                ? $"  |  IPv6 跃点 {IPv6InterfaceMetric}{(IPv6AutomaticMetric ? "（自动）" : "（手动）")}"
                : string.Empty;
            var wcmPart = WcmTracking switch
            {
                WcmTrackingState.Tracked => "  |  WCM 已跟踪",
                WcmTrackingState.Untracked => "  |  ⚠ WCM 未跟踪",
                WcmTrackingState.ServiceStopped => "  |  ⚠ Wcmsvc 未运行",
                _ => string.Empty,
            };
            return $"{Description}  |  网关 {Gateway}  |  {v4Part}{v6Part}{wcmPart}";
        }
    }
}

public sealed record NetworkTestResult(
    string StepName,
    bool Success,
    string Detail);
