using System.Diagnostics;
using System.Runtime.InteropServices;
using NetModeChange.Models;

namespace NetModeChange.Services;

public sealed class WcmStatusService
{
    private const int IfTypeEthernetCsmacd = 6;
    private const int WcmIntfPropertyConnectionCost = 4;

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceRunning = 0x00000004;
    private const uint ErrorSuccess = 0;
    private const uint ErrorServiceNotActive = 1062;
    private const uint RpcServerUnavailable = 1722;
    private const uint EptNotRegistered = 1753;

    public (bool IsRunning, int? ErrorCode) QueryWcmServiceState()
    {
        IntPtr scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            return (false, Marshal.GetLastWin32Error());
        }

        try
        {
            IntPtr service = OpenServiceW(scm, "Wcmsvc", ServiceQueryStatus);
            if (service == IntPtr.Zero)
            {
                return (false, Marshal.GetLastWin32Error());
            }

            try
            {
                if (!QueryServiceStatus(service, out var status))
                {
                    return (false, Marshal.GetLastWin32Error());
                }

                return (status.dwCurrentState == ServiceRunning, null);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public WcmTrackingState CheckAdapterTracking(
        string? interfaceGuid,
        int interfaceType,
        bool hardwareInterface,
        bool isVirtual,
        bool isWcmServiceRunning)
    {
        if (interfaceType != IfTypeEthernetCsmacd || !hardwareInterface || isVirtual)
        {
            return WcmTrackingState.NotApplicable;
        }

        if (!isWcmServiceRunning)
        {
            return WcmTrackingState.ServiceStopped;
        }

        if (string.IsNullOrWhiteSpace(interfaceGuid) || !Guid.TryParse(interfaceGuid, out var guid))
        {
            return WcmTrackingState.NotApplicable;
        }

        try
        {
            uint rc = WcmQueryProperty(
                ref guid,
                null,
                WcmIntfPropertyConnectionCost,
                IntPtr.Zero,
                out _,
                out var dataPtr);

            if (dataPtr != IntPtr.Zero)
            {
                WcmFreeMemory(dataPtr);
            }

            if (rc == ErrorSuccess)
            {
                return WcmTrackingState.Tracked;
            }

            if (rc is ErrorServiceNotActive or RpcServerUnavailable or EptNotRegistered)
            {
                return WcmTrackingState.ServiceStopped;
            }

            return WcmTrackingState.Untracked;
        }
        catch (DllNotFoundException)
        {
            return WcmTrackingState.NotApplicable;
        }
        catch (EntryPointNotFoundException)
        {
            return WcmTrackingState.NotApplicable;
        }
    }

    public WcmHealthSnapshot EvaluateHealth(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        (bool IsRunning, int? ErrorCode)? cachedServiceState = null)
    {
        var (isRunning, errorCode) = cachedServiceState ?? QueryWcmServiceState();
        var tracked = new List<NetworkAdapterInfo>();
        var untracked = new List<NetworkAdapterInfo>();

        foreach (var adapter in adapters)
        {
            if (adapter.WcmTracking == WcmTrackingState.Tracked)
            {
                tracked.Add(adapter);
            }
            else if (adapter.WcmTracking is WcmTrackingState.Untracked or WcmTrackingState.ServiceStopped)
            {
                untracked.Add(adapter);
            }
        }

        return new WcmHealthSnapshot(isRunning, errorCode, tracked, untracked);
    }

    public async Task<WcmRepairResult> RepairWcmAsync(CancellationToken ct)
    {
        const string script = """
            param([string]$ResultPath)
            $ErrorActionPreference='Stop';
            $ProgressPreference='SilentlyContinue';
            try {
                $svc=Get-Service -Name 'Wcmsvc' -ErrorAction Stop;
                $runningDeps=@($svc.DependentServices | Where-Object { $_.Status -eq 'Running' } | Select-Object -ExpandProperty Name);
                if($svc.Status -eq 'Running') {
                    Restart-Service -Name 'Wcmsvc' -Force -ErrorAction Stop;
                } else {
                    Start-Service -Name 'Wcmsvc' -ErrorAction Stop;
                }
                $svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(15));
                $restoredDeps=@();
                foreach($dep in $runningDeps) {
                    try {
                        Start-Service -Name $dep -ErrorAction Stop;
                        $restoredDeps+=$dep;
                    } catch {}
                }
                Start-Sleep -Milliseconds 1500;
                $summary=if($restoredDeps.Count -gt 0){'RESTORED_DEPS:' + ($restoredDeps -join ',')}else{'OK'};
                [System.IO.File]::WriteAllText($ResultPath,$summary,[System.Text.Encoding]::UTF8);
                exit 0;
            } catch {
                [System.IO.File]::WriteAllText($ResultPath,'重启 Wcmsvc 服务失败：' + $_.Exception.Message,[System.Text.Encoding]::UTF8);
                exit 1;
            }
            """;

        var output = await ElevatedPowerShellRunner.RunAsync(
            script,
            filePrefix: "wcm-repair",
            cancelledMessage: "已取消管理员授权，系统网络服务未重启。",
            defaultErrorMessage: "重启 Wcmsvc 服务失败，请确认已允许管理员权限。",
            ct).ConfigureAwait(false);

        int closedSettingsCount = CloseCachedSettingsProcesses();
        var restoredDeps = output.StartsWith("RESTORED_DEPS:", StringComparison.Ordinal)
            ? output["RESTORED_DEPS:".Length..]
            : string.Empty;

        return new WcmRepairResult(closedSettingsCount, restoredDeps);
    }

    public static int CloseCachedSettingsProcesses()
    {
        int closed = 0;
        foreach (var proc in Process.GetProcessesByName("SystemSettings"))
        {
            try
            {
                proc.Kill(entireProcessTree: false);
                proc.WaitForExit(1500);
                closed++;
            }
            catch
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
        return closed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out ServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("wcmapi.dll")]
    private static extern uint WcmQueryProperty(
        ref Guid pInterface,
        [MarshalAs(UnmanagedType.LPWStr)] string? strProfileName,
        int property,
        IntPtr pReserved,
        out uint pdwDataSize,
        out IntPtr ppData);

    [DllImport("wcmapi.dll")]
    private static extern void WcmFreeMemory(IntPtr pMemory);
}

public sealed record WcmRepairResult(
    int ClosedSettingsCount,
    string RestoredDependentServices);
