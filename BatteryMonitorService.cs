using HidSharp;

namespace BatteryMonitor;

internal sealed record DeviceStatus(string Name, DeviceKind Kind, BatteryReading? Reading, string? Error = null)
{
    public string Id { get; init; } = Name;
    public string Connection { get; init; } = "USB · 2,4 ГГц";
    public string Details { get; init; } = "";
    public string Source { get; init; } = "";
    public bool Connected { get; init; } = true;
    public UsbDevice? Usb { get; init; }
    public BluetoothDeviceEntry? Bluetooth { get; init; }
}

internal sealed record MonitorSnapshot(DeviceStatus[] Devices, string ScanMessage);

internal sealed class BatteryMonitorService(DeviceList deviceList, IBatteryProvider[] providers, DevicePluginStore plugins)
{
    public DevicePluginStore Plugins => plugins;

    public event EventHandler<DeviceListChangedEventArgs> DevicesChanged
    {
        add => deviceList.Changed += value;
        remove => deviceList.Changed -= value;
    }

    public async Task<MonitorSnapshot> ScanAsync(CancellationToken cancellation = default)
    {
        var scanTask = WindowsDeviceScanner.ScanAsync(cancellation);
        HidDevice[] hid = ReadHid(out string? hidError);
        InstalledPlugin[] installed;
        string? pluginError = null;
        try { installed = plugins.List(); }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            installed = [];
            pluginError = "Не удалось открыть папку плагинов";
        }

        var scan = await scanTask.ConfigureAwait(false);
        var bluetooth = ReadBluetoothAsync(scan.Bluetooth, installed, cancellation);
        var hidByContainer = hid.Select(device => (Device: device, Container: PnpInventory.GetHidContainer(device.DevicePath)))
            .Where(item => item.Container is not null).ToLookup(item => item.Container!.Value, item => item.Device);
        var statuses = new List<DeviceStatus>();
        var represented = new HashSet<string>();
        foreach (var usb in scan.Usb.OrderBy(device => device.Id, StringComparer.OrdinalIgnoreCase))
        {
            cancellation.ThrowIfCancellationRequested();
            var receiver = providers.FirstOrDefault(p => p.MatchesReceiver(usb.Vendor, usb.Product));
            var manifest = receiver?.PluginProtocol is { } protocol
                ? installed.FirstOrDefault(plugin => plugin.Manifest.Provider == protocol)?.Manifest : null;
            HidDevice[] local = usb.Container is Guid container
                ? hidByContainer[container].Where(d => d.VendorID == usb.Vendor && d.ProductID == usb.Product).ToArray() : [];
            var providerDevices = local;
            if (providerDevices.Length == 0 && manifest is not null &&
                scan.Usb.Count(d => d.Vendor == usb.Vendor && d.Product == usb.Product) == 1)
            {
                providerDevices = hid.Where(d => d.VendorID == usb.Vendor && d.ProductID == usb.Product &&
                    PnpInventory.GetHidContainer(d.DevicePath) is null).ToArray();
            }

            var result = manifest is not null && receiver is not null
                ? ReadProvider(receiver, providerDevices, null, manifest)
                : null;
            // A shared receiver can be linked to different models. Use the model name only after a response.
            bool identified = result?.Reading is not null;
            var status = new DeviceStatus(identified ? result!.Name : usb.Name,
                identified ? result!.Kind : DeviceKind.Generic, result?.Reading, result?.Error)
            {
                Id = identified && represented.Add(receiver!.Name) ? receiver.Name : "usb:" + usb.Id.ToLowerInvariant(),
                Connection = receiver is null ? "USB" : "USB · 2,4 ГГц",
                Source = identified ? result!.Source : "",
                Usb = usb
            };

            BatteryReading? standard = null;
            string? standardError = null;
            if (status.Reading is null)
            {
                foreach (var device in local)
                {
                    cancellation.ThrowIfCancellationRequested();
                    try { standard = HidReports.ReadStandardBattery(device); }
                    catch (Exception ex) when (IsDeviceError(ex)) { standardError = ex.Message; }
                    if (standard is not null) break;
                }
            }

            var plugin = status.Reading is null && standard is null
                ? ReadUsbPlugin(usb, local, installed, cancellation) : default;
            var reading = status.Reading ?? standard ?? plugin.Reading;
            statuses.Add(status with
            {
                Name = plugin.Reading is not null ? plugin.Plugin!.Manifest.Name : status.Name,
                Kind = plugin.Reading is not null ? plugin.Plugin!.Manifest.Kind : status.Kind,
                Details = $"{usb.Vendor:X4}:{usb.Product:X4}",
                Reading = reading,
                Error = reading is null ? plugin.Error ?? status.Error ?? standardError : null,
                Source = standard is not null ? "USB HID" : plugin.Plugin?.Manifest.Name ?? status.Source
            });
        }

        statuses.AddRange(await bluetooth.ConfigureAwait(false));

