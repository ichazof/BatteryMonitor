using System.Text.Json;
using Microsoft.Win32;

namespace BatteryMonitor;

internal sealed record MonitorPreferences(int IntervalSeconds, string[] HiddenDevices);

internal static class AppSettings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "BatteryMonitor";
    private static string StartupCommand => $"\"{Application.ExecutablePath}\" --background";
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName, "settings.json");

    public static MonitorPreferences Load()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            if (json.RootElement.ValueKind == JsonValueKind.Number && json.RootElement.TryGetInt32(out int oldInterval))
                return new(Math.Clamp(oldInterval, 10, 3600), []);

            var settings = json.RootElement.Deserialize<MonitorPreferences>();
            if (settings is not null)
                return new(Math.Clamp(settings.IntervalSeconds, 10, 3600), settings.HiddenDevices ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new(60, []);
    }

    public static bool StartsWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(AppName) is string;
    }

    public static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(AppName, StartupCommand);
        else
            key.DeleteValue(AppName, throwOnMissingValue: false);
    }

    public static bool IsInstalledCopy(string executable)
    {
        using var installed = Registry.CurrentUser.OpenSubKey(@"Software\BatteryMonitor\Installer");
        return string.Equals(installed?.GetValue("Executable") as string, executable, StringComparison.OrdinalIgnoreCase);
    }

    public static void MigrateEnabledStartup()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(AppName) is string existing &&
            !string.Equals(existing, StartupCommand, StringComparison.OrdinalIgnoreCase) &&
            (IsInstalledCopy(Application.ExecutablePath) || IsStartupForThisCopy(existing)))
            run.SetValue(AppName, StartupCommand);
    }

    public static void RemoveStartupForThisCopy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (key?.GetValue(AppName) is string existing && IsStartupForThisCopy(existing))
            key.DeleteValue(AppName, throwOnMissingValue: false);
    }

    private static bool IsStartupForThisCopy(string command) =>
        string.Equals(command, StartupCommand, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(command, $"\"{Application.ExecutablePath}\"", StringComparison.OrdinalIgnoreCase);

    public static void Save(MonitorPreferences preferences)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        string temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(preferences));
        File.Move(temporary, SettingsPath, overwrite: true);
    }
}

internal sealed class SettingsDialog : Form
{
    private readonly NumericUpDown interval;
    private readonly CheckBox startup;
    private readonly ListView devices = new()
    {
        View = View.Details, CheckBoxes = true, FullRowSelect = true, MultiSelect = false,
        Dock = DockStyle.Fill, AccessibleName = "Обнаруженные устройства"
    };
    private readonly Button scan = new() { Text = "Сканировать", AutoSize = true };
    private readonly Button report = new() { Text = "Запросить поддержку…", AutoSize = true, Enabled = false };
    private readonly Label summary = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly HashSet<string> hidden;
    private DeviceStatus[] latestDevices = [];
    private string scanMessage = "";
    private bool scanning;
    private bool rebuilding;
    private PluginDialog? openPlugins;
    private DeviceSupportDialog? openReport;
    private CancellationTokenSource? reportCancellation;

    public MonitorPreferences Preferences { get; private set; }

