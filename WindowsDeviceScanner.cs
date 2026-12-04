using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BatteryMonitor;

internal sealed record UsbDevice(string Id, string Name, ushort Vendor, ushort Product, Guid? Container);
internal sealed record BluetoothDeviceEntry(string Id, string Name, bool Connected, string? LeId,
    BatteryReading? WindowsReading);

internal static partial class WindowsDeviceScanner
{
    private const string Container = "System.Devices.ContainerId";
    private const string AepContainer = "System.Devices.Aep.ContainerId";
    private const string Connected = "System.Devices.Aep.IsConnected";
    private const string Address = "System.Devices.Aep.DeviceAddress";
    private const string BusName = "System.Devices.BusReportedDeviceDesc";
    // Windows exposes this optional driver-supplied byte on some Bluetooth PnP nodes.
    private const string Battery = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    internal static readonly Guid BatteryService = GattServiceUuids.Battery;
    internal static readonly Guid BatteryLevel = GattCharacteristicUuids.BatteryLevel;

    public static async Task<(UsbDevice[] Usb, BluetoothDeviceEntry[] Bluetooth, string? Error)> ScanAsync(
        CancellationToken cancellation)
    {
        var usb = FindAsync("System.Devices.Present:=System.StructuredQueryType.Boolean#True",
            [Container, BusName, Battery], DeviceInformationKind.Device, cancellation);
        var classic = FindAsync(BluetoothDevice.GetDeviceSelector(), [Address, AepContainer, Connected],
            DeviceInformationKind.AssociationEndpoint, cancellation);
        var le = FindAsync(BluetoothLEDevice.GetDeviceSelector(), [Address, AepContainer, Connected],
            DeviceInformationKind.AssociationEndpoint, cancellation);
        await Task.WhenAll(usb, classic, le).ConfigureAwait(false);

        var pnp = usb.Result.Devices;
        var usbDevices = new List<UsbDevice>();
        foreach (var device in pnp)
        {
            var match = UsbId().Match(device.Id);
            if (!match.Success) continue;
            usbDevices.Add(new(device.Id, Property(device, BusName) as string ?? device.Name,
                Convert.ToUInt16(match.Groups[1].Value, 16), Convert.ToUInt16(match.Groups[2].Value, 16),
                Property(device, Container) as Guid?));
        }

        var windowsReadings = pnp.Where(d => (d.Id.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase) ||
                d.Id.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase)) &&
                Property(d, Container) is Guid && Property(d, Battery) is byte and <= 100)
            .ToLookup(d => (Guid)Property(d, Container)!, d => (byte)Property(d, Battery)!);

        var bluetooth = classic.Result.Devices.Select(d => (Device: d, Le: false))
            .Concat(le.Result.Devices.Select(d => (Device: d, Le: true)))
            .GroupBy(endpoint => BluetoothIdentity(endpoint.Device), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var preferred = group.OrderByDescending(e => Property(e.Device, Connected) is true)
                    .ThenByDescending(e => e.Device.Pairing.IsPaired).First();
                bool isConnected = Property(preferred.Device, Connected) is true;
                var leId = group.FirstOrDefault(e => e.Le && Property(e.Device, Connected) is true).Device?.Id;
                var levels = group.SelectMany(e => Property(e.Device, AepContainer) is Guid id
                    ? windowsReadings[id] : []).Distinct().ToArray();
                var reading = isConnected && levels.Length == 1 ? new BatteryReading(levels[0], null) : null;
                return new BluetoothDeviceEntry("bt:" + group.Key.ToLowerInvariant(), preferred.Device.Name,
                    isConnected, leId, reading);
            }).ToArray();

        var errors = new[] { usb.Result.Error, classic.Result.Error, le.Result.Error }
            .Where(error => error is not null).Distinct();
        return (usbDevices.ToArray(), bluetooth, string.Join(" · ", errors));
    }

    private static string BluetoothIdentity(DeviceInformation device)
    {
        if (Property(device, Address) is string address && address.Length != 0)
            return address.Replace(":", "").Replace("-", "");
        return Property(device, AepContainer) is Guid container && container != Guid.Empty
            ? container.ToString("D") : device.Id;
    }

    public static async Task<byte[]?> ReadGattAsync(string id, Guid serviceUuid, Guid characteristicUuid,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var token = deadline.Token;
            using var device = await BluetoothLEDevice.FromIdAsync(id).AsTask(token).ConfigureAwait(false);
            if (device?.ConnectionStatus != BluetoothConnectionStatus.Connected) return null;
            var services = await device.GetGattServicesForUuidAsync(serviceUuid, BluetoothCacheMode.Cached)
                .AsTask(token).ConfigureAwait(false);
            foreach (var service in services.Services)
            {
                using (service)
                {
                    if (services.Status != GattCommunicationStatus.Success || token.IsCancellationRequested) continue;
                    var characteristics = await service.GetCharacteristicsForUuidAsync(characteristicUuid,
                        BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
                    if (characteristics.Status != GattCommunicationStatus.Success) continue;
                    foreach (var characteristic in characteristics.Characteristics)
                    {
                        if (!characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read)) continue;
                        var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached)
                            .AsTask(token).ConfigureAwait(false);
                        if (result.Status != GattCommunicationStatus.Success || result.Value.Length > 512) continue;
                        using var reader = DataReader.FromBuffer(result.Value);
                        var bytes = new byte[result.Value.Length];
                        reader.ReadBytes(bytes);
                        return bytes;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (IsWindowsDeviceError(ex)) { }
        return null;
    }

    private static async Task<(DeviceInformation[] Devices, string? Error)> FindAsync(string selector,
        string[] properties, DeviceInformationKind kind, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var devices = await DeviceInformation.FindAllAsync(selector, properties, kind)
                .AsTask(deadline.Token).ConfigureAwait(false);
            return (devices.ToArray(), null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return ([], "Windows не успела завершить сканирование");
        }
        catch (Exception ex) when (IsWindowsDeviceError(ex))
        {
            return ([], "Windows не вернула часть списка устройств");
        }
    }

    private static bool IsWindowsDeviceError(Exception ex) =>
        ex is COMException or ArgumentException or InvalidOperationException || BatteryMonitorService.IsDeviceError(ex);

    private static object? Property(DeviceInformation device, string key) =>
        device.Properties.TryGetValue(key, out var value) ? value : null;

    [GeneratedRegex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\", RegexOptions.IgnoreCase)]
    private static partial Regex UsbId();

    [GeneratedRegex(@"^\\\\\?\\hid#(vid_([0-9a-f]{4})&pid_([0-9a-f]{4})(?:&[^#]+)?)#([^#]+)#",
        RegexOptions.IgnoreCase)]
    internal static partial Regex HidId();
}
