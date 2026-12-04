using System.Security.Principal;

namespace BatteryMonitor;

internal static class InstanceHandoff
{
    internal const string MutexName = @"Local\BatteryMonitor";
    private static string ShutdownEventName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return $@"Local\BatteryMonitor.Shutdown.v1.{identity.User!.Value}";
        }
    }

    public static EventWaitHandle CreateShutdownEvent() =>
        new(false, EventResetMode.AutoReset, ShutdownEventName);

    public static bool TryTakeMutex(Mutex instance, TimeSpan timeout)
    {
        try { return instance.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    public static bool RequestShutdown()
    {
        // The first instance may own the mutex before its shutdown event exists.
        string name = ShutdownEventName;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(name, out var signal))
                {
                    using (signal) return signal.Set();
                }
            }
            catch (UnauthorizedAccessException) { return false; }
            if (attempt < 4) Thread.Sleep(100);
        }
        return false;
    }
}
