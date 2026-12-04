using System.Net.Http;
using System.Text.Json;

namespace BatteryMonitor;

internal sealed class PluginDialog : Form
{
    private readonly DevicePluginStore store;
    private readonly Action changed;
    private readonly ListBox available = new() { Dock = DockStyle.Fill, AccessibleName = "Доступные плагины" };
    private readonly ListBox installed = new() { Dock = DockStyle.Fill, AccessibleName = "Установленные плагины" };
    private readonly Label catalogStatus = new() { AutoSize = true };
    private readonly Label description = new() { AutoSize = true };
    private readonly TextBox link = new() { Dock = DockStyle.Fill, AccessibleName = "Ссылка GitHub" };
    private readonly Button add = new() { Text = "Установить…", AutoSize = true };
    private readonly Button refresh = new() { Text = "Обновить список", AutoSize = true };
    private readonly Button download = new() { Text = "Загрузить…", AutoSize = true };
    private readonly Button remove = new() { Text = "Удалить", AutoSize = true };
    private readonly CancellationTokenSource closed = new();
    private PluginCatalogSnapshot catalog = new([], false);
    private InstalledPlugin[] local = [];
    private bool busy;

    public PluginDialog(DevicePluginStore store, Action changed)
    {
        this.store = store;
        this.changed = changed;
        Text = "BatteryMonitor — плагины устройств";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 430);
        MinimumSize = new Size(520, 390);
        MinimizeBox = false;
        ShowInTaskbar = false;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var catalogTab = new TabPage("Каталог");
        var installedTab = new TabPage("Установленные");
        var linkTab = new TabPage("По ссылке");
        tabs.TabPages.AddRange([catalogTab, installedTab, linkTab]);

        var catalogLayout = CreateLayout(4);
        catalogLayout.RowStyles.Add(new(SizeType.AutoSize));
        catalogLayout.RowStyles.Add(new(SizeType.Percent, 100));
        catalogLayout.RowStyles.Add(new(SizeType.AutoSize));
        catalogLayout.RowStyles.Add(new(SizeType.AutoSize));
        catalogLayout.Controls.Add(catalogStatus, 0, 0);
        catalogLayout.Controls.Add(available, 0, 1);
        catalogLayout.Controls.Add(description, 0, 2);
        catalogLayout.Controls.Add(Actions(add, refresh), 0, 3);
        catalogTab.Controls.Add(catalogLayout);

        var installedLayout = CreateLayout(2);
        installedLayout.RowStyles.Add(new(SizeType.Percent, 100));
        installedLayout.RowStyles.Add(new(SizeType.AutoSize));
        installedLayout.Controls.Add(installed, 0, 0);
        installedLayout.Controls.Add(Actions(remove), 0, 1);
        installedTab.Controls.Add(installedLayout);

        var linkLayout = CreateLayout(4);
        linkLayout.RowStyles.Add(new(SizeType.AutoSize));
        linkLayout.RowStyles.Add(new(SizeType.AutoSize));
        linkLayout.RowStyles.Add(new(SizeType.AutoSize));
        linkLayout.RowStyles.Add(new(SizeType.Percent, 100));
        linkLayout.Controls.Add(new Label { Text = "Прямая ссылка на .json из GitHub Releases", AutoSize = true }, 0, 0);
        linkLayout.Controls.Add(link, 0, 1);
        linkLayout.Controls.Add(Actions(download), 0, 2);
        linkTab.Controls.Add(linkLayout);
        link.PlaceholderText = "https://github.com/owner/repo/releases/download/v1/plugin.json";

        var layout = CreateLayout(2);
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var close = new Button { Text = "Закрыть", AutoSize = true, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(tabs, 0, 0);
        layout.Controls.Add(new FlowLayoutPanel
        {
            AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Controls = { close }
        }, 0, 1);
        Controls.Add(layout);

        available.SelectedIndexChanged += (_, _) => UpdateActions();
        installed.SelectedIndexChanged += (_, _) => UpdateActions();
        installed.DoubleClick += (_, _) =>
        {
            if (installed.SelectedItem is not InstalledPlugin plugin) return;
            link.Text = plugin.Source;
            tabs.SelectedTab = linkTab;
        };
        add.Click += async (_, _) =>
        {
            if (available.SelectedItem is CatalogRow row)
                await InstallAsync(token => PluginCatalog.GetPluginAsync(row.Entry, catalog.Online, token));
        };
        download.Click += async (_, _) =>
            await InstallAsync(token => DevicePluginStore.DownloadAsync(link.Text.Trim(), token));
        refresh.Click += async (_, _) => await RefreshAsync();
        remove.Click += Remove;
        CancelButton = close;
        Shown += async (_, _) =>
        {
            ReloadLocal();
            catalog = PluginCatalog.BuiltIn();
            RenderCatalog();
            await RefreshAsync();
        };
        UpdateActions();
    }

