using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using HidSharp;

namespace BatteryMonitor;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--apply-update"]) return AppUpdateInstaller.Apply();
        if (args is ["--installer-stop"]) return RunInstallerCommand(removeStartup: false);
        if (args is ["--installer-uninstall"]) return RunInstallerCommand(removeStartup: true);

        bool showSettings = args is [] or ["--settings"];
        bool background = args is ["--background"];
        bool diagnostic = !showSettings && !background;
        if (diagnostic)
        {
            AttachConsole(uint.MaxValue);
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (args is ["--list-hid"]) return Diagnostics.ListHid();
            if (args is ["--validate-plugin", var manifest]) return Diagnostics.ValidatePlugin(manifest);
            if (args is not (["--probe"] or ["--scan"]))
            {
                Console.Error.WriteLine("BatteryMonitor [--settings | --background | --list-hid | --scan | --probe | --validate-plugin path]");
                return 2;
            }
        }

        using var instance = new Mutex(false, InstanceHandoff.MutexName);
        if (!InstanceHandoff.TryTakeMutex(instance, TimeSpan.Zero))
        {
            if (diagnostic)
            {
                Console.Error.WriteLine("Закройте BatteryMonitor перед диагностикой.");
                return 2;
            }

            if (background) return 0;
            var handoff = InstanceHandoff.RequestSettings(instance);
            if (handoff == SettingsHandoff.Opened) return 0;
            if (handoff == SettingsHandoff.Busy)
            {
                MessageBox.Show("BatteryMonitor занят. Попробуйте открыть настройки через несколько секунд.",
                    "BatteryMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 2;
            }

            // Older versions only understand the shutdown request.
            if (handoff == SettingsHandoff.Unsupported)
            {
                bool requested = InstanceHandoff.RequestShutdown();
                if (!InstanceHandoff.TryTakeMutex(instance, requested ? TimeSpan.FromSeconds(10) : TimeSpan.Zero))
                {
                    MessageBox.Show("Прежний BatteryMonitor ещё работает. Выйдите из него через меню трея и откройте настройки снова.",
                        "BatteryMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 2;
                }
            }
        }

        try
        {
            var monitor = new BatteryMonitorService(DeviceList.Local, BatteryProviders.Create(), DevicePluginStore.ForCurrentUser());
            if (args is ["--scan"]) return Diagnostics.Scan(monitor);
            if (args is ["--probe"]) return Diagnostics.Probe(monitor);

            try { AppSettings.MigrateEnabledStartup(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            using var shutdown = InstanceHandoff.CreateShutdownEvent();
            using var settingsHandled = InstanceHandoff.CreateSettingsHandledEvent();
            using var settings = InstanceHandoff.CreateSettingsEvent();
            ApplicationConfiguration.Initialize();
            _ = Task.Run(AppUpdateInstaller.CleanOldFiles);
            using var context = new MonitorApplicationContext(monitor, shutdown, settings, settingsHandled, showSettings);
            Application.Run(context);
            return 0;
        }
        finally { instance.ReleaseMutex(); }
    }

    private static int RunInstallerCommand(bool removeStartup)
    {
        using var current = Process.GetCurrentProcess();
        var copies = Process.GetProcessesByName("BatteryMonitor");
        try
        {
            foreach (var copy in copies)
            {
                if (copy.Id == current.Id || copy.SessionId != current.SessionId) continue;

                try
                {
                    if (!string.Equals(QueryExecutablePath(copy.Id), Application.ExecutablePath,
                        StringComparison.OrdinalIgnoreCase)) continue;
                    InstanceHandoff.RequestShutdown();
                    if (!copy.WaitForExit(10000)) return 2;
                }
                catch (InvalidOperationException) when (copy.HasExited) { }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 5 || copy.HasExited) { }
            }
        }
        finally
        {
            foreach (var copy in copies) copy.Dispose();
        }

        if (removeStartup) AppSettings.RemoveStartupForThisCopy();
        return 0;
    }

    private static string? QueryExecutablePath(int processId)
    {
        const uint queryLimitedInformation = 0x1000;
        using var process = OpenProcess(queryLimitedInformation, false, processId);
        if (process.IsInvalid) return null;
        var path = new StringBuilder(32768);
        uint length = (uint)path.Capacity;
        return QueryFullProcessImageName(process, 0, path, ref length) ? path.ToString() : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint length);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
