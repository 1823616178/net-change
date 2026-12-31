using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using NetModeChange.Models;

namespace NetModeChange;

public partial class MainWindow
{
    private NetworkAdapterInfo? GetSelectedNetworkAdapter() =>
        NetworkAdapterComboBox.SelectedItem as NetworkAdapterInfo;

    private async Task LoadNetworkAdaptersAsync(
        string? preferredGuid,
        int? preferredInterfaceIndex,
        CancellationToken ct,
        bool logWcmAnomaly = true)
    {
        var currentSelected = GetSelectedNetworkAdapter();
        var targetGuid = preferredGuid ?? currentSelected?.InterfaceGuid;
        var targetIndex = preferredInterfaceIndex ?? currentSelected?.InterfaceIndex;

        var (adapters, wcmHealth) = await _networkAdapterService.GetAdaptersWithHealthAsync(ct);

        NetworkAdapterComboBox.ItemsSource = adapters;
        NetworkAdapterComboBox.SelectedItem =
            (!string.IsNullOrWhiteSpace(targetGuid)
                ? adapters.FirstOrDefault(a => a.InterfaceGuid.Equals(targetGuid, StringComparison.OrdinalIgnoreCase))
                : null)
            ?? adapters.FirstOrDefault(a => a.InterfaceIndex == targetIndex)
            ?? adapters.FirstOrDefault(a => a.IsDefault)
            ?? adapters.FirstOrDefault();

        var defaultAdapter = adapters.FirstOrDefault(a => a.IsDefault);
        DefaultRouteText.Text = defaultAdapter is null
            ? "未检测到默认 IPv4 出口"
            : $"当前默认：{defaultAdapter.Name} · {defaultAdapter.IPv4Address}";

        _lastWcmHealth = wcmHealth;
        UpdateWcmStatusVisual();
        if (logWcmAnomaly && _lastWcmHealth.HasAnomaly)
        {
            if (_lastWcmHealth.IsServiceQueryError)
            {
                AppendLog($"⚠ 查询 Wcmsvc 服务状态失败（Win32 错误码 {_lastWcmHealth.ServiceWin32Error}），如设置页显示异常可尝试点击“修复系统网络显示”。");
            }
            else if (!_lastWcmHealth.IsServiceRunning)
            {
                AppendLog("⚠ 检测到 Windows 连接管理器 (Wcmsvc) 未运行，Windows 设置页可能显示“未连接”。可点击“修复系统网络显示”一键修复。");
            }
            else if (_lastWcmHealth.UntrackedAdapters.Count > 0)
            {
                var names = string.Join("、", _lastWcmHealth.UntrackedAdapters.Select(a => a.Name));
                AppendLog($"⚠ 检测到 Wcmsvc 未跟踪网卡“{names}”，拔网线或切换后 Windows 设置页可能误报“未连接/无法访问 Internet”。可点击“修复系统网络显示”一键解决，无需重启电脑。");
            }
        }

        UpdateNetworkControls();
    }

