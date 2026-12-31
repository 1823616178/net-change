using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetModeChange.Models;
using NetModeChange.Services;

namespace NetModeChange;

public partial class MainWindow
{
    private async Task RefreshHardwareSnapshotAsync(
        bool preferCurrentSelection,
        bool logChanges,
        string? forceSelectPort = null,
        CancellationToken ct = default)
    {
        var previousPort = forceSelectPort ?? GetSelectedPortName();
        var (ports, usbInterfaces) = await Task.Run(
            () => (UsbDeviceDiscovery.GetSerialPorts(), UsbDeviceDiscovery.GetQuectelUsbInterfaces()),
            ct);

        if (_lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        PortComboBox.ItemsSource = ports;

        SerialPortInfo? selected = null;
        if (!string.IsNullOrWhiteSpace(forceSelectPort))
        {
            selected = ports.FirstOrDefault(p => p.PortName.Equals(forceSelectPort, StringComparison.OrdinalIgnoreCase));
        }

        if (selected is null && preferCurrentSelection && !string.IsNullOrWhiteSpace(previousPort))
        {
            selected = ports.FirstOrDefault(p => p.PortName.Equals(previousPort, StringComparison.OrdinalIgnoreCase));
        }

        selected ??= ports.FirstOrDefault(p => p.IsQuectelAtPort)
                     ?? ports.FirstOrDefault(p => p.IsQuectel)
                     ?? ports.FirstOrDefault();

        PortComboBox.SelectedItem = selected;

        if (_lastModemInfo is not null
            && (selected is null || !selected.PortName.Equals(_lastModemInfo.PortName, StringComparison.OrdinalIgnoreCase)))
        {
            ClearModemInfo();
        }

        UsbInterfacesList.ItemsSource = usbInterfaces.Select(UsbInterfaceRowView.From).ToList();
        NoUsbDevicesText.Visibility = usbInterfaces.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int okCount = usbInterfaces.Count(i => !i.HasProblem);
        int problemCount = usbInterfaces.Count - okCount;
        UsbSummaryText.Text = usbInterfaces.Count == 0
            ? "（未检测到设备）"
            : problemCount == 0
                ? $"（共 {usbInterfaces.Count} 个接口，全部正常）"
                : $"（共 {usbInterfaces.Count} 个接口：{okCount} 正常，{problemCount} 异常）";

        if (logChanges)
        {
            AppendLog($"扫描完成：发现 {ports.Count} 个串口，{usbInterfaces.Count} 个 Quectel USB 接口。");
        }
    }

    private int GetSelectedBaudRate() =>
        BaudComboBox.SelectedItem is int rate ? rate : 115200;

    private string? GetSelectedPortName() =>
        (PortComboBox.SelectedItem as SerialPortInfo)?.PortName;

    private async Task QueryCurrentStatusAsync()
    {
        var portName = GetSelectedPortName();
        if (string.IsNullOrWhiteSpace(portName))
        {
            AppendLog("错误：没有可用的串口，请先连接设备并点击“刷新端口”。");
            MessageBox.Show(this, "未找到可用串口，请先连接模块并刷新端口。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int baudRate = GetSelectedBaudRate();
        await RunExclusiveAsync(
            $"正在从 {portName} 读取模组状态...",
            async ct =>
            {
                var info = await _atService.QueryModemInfoAsync(portName, baudRate, ct);
                ApplyModemInfo(info);
                await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, forceSelectPort: portName, ct: ct);
                AppendLog($"状态读取完成：{info.Model} ({info.Revision}) · 当前模式 {info.CurrentMode.GetShortName()}");
            },
            onError: ex =>
            {
                AppendLog($"读取失败：{ex.Message}");
                SetHeaderBadge("读取失败", "#FEE2E2", "#DC2626", "#991B1B");
            },
            cancelLogMessage: "已取消状态读取。");
    }

    private async Task SwitchModeAsync(UsbNetMode targetMode)
    {
        var portName = GetSelectedPortName();
        if (string.IsNullOrWhiteSpace(portName))
        {
            MessageBox.Show(this, "请先选择 Quectel USB AT 端口。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_lastModemInfo is { SupportedModes.Count: > 0 } info
            && _lastModemInfo.PortName.Equals(portName, StringComparison.OrdinalIgnoreCase)
            && !info.SupportedModes.Contains((int)targetMode))
        {
            MessageBox.Show(
                this,
                $"当前固件报告支持的 usbnet 值为 ({string.Join(", ", info.SupportedModes)})，不包含 {(int)targetMode}。",
                "不支持的模式",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        bool rebootAfter = AutoRebootCheckBox.IsChecked == true;
        bool waitReconnect = rebootAfter && WaitReconnectCheckBox.IsChecked == true;
        int baudRate = GetSelectedBaudRate();
        var progress = new Progress<string>(msg => ProgressText.Text = msg);

        bool shouldTriggerDelayedRefresh = false;

        await RunExclusiveAsync(
            $"准备切换到 {targetMode.GetDisplayLabel()}...",
            async ct =>
            {
                AppendLog($"=== 开始切换模式 -> {targetMode.GetDisplayLabel()} ===");
                var (updatedInfo, activePort, rebooted) = await _atService.SwitchUsbNetModeAsync(
                    portName,
                    baudRate,
                    targetMode,
                    rebootAfter,
                    waitReconnect,
                    progress,
                    ct);

                await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, forceSelectPort: activePort, ct: ct);

                if (updatedInfo is not null)
                {
                    ApplyModemInfo(updatedInfo);
                    if (updatedInfo.CurrentMode == targetMode)
                    {
                        var suffix = rebooted ? "（已重启生效）" : "（已写入，待手动重启生效）";
                        AppendLog($"✓ 切换成功：当前为 {updatedInfo.CurrentMode.GetDisplayLabel()} {suffix}");
                        shouldTriggerDelayedRefresh = rebooted;
                    }
                    else if (!rebooted)
                    {
                        AppendLog(
                            $"✓ 已写入目标模式 {targetMode.GetDisplayLabel()}（模块返回 OK）。"
                            + $"重启前查询仍显示运行中的 {updatedInfo.CurrentMode.GetShortName()}（EC200A 等固件属正常现象），请点击“重启模块”或重新插拔 USB 使其生效。");
                    }
                    else
                    {
                        var actualDesc = updatedInfo.CurrentMode != UsbNetMode.Unknown
                            ? updatedInfo.CurrentMode.GetShortName()
                            : updatedInfo.RawUsbNetValue?.ToString() ?? "未知";
                        var mismatchMsg = $"重启后回读校验不一致：期望 {targetMode.GetShortName()}，实际返回 {actualDesc}。请确认固件是否支持切换，或尝试重新插拔 USB。";
                        AppendLog($"⚠ {mismatchMsg}");
                        MessageBox.Show(this, mismatchMsg, "切换未生效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                else if (rebooted)
                {
                    SetHeaderBadge("模块重启中", "#FEF3C7", "#D97706", "#92400E");
                }
            },
            onError: ex =>
            {
                AppendLog($"切换失败：{ex.Message}");
                _ = SilentRefreshAfterOperationAsync();
                MessageBox.Show(this, ex.Message, "切换失败", MessageBoxButton.OK, MessageBoxImage.Error);
            },
            cancelLogMessage: "已取消等待/切换操作（若已发送写入指令，请点击“读取状态”确认当前模式）。");

        if (shouldTriggerDelayedRefresh)
        {
            _ = DelayedSilentRefreshUsbAsync();
        }
    }

    private async Task SilentRefreshAfterOperationAsync()
    {
        try
        {
            if (!_isBusy && !_lifetimeCts.IsCancellationRequested)
            {
                await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, ct: _lifetimeCts.Token);
            }
        }
        catch
        {
        }
    }

    private async Task DelayedSilentRefreshUsbAsync()
    {
        try
        {
            await Task.Delay(3500, _lifetimeCts.Token);
            if (!_isBusy && IsLoaded && !_lifetimeCts.IsCancellationRequested)
            {
                await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, ct: _lifetimeCts.Token);
                if (!_isBusy && !_lifetimeCts.IsCancellationRequested)
                {
                    await LoadNetworkAdaptersAsync(null, null, _lifetimeCts.Token, logWcmAnomaly: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"重启后自动刷新网卡失败：{ex.Message}");
        }
    }

    private void ApplyModemInfo(ModemInfo info)
    {
        _lastModemInfo = info;
        ModelText.Text = $"{info.Manufacturer} {info.Model}";
        RevisionText.Text = info.Revision;
        SimStatusText.Text = info.SimStatus;
        NetDevText.Text = info.NetDevStatus?.Description ?? "不支持/未知";

        SupportedModesText.Text = info.SupportedModes.Count > 0
            ? $"固件支持模式：{string.Join("、", info.SupportedModes.Select(m => UsbNetModeExtensions.FromInt(m).GetShortName()))}"
            : "固件支持模式：未返回（默认 ECM / RNDIS）";

        switch (info.CurrentMode)
        {
            case UsbNetMode.Ecm:
                SetHeaderBadge("当前：ECM (1)", "#DBEAFE", "#2563EB", "#1E40AF");
                break;
            case UsbNetMode.Rndis:
                SetHeaderBadge("当前：RNDIS (3)", "#D1FAE5", "#059669", "#065F46");
                break;
            default:
                var rawLabel = info.RawUsbNetValue.HasValue ? $"当前：usbnet={info.RawUsbNetValue}" : "当前：未知";
                SetHeaderBadge(rawLabel, "#FEF3C7", "#D97706", "#92400E");
                break;
        }

        UpdateModeCardsVisual();
    }

    private void ClearModemInfo()
    {
        _lastModemInfo = null;
        ModelText.Text = "—";
        RevisionText.Text = "—";
        SimStatusText.Text = "—";
        NetDevText.Text = "—";
        SupportedModesText.Text = "支持模式：待读取";
        SetHeaderBadge("未读取状态", "#E2E8F0", "#64748B", "#334155");
        UpdateModeCardsVisual();
    }

    private void UpdateModeCardsVisual()
    {
        var current = _lastModemInfo?.CurrentMode ?? UsbNetMode.Unknown;
        var supported = _lastModemInfo?.SupportedModes;
        bool ecmSupported = supported is null || supported.Count == 0 || supported.Contains((int)UsbNetMode.Ecm);
        bool rndisSupported = supported is null || supported.Count == 0 || supported.Contains((int)UsbNetMode.Rndis);
        bool hasPort = GetSelectedPortName() is not null;

        // ECM card visuals
        if (current == UsbNetMode.Ecm)
        {
            EcmCard.Background = BrushFromHex("#EFF6FF");
            EcmCard.BorderBrush = BrushFromHex("#2563EB");
            EcmTagBadge.Background = BrushFromHex("#2563EB");
            EcmTagText.Foreground = Brushes.White;
            EcmTagText.Text = "● 当前模式";
            SwitchToEcmButton.Content = "当前已是 ECM 模式";
            SwitchToEcmButton.IsEnabled = false;
        }
        else
        {
            EcmCard.Background = BrushFromHex("#F8FAFC");
            EcmCard.BorderBrush = BrushFromHex("#CBD5E1");
            EcmTagBadge.Background = BrushFromHex("#E0E7FF");
            EcmTagText.Foreground = BrushFromHex("#3730A3");
            EcmTagText.Text = "Linux / 路由器";
            SwitchToEcmButton.Content = ecmSupported ? "切换到 ECM (1)" : "固件不支持 ECM";
            SwitchToEcmButton.IsEnabled = !_isBusy && hasPort && ecmSupported;
        }

        // RNDIS card visuals
        if (current == UsbNetMode.Rndis)
        {
            RndisCard.Background = BrushFromHex("#ECFDF5");
            RndisCard.BorderBrush = BrushFromHex("#059669");
            RndisTagBadge.Background = BrushFromHex("#059669");
            RndisTagText.Foreground = Brushes.White;
            RndisTagText.Text = "● 当前模式";
            SwitchToRndisButton.Content = "当前已是 RNDIS 模式";
            SwitchToRndisButton.IsEnabled = false;
        }
        else
        {
            RndisCard.Background = BrushFromHex("#F8FAFC");
            RndisCard.BorderBrush = BrushFromHex("#CBD5E1");
            RndisTagBadge.Background = BrushFromHex("#D1FAE5");
            RndisTagText.Foreground = BrushFromHex("#065F46");
            RndisTagText.Text = "Windows 推荐";
            SwitchToRndisButton.Content = rndisSupported ? "切换到 RNDIS (3)" : "固件不支持 RNDIS";
            SwitchToRndisButton.IsEnabled = !_isBusy && hasPort && rndisSupported;
        }
    }

    private void PortComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        var selectedPort = GetSelectedPortName();
        if (_lastModemInfo is not null
            && (string.IsNullOrWhiteSpace(selectedPort)
                || !_lastModemInfo.PortName.Equals(selectedPort, StringComparison.OrdinalIgnoreCase)))
        {
            ClearModemInfo();
        }
        else
        {
            UpdateModeCardsVisual();
        }
    }

    private async void RefreshPortsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy)
        {
            return;
        }

        try
        {
            await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: true, ct: _lifetimeCts.Token);
            UpdateModeCardsVisual();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"刷新端口失败：{ex.Message}");
        }
    }

    private async void QueryStatusButton_Click(object sender, RoutedEventArgs e) =>
        await QueryCurrentStatusAsync();

    private async void SwitchToEcmButton_Click(object sender, RoutedEventArgs e) =>
        await SwitchModeAsync(UsbNetMode.Ecm);

    private async void SwitchToRndisButton_Click(object sender, RoutedEventArgs e) =>
        await SwitchModeAsync(UsbNetMode.Rndis);

    private void AutoRebootCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (WaitReconnectCheckBox is not null && !_isBusy)
        {
            WaitReconnectCheckBox.IsEnabled = AutoRebootCheckBox.IsChecked == true;
        }
    }

    private async void DialOnceButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteDataCallAsync(1, "手动拨号");

    private async void DialAutoButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteDataCallAsync(3, "开启自动拨号");

    private async void HangupButton_Click(object sender, RoutedEventArgs e) =>
        await ExecuteDataCallAsync(0, "断开拨号");

    private async Task ExecuteDataCallAsync(int operation, string label)
    {
        var portName = GetSelectedPortName();
        if (string.IsNullOrWhiteSpace(portName))
        {
            MessageBox.Show(this, "请先选择 AT 端口。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int baudRate = GetSelectedBaudRate();
        await RunExclusiveAsync(
            $"正在执行{label}...",
            async ct =>
            {
                var res = await _atService.SetDataCallAsync(portName, baudRate, operation, cid: 1, ct);
                if (!res.IsOk)
                {
                    AppendLog($"⚠ {label}失败：{res.ErrorMessage ?? "未返回 OK"}");
                }
                else
                {
                    AppendLog($"✓ {label}指令已执行。");
                    await Task.Delay(500, ct);
                    var info = await _atService.QueryModemInfoAsync(portName, baudRate, ct);
                    ApplyModemInfo(info);
                    await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, forceSelectPort: portName, ct: ct);
                }
            },
            onError: ex => AppendLog($"{label}出错：{ex.Message}"),
            cancelLogMessage: $"已取消{label}。");
    }

    private async void RebootButton_Click(object sender, RoutedEventArgs e)
    {
        var portName = GetSelectedPortName();
        if (string.IsNullOrWhiteSpace(portName))
        {
            MessageBox.Show(this, "请先选择 AT 端口。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        bool waitReconnect = WaitReconnectCheckBox.IsChecked == true;
        int baudRate = GetSelectedBaudRate();
        var progress = new Progress<string>(msg => ProgressText.Text = msg);
        bool reconnected = false;

        await RunExclusiveAsync(
            "正在软重启模块...",
            async ct =>
            {
                var (info, activePort) = await _atService.RebootModemAsync(portName, baudRate, waitReconnect, progress, ct);
                await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, forceSelectPort: activePort, ct: ct);
                if (info is not null)
                {
                    ApplyModemInfo(info);
                    AppendLog($"✓ 模块重启完成，当前模式：{info.CurrentMode.GetDisplayLabel()}");
                    reconnected = true;
                }
            },
            onError: ex => AppendLog($"重启失败：{ex.Message}"),
            cancelLogMessage: "已取消等待重启。");

        if (reconnected)
        {
            _ = DelayedSilentRefreshUsbAsync();
        }
    }

    private async void SendAtButton_Click(object sender, RoutedEventArgs e) =>
        await SendCustomAtCommandAsync();

    private async void CustomAtTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SendCustomAtCommandAsync();
        }
        else if (e.Key == Key.Up && _commandHistory.Count > 0)
        {
            e.Handled = true;
            _historyIndex = _historyIndex < 0 ? _commandHistory.Count - 1 : Math.Max(0, _historyIndex - 1);
            CustomAtTextBox.Text = _commandHistory[_historyIndex];
            CustomAtTextBox.CaretIndex = CustomAtTextBox.Text.Length;
        }
        else if (e.Key == Key.Down && _commandHistory.Count > 0 && _historyIndex >= 0)
        {
            e.Handled = true;
            if (_historyIndex < _commandHistory.Count - 1)
            {
                _historyIndex++;
                CustomAtTextBox.Text = _commandHistory[_historyIndex];
            }
            else
            {
                _historyIndex = -1;
                CustomAtTextBox.Clear();
            }
            CustomAtTextBox.CaretIndex = CustomAtTextBox.Text.Length;
        }
    }

    private void CustomAtTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        CustomAtPlaceholder.Visibility = string.IsNullOrEmpty(CustomAtTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async Task SendCustomAtCommandAsync()
    {
        var cmd = CustomAtTextBox.Text.Trim();
        if (string.IsNullOrEmpty(cmd) || _isBusy)
        {
            return;
        }

        var portName = GetSelectedPortName();
        if (string.IsNullOrWhiteSpace(portName))
        {
            MessageBox.Show(this, "请先选择 AT 端口。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_commandHistory.Count == 0 || !_commandHistory[^1].Equals(cmd, StringComparison.OrdinalIgnoreCase))
        {
            _commandHistory.Add(cmd);
        }
        _historyIndex = -1;
        CustomAtTextBox.Clear();

        int baudRate = GetSelectedBaudRate();
        await RunExclusiveAsync(
            $"正在发送 {cmd}...",
            async ct =>
            {
                await _atService.SendRawCommandAsync(portName, baudRate, cmd, TimeSpan.FromMilliseconds(2500), ct);
            },
            onError: ex => AppendLog($"发送失败：{ex.Message}"),
            cancelLogMessage: "已取消发送。");

        CustomAtTextBox.Focus();
    }

    private sealed class UsbInterfaceRowView
    {
        public required string InterfaceTag { get; init; }
        public required string FriendlyName { get; init; }
        public required string AdapterBadge { get; init; }
        public string DisplayLabel => string.IsNullOrEmpty(AdapterBadge) ? FriendlyName : $"{FriendlyName} {AdapterBadge}";
        public required string StatusText { get; init; }
        public required Brush DotBrush { get; init; }
        public required Brush StatusBrush { get; init; }

        public static UsbInterfaceRowView From(UsbInterfaceStatus s)
        {
            Brush dot;
            Brush fg;
            if (s.HasProblem)
            {
                dot = BrushFromHex(s.ProblemCode == 28 ? "#D97706" : "#DC2626");
                fg = BrushFromHex(s.ProblemCode == 28 ? "#92400E" : "#B91C1C");
            }
            else
            {
                dot = BrushFromHex("#059669");
                fg = BrushFromHex("#065F46");
            }

            return new UsbInterfaceRowView
            {
                InterfaceTag = s.InterfaceTag,
                FriendlyName = s.FriendlyName,
                AdapterBadge = string.IsNullOrWhiteSpace(s.AdapterName) ? string.Empty : $"[{s.AdapterName}]",
                StatusText = s.StatusText,
                DotBrush = dot,
                StatusBrush = fg,
            };
        }
    }
}
