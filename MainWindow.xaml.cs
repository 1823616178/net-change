using System.Collections.ObjectModel;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NetModeChange.Models;
using NetModeChange.Services;

namespace NetModeChange;

public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const int MaxLogChars = 120_000;
    private const int TrimLogChars = 40_000;

    private static readonly int[] BaudRates = [9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly QuectelAtService _atService = new();
    private readonly WcmStatusService _wcmStatusService = new();
    private readonly NetworkAdapterService _networkAdapterService;
    private readonly NetworkTestService _networkTestService = new();
    private readonly ObservableCollection<NetworkTestRowView> _networkTestResults = [];
    private readonly DispatcherTimer _hotplugDebounceTimer;
    private readonly List<string> _commandHistory = [];
    private readonly CancellationTokenSource _lifetimeCts = new();

    private HwndSource? _hwndSource;
    private CancellationTokenSource? _activeCts;
    private ModemInfo? _lastModemInfo;
    private WcmHealthSnapshot? _lastWcmHealth;
    private bool _isBusy;
    private bool _isSilentRefreshRunning;
    private int _historyIndex = -1;

    public MainWindow()
    {
        _networkAdapterService = new NetworkAdapterService(_wcmStatusService);
        InitializeComponent();

        var appVersion = GetAppVersionLabel();
        Title = $"Quectel 网卡模式切换工具 {appVersion}";
        HeaderTitleText.Text = $"Quectel 网卡模式切换工具  {appVersion}";

        NetworkTestResultsList.ItemsSource = _networkTestResults;
        BaudComboBox.ItemsSource = BaudRates;
        BaudComboBox.SelectedItem = 115200;

        _atService.LogEmitted += line => Dispatcher.InvokeAsync(() => AppendLog(line));

        _hotplugDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(650),
        };
        _hotplugDebounceTimer.Tick += async (_, _) =>
        {
            _hotplugDebounceTimer.Stop();
            await HandleHotplugRefreshAsync();
        };

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(WndProc);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DEVICECHANGE && wParam == (IntPtr)DBT_DEVNODES_CHANGED && !_isBusy)
        {
            _hotplugDebounceTimer.Stop();
            _hotplugDebounceTimer.Start();
        }
        return IntPtr.Zero;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            AppendLog("工具已启动，正在扫描串口与移远 USB 接口...");
            await RefreshHardwareSnapshotAsync(preferCurrentSelection: false, logChanges: true, ct: _lifetimeCts.Token);
            await RefreshNetworkAdaptersAsync(showErrorDialog: false);

            if (PortComboBox.SelectedItem is SerialPortInfo { IsQuectelAtPort: true } atPort)
            {
                AppendLog($"自动检测到 AT 端口：{atPort.DisplayText}，正在读取当前模式...");
                await QueryCurrentStatusAsync();
            }
            else
            {
                UpdateModeCardsVisual();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"初始化失败：{ex.Message}");
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _hotplugDebounceTimer.Stop();
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
        _activeCts?.Cancel();
        _activeCts?.Dispose();
        _activeCts = null;
    }

    private async Task HandleHotplugRefreshAsync()
    {
        if (_isBusy || _isSilentRefreshRunning || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        _isSilentRefreshRunning = true;
        try
        {
            await RefreshHardwareSnapshotAsync(preferCurrentSelection: true, logChanges: false, ct: _lifetimeCts.Token);
            if (!_isBusy && !_lifetimeCts.IsCancellationRequested)
            {
                await LoadNetworkAdaptersAsync(null, null, _lifetimeCts.Token, logWcmAnomaly: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"热插拔自动刷新异常：{ex.Message}");
        }
        finally
        {
            _isSilentRefreshRunning = false;
        }
    }

    private async Task RunExclusiveAsync(
        string busyMessage,
        Func<CancellationToken, Task> action,
        Action<Exception>? onError = null,
        string? cancelLogMessage = null,
        Action? onCancelled = null)
    {
        if (_isBusy)
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _activeCts = cts;
        SetBusy(true, busyMessage);

        try
        {
            await action(cts.Token);
        }
        catch (OperationCanceledException)
        {
            onCancelled?.Invoke();
            if (!string.IsNullOrWhiteSpace(cancelLogMessage))
            {
                AppendLog(cancelLogMessage);
            }
        }
        catch (Exception ex)
        {
            if (onError is not null)
            {
                onError(ex);
            }
            else
            {
                AppendLog($"操作出错：{ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
            }
            if (!_lifetimeCts.IsCancellationRequested)
            {
                SetBusy(false);
            }
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        PortComboBox.IsEnabled = !busy;
        BaudComboBox.IsEnabled = !busy;
        RefreshPortsButton.IsEnabled = !busy;
        QueryStatusButton.IsEnabled = !busy;
        AutoRebootCheckBox.IsEnabled = !busy;
        WaitReconnectCheckBox.IsEnabled = !busy && AutoRebootCheckBox.IsChecked == true;
        DialOnceButton.IsEnabled = !busy;
        DialAutoButton.IsEnabled = !busy;
        HangupButton.IsEnabled = !busy;
        RebootButton.IsEnabled = !busy;
        SendAtButton.IsEnabled = !busy;
        CustomAtTextBox.IsEnabled = !busy;
        NetworkAdapterComboBox.IsEnabled = !busy;
        RefreshAdaptersButton.IsEnabled = !busy;

        if (busy)
        {
            SwitchToEcmButton.IsEnabled = false;
            SwitchToRndisButton.IsEnabled = false;
            SwitchDefaultAdapterButton.IsEnabled = false;
            RestoreRouteButton.IsEnabled = false;
            RunNetworkTestButton.IsEnabled = false;
            RepairWcmButton.IsEnabled = false;
            ProgressText.Text = message ?? "正在处理...";
            ProgressBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ProgressBanner.Visibility = Visibility.Collapsed;
            UpdateModeCardsVisual();
            UpdateNetworkControls();
        }
    }

    private void SetHeaderBadge(string text, string bgHex, string dotHex, string fgHex)
    {
        HeaderModeText.Text = text;
        HeaderModeBadge.Background = BrushFromHex(bgHex);
        HeaderModeDot.Fill = BrushFromHex(dotHex);
        HeaderModeText.Foreground = BrushFromHex(fgHex);
    }

    private void AppendLog(string message)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        LogTextBox.AppendText($"[{stamp}] {message}{Environment.NewLine}");

        if (LogTextBox.Text.Length > MaxLogChars)
        {
            var text = LogTextBox.Text;
            int cutIndex = text.IndexOf('\n', TrimLogChars);
            LogTextBox.Text = cutIndex > 0 ? text[(cutIndex + 1)..] : text[TrimLogChars..];
        }

        LogTextBox.ScrollToEnd();
    }

    private static SolidColorBrush BrushFromHex(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached))
        {
            return cached;
        }

        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        BrushCache[hex] = brush;
        return brush;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _activeCts?.Cancel();
        ProgressText.Text = "正在取消...";
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(LogTextBox.Text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(LogTextBox.Text);
            AppendLog("（日志已复制到剪贴板）");
        }
        catch (Exception ex)
        {
            AppendLog($"复制日志到剪贴板失败：{ex.Message}");
        }
    }

    private void ClearLogButton_Click(object sender, RoutedEventArgs e) => LogTextBox.Clear();

    private static string GetAppVersionLabel()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var clean = infoVer.Split('+')[0].Trim();
            if (!string.IsNullOrEmpty(clean))
            {
                return clean.StartsWith('v') ? clean : $"v{clean}";
            }
        }

        var ver = assembly.GetName().Version;
        return ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";
    }
}
