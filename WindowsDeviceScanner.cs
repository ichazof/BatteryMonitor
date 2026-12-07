using System.Globalization;
using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Storage.Streams;

namespace BatteryMonitor;

internal sealed record UsbDevice(string Id, string Name, ushort Vendor, ushort Product, Guid? Container);
internal sealed record BluetoothDeviceEntry(string Id, string Name, bool Connected, bool Le, string? LeId,
    ulong? LeAddress, BatteryReading? WindowsReading);

internal static class WindowsDeviceScanner
{
    private const string Container = "System.Devices.Aep.ContainerId";
    private const string Connected = "System.Devices.Aep.IsConnected";
    private const string Address = "System.Devices.Aep.DeviceAddress";
    internal static readonly Guid BatteryService = GattServiceUuids.Battery;
    internal static readonly Guid BatteryLevel = GattCharacteristicUuids.BatteryLevel;

    public static async Task<(UsbDevice[] Usb, BluetoothDeviceEntry[] Bluetooth, string Error)> ScanAsync(
        CancellationToken cancellation)
    {
        var classic = FindAsync(BluetoothDevice.GetDeviceSelector, cancellation);
        var le = FindAsync(BluetoothLEDevice.GetDeviceSelector, cancellation);
        UsbDevice[] usbDevices = [];
        PnpBluetoothDevice[] pnp = [];
        var errors = new List<string>();
        try { usbDevices = PnpInventory.ListUsb(); }
        catch (IOException ex) { errors.Add(ex.Message); }
        try { pnp = PnpInventory.ListBluetooth(); }
        catch (IOException ex) { errors.Add(ex.Message); }

        await Task.WhenAll(classic, le).ConfigureAwait(false);
        var unmatched = pnp.ToDictionary(d => d.Address, StringComparer.OrdinalIgnoreCase);
        var bluetooth = new List<BluetoothDeviceEntry>();
        foreach (var group in classic.Result.Devices.Select(d => (Device: d, Le: false))
            .Concat(le.Result.Devices.Select(d => (Device: d, Le: true)))
            .Where(e => e.Device.Pairing.IsPaired || Property(e.Device, Connected) is true)
            .GroupBy(e => BluetoothIdentity(e.Device), StringComparer.OrdinalIgnoreCase))
        {
            var preferred = group.OrderByDescending(e => Property(e.Device, Connected) is true)
                .ThenByDescending(e => e.Device.Pairing.IsPaired).First();
            bool connected = Property(preferred.Device, Connected) is true;
            var leDevice = group.FirstOrDefault(e => e.Le && Property(e.Device, Connected) is true).Device;
            Guid? container = Property(preferred.Device, Container) as Guid?;
            var system = pnp.FirstOrDefault(d => d.Address.Equals(group.Key, StringComparison.OrdinalIgnoreCase) ||
                container is not null && d.Container == container);
            if (system is not null) unmatched.Remove(system.Address);
            bluetooth.Add(new("bt:" + (system?.Address ?? group.Key.ToLowerInvariant()), preferred.Device.Name,
                connected, group.Any(e => e.Le), leDevice?.Id, null, connected ? system?.Reading : null));
        }
        foreach (var device in unmatched.Values)
        {
            ulong? address = device.Le && ulong.TryParse(device.Address, NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out ulong value) ? value : null;
            bluetooth.Add(new("bt:" + device.Address, device.Name, device.Connected, device.Le, null, address,
                device.Connected ? device.Reading : null));
        }

        if (classic.Result.Error || le.Result.Error)
            errors.Add("Список Bluetooth получен через Windows PnP. Некоторые устройства могут отсутствовать.");
        return (usbDevices, bluetooth.ToArray(), string.Join(" · ", errors));
    }

    private static string BluetoothIdentity(DeviceInformation device)
    {
        if (Property(device, Address) is string address && address.Length != 0)
            return address.Replace(":", "").Replace("-", "");
        return Property(device, Container) is Guid container && container != Guid.Empty
            ? container.ToString("D") : device.Id;
    }

