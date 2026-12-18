using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VirtualSerial.Native;

internal static unsafe class Win32
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;

    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INVALID_HANDLE = 6;
    public const int ERROR_GEN_FAILURE = 31;
    public const int ERROR_HANDLE_EOF = 38;
    public const int ERROR_BROKEN_PIPE = 109;
    public const int ERROR_SEM_TIMEOUT = 121;
    public const int ERROR_OPERATION_ABORTED = 995;
    public const int ERROR_IO_PENDING = 997;
    public const int ERROR_DEVICE_NOT_CONNECTED = 1167;
    public const int ERROR_NOT_FOUND = 1168;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle h, byte* buffer, int count, IntPtr read, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle h, byte* buffer, int count, IntPtr written, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte* inBuf, int inSize,
        byte* outBuf, int outSize, IntPtr returned, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIoEx(SafeFileHandle h, NativeOverlapped* ov);

    // ---- Comm API ----

    [StructLayout(LayoutKind.Sequential)]
    public struct DCB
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
        public byte XonChar;
        public byte XoffChar;
        public byte ErrorChar;
        public byte EofChar;
        public byte EvtChar;
        public ushort wReserved1;
    }

    public const uint DCB_fBinary = 1 << 0;
    public const uint DCB_fParity = 1 << 1;
    public const uint DCB_fOutxCtsFlow = 1 << 2;
    public const uint DCB_fOutxDsrFlow = 1 << 3;
    public const int DCB_fDtrControlShift = 4;
    public const uint DCB_fTXContinueOnXoff = 1 << 7;
    public const uint DCB_fOutX = 1 << 8;
    public const uint DCB_fInX = 1 << 9;
    public const int DCB_fRtsControlShift = 12;
    public const uint DTR_CONTROL_DISABLE = 0, DTR_CONTROL_ENABLE = 1, DTR_CONTROL_HANDSHAKE = 2;
    public const uint RTS_CONTROL_DISABLE = 0, RTS_CONTROL_ENABLE = 1, RTS_CONTROL_HANDSHAKE = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct COMMTIMEOUTS
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct COMSTAT
    {
        public uint Flags;
        public uint cbInQue;
        public uint cbOutQue;
    }

    public const uint EV_RXCHAR = 0x0001, EV_CTS = 0x0008, EV_DSR = 0x0010, EV_RLSD = 0x0020,
        EV_BREAK = 0x0040, EV_ERR = 0x0080, EV_RING = 0x0100;
    public const uint MS_CTS_ON = 0x10, MS_DSR_ON = 0x20, MS_RING_ON = 0x40, MS_RLSD_ON = 0x80;
    public const uint SETRTS = 3, CLRRTS = 4, SETDTR = 5, CLRDTR = 6, SETBREAK = 8, CLRBREAK = 9;
    public const uint PURGE_TXABORT = 1, PURGE_RXABORT = 2, PURGE_TXCLEAR = 4, PURGE_RXCLEAR = 8;
    public const uint CE_BREAK = 0x10, CE_FRAME = 0x08, CE_OVERRUN = 0x02, CE_RXPARITY = 0x04, CE_RXOVER = 0x01;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetCommState(SafeFileHandle h, ref DCB dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetCommState(SafeFileHandle h, ref DCB dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetCommTimeouts(SafeFileHandle h, ref COMMTIMEOUTS t);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetCommMask(SafeFileHandle h, uint mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WaitCommEvent(SafeFileHandle h, uint* mask, NativeOverlapped* ov);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetCommModemStatus(SafeFileHandle h, out uint status);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool EscapeCommFunction(SafeFileHandle h, uint func);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ClearCommError(SafeFileHandle h, out uint errors, out COMSTAT stat);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool PurgeComm(SafeFileHandle h, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetupComm(SafeFileHandle h, uint inQueue, uint outQueue);

    public static Win32Exception LastError(string what)
    {
        int err = Marshal.GetLastPInvokeError();
        return new Win32Exception(err, $"{what} failed: {new Win32Exception(err).Message}");
    }
}
