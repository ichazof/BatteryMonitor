using System.Text.Json;

namespace BatteryMonitor.Widgets;

internal static class WidgetCard
{
    public static string CreateData(WidgetSnapshot? snapshot, bool compact)
    {
        var devices = snapshot?.Devices ?? [];
        // Prioritize live readings in compact layouts when some devices are offline.
        int limit = compact ? 2 : 4;
        var rows = devices.OrderBy(device => device.Percent is null).Take(limit).Select(device =>
        {
            int? percent = device.Percent;
            return new
            {
                name = device.Name,
                charge = percent is int value ? $"{value}%" : "—",
                state = percent is null ? "Нет данных" :
                    percent == 100 ? "Полный заряд" :
                    device.Charging == true ? "Заряжается" : "",
                color = percent switch
                {
                    null => "default",
                    < 20 => "attention",
                    < 35 => "warning",
                    _ => "good"
                }
            };
        });

        string message = snapshot is null ? "Запустите BatteryMonitor." :
            devices.Length == 0 ? "Выберите устройства в настройках." :
            devices.Length > limit ? $"Ещё устройств: {devices.Length - limit}" : "";

        return JsonSerializer.Serialize(new { rows, message, showMessage = message.Length > 0 });
    }
}
