using System.Text.Json;
using Microsoft.Win32;

namespace BatteryMonitor;

internal sealed record MonitorPreferences(int IntervalSeconds, string[] HiddenDevices);

internal static class AppSettings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppName = "BatteryMonitor";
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
            key.SetValue(AppName, $"\"{Application.ExecutablePath}\"");
        else
            key.DeleteValue(AppName, throwOnMissingValue: false);
    }

    public static void MigrateEnabledStartupToInstalledCopy()
    {
        using var installed = Registry.CurrentUser.OpenSubKey(@"Software\BatteryMonitor\Installer");
        if (!string.Equals(installed?.GetValue("Executable") as string, Application.ExecutablePath,
                StringComparison.OrdinalIgnoreCase)) return;

        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(AppName) is string existing &&
            !string.Equals(existing, $"\"{Application.ExecutablePath}\"", StringComparison.OrdinalIgnoreCase))
            run.SetValue(AppName, $"\"{Application.ExecutablePath}\"");
    }

    public static void RemoveStartupForThisCopy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (string.Equals(key?.GetValue(AppName) as string, $"\"{Application.ExecutablePath}\"",
            StringComparison.OrdinalIgnoreCase))
            key!.DeleteValue(AppName, throwOnMissingValue: false);
    }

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
    private readonly CheckedListBox deviceList;
    private readonly string[] deviceNames;
    public MonitorPreferences Preferences { get; private set; }

    public SettingsDialog(MonitorPreferences preferences, IEnumerable<string> names, IEnumerable<DeviceStatus> statuses)
    {
        Preferences = preferences;
        deviceNames = names.ToArray();
        Text = "BatteryMonitor — устройства и настройки";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimizeBox = MaximizeBox = false;
        ShowInTaskbar = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        interval = new NumericUpDown { Minimum = 10, Maximum = 3600, Value = preferences.IntervalSeconds, Width = 90 };
        startup = new CheckBox { Text = "Запускать при входе в Windows", AutoSize = true };
        try { startup.Checked = AppSettings.StartsWithWindows(); }
        catch (Exception ex) when (IsSettingsError(ex)) { startup.Enabled = false; }

        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Dock = DockStyle.Fill, Padding = new Padding(12)
        };
        layout.Controls.Add(new Label { Text = "Интервал обновления, с", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(interval, 1, 0);
        AddWide(startup);
        AddWide(new Label { Text = "Устройства для отображения", AutoSize = true });
        deviceList = new CheckedListBox
        {
            CheckOnClick = true,
            AccessibleName = "Устройства для отображения",
            Width = 290,
            Height = 96,
            IntegralHeight = false,
            Dock = DockStyle.Fill
        };
        var readings = statuses.ToDictionary(status => status.Name, status => status.Reading);
        foreach (var name in deviceNames)
        {
            string value = readings.GetValueOrDefault(name) is { } reading ? $"{reading.Percent}%" : "нет показаний";
            deviceList.Items.Add($"{name} — {value}", !preferences.HiddenDevices.Contains(name));
        }
        AddWide(deviceList);
        var copyHid = new Button { Text = "Скопировать HID-диагностику", AutoSize = true };
        copyHid.Click += async (_, _) =>
        {
            copyHid.Enabled = false;
            try
            {
                string report = await Task.Run(Diagnostics.DescribeHid);
                if (IsDisposed) return;
                Clipboard.SetText(report);
                copyHid.Text = "HID-диагностика скопирована";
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
        AddWide(copyHid);
        var save = new Button { Text = "Сохранить", AutoSize = true };
        var cancel = new Button { Text = "Отмена", AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += (_, _) => Save();
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, save]);
        AddWide(buttons);
        AcceptButton = save;
        CancelButton = cancel;
        Controls.Add(layout);

        void AddWide(Control control)
        {
            layout.Controls.Add(control);
            layout.SetColumnSpan(control, 2);
        }
    }

    private void Save()
    {
        try
        {
            var hidden = deviceNames.Where((_, index) => !deviceList.GetItemChecked(index)).ToArray();
            var updated = new MonitorPreferences((int)interval.Value, hidden);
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
