using System.Diagnostics;
using System.Text;
using HidSharp;

namespace BatteryMonitor;

internal static class DeviceSupportReport
{
    internal static bool CanReport(DeviceStatus? device) =>
        device is { Connected: true, Reading: null } && (device.Usb is not null || device.Bluetooth is not null);

    public static async Task<string> BuildAsync(DeviceStatus device, CancellationToken cancellation)
    {
        var report = new StringBuilder();
        report.AppendLine($"Устройство: {DisplayName(device.Name)}");
        report.AppendLine($"Подключение: {device.Connection}");
        report.AppendLine($"BatteryMonitor: {GitHubUpdates.CurrentVersion}");
        report.AppendLine($"Windows: {Environment.OSVersion.Version}");
        if (device.Usb is { } usb)
        {
            report.AppendLine($"USB VID:PID: {usb.Vendor:X4}:{usb.Product:X4}");
            report.AppendLine();
            report.AppendLine("Коллекции HID (интерфейс, Usage, размеры IN/OUT/FEATURE):");
            foreach (string line in DescribeUsb(usb, cancellation)) report.AppendLine(line);
        }
        else if (device.Bluetooth is { Le: true } bluetooth)
        {
            report.AppendLine();
            report.AppendLine("Сервисы GATT и характеристики с чтением:");
            var lines = await WindowsDeviceScanner.DescribeGattAsync(bluetooth, cancellation).ConfigureAwait(false);
            foreach (string line in lines) report.AppendLine(line);
        }
        return report.ToString().TrimEnd();
    }

    private static string[] DescribeUsb(UsbDevice usb, CancellationToken cancellation)
    {
        if (usb.Container is not { } container) return ["Windows не сообщила контейнер устройства."];
        var lines = new List<string>();
        try
        {
            foreach (var device in DeviceList.Local.GetHidDevices(usb.Vendor, usb.Product))
            {
                cancellation.ThrowIfCancellationRequested();
                if (PnpInventory.GetHidContainer(device.DevicePath) != container) continue;
                try { lines.Add(Diagnostics.DescribeHidInterface(device)); }
                catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex))
                {
                    lines.Add("Не удалось прочитать описание коллекции.");
                }
            }
        }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex)) { }
        return lines.Count == 0 ? ["Доступных коллекций HID для этого устройства нет."] :
            lines.Distinct().Order(StringComparer.Ordinal).ToArray();
    }

    internal static string DisplayName(string name) =>
        new string(name.Where(c => !char.IsControl(c)).Take(100).ToArray()).Trim();

    internal static (Uri Uri, bool CopyBody) CreateDraft(string title, string body)
    {
        const string endpoint = "https://github.com/ichazof/BatteryMonitor/issues/new";
        string destination = endpoint + "?title=" + Uri.EscapeDataString(title);
        string full = destination + "&body=" + Uri.EscapeDataString(body);
        return full.Length <= 3800 ? (new Uri(full), false) : (new Uri(destination), true);
    }
}

internal sealed class DeviceSupportDialog : Form
{
    private readonly TextBox issueTitle = new() { Dock = DockStyle.Fill, MaxLength = 140, AccessibleName = "Заголовок" };
    private readonly TextBox body = new()
    {
        Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
        MaxLength = 12000, AccessibleName = "Текст отчёта"
    };
    private readonly Label status = new() { AutoSize = true };

    public DeviceSupportDialog(string deviceName, string report)
    {
        Text = "BatteryMonitor — запрос поддержки";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 420);
        MinimumSize = new Size(540, 360);
        MinimizeBox = false;
        ShowInTaskbar = false;

        issueTitle.Text = $"Поддержка устройства: {DeviceSupportReport.DisplayName(deviceName)}";
        body.Text = report;
        var copy = new Button { Text = "Скопировать отчёт", AutoSize = true };
        var open = new Button { Text = "Открыть черновик на GitHub", AutoSize = true };
        var close = new Button { Text = "Закрыть", AutoSize = true, DialogResult = DialogResult.Cancel };
        copy.Click += (_, _) => CopyReport();
        open.Click += (_, _) => OpenDraft();
        body.TextChanged += (_, _) => copy.Enabled = open.Enabled = !string.IsNullOrWhiteSpace(body.Text);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        actions.Controls.AddRange([open, copy, close]);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            Text = "Отчёт можно отредактировать. Задача станет публичной после отправки на GitHub."
        }, 0, 0);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Заголовок задачи" }, 0, 1);
        layout.Controls.Add(issueTitle, 0, 2);
        layout.Controls.Add(body, 0, 3);
        layout.Controls.Add(status, 0, 4);
        layout.Controls.Add(actions, 0, 5);
        Controls.Add(layout);
        CancelButton = close;
    }

    private bool CopyReport()
    {
        try
        {
            Clipboard.SetText(body.Text);
            status.Text = "Отчёт скопирован.";
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            status.Text = "Буфер обмена занят. Выделите текст отчёта и скопируйте его.";
            return false;
        }
    }

    private void OpenDraft()
    {
        var (uri, copyBody) = DeviceSupportReport.CreateDraft(issueTitle.Text.Trim(), body.Text);
        if (copyBody && !CopyReport()) return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            status.Text = copyBody
                ? "Отчёт скопирован. Вставьте его в описание задачи на GitHub."
                : "Проверьте черновик и отправьте его на GitHub.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            status.Text = "Браузер не открылся. Скопируйте отчёт и откройте GitHub Issues вручную.";
        }
    }
}