    private async Task RefreshNetworkAdaptersAsync(bool showErrorDialog = true)
    {
        await RunExclusiveAsync(
            "正在读取本机网卡与默认路由...",
            async ct =>
            {
                await LoadNetworkAdaptersAsync(null, null, ct);
                AppendLog("网卡列表、默认路由与 Wcmsvc 跟踪状态已刷新。");
            },
            onError: ex =>
            {
                DefaultRouteText.Text = "网卡状态读取失败";
                AppendLog($"网卡刷新失败：{ex.Message}");
                if (showErrorDialog)
                {
                    MessageBox.Show(this, ex.Message, "网卡刷新失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            },
            cancelLogMessage: "已取消网卡刷新。");
    }

    private void UpdateNetworkControls()
    {
        if (_isBusy)
        {
            return;
        }

        var adapter = GetSelectedNetworkAdapter();
        NetworkAdapterDetailText.Text = adapter?.DetailText ?? "没有可切换的网卡。网卡需已连接、具有 IPv4 地址和默认网关。";
        SwitchDefaultAdapterButton.IsEnabled = adapter is not null && !adapter.IsDefault;
        SwitchDefaultAdapterButton.Content = adapter is { IsDefault: true } ? "当前默认网卡" : "设为默认网卡";
        RestoreRouteButton.IsEnabled = _networkAdapterService.HasRouteBackup;
        RunNetworkTestButton.IsEnabled = adapter is not null;
        RepairWcmButton.IsEnabled = true;
    }

    private void UpdateWcmStatusVisual()
    {
        var health = _lastWcmHealth;
        if (health is null)
        {
            WcmStatusBanner.Background = BrushFromHex("#F8FAFC");
            WcmStatusBanner.BorderBrush = BrushFromHex("#E2E8F0");
            WcmStatusDot.Fill = BrushFromHex("#94A3B8");
            WcmStatusText.Foreground = BrushFromHex("#475569");
            WcmStatusText.Text = "系统网络识别 (Wcmsvc)：待检测";
            RepairWcmButton.Style = (Style)FindResource("SecondaryButton");
            return;
        }

        if (health.IsServiceQueryError)
        {
            WcmStatusBanner.Background = BrushFromHex("#FFFBEB");
            WcmStatusBanner.BorderBrush = BrushFromHex("#FCD34D");
            WcmStatusDot.Fill = BrushFromHex("#D97706");
            WcmStatusText.Foreground = BrushFromHex("#92400E");
            WcmStatusText.Text = $"系统网络识别 (Wcmsvc)：无法查询服务状态（Win32 错误 {health.ServiceWin32Error}），可点右侧以管理员尝试修复";
            RepairWcmButton.Style = (Style)FindResource("SecondaryButton");
            return;
        }

        if (!health.IsServiceRunning)
        {
            WcmStatusBanner.Background = BrushFromHex("#FEF2F2");
            WcmStatusBanner.BorderBrush = BrushFromHex("#FECACA");
            WcmStatusDot.Fill = BrushFromHex("#DC2626");
            WcmStatusText.Foreground = BrushFromHex("#991B1B");
            WcmStatusText.Text = "系统网络识别异常：Windows 连接管理器 (Wcmsvc) 未运行，请点击右侧一键启动修复";
            RepairWcmButton.Style = (Style)FindResource("PrimaryAmberButton");
            return;
        }

        if (health.UntrackedAdapters.Count > 0)
        {
            var names = string.Join("、", health.UntrackedAdapters.Select(a => a.Name));
            WcmStatusBanner.Background = BrushFromHex("#FFFBEB");
            WcmStatusBanner.BorderBrush = BrushFromHex("#FCD34D");
            WcmStatusDot.Fill = BrushFromHex("#D97706");
            WcmStatusText.Foreground = BrushFromHex("#92400E");
            WcmStatusText.Text = $"系统网络识别异常：Wcmsvc 未跟踪 {names}（设置页可能误报未连接），点右侧修复，无需重启";
            RepairWcmButton.Style = (Style)FindResource("PrimaryAmberButton");
            return;
        }

        WcmStatusBanner.Background = BrushFromHex("#F0FDF4");
        WcmStatusBanner.BorderBrush = BrushFromHex("#BBF7D0");
        WcmStatusDot.Fill = BrushFromHex("#059669");
        WcmStatusText.Foreground = BrushFromHex("#065F46");
        WcmStatusText.Text = health.TrackedAdapters.Count > 0
            ? $"系统网络识别 (Wcmsvc)：正常 · 已跟踪 {string.Join("、", health.TrackedAdapters.Select(a => a.Name))}"
            : "系统网络识别 (Wcmsvc)：服务运行正常（若设置页仍显示异常，可点击右侧手动刷新）";
        RepairWcmButton.Style = (Style)FindResource("SecondaryButton");
    }

    private void ResetNetworkTest()
    {
        _networkTestResults.Clear();
        NetworkTestSummaryText.Text = "测试将绑定所选网卡，不会误用其他网络出口。";
        NetworkTestSummaryText.Foreground = BrushFromHex("#64748B");
    }

    private async void RefreshAdaptersButton_Click(object sender, RoutedEventArgs e) =>
        await RefreshNetworkAdaptersAsync();

    private async void SwitchDefaultAdapterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var adapter = GetSelectedNetworkAdapter();
        if (adapter is null || adapter.IsDefault)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            this,
            $"将默认上网出口切换到“{adapter.Name} ({adapter.IPv4Address})”。\n\n"
            + "软件会按网卡 GUID 保存原 IPv4/IPv6 路由优先级，仅调整跃点数，不会禁用任何网卡。Windows 将请求管理员权限。是否继续？",
            "切换默认上网网卡",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        await RunExclusiveAsync(
            $"正在将默认出口切换到 {adapter.Name}...",
            async ct =>
            {
                await _networkAdapterService.SwitchDefaultAdapterAsync(adapter.InterfaceGuid, adapter.InterfaceIndex, ct);
                await LoadNetworkAdaptersAsync(adapter.InterfaceGuid, adapter.InterfaceIndex, ct);
                ResetNetworkTest();
                AppendLog($"默认上网网卡已切换：{adapter.Name} · {adapter.IPv4Address}（已同步 IPv4/IPv6 跃点数）");
                MessageBox.Show(this, $"默认上网出口已切换到“{adapter.Name}”。\n可点击“测试选中网卡”验证实际链路。", "切换成功", MessageBoxButton.OK, MessageBoxImage.Information);
            },
            onError: ex =>
            {
                AppendLog($"网卡切换失败：{ex.Message}");
                MessageBox.Show(this, ex.Message, "网卡切换失败", MessageBoxButton.OK, MessageBoxImage.Error);
            },
            cancelLogMessage: "已取消网卡切换。");
    }

    private async void RestoreRouteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_networkAdapterService.HasRouteBackup)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            this,
            "将恢复首次切换前保存的网卡跃点数和自动路由设置。Windows 将请求管理员权限。是否继续？",
            "恢复切换前配置",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        await RunExclusiveAsync(
            "正在恢复切换前的路由配置...",
            async ct =>
            {
                await _networkAdapterService.RestoreRouteMetricsAsync(ct);
                await LoadNetworkAdaptersAsync(null, null, ct);
                ResetNetworkTest();
                AppendLog("已恢复切换前的网卡路由配置。");
                MessageBox.Show(this, "切换前的路由配置已恢复。", "恢复成功", MessageBoxButton.OK, MessageBoxImage.Information);
            },
            onError: ex =>
            {
                AppendLog($"恢复路由配置失败：{ex.Message}");
                MessageBox.Show(this, ex.Message, "恢复失败", MessageBoxButton.OK, MessageBoxImage.Error);
            },
            cancelLogMessage: "已取消恢复路由配置。");
    }

