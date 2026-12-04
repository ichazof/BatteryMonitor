using HidSharp;

namespace BatteryMonitor;

internal sealed record DeviceStatus(string Name, DeviceKind Kind, BatteryReading? Reading, string? Error = null)
{
    public string Id { get; init; } = Name;
    public string Connection { get; init; } = "USB · 2,4 ГГц";
    public string Details { get; init; } = "";
    public string Source { get; init; } = "";
    public bool Connected { get; init; } = true;
    public bool KnownModel { get; init; }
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
            var provider = providers.FirstOrDefault(p => p.MatchesReceiver(usb.Vendor, usb.Product));
            HidDevice[] local = usb.Container is Guid container
                ? hidByContainer[container].Where(d => d.VendorID == usb.Vendor && d.ProductID == usb.Product).ToArray() : [];
            var providerDevices = local;
            if (providerDevices.Length == 0 && provider is not null &&
                scan.Usb.Count(d => d.Vendor == usb.Vendor && d.Product == usb.Product) == 1)
            {
                providerDevices = hid.Where(d => d.VendorID == usb.Vendor && d.ProductID == usb.Product &&
                    PnpInventory.GetHidContainer(d.DevicePath) is null).ToArray();
            }

            var status = provider is null ? new DeviceStatus(usb.Name, DeviceKind.Generic, null) : ReadProvider(provider, providerDevices, null, installed);
            if (provider is null || !represented.Add(provider.Name))
                status = status with { Id = "usb:" + usb.Id.ToLowerInvariant() };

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
                Name = provider is null && plugin.Plugin is not null ? plugin.Plugin.Manifest.Name : status.Name,
                Kind = plugin.Plugin?.Manifest.Kind ?? status.Kind,
                Connection = provider is null ? "USB" : status.Connection,
                Details = $"{usb.Vendor:X4}:{usb.Product:X4}",
                Reading = reading,
                Error = reading is null ? plugin.Error ?? status.Error ?? standardError : null,
                Source = standard is not null ? "USB HID" : plugin.Plugin?.Manifest.Name ?? status.Source
            });
        }

        // Keep the known model visible when its receiver is unplugged.
        foreach (var provider in providers.Where(p => !represented.Contains(p.Name)))
        {
            cancellation.ThrowIfCancellationRequested();
            var status = ReadProvider(provider, hid, null, installed);
            statuses.Add(status with
            {
                Connected = status.Reading is not null || hid.Any(d => provider.MatchesReceiver(d.VendorID, d.ProductID))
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
        var hid = ReadHid(out string? error);
        return error is null ? ReadProviders(hid, cancellation, trace) :
            providers.Select(provider => new DeviceStatus(provider.Name, provider.Kind, null, error)).ToArray();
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
            statuses.Add(ReadProvider(provider, devices, trace));
        }
        return statuses.ToArray();
    }

    private static DeviceStatus ReadProvider(IBatteryProvider provider, HidDevice[] devices, Action<string>? trace,
        InstalledPlugin[]? installed = null)
    {
        trace?.Invoke(provider.Name);
        try
        {
            var reading = provider.Read(devices, trace);
            var manifest = provider.PluginProtocol is { } protocol
                ? installed?.FirstOrDefault(plugin => plugin.Manifest.Provider == protocol)?.Manifest : null;
            return new(manifest?.Name ?? provider.Name, manifest?.Kind ?? provider.Kind, reading)
            {
                Id = provider.Name, KnownModel = true,
                Source = reading is null ? "" : manifest is null ? "Встроенный протокол" : "Плагин BatteryMonitor"
            };
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return new(provider.Name, provider.Kind, null, ex.Message) { KnownModel = true };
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
