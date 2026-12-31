using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NetModeChange.Services;

public sealed class NativeSerialPort : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    private const uint PURGE_TXABORT = 0x0001;
    private const uint PURGE_RXABORT = 0x0002;
    private const uint PURGE_TXCLEAR = 0x0004;
    private const uint PURGE_RXCLEAR = 0x0008;

    private const uint SETRTS = 3;
    private const uint SETDTR = 5;

    private const uint ERROR_ACCESS_DENIED = 5;
    private const uint ERROR_FILE_NOT_FOUND = 2;

    private SafeFileHandle? _handle;
    private bool _disposed;

    public string PortName { get; }
    public int BaudRate { get; }

    public NativeSerialPort(string portName, int baudRate = 115200)
    {
        if (string.IsNullOrWhiteSpace(portName))
        {
            throw new ArgumentException("串口名称不能为空。", nameof(portName));
        }

        PortName = portName.Trim().ToUpperInvariant();
        BaudRate = baudRate;
    }

    public void Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle is { IsInvalid: false, IsClosed: false })
        {
            return;
        }

        var devicePath = PortName.StartsWith(@"\\.\", StringComparison.Ordinal)
            ? PortName
            : $@"\\.\{PortName}";

        var handle = CreateFileW(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            0,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            handle.Dispose();
            var hint = err switch
            {
                (int)ERROR_ACCESS_DENIED => $"串口 {PortName} 被其他程序占用，请先关闭串口助手后重试。",
                (int)ERROR_FILE_NOT_FOUND => $"找不到串口 {PortName}，设备可能已断开或正在重启。",
                _ => $"无法打开串口 {PortName} (Win32 错误 {err}: {new Win32Exception(err).Message})。",
            };
            throw new IOException(hint, new Win32Exception(err));
        }

        try
        {
            var dcb = new DCB { DCBlength = (uint)Marshal.SizeOf<DCB>() };
            if (!GetCommState(handle, ref dcb))
            {
                throw CreateIoError($"读取串口 {PortName} 参数失败");
            }

            dcb.BaudRate = (uint)BaudRate;
            dcb.ByteSize = 8;
            dcb.Parity = 0;   // NOPARITY
            dcb.StopBits = 0; // ONESTOPBIT
            // fBinary = 1 (bit 0), fDtrControl = DTR_CONTROL_ENABLE (1 << 4), fRtsControl = RTS_CONTROL_ENABLE (1 << 12)
            // Keep flow control bits cleared.
            dcb.Flags = 0x00000001u | (1u << 4) | (1u << 12);

            if (!SetCommState(handle, ref dcb))
            {
                throw CreateIoError($"设置串口 {PortName} 参数失败");
            }

            var timeouts = new COMMTIMEOUTS
            {
                ReadIntervalTimeout = 40,
                ReadTotalTimeoutMultiplier = 0,
                ReadTotalTimeoutConstant = 100,
                WriteTotalTimeoutMultiplier = 0,
                WriteTotalTimeoutConstant = 1500,
            };

            if (!SetCommTimeouts(handle, ref timeouts))
            {
                throw CreateIoError($"设置串口 {PortName} 超时失败");
            }

            EscapeCommFunction(handle, SETDTR);
            EscapeCommFunction(handle, SETRTS);
            PurgeComm(handle, PURGE_RXABORT | PURGE_TXABORT | PURGE_RXCLEAR | PURGE_TXCLEAR);

            _handle = handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void DiscardBuffers()
    {
        if (_handle is { IsInvalid: false, IsClosed: false })
        {
            PurgeComm(_handle, PURGE_RXCLEAR | PURGE_TXCLEAR);
        }
    }

    public void DiscardRxBuffer()
    {
        if (_handle is { IsInvalid: false, IsClosed: false })
        {
            PurgeComm(_handle, PURGE_RXCLEAR);
        }
    }

    public void WriteAscii(string text)
    {
        EnsureOpen();
        var bytes = Encoding.ASCII.GetBytes(text);
        if (!WriteFile(_handle!, bytes, (uint)bytes.Length, out uint written, IntPtr.Zero))
        {
            throw CreateIoError($"向串口 {PortName} 写入失败");
        }

        if (written != bytes.Length)
        {
            throw new IOException($"向串口 {PortName} 写入不完整 ({written}/{bytes.Length})。");
        }
    }

    public string ReadUntilTerminal(TimeSpan timeout, CancellationToken ct)
    {
        EnsureOpen();
        var sb = new StringBuilder(512);
        var buffer = new byte[1024];
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        int scanStart = 0;

        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (!ReadFile(_handle!, buffer, (uint)buffer.Length, out uint bytesRead, IntPtr.Zero))
            {
                throw CreateIoError($"从串口 {PortName} 读取失败");
            }

            if (bytesRead > 0)
            {
                sb.Append(Encoding.ASCII.GetString(buffer, 0, (int)bytesRead));
                var tail = sb.ToString(scanStart, sb.Length - scanStart);
                if (AtResponseParser.HasTerminalLine(tail.AsSpan()))
                {
                    return sb.ToString();
                }

                // Advance scan offset to just after the last completed CR/LF to avoid O(N^2) rescanning
                int lastNewline = tail.LastIndexOfAny(['\r', '\n']);
                if (lastNewline >= 0)
                {
                    scanStart += lastNewline + 1;
                }
            }
        }

        return sb.ToString();
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle is null || _handle.IsInvalid || _handle.IsClosed)
        {
            throw new InvalidOperationException($"串口 {PortName} 尚未打开。");
        }
    }

    private static IOException CreateIoError(string prefix)
    {
        int err = Marshal.GetLastWin32Error();
        return new IOException($"{prefix} (Win32 错误 {err}: {new Win32Exception(err).Message})。", new Win32Exception(err));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle is not null)
        {
            if (!_handle.IsInvalid && !_handle.IsClosed)
            {
                PurgeComm(_handle, PURGE_RXABORT | PURGE_TXABORT | PURGE_RXCLEAR | PURGE_TXCLEAR);
            }
            _handle.Dispose();
            _handle = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DCB
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle hFile, ref DCB lpDCB);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle hFile, ref COMMTIMEOUTS lpCommTimeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool EscapeCommFunction(SafeFileHandle hFile, uint dwFunc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile,
        [Out] byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped);
}