    private static TableLayoutPanel CreateLayout(int count)
    {
        var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = count, Padding = new Padding(12), Dock = DockStyle.Fill };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        return layout;
    }

    private static FlowLayoutPanel Actions(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private async Task RefreshAsync()
    {
        SetBusy(true);
        catalogStatus.Text = "Загружаю каталог GitHub…";
        try
        {
            var result = await PluginCatalog.FetchAsync(closed.Token);
            if (IsDisposed || closed.IsCancellationRequested) return;
            catalog = result;
            RenderCatalog();
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        finally
        {
            if (!IsDisposed && !closed.IsCancellationRequested) SetBusy(false);
        }
    }

    private void RenderCatalog()
    {
        string? selected = (available.SelectedItem as CatalogRow)?.Entry.Id;
        available.BeginUpdate();
        try
        {
            available.Items.Clear();
            foreach (var entry in catalog.Entries)
            {
                bool configured = local.Any(plugin => plugin.Manifest.Id == entry.Id);
                int index = available.Items.Add(new CatalogRow(entry, configured));
                if (entry.Id == selected) available.SelectedIndex = index;
            }
            if (available.SelectedIndex < 0 && available.Items.Count > 0) available.SelectedIndex = 0;
        }
        finally { available.EndUpdate(); }
        catalogStatus.Text = catalog.Online ? "Каталог GitHub" : "Встроенная копия каталога";
        UpdateActions();
    }

    private void ReloadLocal()
    {
        try
        {
            local = store.List();
            installed.Items.Clear();
            installed.Items.AddRange(local);
        }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex)) { ShowError(ex.Message); }
        RenderCatalog();
    }

    private async Task InstallAsync(Func<CancellationToken, Task<InstalledPlugin>> load)
    {
        SetBusy(true);
        try
        {
            var plugin = await load(closed.Token);
            if (IsDisposed || closed.IsCancellationRequested) return;
            var manifest = plugin.Manifest;
            string detail = manifest.Hid is { } hid
                ? $"{hid.VendorId:X4}:{hid.ProductId:X4} · HID {hid.Usage:X8}" +
                    (hid.Operation == "exchange" ? "\n\nПлагин отправляет устройству HID-команду. Проверьте источник перед установкой." : "")
                : manifest.Gatt is { } gatt ? $"Bluetooth LE · {gatt.DeviceName}" : "Профиль встроенного провайдера";
            bool exists = local.Any(current => current.Manifest.Id == manifest.Id);
            var prompt = $"{manifest.Name}\n{detail}\n\n{plugin.Source}\n\n" +
                (exists ? "Обновить установленный плагин?" : "Установить плагин?");
            if (MessageBox.Show(this, prompt, "Плагин BatteryMonitor", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes ||
                IsDisposed || closed.IsCancellationRequested) return;
            store.Install(plugin);
            ReloadLocal();
            changed();
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (OperationCanceledException) { ShowError("GitHub не ответил вовремя."); }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex) ||
            ex is HttpRequestException or JsonException or FormatException)
        {
            ShowError(ex.Message);
        }
        finally
        {
            if (!IsDisposed && !closed.IsCancellationRequested) SetBusy(false);
        }
    }

    private void Remove(object? sender, EventArgs e)
    {
        if (installed.SelectedItem is not InstalledPlugin plugin) return;
        try
        {
            store.Remove(plugin);
            ReloadLocal();
            changed();
        }
        catch (Exception ex) when (BatteryMonitorService.IsDeviceError(ex)) { ShowError(ex.Message); }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        UpdateActions();
    }

    private void UpdateActions()
    {
        var row = available.SelectedItem as CatalogRow;
        description.Text = row?.Entry.Description ?? "";
        add.Text = row is { IsInstalled: true } ? "Обновить плагин…" : "Установить…";
        add.Enabled = !busy && row is not null;
        refresh.Enabled = !busy;
        download.Enabled = link.Enabled = !busy;
        remove.Enabled = !busy && installed.SelectedItem is InstalledPlugin;
    }

    private void ShowError(string message)
    {
        if (!IsDisposed && !closed.IsCancellationRequested)
            MessageBox.Show(this, message, "Плагины BatteryMonitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        closed.Cancel();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) closed.Dispose();
        base.Dispose(disposing);
    }

    private sealed record CatalogRow(CatalogEntry Entry, bool IsInstalled)
    {
        public override string ToString() =>
            Entry.Name + (IsInstalled ? " · установлен" : Entry.Included ? " · в комплекте" : "");
    }
}