        string message = string.Join(" · ", new[] { scan.Error, hidError, pluginError }
            .Where(s => !string.IsNullOrEmpty(s)));
        return new(statuses.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.Id, StringComparer.Ordinal).ToArray(), message);
    }

    public DeviceStatus[] Probe(CancellationToken cancellation = default, Action<string>? trace = null)
    {
        var hid = ReadHid(out _);
        return ReadProviders(hid, cancellation, trace);
    }

    private HidDevice[] ReadHid(out string? error)
    {
        error = null;
        try { return deviceList.GetHidDevices().ToArray(); }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            error = ex.Message;
            return [];
        }
    }

    private DeviceStatus[] ReadProviders(HidDevice[] devices, CancellationToken cancellation, Action<string>? trace)
    {
        var statuses = new List<DeviceStatus>(providers.Length);
        foreach (var provider in providers)
        {
            cancellation.ThrowIfCancellationRequested();
            if (devices.Any(device => provider.MatchesReceiver(device.VendorID, device.ProductID)))
                statuses.Add(ReadProvider(provider, devices, trace));
        }
        return statuses.ToArray();
    }

    private static DeviceStatus ReadProvider(IBatteryProvider provider, HidDevice[] devices, Action<string>? trace,
        PluginManifest? manifest = null)
    {
        trace?.Invoke(provider.Name);
        try
        {
            var reading = provider.Read(devices, trace);
            return new(manifest?.Name ?? provider.Name, manifest?.Kind ?? provider.Kind, reading)
            {
                Source = reading is null ? "" : manifest is null ? "Проверка протокола" : "Плагин BatteryMonitor"
            };
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return new(provider.Name, provider.Kind, null, ex.Message);
        }
    }

    private static (InstalledPlugin? Plugin, BatteryReading? Reading, string? Error) ReadUsbPlugin(UsbDevice usb,
        HidDevice[] hid, InstalledPlugin[] installed, CancellationToken cancellation)
    {
        if (hid.Length == 0) return default;
        InstalledPlugin? matched = null;
        string? error = null;
        foreach (var plugin in installed)
        {
            if (plugin.Manifest is not { Hid: { } protocol, Value: { } format } || protocol.VendorId != usb.Vendor ||
                protocol.ProductId != usb.Product) continue;
            matched ??= plugin;
            foreach (var device in hid)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (protocol.Read(device, format) is { } reading) return (plugin, reading, null);
                }
                catch (Exception ex) when (IsDeviceError(ex)) { error = ex.Message; }
            }
        }
        return (matched, null, error);
    }

    private static async Task<DeviceStatus[]> ReadBluetoothAsync(BluetoothDeviceEntry[] devices,
        InstalledPlugin[] plugins, CancellationToken cancellation)
    {
        var results = new DeviceStatus[devices.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, devices.Length), new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellation
        }, async (index, token) =>
        {
            var device = devices[index];
            var status = new DeviceStatus(device.Name, GuessKind(device.Name), device.WindowsReading)
            {
                Id = device.Id,
                Connected = device.Connected,
                Bluetooth = device,
                Connection = device.Le ? "Bluetooth LE" : "Bluetooth",
                Source = device.WindowsReading is null ? "" : "Windows"
            };
            if (status.Reading is null && device.Connected && (device.LeId is not null || device.LeAddress is not null))
            {
                var battery = await WindowsDeviceScanner.ReadGattAsync(device, WindowsDeviceScanner.BatteryService,
                    WindowsDeviceScanner.BatteryLevel, token).ConfigureAwait(false);
                if (battery is [<= 100])
                    status = status with { Reading = new(battery[0], null), Source = "Bluetooth Battery Service" };
                else
                {
                    foreach (var plugin in plugins)
                    {
                        if (plugin.Manifest is not { Gatt: { } gatt, Value: { } format } ||
                            !string.Equals(gatt.DeviceName, device.Name, StringComparison.OrdinalIgnoreCase)) continue;
                        var raw = await WindowsDeviceScanner.ReadGattAsync(device, gatt.Service, gatt.Characteristic, token)
                            .ConfigureAwait(false);
                        if (raw is null || format.Decode(raw) is not { } reading) continue;
                        status = status with { Reading = reading, Kind = plugin.Manifest.Kind, Source = plugin.Manifest.Name };
                        break;
                    }
                }
            }
            results[index] = status;
        }).ConfigureAwait(false);
        return results;
    }

    private static DeviceKind GuessKind(string name)
    {
        if (name.Contains("mouse", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Mouse;
        if (name.Contains("keyboard", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Keyboard;
        if (name.Contains("head", StringComparison.OrdinalIgnoreCase)) return DeviceKind.Headset;
        return DeviceKind.Generic;
    }

    internal static bool IsDeviceError(Exception ex) =>
        ex is IOException or TimeoutException or UnauthorizedAccessException or NotSupportedException;
}
