using System.Buffers;
using System.Buffers.Binary;
using VirtualSerial.Serial;

namespace VirtualSerial.Network;

public static class TelnetConst
{
    public const byte IAC = 255, DONT = 254, DO = 253, WONT = 252, WILL = 251, SB = 250, SE = 240, NOP = 241;
    public const byte OPT_BINARY = 0, OPT_ECHO = 1, OPT_SGA = 3, OPT_COMPORT = 44;
}

/// <summary>RFC 2217 command codes (client to server; server replies add 100).</summary>
public static class Rfc2217
{
    public const byte SIGNATURE = 0, SET_BAUDRATE = 1, SET_DATASIZE = 2, SET_PARITY = 3, SET_STOPSIZE = 4,
        SET_CONTROL = 5, NOTIFY_LINESTATE = 6, NOTIFY_MODEMSTATE = 7, FLOWCONTROL_SUSPEND = 8,
        FLOWCONTROL_RESUME = 9, SET_LINESTATE_MASK = 10, SET_MODEMSTATE_MASK = 11, PURGE_DATA = 12;
    public const byte SERVER_OFFSET = 100;

    // SET-CONTROL values
    public const byte CTL_FLOW_QUERY = 0, CTL_FLOW_NONE = 1, CTL_FLOW_XONXOFF = 2, CTL_FLOW_HARDWARE = 3,
        CTL_BREAK_QUERY = 4, CTL_BREAK_ON = 5, CTL_BREAK_OFF = 6,
        CTL_DTR_QUERY = 7, CTL_DTR_ON = 8, CTL_DTR_OFF = 9,
        CTL_RTS_QUERY = 10, CTL_RTS_ON = 11, CTL_RTS_OFF = 12,
        CTL_FLOW_DSR = 19;

    // Modem state bits
    public const byte MS_CTS = 0x10, MS_DSR = 0x20, MS_RI = 0x40, MS_DCD = 0x80;
    // Line state bits
    public const byte LS_BREAK = 0x10;

    public static byte ParityToWire(SerialParity p) => (byte)((int)p + 1);
    public static SerialParity ParityFromWire(byte b) => b is >= 1 and <= 5 ? (SerialParity)(b - 1) : SerialParity.None;

    public static byte StopToWire(SerialStopBits s) => s switch
    {
        SerialStopBits.One => 1, SerialStopBits.Two => 2, _ => 3,
    };
    public static SerialStopBits StopFromWire(byte b) => b switch
    {
        2 => SerialStopBits.Two, 3 => SerialStopBits.OnePointFive, _ => SerialStopBits.One,
    };

    public static byte LinesToModemState(SerialLines l) => (byte)(
        ((l & SerialLines.Cts) != 0 ? MS_CTS : 0) | ((l & SerialLines.Dsr) != 0 ? MS_DSR : 0) |
        ((l & SerialLines.Ri) != 0 ? MS_RI : 0) | ((l & SerialLines.Dcd) != 0 ? MS_DCD : 0));

    public static SerialLines ModemStateToLines(byte b) =>
        ((b & MS_CTS) != 0 ? SerialLines.Cts : 0) | ((b & MS_DSR) != 0 ? SerialLines.Dsr : 0) |
        ((b & MS_RI) != 0 ? SerialLines.Ri : 0) | ((b & MS_DCD) != 0 ? SerialLines.Dcd : 0);
}

public enum TelnetEventKind { Negotiation, Subnegotiation }

public sealed record TelnetEvent(TelnetEventKind Kind, byte Command, byte Option, byte[] Payload);

/// <summary>Incremental Telnet stream decoder and encoder helpers.</summary>
public sealed class TelnetCodec
{
    private enum State { Data, Iac, Option, Sb, SbData, SbIac }

    private State _state;
    private byte _command;
    private byte _sbOption;
    private readonly List<byte> _sb = new();

