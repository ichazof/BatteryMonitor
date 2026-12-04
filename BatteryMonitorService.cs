using HidSharp;

namespace BatteryMonitor;

internal sealed record DeviceStatus(string Name, DeviceKind Kind, BatteryReading? Reading, string? Error = null);

internal sealed class BatteryMonitorService(DeviceList deviceList, IBatteryProvider[] providers)
{
    public IEnumerable<string> DeviceNames => providers.Select(provider => provider.Name);

    public event EventHandler<DeviceListChangedEventArgs> DevicesChanged
    {
        add => deviceList.Changed += value;
        remove => deviceList.Changed -= value;
    }

    public DeviceStatus[] Read(CancellationToken cancellation = default, Action<string>? trace = null)
    {
        HidDevice[] devices;
        try { devices = deviceList.GetHidDevices().ToArray(); }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return providers.Select(provider => new DeviceStatus(provider.Name, provider.Kind, null, ex.Message)).ToArray();
        }

        var statuses = new List<DeviceStatus>(providers.Length);
        foreach (var provider in providers)
        {
            cancellation.ThrowIfCancellationRequested();
            trace?.Invoke(provider.Name);
            try
            {
                statuses.Add(new(provider.Name, provider.Kind, provider.Read(devices, trace)));
            }
            catch (Exception ex) when (IsDeviceError(ex))
            {
                statuses.Add(new(provider.Name, provider.Kind, null, ex.Message));
            }
        }
        return statuses.ToArray();
    }

    internal static bool IsDeviceError(Exception ex) =>
        ex is IOException or TimeoutException or UnauthorizedAccessException or NotSupportedException;
}
