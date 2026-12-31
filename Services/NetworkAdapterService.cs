using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using NetModeChange.Models;

namespace NetModeChange.Services;

public sealed class NetworkAdapterService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };
    private static readonly string BackupFilePath = Path.Combine(ElevatedPowerShellRunner.DataDirectory, "route-metrics.json");

    private readonly WcmStatusService _wcmStatusService;

    public NetworkAdapterService(WcmStatusService? wcmStatusService = null)
    {
        _wcmStatusService = wcmStatusService ?? new WcmStatusService();
    }

    public bool HasRouteBackup => File.Exists(BackupFilePath);

    public Task<(IReadOnlyList<NetworkAdapterInfo> Adapters, WcmHealthSnapshot WcmHealth)> GetAdaptersWithHealthAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            var nics = NetworkInterface.GetAllNetworkInterfaces();
            var ifTable = NativeIpHelper.GetInterfaces();
            var ipV4Ifaces = NativeIpHelper.GetIpInterfaces(ipv6: false);
            var ipV6Ifaces = NativeIpHelper.GetIpInterfaces(ipv6: true);
            var v4DefaultRoutes = NativeIpHelper.GetDefaultRoutes(ipv6: false);
            var v6DefaultRoutes = NativeIpHelper.GetDefaultRoutes(ipv6: true);

            // Identify Up interfaces via MIB_IF_ROW2 OperStatus == 1 (IfOperStatusUp) or managed OperationalStatus == Up
            var upIndices = new HashSet<int>();
            foreach (var nic in nics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                try
                {
                    if (nic.Supports(NetworkInterfaceComponent.IPv4))
                    {
                        upIndices.Add(nic.GetIPProperties().GetIPv4Properties().Index);
                    }
                }
                catch
                {
                }
            }

            foreach (var kv in ifTable)
            {
                if (kv.Value.OperStatus == 1)
                {
                    upIndices.Add(kv.Key);
                }
            }

            // Compute winning default IPv4 route using exact Windows effective metric ordering
            int defaultIndex = v4DefaultRoutes
                .Where(r => upIndices.Contains(r.InterfaceIndex) && ipV4Ifaces.ContainsKey(r.InterfaceIndex))
                .OrderBy(r => r.RouteMetric + ipV4Ifaces[r.InterfaceIndex].Metric)
                .ThenBy(r => r.RouteMetric)
                .ThenBy(r => ipV4Ifaces[r.InterfaceIndex].Metric)
                .Select(r => r.InterfaceIndex)
                .DefaultIfEmpty(-1)
                .First();

            var bestV4RouteByIndex = v4DefaultRoutes
                .GroupBy(r => r.InterfaceIndex)
                .ToDictionary(g => g.Key, g => g.OrderBy(r => r.RouteMetric).First());

            var bestV6RouteMetricByIndex = v6DefaultRoutes
                .GroupBy(r => r.InterfaceIndex)
                .ToDictionary(g => g.Key, g => g.Min(r => r.RouteMetric));

            var wcmServiceState = _wcmStatusService.QueryWcmServiceState();
            var rawAdapters = new List<NetworkAdapterInfo>();

            foreach (var nic in nics)
            {
                ct.ThrowIfCancellationRequested();
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }

                if (!nic.Supports(NetworkInterfaceComponent.IPv4))
                {
                    continue;
                }

                IPInterfaceProperties ipProps;
                int ifIndex;
                try
                {
                    ipProps = nic.GetIPProperties();
                    ifIndex = ipProps.GetIPv4Properties().Index;
                }
                catch
                {
                    continue;
                }

                var ipv4 = SelectPreferredIPv4(ipProps);
                if (string.IsNullOrWhiteSpace(ipv4))
                {
                    continue;
                }

                string? gateway = SelectIPv4Gateway(ipProps, bestV4RouteByIndex.GetValueOrDefault(ifIndex));
                if (string.IsNullOrWhiteSpace(gateway))
                {
                    continue;
                }

                if (!ipV4Ifaces.TryGetValue(ifIndex, out var v4Metric))
                {
                    continue;
                }

                bool hasV6 = ipV6Ifaces.TryGetValue(ifIndex, out var v6Metric);
                int routeMetric = bestV4RouteByIndex.TryGetValue(ifIndex, out var v4Route) ? v4Route.RouteMetric : 0;
                int v6RouteMetric = bestV6RouteMetricByIndex.GetValueOrDefault(ifIndex, 0);

                ifTable.TryGetValue(ifIndex, out var nativeIf);
                string interfaceGuid = nativeIf is not null && nativeIf.InterfaceGuid != Guid.Empty
                    ? nativeIf.InterfaceGuid.ToString("B").ToUpperInvariant()
                    : nic.Id;
                int interfaceType = nativeIf?.InterfaceType ?? (int)nic.NetworkInterfaceType;
                bool hardwareInterface = nativeIf?.HardwareInterface ?? false;
                bool isVirtual = nativeIf is not null ? !nativeIf.ConnectorPresent : !hardwareInterface;

                var dnsServers = ipProps.DnsAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.ToString())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var wcmTracking = _wcmStatusService.CheckAdapterTracking(
                    interfaceGuid,
                    interfaceType,
                    hardwareInterface,
                    isVirtual,
                    wcmServiceState.IsRunning);

                rawAdapters.Add(new NetworkAdapterInfo(
                    InterfaceIndex: ifIndex,
                    InterfaceGuid: interfaceGuid,
                    Name: nic.Name,
                    Description: nic.Description,
                    IPv4Address: ipv4,
                    Gateway: gateway,
                    DnsServers: dnsServers,
                    AutomaticMetric: v4Metric.UseAutomaticMetric,
                    InterfaceMetric: v4Metric.Metric,
                    RouteMetric: routeMetric,
                    IsDefault: ifIndex == defaultIndex,
                    InterfaceType: interfaceType,
                    HardwareInterface: hardwareInterface,
                    IsVirtual: isVirtual,
                    HasIPv6: hasV6,
                    IPv6AutomaticMetric: !hasV6 || v6Metric!.UseAutomaticMetric,
                    IPv6InterfaceMetric: hasV6 ? v6Metric!.Metric : 0,
                    WcmTracking: wcmTracking,
                    IPv6RouteMetric: v6RouteMetric));
            }

            var adapters = rawAdapters
                .OrderByDescending(a => a.IsDefault)
                .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var health = _wcmStatusService.EvaluateHealth(adapters, wcmServiceState);
            return ((IReadOnlyList<NetworkAdapterInfo>)adapters, health);
        }, ct);
    }

    public async Task<IReadOnlyList<NetworkAdapterInfo>> GetAdaptersAsync(CancellationToken ct)
    {
        var (adapters, _) = await GetAdaptersWithHealthAsync(ct).ConfigureAwait(false);
        return adapters;
    }

    public async Task SwitchDefaultAdapterAsync(string targetGuid, int targetInterfaceIndex, CancellationToken ct)
    {
        var adapters = await GetAdaptersAsync(ct).ConfigureAwait(false);
        var target = FindAdapter(adapters, targetGuid, targetInterfaceIndex)
            ?? throw new InvalidOperationException("所选网卡已断开，请刷新网卡列表后重试。");
        if (target.IsDefault)
        {
            return;
        }

        var currentSettings = ToSettings(adapters);
        bool hadBackup = HasRouteBackup;
        RouteBackup? previousBackup = null;
        if (hadBackup)
        {
            previousBackup = await ReadBackupAsync(ct).ConfigureAwait(false);
            var merged = MergeBackup(previousBackup, currentSettings);
            if (merged.Settings.Count != previousBackup.Settings.Count)
            {
                await WriteBackupAsync(merged, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await WriteBackupAsync(new RouteBackup(currentSettings), ct).ConfigureAwait(false);
        }

        try
        {
            var script = BuildSwitchScript(currentSettings, target);
            await ElevatedPowerShellRunner.RunAsync(
                script,
                filePrefix: "route-op",
                cancelledMessage: "已取消管理员授权，网卡配置未更改。",
                defaultErrorMessage: "系统网络配置失败，请确认已允许管理员权限。",
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // If the elevated script never ran (UAC cancelled) or rolled back cleanly without a rollback error,
            // restore the backup file to its pre-call state so we never leave stale backup entries behind.
            bool rollbackFailed = ex.Message.Contains("恢复原配置失败", StringComparison.Ordinal);
            if (!rollbackFailed)
            {
                if (!hadBackup)
                {
                    TryDeleteBackup();
                }
                else if (previousBackup is not null)
                {
                    try
                    {
                        await WriteBackupAsync(previousBackup, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
            }
            throw;
        }
    }

    public async Task RestoreRouteMetricsAsync(CancellationToken ct)
    {
        var backup = await ReadBackupAsync(ct).ConfigureAwait(false);
        var script = BuildRestoreScript(backup.Settings);
        await ElevatedPowerShellRunner.RunAsync(
            script,
            filePrefix: "route-op",
            cancelledMessage: "已取消管理员授权，路由配置未更改。",
            defaultErrorMessage: "恢复路由配置失败，请确认已允许管理员权限。",
            ct).ConfigureAwait(false);
        TryDeleteBackup();
    }

    internal static RouteBackup MergeBackup(RouteBackup existing, IReadOnlyCollection<RouteMetricSetting> current)
    {
        var merged = new List<RouteMetricSetting>(existing.Settings);
        var knownGuids = new HashSet<string>(
            existing.Settings.Where(s => !string.IsNullOrWhiteSpace(s.InterfaceGuid)).Select(s => s.InterfaceGuid!),
            StringComparer.OrdinalIgnoreCase);
        var knownNames = new HashSet<string>(
            existing.Settings.Where(s => string.IsNullOrWhiteSpace(s.InterfaceGuid)).Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var item in current)
        {
            if (!string.IsNullOrWhiteSpace(item.InterfaceGuid))
            {
                if (knownGuids.Add(item.InterfaceGuid))
                {
                    merged.Add(item);
                }
            }
            else if (knownNames.Add(item.Name))
            {
                merged.Add(item);
            }
        }

        return new RouteBackup(merged);
    }

    private static string? SelectPreferredIPv4(IPInterfaceProperties ipProps)
    {
        var ipv4Unicast = ipProps.UnicastAddresses
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .ToList();

        if (ipv4Unicast.Count == 0)
        {
            return null;
        }

        var preferredNonApipa = ipv4Unicast.FirstOrDefault(a =>
            a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred
            && !IsApipa(a.Address));
        if (preferredNonApipa is not null)
        {
            return preferredNonApipa.Address.ToString();
        }

        var nonApipa = ipv4Unicast.FirstOrDefault(a => !IsApipa(a.Address));
        return (nonApipa ?? ipv4Unicast[0]).Address.ToString();
    }

    private static bool IsApipa(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out int written) && written == 4 && bytes[0] == 169 && bytes[1] == 254;
    }

    private static string? SelectIPv4Gateway(IPInterfaceProperties ipProps, NativeDefaultRouteInfo? defaultRoute)
    {
        var gateway = ipProps.GatewayAddresses
            .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
        if (gateway is not null)
        {
            return gateway.Address.ToString();
        }

        if (defaultRoute is not null && !IPAddress.Any.Equals(defaultRoute.NextHop))
        {
            return defaultRoute.NextHop.ToString();
        }

        return null;
    }

    private static NetworkAdapterInfo? FindAdapter(
        IReadOnlyList<NetworkAdapterInfo> adapters,
        string? guid,
        int interfaceIndex)
    {
        if (!string.IsNullOrWhiteSpace(guid))
        {
            var byGuid = adapters.FirstOrDefault(a =>
                a.InterfaceGuid.Equals(guid, StringComparison.OrdinalIgnoreCase));
            if (byGuid is not null)
            {
                return byGuid;
            }
        }

        return adapters.FirstOrDefault(a => a.InterfaceIndex == interfaceIndex);
    }

    private static async Task<RouteBackup> ReadBackupAsync(CancellationToken ct)
    {
        if (!File.Exists(BackupFilePath))
        {
            throw new InvalidOperationException("没有找到切换前的路由配置备份。");
        }

        try
        {
            var json = await File.ReadAllTextAsync(BackupFilePath, ct).ConfigureAwait(false);
            var backup = JsonSerializer.Deserialize<RouteBackup>(json, JsonOptions);
            if (backup is null || backup.Settings.Count == 0)
            {
                throw new InvalidOperationException("路由配置备份为空。");
            }
            return backup;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("路由配置备份已损坏，请在“网络连接”中手动检查网卡跃点数。", ex);
        }
    }

    private static async Task WriteBackupAsync(RouteBackup backup, CancellationToken ct)
    {
        Directory.CreateDirectory(ElevatedPowerShellRunner.DataDirectory);
        var json = JsonSerializer.Serialize(backup, IndentedJsonOptions);
        await File.WriteAllTextAsync(BackupFilePath, json, ct).ConfigureAwait(false);
    }

    private static List<RouteMetricSetting> ToSettings(IEnumerable<NetworkAdapterInfo> adapters) =>
        adapters.Select(a => new RouteMetricSetting(
            a.InterfaceIndex,
            a.Name,
            a.AutomaticMetric,
            a.InterfaceMetric,
            a.InterfaceGuid,
            a.HasIPv6 ? a.IPv6AutomaticMetric : null,
            a.HasIPv6 ? a.IPv6InterfaceMetric : null,
            a.RouteMetric,
            a.HasIPv6 ? a.IPv6RouteMetric : null)).ToList();

    private static string BuildSwitchScript(
        IReadOnlyCollection<RouteMetricSetting> settings,
        NetworkAdapterInfo target)
    {
        var escapedTargetGuid = ElevatedPowerShellRunner.EscapeSingleQuoted(target.InterfaceGuid);
        var escapedTargetName = ElevatedPowerShellRunner.EscapeSingleQuoted(target.Name);
        return BuildScript(settings, $$"""
            $targetIdx=Resolve-AdapterIndex -Guid '{{escapedTargetGuid}}' -Name '{{escapedTargetName}}' -FallbackIndex {{target.InterfaceIndex}};
            if($targetIdx -eq $null) {
                throw '未找到目标网卡，请刷新网卡列表后重试。';
            }
            foreach($s in $settings) {
                $idx=Resolve-AdapterIndex -Guid $s.Guid -Name $s.Name -FallbackIndex $s.Index;
                if($idx -eq $null) { continue; }
                $metric=if($idx -eq $targetIdx){5}else{[Math]::Max(50, [int]$s.Metric)};
                Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -AutomaticMetric Disabled -InterfaceMetric $metric -ErrorAction Stop;
                Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                    Set-NetRoute -RouteMetric 0 -ErrorAction SilentlyContinue;
                if(Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction SilentlyContinue) {
                    Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -AutomaticMetric Disabled -InterfaceMetric $metric -ErrorAction Stop;
                    Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv6 -DestinationPrefix '::/0' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                        Set-NetRoute -RouteMetric 0 -ErrorAction SilentlyContinue;
                }
            }
            Start-Sleep -Milliseconds 800;
            $upIndices=@(Get-NetAdapter | Where-Object { $_.Status -eq 'Up' } | Select-Object -ExpandProperty ifIndex);
            $route=Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                Where-Object { $upIndices -contains [int]$_.InterfaceIndex } |
                Sort-Object @{Expression={ [int]$_.RouteMetric + [int]$_.InterfaceMetric } }, RouteMetric, InterfaceMetric |
                Select-Object -First 1;
            if(-not $route -or [int]$route.InterfaceIndex -ne $targetIdx) {
                $actual=if($route){"$($route.InterfaceAlias)(ifIndex=$($route.InterfaceIndex), Route=$($route.RouteMetric), If=$($route.InterfaceMetric))"}else{'无'};
                throw "路由已写入，但默认出口核验不一致（期望 ifIndex=$targetIdx，实际 $actual；如开启了 VPN/TUN 代理网卡，请先关闭或调高其跃点数）。";
            }
            """);
    }

    private static string BuildRestoreScript(IReadOnlyCollection<RouteMetricSetting> settings) =>
        BuildScript(settings, "Restore-Settings;");

    private static string BuildScript(IReadOnlyCollection<RouteMetricSetting> settings, string operation)
    {
        var settingItems = string.Join(",", settings.Select(s =>
        {
            var escapedGuid = ElevatedPowerShellRunner.EscapeSingleQuoted(s.InterfaceGuid ?? string.Empty);
            var escapedName = ElevatedPowerShellRunner.EscapeSingleQuoted(s.Name);
            var hasV6 = s.IPv6AutomaticMetric.HasValue ? "$true" : "$false";
            var auto6 = (s.IPv6AutomaticMetric ?? true).ToString().ToLowerInvariant();
            var metric6 = s.IPv6InterfaceMetric ?? 0;
            var routeMetric = s.RouteMetric ?? 0;
            var routeMetric6 = s.IPv6RouteMetric ?? 0;
            return $"@{{Index={s.InterfaceIndex};Guid='{escapedGuid}';Name='{escapedName}';Metric={s.InterfaceMetric};Auto=${s.AutomaticMetric.ToString().ToLowerInvariant()};RouteMetric={routeMetric};HasV6={hasV6};Metric6={metric6};Auto6=${auto6};RouteMetric6={routeMetric6}}}";
        }));

        return $$"""
            param([string]$ResultPath)
            $ErrorActionPreference='Stop';
            $ProgressPreference='SilentlyContinue';
            $settings=@({{settingItems}});
            $allAdapters=@(Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue);
            function Resolve-AdapterIndex {
                param([string]$Guid, [string]$Name, [int]$FallbackIndex)
                if(-not [string]::IsNullOrWhiteSpace($Guid)) {
                    $byGuid=$allAdapters | Where-Object { $_.InterfaceGuid -ieq $Guid } | Select-Object -First 1;
                    if($byGuid) { return [int]$byGuid.ifIndex; }
                }
                if(-not [string]::IsNullOrWhiteSpace($Name)) {
                    $byName=$allAdapters | Where-Object { $_.Name -ieq $Name } | Select-Object -First 1;
                    if($byName) { return [int]$byName.ifIndex; }
                }
                $byIdx=$allAdapters | Where-Object { [int]$_.ifIndex -eq $FallbackIndex } | Select-Object -First 1;
                if($byIdx -and ([string]::IsNullOrWhiteSpace($Name) -or $byIdx.Name -ieq $Name)) {
                    return [int]$byIdx.ifIndex;
                }
                return $null;
            }
            function Restore-Settings {
                foreach($s in $settings) {
                    $idx=Resolve-AdapterIndex -Guid $s.Guid -Name $s.Name -FallbackIndex $s.Index;
                    if($idx -eq $null) { continue; }
                    if(Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -ErrorAction SilentlyContinue) {
                        if($s.Metric -gt 0) {
                            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -AutomaticMetric Disabled -InterfaceMetric $s.Metric -ErrorAction Stop;
                        }
                        if($s.Auto) {
                            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv4 -AutomaticMetric Enabled -ErrorAction Stop;
                        }
                        $restoredRouteMetric=if($s.Auto){0}else{[int]$s.RouteMetric};
                        Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                            Set-NetRoute -RouteMetric $restoredRouteMetric -ErrorAction SilentlyContinue;
                    }
                    if($s.HasV6 -and (Get-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -ErrorAction SilentlyContinue)) {
                        if($s.Metric6 -gt 0) {
                            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -AutomaticMetric Disabled -InterfaceMetric $s.Metric6 -ErrorAction Stop;
                        }
                        if($s.Auto6) {
                            Set-NetIPInterface -InterfaceIndex $idx -AddressFamily IPv6 -AutomaticMetric Enabled -ErrorAction Stop;
                        }
                        $restoredRouteMetric6=if($s.Auto6){0}else{[int]$s.RouteMetric6};
                        Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv6 -DestinationPrefix '::/0' -PolicyStore ActiveStore -ErrorAction SilentlyContinue |
                            Set-NetRoute -RouteMetric $restoredRouteMetric6 -ErrorAction SilentlyContinue;
                    }
                }
            }
            try {
                {{operation}}
                exit 0;
            } catch {
                $message='系统网络配置失败：' + $_.Exception.Message;
                try { Restore-Settings; } catch { $message += '；恢复原配置失败：' + $_.Exception.Message; }
                [System.IO.File]::WriteAllText($ResultPath,$message,[System.Text.Encoding]::UTF8);
                exit 1;
            }
            """;
    }

    private static void TryDeleteBackup()
    {
        try
        {
            if (File.Exists(BackupFilePath))
            {
                File.Delete(BackupFilePath);
            }
        }
        catch
        {
        }
    }
}

internal sealed record RouteBackup(IReadOnlyList<RouteMetricSetting> Settings);

internal sealed record RouteMetricSetting(
    int InterfaceIndex,
    string Name,
    bool AutomaticMetric,
    int InterfaceMetric,
    string? InterfaceGuid = null,
    bool? IPv6AutomaticMetric = null,
    int? IPv6InterfaceMetric = null,
    int? RouteMetric = null,
    int? IPv6RouteMetric = null);