    public void Decode(ReadOnlySpan<byte> input, IBufferWriter<byte> data, List<TelnetEvent> events)
    {
        int runStart = -1;
        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            switch (_state)
            {
                case State.Data:
                    if (b == TelnetConst.IAC)
                    {
                        if (runStart >= 0) { data.Write(input[runStart..i]); runStart = -1; }
                        _state = State.Iac;
                    }
                    else if (runStart < 0) runStart = i;
                    break;
                case State.Iac:
                    switch (b)
                    {
                        case TelnetConst.IAC: data.Write([TelnetConst.IAC]); _state = State.Data; break;
                        case TelnetConst.DO or TelnetConst.DONT or TelnetConst.WILL or TelnetConst.WONT:
                            _command = b; _state = State.Option; break;
                        case TelnetConst.SB: _state = State.Sb; break;
                        default: _state = State.Data; break; // NOP, GA, etc.
                    }
                    break;
                case State.Option:
                    events.Add(new TelnetEvent(TelnetEventKind.Negotiation, _command, b, []));
                    _state = State.Data;
                    break;
                case State.Sb:
                    _sbOption = b;
                    _sb.Clear();
                    _state = State.SbData;
                    break;
                case State.SbData:
                    if (b == TelnetConst.IAC) _state = State.SbIac;
                    else if (_sb.Count < 4096) _sb.Add(b);
                    break;
                case State.SbIac:
                    if (b == TelnetConst.SE)
                    {
                        events.Add(new TelnetEvent(TelnetEventKind.Subnegotiation, TelnetConst.SB, _sbOption, _sb.ToArray()));
                        _state = State.Data;
                    }
                    else
                    {
                        if (b == TelnetConst.IAC && _sb.Count < 4096) _sb.Add(b);
                        _state = State.SbData;
                    }
                    break;
            }
        }
        if (runStart >= 0) data.Write(input[runStart..]);
    }

    public static byte[] EscapeData(ReadOnlySpan<byte> data)
    {
        int extra = 0;
        foreach (var b in data) if (b == TelnetConst.IAC) extra++;
        if (extra == 0) return data.ToArray();
        var result = new byte[data.Length + extra];
        int j = 0;
        foreach (var b in data)
        {
            result[j++] = b;
            if (b == TelnetConst.IAC) result[j++] = TelnetConst.IAC;
        }
        return result;
    }

    public static byte[] Negotiation(byte command, byte option) => [TelnetConst.IAC, command, option];

    public static byte[] Subnegotiation(byte option, ReadOnlySpan<byte> payload)
    {
        var list = new List<byte>(payload.Length + 6) { TelnetConst.IAC, TelnetConst.SB, option };
        foreach (var b in payload)
        {
            list.Add(b);
            if (b == TelnetConst.IAC) list.Add(TelnetConst.IAC);
        }
        list.Add(TelnetConst.IAC);
        list.Add(TelnetConst.SE);
        return list.ToArray();
    }

    public static byte[] ComPort(byte code, ReadOnlySpan<byte> value)
    {
        Span<byte> p = stackalloc byte[1 + value.Length];
        p[0] = code;
        value.CopyTo(p[1..]);
        return Subnegotiation(TelnetConst.OPT_COMPORT, p);
    }

    public static byte[] ComPortByte(byte code, byte value) => ComPort(code, [value]);

    public static byte[] ComPortUInt32(byte code, uint value)
    {
        Span<byte> v = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(v, value);
        return ComPort(code, v);
    }
}

/// <summary>
/// Option negotiation policy for one Telnet connection. Accepts BINARY and SGA, and
/// COM-PORT-OPTION when RFC 2217 is enabled; refuses everything else.
/// </summary>
public sealed class TelnetNegotiator
{
    private readonly bool _isServer;
    private readonly bool _comPort;
    private readonly HashSet<(byte, byte)> _sent = new();

    public TelnetNegotiator(bool isServer, bool comPort)
    {
        _isServer = isServer;
        _comPort = comPort;
    }

    public bool ComPortEnabled { get; private set; }

    public byte[] Initial()
    {
        var list = new List<byte>();
        void Send(byte cmd, byte opt) { _sent.Add((cmd, opt)); list.AddRange(TelnetCodec.Negotiation(cmd, opt)); }
        Send(TelnetConst.WILL, TelnetConst.OPT_BINARY);
        Send(TelnetConst.DO, TelnetConst.OPT_BINARY);
        if (_isServer)
        {
            Send(TelnetConst.WILL, TelnetConst.OPT_SGA);
        }
        else
        {
            Send(TelnetConst.DO, TelnetConst.OPT_SGA);
            if (_comPort) Send(TelnetConst.WILL, TelnetConst.OPT_COMPORT);
        }
        return list.ToArray();
    }

    /// <summary>Returns the reply (possibly empty) to a received negotiation.</summary>
    public byte[] Handle(TelnetEvent ev)
    {
        byte opt = ev.Option;
        bool acceptable = opt is TelnetConst.OPT_BINARY or TelnetConst.OPT_SGA ||
                          (opt == TelnetConst.OPT_COMPORT && _comPort);
        switch (ev.Command)
        {
            case TelnetConst.WILL:
                if (opt == TelnetConst.OPT_COMPORT && _comPort && _isServer) ComPortEnabled = true;
                return Reply(acceptable ? TelnetConst.DO : TelnetConst.DONT, opt);
            case TelnetConst.DO:
                if (opt == TelnetConst.OPT_COMPORT && _comPort && !_isServer) ComPortEnabled = true;
                return Reply(acceptable ? TelnetConst.WILL : TelnetConst.WONT, opt);
            case TelnetConst.WONT:
                if (opt == TelnetConst.OPT_COMPORT) ComPortEnabled = false;
                return Reply(TelnetConst.DONT, opt);
            case TelnetConst.DONT:
                if (opt == TelnetConst.OPT_COMPORT) ComPortEnabled = false;
                return Reply(TelnetConst.WONT, opt);
        }
        return [];
    }

    private byte[] Reply(byte cmd, byte opt)
    {
        // Do not answer a request we already made ourselves (avoids negotiation loops).
        if (!_sent.Add((cmd, opt))) return [];
        return TelnetCodec.Negotiation(cmd, opt);
    }
}
