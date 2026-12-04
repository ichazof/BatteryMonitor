using System.Text;
using System.Text.RegularExpressions;
using HidSharp;

namespace BatteryMonitor;

internal static partial class Diagnostics
{
    public static int ListHid()
    {
        Console.Write(DescribeHid());
        return 0;
    }

    public static string DescribeHid()
    {
        var report = new StringBuilder();
        report.AppendLine("VID:PID   Интерфейс       Usage            IN / OUT / FEATURE (байт с ID отчёта)");
        foreach (var device in DeviceList.Local.GetHidDevices().OrderBy(x => x.DevicePath))
        {
            var match = InterfaceId().Match(device.DevicePath);
            string identity = $"{device.VendorID:X4}:{device.ProductID:X4} {match.Value,-14}";
            try
            {
                string sizes = $"{device.GetMaxInputReportLength()}/{device.GetMaxOutputReportLength()}/{device.GetMaxFeatureReportLength()}";
                string usages = DescribeUsages(device);
                string name = device.GetFriendlyName();
                report.AppendLine($"{identity} {usages,-16} {sizes,-10} {name}");
            }
            catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex))
            {
                report.AppendLine($"{identity} {ex.Message}");
            }
        }
        return report.ToString();
    }

    private static string DescribeUsages(HidDevice device)
    {
        try
        {
            return string.Join(", ", device.GetReportDescriptor().DeviceItems
                .SelectMany(item => item.Usages.GetAllValues())
                .Select(usage => $"{usage >> 16:X4}:{usage & 0xFFFF:X4}"));
        }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex))
        {
            return "?";
        }
    }

    public static int Probe(BatteryMonitorService monitor)
    {
        var statuses = monitor.Read(trace: Console.WriteLine);
        foreach (var status in statuses)
        {
            string value = status.Reading is { } reading
                ? $"{reading.Percent}%, зарядка {reading.Charging switch { true => "идёт", false => "не идёт", _ => "неизвестна" }}"
                : status.Error ?? "нет показаний";
            Console.WriteLine($"{status.Name} — {value}");
        }
        return statuses.Any(status => status.Reading is not null) ? 0 : 1;
    }

    [GeneratedRegex(@"mi_[0-9a-f]{2}(&col[0-9a-f]{2})?", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceId();
}
