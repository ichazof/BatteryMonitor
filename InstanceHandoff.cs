using System.Security.Principal;

namespace BatteryMonitor;

internal enum SettingsHandoff { Opened, Acquired, Busy, Unsupported }

internal static class InstanceHandoff
{
    internal const string MutexName = @"Local\BatteryMonitor";
    private static string EventName(string operation)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $@"Local\BatteryMonitor.{operation}.v1.{identity.User!.Value}";
    }

    public static EventWaitHandle CreateShutdownEvent() => CreateEvent("Shutdown");
    public static EventWaitHandle CreateSettingsEvent() => CreateEvent("Settings");
    public static EventWaitHandle CreateSettingsHandledEvent() => CreateEvent("SettingsHandled");

    private static EventWaitHandle CreateEvent(string operation) =>
        new(false, EventResetMode.AutoReset, EventName(operation));

    public static SettingsHandoff RequestSettings(Mutex instance)
    {
        string requestName = EventName("Settings");
        string responseName = EventName("SettingsHandled");
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (TryTakeMutex(instance, TimeSpan.Zero)) return SettingsHandoff.Acquired;
            try
            {
                if (EventWaitHandle.TryOpenExisting(requestName, out var request))
                {
                    using (request)
                    {
                        if (EventWaitHandle.TryOpenExisting(responseName, out var response))
                        {
                            using (response)
                            {
                                request.Set();
                                try
                                {
                                    return WaitHandle.WaitAny([response, instance], TimeSpan.FromSeconds(5)) switch
                                    {
                                        0 => SettingsHandoff.Opened,
                                        1 => SettingsHandoff.Acquired,
                                        _ => SettingsHandoff.Busy
                                    };
                                }
                                catch (AbandonedMutexException ex) when (ex.MutexIndex == 1)
                                {
                                    return SettingsHandoff.Acquired;
                                }
                            }
                        }
                    }
                }
            }
            catch (UnauthorizedAccessException) { return SettingsHandoff.Busy; }
            if (attempt < 4) Thread.Sleep(100);
        }

        return TryTakeMutex(instance, TimeSpan.Zero) ? SettingsHandoff.Acquired : SettingsHandoff.Unsupported;
    }

    public static bool TryTakeMutex(Mutex instance, TimeSpan timeout)
    {
        try { return instance.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    public static bool RequestShutdown()
    {
        // The first instance may own the mutex before its shutdown event exists.
        string name = EventName("Shutdown");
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