    public SettingsDialog(MonitorPreferences preferences, MonitorSnapshot snapshot, DevicePluginStore plugins,
        Action refresh, bool scanning)
    {
        Preferences = preferences;
        hidden = new HashSet<string>(preferences.HiddenDevices);
        Text = "BatteryMonitor — устройства и настройки";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimizeBox = false;
        MinimumSize = new Size(660, 350);
        ClientSize = new Size(790, 470);

        interval = new NumericUpDown { Minimum = 10, Maximum = 3600, Value = preferences.IntervalSeconds, Width = 90 };
        startup = new CheckBox { Text = "Запускать при входе в Windows", AutoSize = true, Margin = new Padding(18, 5, 3, 0) };
        try { startup.Checked = AppSettings.StartsWithWindows(); }
        catch (Exception ex) when (IsSettingsError(ex)) { startup.Enabled = false; }

        var settings = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        settings.Controls.AddRange([
            new Label { Text = "Интервал обновления, с", AutoSize = true, Margin = new Padding(3, 6, 6, 0) },
            interval, startup]);

        devices.Columns.Add("Устройство", 265);
        devices.Columns.Add("Подключение", 115);
        devices.Columns.Add("VID:PID", 85);
        devices.Columns.Add("Заряд", 130);
        devices.Columns.Add("Источник", 150);
        devices.ItemChecked += (_, e) =>
        {
            if (rebuilding || e.Item.Tag is not DeviceStatus device) return;
            if (e.Item.Checked) hidden.Remove(device.Id);
            else hidden.Add(device.Id);
            UpdateSummary();
        };

        scan.Click += (_, _) => refresh();
        var manage = new Button { Text = "Плагины…", AutoSize = true };
        manage.Click += (_, _) =>
        {
            using var dialog = new PluginDialog(plugins, refresh);
            openPlugins = dialog;
            try { dialog.ShowDialog(this); }
            finally { openPlugins = null; }
        };
        FormClosing += (_, _) =>
        {
            reportCancellation?.Cancel();
            openReport?.Close();
            openPlugins?.Close();
        };
        devices.SelectedIndexChanged += (_, _) => UpdateReportButton();
        report.Click += (_, _) => ShowDeviceReport();

        var copyHid = new Button { Text = "Копировать HID-диагностику", AutoSize = true };
        copyHid.Click += async (_, _) =>
        {
            copyHid.Enabled = false;
            try
            {
                string report = await Task.Run(Diagnostics.DescribeHid);
                if (IsDisposed) return;
                Clipboard.SetText(report);
                copyHid.Text = "Диагностика скопирована";
            }
            catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex) ||
                ex is System.Runtime.InteropServices.ExternalException)
            {
                if (!IsDisposed) MessageBox.Show(this, ex.Message, "Не удалось скопировать диагностику");
            }
            finally
            {
                if (!IsDisposed) copyHid.Enabled = true;
            }
        };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange([scan, manage, copyHid, report]);
        var save = new Button { Text = "Сохранить", AutoSize = true };
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => Save();
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, save]);

        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 5, Padding = new Padding(12), Dock = DockStyle.Fill };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.Controls.Add(settings, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        layout.Controls.Add(devices, 0, 2);
        layout.Controls.Add(summary, 0, 3);
        layout.Controls.Add(buttons, 0, 4);
        AcceptButton = save;
        CancelButton = cancel;
        Controls.Add(layout);

        ShowSnapshot(snapshot);
        SetScanning(scanning);
    }

    public void ShowSnapshot(MonitorSnapshot snapshot)
    {
        latestDevices = snapshot.Devices;
        scanMessage = snapshot.ScanMessage;
        string? selected = SelectedDevice?.Id;
        rebuilding = true;
        devices.BeginUpdate();
        try
        {
            devices.Items.Clear();
            foreach (var device in snapshot.Devices)
            {
                string value = device.Reading is { } reading
                    ? $"{reading.Percent}%" + (reading is { Charging: true, Percent: < 100 } ? " · зарядка" : "")
                    : device.Connected ? "Нет данных" : "Отключено";
                var item = new ListViewItem([device.Name, device.Connection, device.Details, value, device.Source])
                {
                    Tag = device,
                    Checked = !hidden.Contains(device.Id),
                    ToolTipText = device.Error ?? ""
                };
                devices.Items.Add(item);
                item.Selected = device.Id == selected;
            }
        }
        finally
        {
            devices.EndUpdate();
            rebuilding = false;
        }
        devices.ShowItemToolTips = true;
        UpdateReportButton();
        SetScanning(false);
    }

    public void SetScanning(bool scanning)
    {
        this.scanning = scanning;
        scan.Enabled = !scanning;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (scanning)
        {
            summary.Text = "Сканирование устройств…";
            return;
        }

        var readings = latestDevices.Where(device => device.Reading is not null).ToArray();
        string status = readings.Length == 0
            ? "Заряд пока недоступен. Подключите устройство, повторите сканирование или установите его плагин."
            : readings.All(device => hidden.Contains(device.Id))
                ? "Отметьте хотя бы одно устройство с показаниями, чтобы видеть его заряд в трее."
                : $"В списке {latestDevices.Length}. Отметьте устройства, заряд которых хотите видеть в трее.";
        if (readings.All(device => hidden.Contains(device.Id)))
            status += "\nБез устройств для трея BatteryMonitor завершится после закрытия настроек.";
        summary.Text = scanMessage.Length == 0 ? status : $"{scanMessage}\n{status}";
    }

    private DeviceStatus? SelectedDevice =>
        devices.SelectedItems.Count == 0 ? null : devices.SelectedItems[0].Tag as DeviceStatus;

    private void UpdateReportButton() =>
        report.Enabled = reportCancellation is null && DeviceSupportReport.CanReport(SelectedDevice);

    private async void ShowDeviceReport()
    {
        var device = SelectedDevice;
        if (reportCancellation is not null || !DeviceSupportReport.CanReport(device)) return;

        using var cancellation = new CancellationTokenSource();
        reportCancellation = cancellation;
        UpdateReportButton();
        report.Text = "Собираю диагностику…";
        try
        {
            var text = await Task.Run(() => DeviceSupportReport.BuildAsync(device!, cancellation.Token), cancellation.Token);
            if (IsDisposed || cancellation.IsCancellationRequested) return;
            using var dialog = new DeviceSupportDialog(device!.Name, text);
            openReport = dialog;
            try { dialog.ShowDialog(this); }
            finally { openReport = null; }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex))
        {
            if (!IsDisposed) MessageBox.Show(this, "Не удалось собрать диагностику выбранного устройства.",
                "BatteryMonitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            reportCancellation = null;
            if (!IsDisposed)
            {
                report.Text = "Запросить поддержку…";
                UpdateReportButton();
            }
        }
    }

    private void Save()
    {
        try
        {
            var updated = new MonitorPreferences((int)interval.Value, hidden.Order(StringComparer.Ordinal).ToArray());
            AppSettings.Save(updated);
            if (startup.Enabled) AppSettings.SetStartup(startup.Checked);
            Preferences = updated;
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (IsSettingsError(ex))
        {
            MessageBox.Show(this, ex.Message, "Не удалось сохранить настройки BatteryMonitor",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool IsSettingsError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}
