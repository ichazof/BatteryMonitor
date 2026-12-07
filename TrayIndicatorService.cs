using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace BatteryMonitor;

internal sealed class TrayIndicatorService : IDisposable
{
    private const int LowBatteryThreshold = 20;
    private readonly Icon idleIcon = Render(DeviceKind.Generic, null);
    private readonly ContextMenuStrip menu = new();
    private readonly NotifyIcon fallback;
    private readonly ToolStripItem updateItem;
    private readonly Dictionary<string, Indicator> indicators = [];
    private readonly HashSet<string> notified = [];
    private readonly HashSet<string> chargingDevices = [];

    public TrayIndicatorService(Action refresh, Action settings, Action updates, Action exit)
    {
        menu.Items.Add("Обновить заряд", null, (_, _) => refresh());
        menu.Items.Add("Устройства и настройки…", null, (_, _) => settings());
        updateItem = menu.Items.Add("Проверить обновления…", null, (_, _) => updates());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => exit());
        fallback = new NotifyIcon
        {
            Icon = idleIcon,
            Text = "BatteryMonitor — ожидание показаний",
            ContextMenuStrip = menu,
            Visible = true
        };
    }

    public void Update(IEnumerable<DeviceStatus> statuses)
    {
        var available = statuses.Where(status => status.Reading is not null).ToArray();
        var active = available.Select(status => status.Id).ToHashSet();
        foreach (string id in indicators.Keys.Where(id => !active.Contains(id)).ToArray())
        {
            chargingDevices.Remove(id);
            if (indicators.Remove(id, out var missing)) missing.Dispose();
        }

        foreach (var status in available)
        {
            var reading = status.Reading!;

            if (!indicators.TryGetValue(status.Id, out var indicator))
            {
                indicator = new Indicator(menu, status.Kind);
                indicators.Add(status.Id, indicator);
            }
            indicator.Update(status.Name, reading);

            if (ShouldNotifyLow(status.Id, reading.Percent))
                indicator.NotifyLow(status.Name, reading.Percent);
            if (ShouldNotifyCharged(status.Id, reading))
                indicator.NotifyCharged(status.Name);
        }

        fallback.Text = "BatteryMonitor — нет показаний";
        fallback.Visible = indicators.Count == 0;
    }

    public void SetUpdateMenu(string text, bool enabled)
    {
        updateItem.Text = text;
        updateItem.Enabled = enabled;
    }

    public void NotifyUpdate(Version version)
    {
        var icon = indicators.Values.FirstOrDefault()?.NotificationIcon ?? fallback;
        icon.ShowBalloonTip(4500, "BatteryMonitor", $"Доступна версия {version}. Установка — через меню значка в трее.",
            ToolTipIcon.Info);
    }

    private bool ShouldNotifyLow(string name, int percent)
    {
        if (percent < LowBatteryThreshold) return notified.Add(name);
        notified.Remove(name);
        return false;
    }

    private bool ShouldNotifyCharged(string name, BatteryReading reading)
    {
        if (reading.Percent == 100) return chargingDevices.Remove(name);

        if (reading.Charging == true) chargingDevices.Add(name);
        else if (reading.Charging == false) chargingDevices.Remove(name);
        return false;
    }

    public void Dispose()
    {
        foreach (var indicator in indicators.Values) indicator.Dispose();
        fallback.Dispose();
        idleIcon.Dispose();
        menu.Dispose();
    }

    private sealed class Indicator(ContextMenuStrip menu, DeviceKind kind) : IDisposable
    {
        private readonly NotifyIcon icon = new() { ContextMenuStrip = menu };
        public NotifyIcon NotificationIcon => icon;
        private BatteryReading? shown;
        private Icon? image;

        public void Update(string name, BatteryReading reading)
        {
            if (shown == reading) return;
            var next = Render(kind, reading);
            icon.Icon = next;
            image?.Dispose();
            image = next;
            string charging = reading.Charging == true && reading.Percent < 100 ? " · зарядка" : "";
            string title = name.Length <= 80 ? name : string.Concat(name.AsSpan(0, char.IsHighSurrogate(name[79]) ? 79 : 80), "…");
            icon.Text = $"{title} — {reading.Percent}%{charging}";
            icon.Visible = true;
            shown = reading;
        }

        public void NotifyLow(string name, int percent) =>
            icon.ShowBalloonTip(4500, name, $"Низкий заряд — {percent}%", ToolTipIcon.Warning);

        public void NotifyCharged(string name) =>
            icon.ShowBalloonTip(4500, name, "Зарядка завершена · 100%", ToolTipIcon.Info);

        public void Dispose()
        {
            icon.Dispose();
            image?.Dispose();
        }
    }

    private static Icon Render(DeviceKind kind, BatteryReading? reading)
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        Color accent = reading?.Percent switch
        {
            null => Color.FromArgb(148, 163, 184),
            < LowBatteryThreshold => Color.FromArgb(255, 119, 133),
            < 35 => Color.FromArgb(255, 199, 110),
            _ => Color.FromArgb(113, 231, 183)
        };
        bool charging = reading is { Charging: true, Percent: < 100 };

        using var tile = new GraphicsPath();
        tile.AddRoundedRectangle(new RectangleF(1, 1, 30, 30), new SizeF(10, 10));
        using var background = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
            Color.FromArgb(35, 44, 58), Color.FromArgb(14, 19, 28), LinearGradientMode.Vertical);
        using var outline = new Pen(Color.FromArgb(180, 118, 135, 156), 1.25f);
        graphics.FillPath(background, tile);
        graphics.DrawPath(outline, tile);

        DrawDeviceGlyph(graphics, kind, accent, charging ? 13 : 16);
        if (charging)
        {
            using var bolt = new SolidBrush(Color.FromArgb(126, 212, 255));
            graphics.FillPolygon(bolt, [new PointF(23.5f, 4), new PointF(19.5f, 9.5f),
                new PointF(22.5f, 9.5f), new PointF(21.5f, 13.5f), new PointF(26, 7.5f),
                new PointF(23, 7.5f)]);
        }

        using var font = new Font("Segoe UI", reading?.Percent == 100 ? 14 : 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        graphics.DrawString(reading?.Percent.ToString() ?? "–", font, Brushes.White, new RectangleF(0, 12, 32, 17), center);

        nint handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    private static void DrawDeviceGlyph(Graphics graphics, DeviceKind kind, Color color, float center)
    {
        using var stroke = new Pen(color, 1.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var fill = new SolidBrush(color);
        switch (kind)
        {
            case DeviceKind.Mouse:
                using (var body = new GraphicsPath())
                {
                    body.AddRoundedRectangle(new RectangleF(center - 4, 4, 8, 8), new SizeF(4, 4));
                    graphics.DrawPath(stroke, body);
                }
                graphics.DrawLine(stroke, center, 5, center, 7.5f);
                break;
            case DeviceKind.Headset:
                graphics.DrawArc(stroke, center - 5, 4, 10, 10, 180, 180);
                graphics.FillRectangle(fill, center - 5.8f, 8.5f, 2.8f, 3.8f);
                graphics.FillRectangle(fill, center + 3, 8.5f, 2.8f, 3.8f);
                break;
            case DeviceKind.Keyboard:
                graphics.DrawRectangle(stroke, center - 6, 5, 12, 6);
                graphics.DrawLine(stroke, center - 2, 8, center + 2, 8);
                break;
            default:
                graphics.DrawRectangle(stroke, center - 5, 5, 9, 6);
                graphics.FillRectangle(fill, center + 4, 7, 2, 2);
                break;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint icon);
}