    public static async Task<byte[]?> ReadGattAsync(BluetoothDeviceEntry entry, Guid serviceUuid, Guid characteristicUuid,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var token = deadline.Token;
            using var device = await OpenGattDeviceAsync(entry, token).ConfigureAwait(false);
            if (device?.ConnectionStatus != BluetoothConnectionStatus.Connected) return null;
            var result = await device.GetGattServicesForUuidAsync(serviceUuid, BluetoothCacheMode.Cached)
                .AsTask(token).ConfigureAwait(false);
            try
            {
                if (result.Status != GattCommunicationStatus.Success) return null;
                foreach (var service in result.Services)
                {
                    var characteristics = await service.GetCharacteristicsForUuidAsync(characteristicUuid,
                        BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
                    if (characteristics.Status != GattCommunicationStatus.Success) continue;
                    foreach (var characteristic in characteristics.Characteristics)
                    {
                        if (!characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read)) continue;
                        var reading = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached)
                            .AsTask(token).ConfigureAwait(false);
                        if (reading.Status != GattCommunicationStatus.Success || reading.Value.Length > 512) continue;
                        using var reader = DataReader.FromBuffer(reading.Value);
                        var bytes = new byte[reading.Value.Length];
                        reader.ReadBytes(bytes);
                        return bytes;
                    }
                }
            }
            finally
            {
                foreach (var service in result.Services) service.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (IsWindowsDeviceError(ex)) { }
        return null;
    }

    public static async Task<string[]> DescribeGattAsync(BluetoothDeviceEntry entry, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        var lines = new List<string>();
        try
        {
            var token = deadline.Token;
            using var device = await OpenGattDeviceAsync(entry, token).ConfigureAwait(false);
            if (device?.ConnectionStatus != BluetoothConnectionStatus.Connected)
                return ["Нет доступа к подключённому устройству Bluetooth LE."];

            var result = await device.GetGattServicesAsync(BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
            try
            {
                if (result.Status != GattCommunicationStatus.Success)
                    return ["Windows не вернула список сервисов GATT."];

                foreach (var service in result.Services.Take(12))
                {
                    var characteristics = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached)
                        .AsTask(token).ConfigureAwait(false);
                    string entries = characteristics.Status == GattCommunicationStatus.Success
                        ? string.Join(", ", characteristics.Characteristics
                            .Where(c => c.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                            .Select(c => c.Uuid).Distinct().Take(8))
                        : "характеристики недоступны";
                    lines.Add($"{service.Uuid} · {(entries.Length == 0 ? "нет чтения" : entries)}");
                }
            }
            finally
            {
                foreach (var service in result.Services) service.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            lines.Add("Windows не успела завершить проверку GATT.");
        }
        catch (Exception ex) when (IsWindowsDeviceError(ex))
        {
            lines.Add("Windows не предоставила полное описание GATT.");
        }
        return lines.Count == 0 ? ["Доступных сервисов GATT нет."] : lines.ToArray();
    }

    private static async Task<BluetoothLEDevice?> OpenGattDeviceAsync(BluetoothDeviceEntry entry,
        CancellationToken cancellation)
    {
        if (entry.LeId is { } id)
            return await BluetoothLEDevice.FromIdAsync(id).AsTask(cancellation).ConfigureAwait(false);
        if (entry.LeAddress is { } address)
            return await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(cancellation).ConfigureAwait(false);
        return null;
    }

    private static async Task<(DeviceInformation[] Devices, bool Error)> FindAsync(
        Func<string> selector, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var devices = await DeviceInformation.FindAllAsync(selector(), [Address, Container, Connected],
                    DeviceInformationKind.AssociationEndpoint).AsTask(deadline.Token).ConfigureAwait(false);
            return (devices.ToArray(), false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return ([], true); }
        catch (Exception ex) when (IsWindowsDeviceError(ex)) { return ([], true); }
    }

    private static bool IsWindowsDeviceError(Exception ex) =>
        ex is COMException or ArgumentException or InvalidOperationException || BatteryMonitorService.IsDeviceError(ex);

    private static object? Property(DeviceInformation device, string key) =>
        device.Properties.TryGetValue(key, out var value) ? value : null;
}
