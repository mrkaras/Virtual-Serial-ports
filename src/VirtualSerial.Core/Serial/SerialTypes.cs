namespace VirtualSerial.Serial;

/// <summary>RS-232 control lines plus a break condition.</summary>
[Flags]
public enum SerialLines
{
    None = 0,
    Dtr = 1,
    Rts = 2,
    Cts = 4,
    Dsr = 8,
    Ri = 16,
    Dcd = 32,
    Break = 64,

    /// <summary>Lines a DTE drives.</summary>
    DteOutputs = Dtr | Rts,
    /// <summary>Lines a DTE reads.</summary>
    DteInputs = Cts | Dsr | Ri | Dcd,
    All = Dtr | Rts | Cts | Dsr | Ri | Dcd | Break,
}

public enum SerialParity : byte { None = 0, Odd = 1, Even = 2, Mark = 3, Space = 4 }

public enum SerialStopBits : byte { One = 0, OnePointFive = 1, Two = 2 }

public enum FlowControl { None, RtsCts, DtrDsr, XonXoff }

/// <summary>Communication parameters of a port.</summary>
public sealed record SerialSettings
{
    public int BaudRate { get; init; } = 9600;
    public int DataBits { get; init; } = 8;
    public SerialParity Parity { get; init; } = SerialParity.None;
    public SerialStopBits StopBits { get; init; } = SerialStopBits.One;
    public FlowControl FlowControl { get; init; } = FlowControl.None;

    public static SerialSettings Default { get; } = new();

    /// <summary>Bits on the wire per character (start + data + parity + stop).</summary>
    public double BitsPerCharacter =>
        1 + DataBits + (Parity == SerialParity.None ? 0 : 1) +
        StopBits switch { SerialStopBits.One => 1, SerialStopBits.OnePointFive => 1.5, _ => 2 };

    public override string ToString()
    {
        char p = Parity switch
        {
            SerialParity.None => 'N', SerialParity.Odd => 'O', SerialParity.Even => 'E',
            SerialParity.Mark => 'M', _ => 'S',
        };
        string s = StopBits switch { SerialStopBits.One => "1", SerialStopBits.OnePointFive => "1.5", _ => "2" };
        string f = FlowControl == FlowControl.None ? "" : $" {FlowControl}";
        return $"{BaudRate} {DataBits}{p}{s}{f}";
    }

    /// <summary>Parses "9600", "9600 8N1", "115200,8,N,1".</summary>
    public static SerialSettings Parse(string text)
    {
        var parts = text.Split([' ', ',', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return Default;
        var result = new SerialSettings { BaudRate = int.Parse(parts[0]) };
        if (parts.Length == 2 && parts[1].Length >= 3)
        {
            var f = parts[1].ToUpperInvariant();
            result = result with
            {
                DataBits = f[0] - '0',
                Parity = ParseParity(f[1]),
                StopBits = ParseStop(f[2..]),
            };
        }
        else if (parts.Length >= 4)
        {
            result = result with
            {
                DataBits = int.Parse(parts[1]),
                Parity = ParseParity(char.ToUpperInvariant(parts[2][0])),
                StopBits = ParseStop(parts[3]),
            };
        }
        return result;
    }

    private static SerialParity ParseParity(char c) => c switch
    {
        'N' => SerialParity.None, 'O' => SerialParity.Odd, 'E' => SerialParity.Even,
        'M' => SerialParity.Mark, 'S' => SerialParity.Space,
        _ => throw new FormatException($"Unknown parity '{c}'"),
    };

    private static SerialStopBits ParseStop(string s) => s switch
    {
        "1" => SerialStopBits.One, "1.5" or "15" => SerialStopBits.OnePointFive, "2" => SerialStopBits.Two,
        _ => throw new FormatException($"Unknown stop bits '{s}'"),
    };
}

public static class SerialLinesExtensions
{
    public static string Describe(this SerialLines lines)
    {
        if (lines == SerialLines.None) return "-";
        var parts = new List<string>();
        foreach (var l in new[] { SerialLines.Dtr, SerialLines.Rts, SerialLines.Cts, SerialLines.Dsr, SerialLines.Ri, SerialLines.Dcd, SerialLines.Break })
            if ((lines & l) != 0) parts.Add(l.ToString().ToUpperInvariant());
        return string.Join(" ", parts);
    }
}
