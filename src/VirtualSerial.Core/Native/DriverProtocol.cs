using System.Buffers.Binary;
using VirtualSerial.Serial;

namespace VirtualSerial.Native;

/// <summary>C# mirror of driver/inc/vsp_public.h.</summary>
internal static class DriverProtocol
{
    public static readonly Guid ControlInterface = new("9c3e6e0b-8d1c-4e7f-9c59-2b0e5f3d7a11");
    public static readonly Guid PortsClass = new("4d36e978-e325-11ce-bfc1-08002be10318");
    public const string ControlRefString = "VspControl";
    public const string HardwareId = @"VirtualSerial\VSPort";
    public const string PortNameValue = "VspPortName";
    public const int ProtocolVersion = 1;

    private static uint Ctl(uint fn) => (0x1bu << 16) | (fn << 2);
    public static readonly uint IOCTL_VSP_GET_STATE = Ctl(0x800);
    public static readonly uint IOCTL_VSP_WAIT_STATE = Ctl(0x801);
    public static readonly uint IOCTL_VSP_SET_MODEM = Ctl(0x802);
    public static readonly uint IOCTL_VSP_SIGNAL_ERRORS = Ctl(0x803);
    public static readonly uint IOCTL_VSP_GET_INFO = Ctl(0x804);
    public static readonly uint IOCTL_VSP_PURGE = Ctl(0x805);

    public const uint FLAG_APP_OPEN = 0x01, FLAG_DTR = 0x02, FLAG_RTS = 0x04, FLAG_BREAK = 0x08,
        FLAG_TX_HELD = 0x10, FLAG_RX_HOLD = 0x20;
    public const uint MSR_CTS = 0x10, MSR_DSR = 0x20, MSR_RI = 0x40, MSR_DCD = 0x80;
    public const uint ERROR_BREAK = 0x01, ERROR_FRAMING = 0x02, ERROR_OVERRUN = 0x04, ERROR_PARITY = 0x10;
    public const uint PURGE_TX = 1, PURGE_RX = 2;

    // SERIAL_HANDFLOW bits used to report the app's flow control choice
    public const uint SERIAL_DTR_MASK = 0x03, SERIAL_DTR_HANDSHAKE = 0x02, SERIAL_CTS_HANDSHAKE = 0x08,
        SERIAL_DSR_HANDSHAKE = 0x10, SERIAL_AUTO_TRANSMIT = 0x01, SERIAL_AUTO_RECEIVE = 0x02,
        SERIAL_RTS_MASK = 0xC0, SERIAL_RTS_HANDSHAKE = 0x80;

    public const int StateSize = 80;
    public const int InfoSize = 68;

    public readonly record struct PortState(
        uint ChangeCounter, uint Flags, uint BaudRate, byte WordLength, byte Parity, byte StopBits,
        uint ControlHandShake, uint FlowReplace, uint ModemStatus, uint TxQueued, uint RxQueued,
        uint PurgeCounter, uint OpenCounter, ulong TxTotal, ulong RxTotal)
    {
        public bool AppOpen => (Flags & FLAG_APP_OPEN) != 0;

        public SerialLines Lines =>
            ((Flags & FLAG_DTR) != 0 ? SerialLines.Dtr : 0) |
            ((Flags & FLAG_RTS) != 0 ? SerialLines.Rts : 0) |
            ((Flags & FLAG_BREAK) != 0 ? SerialLines.Break : 0);

        public SerialSettings Settings => new()
        {
            BaudRate = (int)Math.Max(1u, BaudRate),
            DataBits = WordLength is >= 5 and <= 8 ? WordLength : 8,
            Parity = (SerialParity)Math.Min((byte)4, Parity),
            StopBits = (SerialStopBits)Math.Min((byte)2, StopBits),
            FlowControl =
                (ControlHandShake & SERIAL_CTS_HANDSHAKE) != 0 || (FlowReplace & SERIAL_RTS_MASK) == SERIAL_RTS_HANDSHAKE ? FlowControl.RtsCts :
                (ControlHandShake & SERIAL_DSR_HANDSHAKE) != 0 || (ControlHandShake & SERIAL_DTR_MASK) == SERIAL_DTR_HANDSHAKE ? FlowControl.DtrDsr :
                (FlowReplace & (SERIAL_AUTO_TRANSMIT | SERIAL_AUTO_RECEIVE)) != 0 ? FlowControl.XonXoff :
                FlowControl.None,
        };
    }

    public static PortState ParseState(ReadOnlySpan<byte> b)
    {
        if (b.Length < StateSize) throw new InvalidDataException("Short VSP_PORT_STATE");
        return new PortState(
            ChangeCounter: U(b, 4), Flags: U(b, 8), BaudRate: U(b, 12),
            WordLength: b[16], Parity: b[17], StopBits: b[18],
            ControlHandShake: U(b, 20), FlowReplace: U(b, 24),
            ModemStatus: U(b, 44), TxQueued: U(b, 48), RxQueued: U(b, 52),
            PurgeCounter: U(b, 56), OpenCounter: U(b, 60),
            TxTotal: BinaryPrimitives.ReadUInt64LittleEndian(b[64..]),
            RxTotal: BinaryPrimitives.ReadUInt64LittleEndian(b[72..]));
    }

    private static uint U(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);

    public static uint LinesToMsr(SerialLines lines) =>
        ((lines & SerialLines.Cts) != 0 ? MSR_CTS : 0) |
        ((lines & SerialLines.Dsr) != 0 ? MSR_DSR : 0) |
        ((lines & SerialLines.Ri) != 0 ? MSR_RI : 0) |
        ((lines & SerialLines.Dcd) != 0 ? MSR_DCD : 0);
}
