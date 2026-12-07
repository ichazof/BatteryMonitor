using HidSharp;

namespace BatteryMonitor;

internal sealed class MonitorApplicationContext : ApplicationContext
{
    private readonly BatteryMonitorService monitor;
    private readonly Control dispatcher = new();
    private readonly System.Windows.Forms.Timer pollTimer = new();
    private readonly System.Windows.Forms.Timer deviceTimer = new() { Interval = 750 };
    private readonly System.Windows.Forms.Timer updateTimer = new() { Interval = 60 * 60 * 1000 };
    private readonly CancellationTokenSource stop = new();
    private readonly TrayIndicatorService tray;
    private readonly RegisteredWaitHandle shutdownRegistration;
    private readonly RegisteredWaitHandle settingsRegistration;
    private SettingsDialog? openSettings;
    private readonly WidgetPublisher widget = new();
    private MonitorSnapshot snapshot = new([], "Сканирование устройств…");
    private MonitorPreferences preferences;
    private bool polling;
    private bool refreshPending;
    private bool exiting;
    private bool disposed;
    private bool updating;
    private bool scanned;
    private bool hasShownReadings;
    private bool retryingEmpty;
    private bool exitIfEmptyAfterSettings;
    private AppRelease? availableUpdate;
    private Version? lastNotifiedUpdate;

    public MonitorApplicationContext(BatteryMonitorService monitor, EventWaitHandle shutdown,
        EventWaitHandle settings, EventWaitHandle settingsHandled, bool showSettings)
    {
        this.monitor = monitor;
        _ = dispatcher.Handle;
        tray = new TrayIndicatorService(RequestRefresh, ShowSettings, () => CheckUpdates(manual: true), ExitThread);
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
        settingsRegistration = ThreadPool.RegisterWaitForSingleObject(settings, (_, _) =>
            PostSettings(settingsHandled), null, Timeout.Infinite, executeOnlyOnce: false);
        updateTimer.Tick += (_, _) => CheckUpdates(manual: false);
        dispatcher.BeginInvoke(showSettings ? ShowSettings : RequestRefresh);
    }

    private void PostExit()
    {
        try { dispatcher.BeginInvoke(ExitThread); }
        catch (InvalidOperationException) { }
    }

