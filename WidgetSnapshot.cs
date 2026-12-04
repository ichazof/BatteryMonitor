namespace BatteryMonitor;

internal sealed record WidgetDevice(string Name, int? Percent, bool? Charging);

internal sealed record WidgetSnapshot(WidgetDevice[] Devices)
{
    public static string PipeName { get; } =
        $"BatteryMonitor.Widget.v1.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
}
