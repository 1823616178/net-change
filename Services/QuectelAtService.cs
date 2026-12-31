using System.Collections.Concurrent;
using System.IO;
using NetModeChange.Models;

namespace NetModeChange.Services;

public sealed class QuectelAtService
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<int>> _supportedModesCache = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string>? LogEmitted;

    private void Emit(string message) => LogEmitted?.Invoke(message);

    public Task<ModemInfo> QueryModemInfoAsync(
        string portName,
        int baudRate,
        CancellationToken ct,
        bool forceRefreshSupportedModes = false)
    {
        return Task.Run(() =>
        {
            using var port = new NativeSerialPort(portName, baudRate);
            port.Open();
            WaitCancellable(80, ct);
            port.DiscardBuffers();

            var atRes = ExecuteOnOpenPort(port, "AT", TimeSpan.FromMilliseconds(1200), ct);
            if (!atRes.IsOk)
            {
                throw new IOException($"串口 {portName} 未响应 AT 指令（请确认选择的是 AT 端口，而不是 DIAG 端口）。");
            }

            var atiRes = ExecuteOnOpenPort(port, "ATI", TimeSpan.FromMilliseconds(1500), ct);
            var (manufacturer, model, revision) = AtResponseParser.ParseAti(atiRes.Lines);

            var qgmrRes = ExecuteOnOpenPort(port, "AT+QGMR", TimeSpan.FromMilliseconds(1500), ct);
            if (qgmrRes.IsOk)
            {
                var parsedRev = AtResponseParser.ParseRevision(qgmrRes.Lines);
                if (!string.IsNullOrWhiteSpace(parsedRev))
                {
                    revision = parsedRev;
                }
            }

            var usbNetRes = ExecuteOnOpenPort(port, "AT+QCFG=\"usbnet\"", TimeSpan.FromMilliseconds(1500), ct);
            int? rawUsbNet = AtResponseParser.ParseUsbNetValue(usbNetRes.Lines);
            var currentMode = rawUsbNet.HasValue ? UsbNetModeExtensions.FromInt(rawUsbNet.Value) : UsbNetMode.Unknown;

            var cacheKey = $"{portName}|{revision}";
            IReadOnlyList<int> supportedModes;
            if (!forceRefreshSupportedModes
                && !string.IsNullOrWhiteSpace(revision)
                && _supportedModesCache.TryGetValue(cacheKey, out var cached))
            {
                supportedModes = cached;
            }
            else
            {
                var qcfgTestRes = ExecuteOnOpenPort(port, "AT+QCFG=?", TimeSpan.FromMilliseconds(2600), ct, quietBody: true);
                supportedModes = AtResponseParser.ParseSupportedUsbNetModes(qcfgTestRes.Lines);
                if (supportedModes.Count > 0 && !string.IsNullOrWhiteSpace(revision))
                {
                    _supportedModesCache[cacheKey] = supportedModes;
                }
            }

            var netDevRes = ExecuteOnOpenPort(port, "AT+QNETDEVCTL?", TimeSpan.FromMilliseconds(1500), ct);
            var netDevStatus = AtResponseParser.ParseNetDevCtl(netDevRes.Lines);

            var cpinRes = ExecuteOnOpenPort(port, "AT+CPIN?", TimeSpan.FromMilliseconds(1500), ct);
            var simStatus = AtResponseParser.ParseSimStatus(cpinRes);

            return new ModemInfo(
                portName,
                string.IsNullOrWhiteSpace(manufacturer) ? "Quectel" : manufacturer,
                string.IsNullOrWhiteSpace(model) ? "未知型号" : model,
                string.IsNullOrWhiteSpace(revision) ? "未知版本" : revision,
                currentMode,
                supportedModes,
                netDevStatus,
                simStatus,
                rawUsbNet);
        }, ct);
    }

    public async Task<(ModemInfo? Info, string ActivePortName, bool Rebooted)> SwitchUsbNetModeAsync(
        string portName,
        int baudRate,
        UsbNetMode targetMode,
        bool rebootAfter,
        bool waitForReconnect,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        int modeVal = (int)targetMode;
        if (modeVal < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(targetMode), "目标网卡模式无效。");
        }

        progress?.Report($"正在向 {portName} 写入 usbnet={modeVal} ({targetMode.GetShortName()})...");

        await Task.Run(() =>
        {
            using var port = new NativeSerialPort(portName, baudRate);
            port.Open();
            WaitCancellable(80, ct);
            port.DiscardBuffers();

            var atRes = ExecuteOnOpenPort(port, "AT", TimeSpan.FromMilliseconds(1200), ct);
            if (!atRes.IsOk)
            {
                throw new IOException($"串口 {portName} 未响应 AT 指令（请确认选择的是 AT 端口，而不是 DIAG 端口）。");
            }

            var setCmd = $"AT+QCFG=\"usbnet\",{modeVal}";
            var setRes = ExecuteOnOpenPort(port, setCmd, TimeSpan.FromMilliseconds(2000), ct);
            if (!setRes.IsOk)
            {
                throw new IOException($"设置 {setCmd} 失败：{setRes.ErrorMessage ?? "模块未返回 OK"}");
            }

            // Brief settle for NVRAM persistence before pre-reboot query / reboot
            WaitCancellable(150, ct);

            // Note: Some Quectel firmwares (e.g. EC200A / ASR platform) persist the new usbnet value
            // to NVRAM on OK, while AT+QCFG="usbnet" continues reporting the currently active runtime
            // mode until after reboot. Treat pre-reboot readback as informational only, and perform
            // authoritative verification after reboot.
            var verifyRes = ExecuteOnOpenPort(port, "AT+QCFG=\"usbnet\"", TimeSpan.FromMilliseconds(1500), ct);
            int? preRebootVal = AtResponseParser.ParseUsbNetValue(verifyRes.Lines);
            if (preRebootVal == modeVal)
            {
                Emit($"重启前回读已更新：usbnet={preRebootVal}");
            }
            else if (preRebootVal.HasValue)
            {
                Emit($"提示：重启前回读仍为当前运行模式 usbnet={preRebootVal}（移远 EC200A 等固件需重启后才会更新查询值，属正常现象）。");
            }
            else
            {
                Emit("提示：重启前回读未返回数值，将在重启后核验。");
            }

            if (rebootAfter)
            {
                progress?.Report("配置已写入，正在发送 AT+CFUN=1,1 重启模块...");
                SendRebootCommand(port, ct);
            }
        }, ct).ConfigureAwait(false);

        if (!rebootAfter)
        {
            Emit("提示：已写入目标模式，但未重启模块；请稍后手动重启或重新插拔 USB 使其生效。");
            var info = await QueryModemInfoAsync(portName, baudRate, ct).ConfigureAwait(false);
            return (info, portName, false);
        }

        if (!waitForReconnect)
        {
            Emit("已发送重启指令，未启用自动等待重连。请等待数秒后点击“读取状态”。");
            return (null, portName, true);
        }

        var reconnectedPort = await WaitForModemReconnectAsync(portName, baudRate, TimeSpan.FromSeconds(40), progress, ct).ConfigureAwait(false);
        progress?.Report($"模块已在 {reconnectedPort} 重新上线，正在核验新模式...");
        await Task.Delay(1200, ct).ConfigureAwait(false);
        var updatedInfo = await QueryModemInfoAsync(reconnectedPort, baudRate, ct, forceRefreshSupportedModes: true).ConfigureAwait(false);
        return (updatedInfo, reconnectedPort, true);
    }

    public async Task<(ModemInfo? Info, string ActivePortName)> RebootModemAsync(
        string portName,
        int baudRate,
        bool waitForReconnect,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        progress?.Report($"正在向 {portName} 发送 AT+CFUN=1,1...");
        await Task.Run(() =>
        {
            using var port = new NativeSerialPort(portName, baudRate);
            port.Open();
            WaitCancellable(80, ct);
            port.DiscardBuffers();
            SendRebootCommand(port, ct);
        }, ct).ConfigureAwait(false);

        if (!waitForReconnect)
        {
            return (null, portName);
        }

        var reconnectedPort = await WaitForModemReconnectAsync(portName, baudRate, TimeSpan.FromSeconds(40), progress, ct).ConfigureAwait(false);
        await Task.Delay(1200, ct).ConfigureAwait(false);
        var info = await QueryModemInfoAsync(reconnectedPort, baudRate, ct).ConfigureAwait(false);
        return (info, reconnectedPort);
    }

    public Task<AtCommandResult> SetDataCallAsync(string portName, int baudRate, int operation, int cid, CancellationToken ct)
    {
        string cmd = operation == 0
            ? $"AT+QNETDEVCTL=0,{cid}"
            : $"AT+QNETDEVCTL={operation},{cid},1";
        return SendRawCommandAsync(portName, baudRate, cmd, TimeSpan.FromMilliseconds(3000), ct);
    }

    public Task<AtCommandResult> SendRawCommandAsync(
        string portName,
        int baudRate,
        string command,
        TimeSpan? timeout,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var trimmed = command.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new ArgumentException("AT 指令不能为空。", nameof(command));
            }

            using var port = new NativeSerialPort(portName, baudRate);
            port.Open();
            WaitCancellable(60, ct);
            port.DiscardBuffers();
            return ExecuteOnOpenPort(port, trimmed, timeout ?? TimeSpan.FromMilliseconds(2000), ct);
        }, ct);
    }

    private async Task<string> WaitForModemReconnectAsync(
        string previousPort,
        int baudRate,
        TimeSpan maxWait,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var startTick = Environment.TickCount64;
        var deadline = startTick + (long)maxWait.TotalMilliseconds;

        // Phase 1: Wait briefly for the port to actually drop (up to 10s)
        Emit("等待模块 USB 断开并重新枚举...");
        var dropDeadline = startTick + 10_000;
        bool sawDisconnect = false;
        while (Environment.TickCount64 < dropDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var ports = await Task.Run(UsbDeviceDiscovery.GetSerialPorts, ct).ConfigureAwait(false);
            if (!ports.Any(p => p.PortName.Equals(previousPort, StringComparison.OrdinalIgnoreCase)))
            {
                sawDisconnect = true;
                Emit($"检测到 {previousPort} 已断开，等待重新上线...");
                break;
            }
            var elapsed = (int)((Environment.TickCount64 - startTick) / 1000);
            progress?.Report($"正在等待模块重启断开... ({elapsed}s)");
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        if (!sawDisconnect)
        {
            // Give firmware a short settle period if USB reset happened faster than our poll interval
            await Task.Delay(1500, ct).ConfigureAwait(false);
        }

        // Phase 2: Wait for Quectel AT port (preferring previous port if multiple devices exist) to reply OK to AT
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var elapsed = (int)((Environment.TickCount64 - startTick) / 1000);
            progress?.Report($"等待模块 AT 串口重新上线... ({elapsed}s / {(int)maxWait.TotalSeconds}s)");

            var ports = await Task.Run(UsbDeviceDiscovery.GetSerialPorts, ct).ConfigureAwait(false);
            var candidate = ports.FirstOrDefault(p => p.IsQuectelAtPort && p.PortName.Equals(previousPort, StringComparison.OrdinalIgnoreCase))
                            ?? ports.FirstOrDefault(p => p.IsQuectelAtPort)
                            ?? ports.FirstOrDefault(p => p.PortName.Equals(previousPort, StringComparison.OrdinalIgnoreCase));

            if (candidate is not null)
            {
                bool responsive = await Task.Run(() => TryProbeAt(candidate.PortName, baudRate, ct), ct).ConfigureAwait(false);
                if (responsive)
                {
                    Emit($"模块已重新上线：{candidate.DisplayText}（耗时 {elapsed}s）");
                    return candidate.PortName;
                }
            }

            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"等待模块重新上线超时（>{(int)maxWait.TotalSeconds} 秒），请检查 USB 连接后点击“刷新端口”。");
    }

    private static bool TryProbeAt(string portName, int baudRate, CancellationToken ct)
    {
        try
        {
            using var port = new NativeSerialPort(portName, baudRate);
            port.Open();
            WaitCancellable(100, ct);
            port.DiscardBuffers();
            port.WriteAscii("AT\r\n");
            var raw = port.ReadUntilTerminal(TimeSpan.FromMilliseconds(700), ct);
            return AtResponseParser.ParseCommandResult("AT", raw).IsOk;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static void WaitCancellable(int milliseconds, CancellationToken ct)
    {
        if (ct.WaitHandle.WaitOne(milliseconds))
        {
            ct.ThrowIfCancellationRequested();
        }
    }

    private void SendRebootCommand(NativeSerialPort port, CancellationToken ct)
    {
        AtCommandResult res;
        try
        {
            res = ExecuteOnOpenPort(port, "AT+CFUN=1,1", TimeSpan.FromMilliseconds(1500), ct, quietTimeout: true);
        }
        catch (IOException)
        {
            // Some firmwares drop the USB device immediately before flushing OK
            Emit("<< (模块已立即断开进入重启)");
            return;
        }

        if (res.IsError)
        {
            throw new IOException($"发送重启指令 AT+CFUN=1,1 失败：{res.ErrorMessage}");
        }

        if (!res.IsOk)
        {
            Emit("<< (模块未返回 OK，已进入重启流程)");
        }
    }

    private AtCommandResult ExecuteOnOpenPort(
        NativeSerialPort port,
        string command,
        TimeSpan timeout,
        CancellationToken ct,
        bool quietBody = false,
        bool quietTimeout = false)
    {
        port.DiscardRxBuffer();
        Emit($">> {command}");
        port.WriteAscii(command + "\r\n");
        var raw = port.ReadUntilTerminal(timeout, ct);
        var result = AtResponseParser.ParseCommandResult(command, raw);

        if (quietBody)
        {
            var usbNetLines = result.Lines.Where(l => l.Contains("usbnet", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var line in usbNetLines)
            {
                Emit($"<< {line}");
            }
            Emit(result.IsOk ? "<< OK (其余 QCFG 项已省略)" : $"<< {result.ErrorMessage ?? "(超时无响应)"}");
        }
        else
        {
            foreach (var line in result.Lines)
            {
                Emit($"<< {line}");
            }
            if (result.IsOk)
            {
                Emit("<< OK");
            }
            else if (result.IsError)
            {
                Emit($"<< {result.ErrorMessage}");
            }
            else if (!quietTimeout)
            {
                Emit("<< (超时/未收到结束符)");
            }
        }

        return result;
    }
}