    private void PostSettings(EventWaitHandle handled)
    {
        try
        {
            dispatcher.BeginInvoke(() =>
            {
                if (exiting) return;
                handled.Set();
                ShowSettings();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void OnDevicesChanged(object? sender, DeviceListChangedEventArgs e)
    {
        try
        {
            dispatcher.BeginInvoke(() =>
            {
                if (exiting || retryingEmpty) return;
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
                scanned = true;
                openSettings?.ShowSnapshot(snapshot);
                EvaluateReadings(UpdateIndicators());
            }
        }
        catch (OperationCanceledException) when (exiting) { }
        finally
        {
            polling = false;
            openSettings?.SetScanning(false);
            if (exiting)
                base.ExitThreadCore();
            else if (retryingEmpty)
            {
                refreshPending = false;
                deviceTimer.Stop();
                pollTimer.Interval = 10_000;
                pollTimer.Start();
            }
            else if (refreshPending)
            {
                refreshPending = false;
                dispatcher.BeginInvoke(RequestRefresh);
            }
            else
            {
                pollTimer.Interval = preferences.IntervalSeconds * 1000;
                pollTimer.Start();
            }
        }
    }

    private async void CheckUpdates(bool manual)
    {
        if (exiting || updating) return;
        updating = true;
        var cancellation = stop.Token;
        tray.SetUpdateMenu("Проверка обновлений…", enabled: false);
        try
        {
            bool installed = AppSettings.IsInstalledCopy(Application.ExecutablePath);
            availableUpdate = await GitHubUpdates.CheckAsync(installed, cancellation);
            if (exiting) return;
            if (availableUpdate is not { } release)
            {
                if (manual) MessageBox.Show($"Версия {GitHubUpdates.CurrentVersion} актуальна.", "BatteryMonitor");
                return;
            }

            bool notify = release.Version != lastNotifiedUpdate;
            lastNotifiedUpdate = release.Version;
            if (!manual)
            {
                if (notify) tray.NotifyUpdate(release.Version);
                return;
            }

            string mode = installed ? "Установленная копия обновится через MSI."
                : "Портативная копия обновится в своей папке.";
            if (MessageBox.Show($"Доступна версия {release.Version}.\n{mode}\n\nСкачать и перезапустить BatteryMonitor?",
                    "BatteryMonitor — обновление", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes || exiting) return;

            tray.SetUpdateMenu("Загрузка обновления…", enabled: false);
            await AppUpdateInstaller.StartAsync(release, cancellation);
            if (!exiting) ExitThread();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            if (manual && !exiting) MessageBox.Show("GitHub не ответил вовремя. Повторите попытку.", "BatteryMonitor");
        }
        catch (Exception ex) when (AppUpdateInstaller.IsUpdateError(ex))
        {
            if (manual && !exiting) MessageBox.Show(ex.Message, "BatteryMonitor — обновление",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            updating = false;
            if (!exiting) tray.SetUpdateMenu(availableUpdate is { } update
                ? $"Установить обновление {update.Version}…" : "Проверить обновления…", enabled: true);
        }
    }

    private void ShowSettings()
    {
        if (exiting) return;
        if (openSettings is not null)
        {
            openSettings.Activate();
            return;
        }

        using var dialog = new SettingsDialog(preferences, snapshot, monitor.Plugins, RequestRefresh, polling || !scanned);
        openSettings = dialog;
        dialog.Shown += (_, _) =>
        {
            if (!scanned && !polling) RequestRefresh();
        };
        DialogResult result;
        try { result = dialog.ShowDialog(); }
        finally { openSettings = null; }
        if (exiting) return;

        if (result == DialogResult.OK)
        {
            preferences = dialog.Preferences;
            pollTimer.Interval = preferences.IntervalSeconds * 1000;
        }

        exitIfEmptyAfterSettings = true;
        bool hasReadings = UpdateIndicators();
        if (polling) return;
        if (!scanned)
        {
            RequestRefresh();
            return;
        }

        EvaluateReadings(hasReadings);
        if (!exiting && result == DialogResult.OK) RequestRefresh();
    }

    private bool UpdateIndicators()
    {
        var visible = snapshot.Devices.Where(status =>
            status.Reading is not null && !preferences.HiddenDevices.Contains(status.Id)).ToArray();
        tray.Update(visible);
        widget.Publish(visible.Select(status =>
            new WidgetDevice(status.Name, status.Reading!.Percent, status.Reading.Charging)).ToArray());
        return visible.Length != 0;
    }

    private void EvaluateReadings(bool hasReadings)
    {
        if (hasReadings)
        {
            hasShownReadings = true;
            retryingEmpty = false;
            if (!updateTimer.Enabled)
            {
                updateTimer.Start();
                CheckUpdates(manual: false);
            }
        }
        else if (openSettings is not null)
        {
            retryingEmpty = false;
        }
        else if (refreshPending && (exitIfEmptyAfterSettings || !hasShownReadings))
        {
            // A settings change or a new connection still needs to be scanned.
            retryingEmpty = false;
            return;
        }
        else if (exitIfEmptyAfterSettings || !hasShownReadings || retryingEmpty)
        {
            ExitThread();
        }
        else
        {
            retryingEmpty = true;
        }
        exitIfEmptyAfterSettings = false;
    }

    protected override void ExitThreadCore()
    {
        if (exiting) return;
        exiting = true;
        pollTimer.Stop();
        deviceTimer.Stop();
        updateTimer.Stop();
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
            settingsRegistration.Unregister(null);
            monitor.DevicesChanged -= OnDevicesChanged;
            pollTimer.Dispose();
            deviceTimer.Dispose();
            updateTimer.Dispose();
            widget.Dispose();
            tray.Dispose();
            dispatcher.Dispose();
            stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