    private async void RunNetworkTestButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var adapter = GetSelectedNetworkAdapter();
        if (adapter is null)
        {
            return;
        }

        ResetNetworkTest();
        NetworkTestSummaryText.Text = $"正在测试 {adapter.Name} · {adapter.IPv4Address}";
        AppendLog($"开始网络测试：{adapter.Name} · 源地址 {adapter.IPv4Address}");

        var progress = new Progress<NetworkTestResult>(result =>
        {
            _networkTestResults.Add(NetworkTestRowView.From(result));
            AppendLog($"网络测试 [{adapter.Name}] {result.StepName}：{(result.Success ? "通过" : "失败")} · {result.Detail}");
        });

        await RunExclusiveAsync(
            $"正在通过 {adapter.Name} 测试网络...",
            async ct =>
            {
                var results = await _networkTestService.RunTestsAsync(adapter, progress, ct);
                int passed = results.Count(r => r.Success);
                bool allPassed = results.Count > 0 && passed == results.Count;
                NetworkTestSummaryText.Text = allPassed
                    ? $"{adapter.Name}：{passed}/{results.Count} 项全部通过"
                    : $"{adapter.Name}：{passed}/{results.Count} 项通过，请查看失败项";
                NetworkTestSummaryText.Foreground = BrushFromHex(allPassed ? "#059669" : "#DC2626");
            },
            onError: ex =>
            {
                NetworkTestSummaryText.Text = "网络测试出错。";
                NetworkTestSummaryText.Foreground = BrushFromHex("#DC2626");
                AppendLog($"网络测试出错：{ex.Message}");
            },
            cancelLogMessage: "网络测试已取消。",
            onCancelled: () => NetworkTestSummaryText.Text = "网络测试已取消。");
    }

    private void NetworkAdapterComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }
        ResetNetworkTest();
        UpdateNetworkControls();
    }

    private async void RepairWcmButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            this,
            "将重启 Windows 连接管理器服务 (Wcmsvc) 并清理“设置”应用缓存，让系统重新识别当前网卡。\n\n"
            + "• 不会中断 4G / 有线的 TCP/IP 上网，也无需重启电脑。\n"
            + "• 若开启了 Wi-Fi 或移动热点，相关依赖服务会在 1~2 秒内自动恢复。\n"
            + "• Windows 将请求管理员权限。\n\n是否继续？",
            "修复系统网络显示 (Wcmsvc)",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        AppendLog("开始修复系统网络状态显示：重启 Wcmsvc 服务...");
        await RunExclusiveAsync(
            "正在重启 Windows 连接管理器 (Wcmsvc) 并核验网卡跟踪...",
            async ct =>
            {
                var result = await _wcmStatusService.RepairWcmAsync(ct);
                await LoadNetworkAdaptersAsync(null, null, ct, logWcmAnomaly: false);
                if (_lastWcmHealth is { HasAnomaly: true })
                {
                    await Task.Delay(1500, ct);
                    await LoadNetworkAdaptersAsync(null, null, ct, logWcmAnomaly: false);
                }

                var detailParts = new List<string> { "Wcmsvc 已重启" };
                if (!string.IsNullOrWhiteSpace(result.RestoredDependentServices))
                {
                    detailParts.Add($"已恢复依赖服务 {result.RestoredDependentServices}");
                }
                if (result.ClosedSettingsCount > 0)
                {
                    detailParts.Add($"已清理 {result.ClosedSettingsCount} 个缓存设置进程");
                }

                var health = _lastWcmHealth;
                if (health is { HasAnomaly: false })
                {
                    var trackedDesc = health.TrackedAdapters.Count > 0
                        ? $"，当前已跟踪：{string.Join("、", health.TrackedAdapters.Select(a => a.Name))}"
                        : string.Empty;
                    AppendLog($"✓ 系统网络显示修复完成：{string.Join("，", detailParts)}{trackedDesc}。");
                    MessageBox.Show(
                        this,
                        $"修复完成（{string.Join("，", detailParts)}）{trackedDesc}。\n\n现在重新打开 Windows“设置 → 网络和 Internet”即可看到正确的联网状态。",
                        "修复完成",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                else
                {
                    var issue = health is { IsServiceQueryError: true }
                        ? $"无法确认 Wcmsvc 服务状态（Win32 错误 {health.ServiceWin32Error}）"
                        : health is { IsServiceRunning: false }
                            ? "Wcmsvc 服务重启后仍未处于运行状态"
                            : $"仍有网卡未被 Wcmsvc 跟踪：{string.Join("、", health!.UntrackedAdapters.Select(a => a.Name))}";
                    AppendLog($"⚠ Wcmsvc 已尝试重启，但核验仍异常：{issue}。");
                    MessageBox.Show(
                        this,
                        $"已完成服务重启，但复检仍存在异常：{issue}。\n\n如 4G 网卡刚插入，可稍等几秒点“刷新”或重新插拔后再试。",
                        "复检提示",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            },
            onError: ex =>
            {
                AppendLog($"修复系统网络显示失败：{ex.Message}");
                MessageBox.Show(this, ex.Message, "修复失败", MessageBoxButton.OK, MessageBoxImage.Error);
            },
            cancelLogMessage: "已取消系统网络显示修复。");
    }

    private void OpenDeviceManager_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"打开设备管理器失败：{ex.Message}");
        }
    }

    private void OpenNetworkSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-status") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"打开系统网络设置失败：{ex.Message}");
        }
    }

    private void OpenNetConnections_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ncpa.cpl") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog($"打开网络连接失败：{ex.Message}");
        }
    }

    private sealed class NetworkTestRowView
    {
        public required string StepName { get; init; }
        public required string StatusText { get; init; }
        public required string DetailText { get; init; }
        public required Brush StatusBrush { get; init; }

        public static NetworkTestRowView From(NetworkTestResult result) => new()
        {
            StepName = result.StepName,
            StatusText = result.Success ? "通过" : "失败",
            DetailText = result.Detail,
            StatusBrush = BrushFromHex(result.Success ? "#059669" : "#DC2626"),
        };
    }
}
