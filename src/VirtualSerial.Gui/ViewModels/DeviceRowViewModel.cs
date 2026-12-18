using System.Collections.ObjectModel;
using VirtualSerial.Gui.Infrastructure;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.ViewModels;

public sealed class DeviceRowViewModel : ObservableObject
{
    private DeviceInfo _info;
    private string _typeName = "";

    public DeviceRowViewModel(DeviceInfo info, string typeName)
    {
        _info = info;
        _typeName = typeName;
        Update(info, typeName);
    }

    public DeviceInfo Info => _info;
    public string Id => _info.Config.Id;
    public string Name => _info.Config.Name;
    public string TypeName => _typeName;
    public string TypeId => _info.Config.Type;
    public string TypeGlyph => Icons.ForDeviceType(_info.Config.Type);
    public string Summary => _info.Summary;
    public string State => _info.State;
    public string? Error => _info.Error;
    public bool Enabled => _info.Config.Enabled;
    public string BytesFromPrimary => Format.Bytes(_info.BytesFromPrimary);
    public string BytesToPrimary => Format.Bytes(_info.BytesToPrimary);
    public string VirtualPorts => string.Join(", ", _info.VirtualPorts);
    public bool IsRunning => _info.State == "Running";

    public ObservableCollection<EndpointInfo> Endpoints { get; } = new();

    public void Update(DeviceInfo info, string typeName)
    {
        _info = info;
        _typeName = typeName;
        OnPropertyChanged(string.Empty);

        // Update endpoint list in place to keep selection stable.
        var incoming = info.Endpoints;
        while (Endpoints.Count > incoming.Count) Endpoints.RemoveAt(Endpoints.Count - 1);
        for (int i = 0; i < incoming.Count; i++)
        {
            if (i < Endpoints.Count) Endpoints[i] = incoming[i];
            else Endpoints.Add(incoming[i]);
        }
    }
}
