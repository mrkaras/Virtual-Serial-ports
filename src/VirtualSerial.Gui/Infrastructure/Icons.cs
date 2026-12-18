namespace VirtualSerial.Gui.Infrastructure;

/// <summary>Glyphs of the "Segoe Fluent Icons" / "Segoe MDL2 Assets" fonts used across the app.</summary>
internal static class Icons
{
    public const string Add = "\uE710";
    public const string Edit = "\uE70F";
    public const string Delete = "\uE74D";
    public const string Play = "\uE768";
    public const string Pause = "\uE769";
    public const string Stop = "\uE71A";
    public const string Monitor = "\uE7B3";
    public const string Refresh = "\uE72C";
    public const string Cleanup = "\uEA99";
    public const string Warning = "\uE7BA";
    public const string Info = "\uE946";
    public const string Port = "\uE88E";

    /// <summary>One glyph per device type id.</summary>
    public static string ForDeviceType(string? typeId) => (typeId ?? "").ToLowerInvariant() switch
    {
        "connector" => "\uE8EE",   // loop
        "pair" => "\uE71B",        // link
        "splitter" => "\uE8B1",    // fan out
        "mapper" => "\uE8AB",      // forward / back
        "bridge" => "\uE8AF",      // two plugs
        "hub" => "\uF22C",         // network of nodes
        "tcpserver" => "\uE8CE",   // server
        "tcpclient" => "\uE774",   // globe
        "udp" => "\uEC05",         // antenna
        "pipe" => "\uE8F9",        // pipe
        _ => Port,
    };
}

/// <summary>XAML converter: device type id -> glyph.</summary>
public sealed class DeviceTypeGlyphConverter : System.Windows.Data.IValueConverter
{
    public static DeviceTypeGlyphConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        Icons.ForDeviceType(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
