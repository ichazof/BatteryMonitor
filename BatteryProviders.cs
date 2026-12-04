using System.Buffers.Binary;
using System.Diagnostics;
using HidSharp;

namespace BatteryMonitor;

internal sealed record BatteryReading(int Percent, bool? Charging);

internal enum DeviceKind { Generic, Mouse, Headset, Keyboard }

internal static class BatteryProviders
{
    public static IBatteryProvider[] Create() =>
        [new KeychronM5Provider(), new RazerBarracudaProvider(), new KeychronB6ProProvider()];

    public static bool SupportsPlugin(string id, string provider) =>
        (id, provider) is ("battery-monitor.keychron-m5", "keychron-m5") or
                          ("battery-monitor.razer-barracuda-x-2022", "razer-barracuda-x-2022");
}

internal interface IBatteryProvider
{
    string Name { get; }
    DeviceKind Kind => DeviceKind.Generic;
    string? PluginProtocol => null;
    bool MatchesReceiver(int vendor, int product);
    BatteryReading? Read(IReadOnlyList<HidDevice> devices, Action<string>? trace = null);
}

internal static class HidReports
{
    public static bool HasUsage(HidDevice device, uint usage) =>
        device.GetReportDescriptor().DeviceItems.Any(item => item.Usages.GetAllValues().Contains(usage));


    public static BatteryReading? ReadStandardBattery(HidDevice device)
    {
        const uint batteryStrength = 0x00060020;
        const uint relativeCharge = 0x00850064;
        const uint chargingStatus = 0x00850044;
        int length = device.GetMaxFeatureReportLength();
        if (length is <= 0 or > 512) return null;
        var reports = device.GetReportDescriptor().FeatureReports.Where(report =>
            report.Length <= length && report.GetAllUsages().Any(usage => usage is batteryStrength or relativeCharge));
        foreach (var report in reports)
        {
            var bytes = new byte[length];
            bytes[0] = report.ReportID;
            using var stream = Open(device);
            stream.GetFeature(bytes);
            if (bytes[0] != report.ReportID) continue;
            int? percentage = null;
            bool? charging = null;
            report.Read(bytes, 0, value =>
            {
                var item = value.DataItem;
                if (!value.IsValid || value.IsNull || item.IsConstant || !item.IsVariable || !item.IsAbsolute) return;
                int raw = value.GetLogicalValue();
                if (raw < item.LogicalMinimum || raw > item.LogicalMaximum) return;
                var usages = value.Usages;
                if (usages.Contains(relativeCharge) && raw is >= 0 and <= 100) percentage = raw;
                else if (usages.Contains(batteryStrength) && item.LogicalMaximum > item.LogicalMinimum)
                    percentage = (int)Math.Round(100.0 * ((long)raw - item.LogicalMinimum) /
                        ((long)item.LogicalMaximum - item.LogicalMinimum));
                else if (usages.Contains(chargingStatus) && raw is 0 or 1) charging = raw == 1;
            });
            if (percentage is int percent) return new(percent, charging);
        }
        return null;
    }

    public static HidStream Open(HidDevice device)
    {
        var stream = device.Open();
        stream.WriteTimeout = 700;
        return stream;
    }

    public static byte[]? Read(HidStream stream, int size, Func<byte[], bool> matches, Action<string>? trace)
    {
        var elapsed = Stopwatch.StartNew();
        var report = new byte[size];
        while (true)
        {
            int remaining = 900 - (int)elapsed.ElapsedMilliseconds;
            if (remaining <= 0) return null;
            stream.ReadTimeout = remaining;
            int length;
            try { length = stream.Read(report, 0, report.Length); }
            catch (TimeoutException) { return null; }
            if (length == 0) return null;
            var input = report[..length];
            trace?.Invoke($"< {Convert.ToHexString(input)}");
            if (matches(input)) return input;
        }
    }

    public static byte[]? Exchange(HidStream stream, int size, byte[] request,
        Func<byte[], bool> matches, Action<string>? trace)
    {
        var output = new byte[size];
        request.CopyTo(output, 0);
        trace?.Invoke($"> {Convert.ToHexString(request)}");
        stream.Write(output);
        return Read(stream, size, matches, trace);
    }
}

internal sealed class KeychronM5Provider : IBatteryProvider
{
    public string Name => "Keychron M5";
    public DeviceKind Kind => DeviceKind.Mouse;
    public string PluginProtocol => "keychron-m5";
    public bool MatchesReceiver(int vendor, int product) => vendor == 0x3434 && product is (0xD026 or 0xD028);

    public BatteryReading? Read(IReadOnlyList<HidDevice> devices, Action<string>? trace)
    {
        foreach (var device in devices)
        {
            if (!MatchesReceiver(device.VendorID, device.ProductID) ||
                device.GetMaxOutputReportLength() != 64 || device.GetMaxInputReportLength() != 64 ||
                !HidReports.HasUsage(device, 0xFFC10001)) continue;
            using var stream = HidReports.Open(device);
            // Shared receiver: require the model and an active link before reading settings.
            var slots = HidReports.Exchange(stream, 64, [0xB5, 0x03],
                data => data.Length >= 18 && data[0] == 0xB6 && data[1] == 0x03, trace);
            if (slots is null || !HasConnectedM5(slots)) continue;
            var settings = HidReports.Exchange(stream, 64, [0xB3, 0x06],
                data => data.Length >= 21 && data[0] == 0xB4 && data[1] == 0x06, trace);
            if (settings is null) continue;
            int battery = settings[20];
            if ((battery & 0x7F) <= 100) return new(battery & 0x7F, (battery & 0x80) != 0);
        }
        return null;
    }

    private static bool HasConnectedM5(byte[] slots)
    {
        for (int offset = 3; offset + 5 <= Math.Min(18, slots.Length); offset += 5)
        {
            var slot = slots.AsSpan(offset, 5);
            if (BinaryPrimitives.ReadUInt16LittleEndian(slot) == 0x3434 &&
                BinaryPrimitives.ReadUInt16LittleEndian(slot[2..]) is (0xD048 or 0xD068) && slot[4] == 1) return true;
        }
        return false;
    }
}

internal sealed class KeychronB6ProProvider : IBatteryProvider
{
    public string Name => "Keychron B6 Pro (B6P-K13)";
    public DeviceKind Kind => DeviceKind.Keyboard;
    public bool MatchesReceiver(int vendor, int product) => vendor == 0x3434 && product == 0xD027;

    public BatteryReading? Read(IReadOnlyList<HidDevice> devices, Action<string>? trace)
    {
        // The D027 has a VIA-style collection. Identification is diagnostic only.
        if (trace is null) return null;
        foreach (var device in devices)
        {
            if (!MatchesReceiver(device.VendorID, device.ProductID) ||
                device.GetMaxInputReportLength() != 33 || device.GetMaxOutputReportLength() != 33 ||
                !HidReports.HasUsage(device, 0xFF600061)) continue;
            using var stream = HidReports.Open(device);
            HidReports.Exchange(stream, 33, [0x00, 0xA0], data => data.Length >= 5 && data[1] == 0xA0, trace);
            HidReports.Exchange(stream, 33, [0x00, 0xA1], data => data.Length >= 5 && data[1] == 0xA1, trace);
            trace("Для этого приёмника B6 Pro команда чтения заряда не подтверждена.");
        }
        return null;
    }
}
