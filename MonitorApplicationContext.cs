using HidSharp;

namespace BatteryMonitor;

internal sealed class MonitorApplicationContext : ApplicationContext
{
    private readonly BatteryMonitorService monitor;
    private readonly Control dispatcher = new();
    private readonly System.Windows.Forms.Timer pollTimer = new();
    private readonly System.Windows.Forms.Timer deviceTimer = new() { Interval = 750 };
    private readonly CancellationTokenSource stop = new();
    private readonly TrayIndicatorService tray;
    private readonly RegisteredWaitHandle shutdownRegistration;
    private SettingsDialog? openSettings;
    private readonly WidgetPublisher widget = new();
    private MonitorSnapshot snapshot = new([], "Сканирование устройств…");
    private MonitorPreferences preferences;
    private bool polling;
    private bool refreshPending;
    private bool exiting;
    private bool disposed;

    public MonitorApplicationContext(BatteryMonitorService monitor, EventWaitHandle shutdown)
    {
        this.monitor = monitor;
        _ = dispatcher.Handle;
        tray = new TrayIndicatorService(RequestRefresh, ShowSettings, ExitThread);
        preferences = AppSettings.Load();
        pollTimer.Interval = preferences.IntervalSeconds * 1000;
        pollTimer.Tick += (_, _) => RequestRefresh();
        deviceTimer.Tick += (_, _) =>
        {
            deviceTimer.Stop();
            RequestRefresh();
        };
        monitor.DevicesChanged += OnDevicesChanged;
        shutdownRegistration = ThreadPool.RegisterWaitForSingleObject(shutdown, (_, _) => PostExit(),
            null, Timeout.Infinite, executeOnlyOnce: true);
        dispatcher.BeginInvoke(RequestRefresh);
    }

    private void PostExit()
    {
        try { dispatcher.BeginInvoke(ExitThread); }
        catch (InvalidOperationException) { }
    }

    private void OnDevicesChanged(object? sender, DeviceListChangedEventArgs e)
    {
        try
        {
            dispatcher.BeginInvoke(() =>
            {
                if (exiting) return;
                deviceTimer.Stop();
                deviceTimer.Start();
            });
        }
        catch (InvalidOperationException)
        {
            // The window handle can disappear during shutdown.
        }
    }

    private async void RequestRefresh()
    {
        if (exiting) return;
        if (polling)
        {
            refreshPending = true;
            return;
        }

        pollTimer.Stop();
        polling = true;
        try
        {
            var cancellation = stop.Token;
            openSettings?.SetScanning(true);
            snapshot = await Task.Run(() => monitor.ScanAsync(cancellation), cancellation);
            if (!exiting)
            {
                UpdateIndicators();
                openSettings?.ShowSnapshot(snapshot);
            }
        }
        catch (OperationCanceledException) when (exiting) { }
        finally
        {
            polling = false;
            openSettings?.SetScanning(false);
            if (exiting)
                base.ExitThreadCore();
            else if (refreshPending)
            {
                refreshPending = false;
                dispatcher.BeginInvoke(RequestRefresh);
            }
            else
                pollTimer.Start();
        }
    }

    private void ShowSettings()
    {
        if (exiting || openSettings is not null) return;
        using var dialog = new SettingsDialog(preferences, snapshot, monitor.Plugins, RequestRefresh, polling);
        openSettings = dialog;
        DialogResult result;
        try { result = dialog.ShowDialog(); }
        finally { openSettings = null; }
        if (exiting || result != DialogResult.OK) return;
        preferences = dialog.Preferences;
        pollTimer.Interval = preferences.IntervalSeconds * 1000;
        UpdateIndicators();
        RequestRefresh();
    }

    private void UpdateIndicators()
    {
        var selected = snapshot.Devices.Where(status => !preferences.HiddenDevices.Contains(status.Id)).ToArray();
        tray.Update(selected);
        widget.Publish(selected.Where(status => status.Reading is not null || status.KnownModel).Select(status =>
            new WidgetDevice(status.Name, status.Reading?.Percent, status.Reading?.Charging)).ToArray());
    }

    protected override void ExitThreadCore()
    {
        if (exiting) return;
        exiting = true;
        pollTimer.Stop();
        deviceTimer.Stop();
        stop.Cancel();
        openSettings?.Close();
        if (!polling) base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            shutdownRegistration.Unregister(null);
            monitor.DevicesChanged -= OnDevicesChanged;
            pollTimer.Dispose();
            deviceTimer.Dispose();
            widget.Dispose();
            tray.Dispose();
            dispatcher.Dispose();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
