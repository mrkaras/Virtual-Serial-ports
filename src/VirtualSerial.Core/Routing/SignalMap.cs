using VirtualSerial.Serial;

namespace VirtualSerial.Routing;

public enum SignalMode
{
    /// <summary>
    /// Pick the wiring from what each side can control: DTE-to-DTE becomes a null modem
    /// (virtual pair), DTE-to-port becomes straight through (virtual port in front of a
    /// real port), port-to-port is crossed so two external devices see each other.
    /// </summary>
    Auto,
    /// <summary>DTR drives DSR+DCD, RTS drives CTS.</summary>
    NullModem,
    /// <summary>Each line drives the line of the same name.</summary>
    Straight,
    /// <summary>Lines are not forwarded.</summary>
    None,
}

public static class SignalMap
{
    /// <summary>
    /// Maps the lines observed on a source endpoint onto the lines a target endpoint
    /// controls. Break is not handled here.
    /// </summary>
    public static SerialLines Apply(SignalMode mode, SerialLines source, SerialLines targetControls)
    {
        var r = SerialLines.None;
        bool Has(SerialLines l) => (source & l) != 0;
        bool Can(SerialLines l) => (targetControls & l) != 0;

        switch (mode)
        {
            case SignalMode.None:
                return SerialLines.None;
            case SignalMode.Straight:
                return source & targetControls & ~SerialLines.Break;
            case SignalMode.NullModem:
                if (Has(SerialLines.Dtr)) r |= SerialLines.Dsr | SerialLines.Dcd;
                if (Has(SerialLines.Rts)) r |= SerialLines.Cts;
                if (Has(SerialLines.Dsr)) r |= SerialLines.Dtr;
                if (Has(SerialLines.Cts)) r |= SerialLines.Rts;
                return r & targetControls;
            default:
                // Auto
                if (Has(SerialLines.Dtr)) r |= Can(SerialLines.Dsr) ? SerialLines.Dsr | SerialLines.Dcd : SerialLines.Dtr;
                if (Has(SerialLines.Rts)) r |= Can(SerialLines.Cts) ? SerialLines.Cts : SerialLines.Rts;
                if (Has(SerialLines.Cts)) r |= Can(SerialLines.Cts) ? SerialLines.Cts : SerialLines.Rts;
                if (Has(SerialLines.Dsr)) r |= Can(SerialLines.Dsr) ? SerialLines.Dsr : SerialLines.Dtr;
                if (Has(SerialLines.Dcd) && Can(SerialLines.Dcd)) r |= SerialLines.Dcd;
                if (Has(SerialLines.Ri) && Can(SerialLines.Ri)) r |= SerialLines.Ri;
                return r & targetControls;
        }
    }
}
