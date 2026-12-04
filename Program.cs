using System.Diagnostics;
using System.Runtime.InteropServices;
using HidSharp;

namespace BatteryMonitor;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--installer-stop"]) return RunInstallerCommand(removeStartup: false);
        if (args is ["--installer-uninstall"]) return RunInstallerCommand(removeStartup: true);

        if (args.Length != 0)
        {
            AttachConsole(uint.MaxValue);
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (args is ["--list-hid"]) return Diagnostics.ListHid();
            if (args is not ["--probe"])
            {
                Console.Error.WriteLine("BatteryMonitor [--list-hid | --probe]");
                return 2;
            }
        }

        using var instance = new Mutex(false, InstanceHandoff.MutexName);
        if (!InstanceHandoff.TryTakeMutex(instance, TimeSpan.Zero))
        {
            if (args.Length != 0)
            {
                Console.Error.WriteLine("Закройте BatteryMonitor перед диагностикой.");
                return 2;
            }

            bool requested = InstanceHandoff.RequestShutdown();
            if (!InstanceHandoff.TryTakeMutex(instance, requested ? TimeSpan.FromSeconds(10) : TimeSpan.Zero))
            {
                MessageBox.Show(requested
                    ? "Прежний BatteryMonitor ещё завершает работу. Запустите новую копию чуть позже."
                    : "Запущенный BatteryMonitor не принял запрос завершения. Выберите «Выход» в его меню трея и снова запустите приложение.",
                    "BatteryMonitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 2;
            }
        }

        try
        {
            var monitor = new BatteryMonitorService(DeviceList.Local, BatteryProviders.Create());
            if (args.Length != 0) return Diagnostics.Probe(monitor);

            try { AppSettings.MigrateEnabledStartupToInstalledCopy(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            using var shutdown = InstanceHandoff.CreateShutdownEvent();
            ApplicationConfiguration.Initialize();
            using var context = new MonitorApplicationContext(monitor, shutdown);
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
                    if (!string.Equals(copy.MainModule?.FileName, Application.ExecutablePath,
                        StringComparison.OrdinalIgnoreCase)) continue;
                    InstanceHandoff.RequestShutdown();
                    if (!copy.WaitForExit(10000)) return 2;
                }
                catch (InvalidOperationException) when (copy.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (copy.HasExited) { }
            }
        }
        finally
        {
            foreach (var copy in copies) copy.Dispose();
        }

        if (removeStartup) AppSettings.RemoveStartupForThisCopy();
        return 0;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);
}
