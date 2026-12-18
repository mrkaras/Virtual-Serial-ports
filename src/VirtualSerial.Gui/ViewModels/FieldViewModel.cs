using VirtualSerial.Devices;
using VirtualSerial.Gui.Infrastructure;

namespace VirtualSerial.Gui.ViewModels;

/// <summary>One editable setting of a device, generated from a <see cref="FieldDescriptor"/>.</summary>
public sealed class FieldViewModel : ObservableObject
{
    private string _value;
    private bool _isVisible = true;

    public FieldViewModel(FieldDescriptor descriptor, string value)
    {
        Descriptor = descriptor;
        _value = value;
    }

    public FieldDescriptor Descriptor { get; }
    public string Key => Descriptor.Key;
    public string Label => Descriptor.Required ? Descriptor.Label + " *" : Descriptor.Label;

    public string Value
    {
        get => _value;
        set
        {
            if (Set(ref _value, value ?? "")) OnPropertyChanged(nameof(BoolValue));
        }
    }

    public bool BoolValue
    {
        get => _value.Equals("true", StringComparison.OrdinalIgnoreCase);
        set => Value = value ? "true" : "false";
    }

    public bool IsVisible { get => _isVisible; set => Set(ref _isVisible, value); }

    /// <summary>Evaluates "key=value" against the current field values.</summary>
    public bool EvaluateVisibility(IReadOnlyDictionary<string, string> values)
    {
        if (Descriptor.VisibleWhen is not { } cond) return true;
        var parts = cond.Split('=', 2);
        if (parts.Length != 2) return true;
        values.TryGetValue(parts[0], out var current);
        var allowed = parts[1].Split('|');
        return allowed.Any(a => a.Equals(current ?? "", StringComparison.OrdinalIgnoreCase));
    }
}
