using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Windows.Widgets;
using Microsoft.Windows.Widgets.Providers;

namespace BatteryMonitor.Widgets;

internal sealed class BatteryWidgetProvider : IWidgetProvider, IDisposable
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(5);
    private readonly object gate = new();
    private readonly Dictionary<string, WidgetInstance> widgets = [];
    private readonly ManualResetEvent empty = new(false);
    private readonly Timer timer;
    private readonly string template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "BatteryCard.json"));
    private int updating;

    public BatteryWidgetProvider() => timer = new Timer(state => _ = UpdateAsync());

    public void CreateWidget(WidgetContext context) => Schedule(context, active: null);
    public void Activate(WidgetContext context) => Schedule(context, active: true);
    public void OnWidgetContextChanged(WidgetContextChangedArgs args) => Schedule(args.WidgetContext, active: null);

    public void Deactivate(string widgetId)
    {
        lock (gate)
        {
            if (widgets.TryGetValue(widgetId, out var widget))
            {
                widget.Active = false;
                widget.Pending = false;
            }
            if (!widgets.Values.Any(widget => widget.Active || widget.Pending))
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        lock (gate)
        {
            widgets.Remove(widgetId);
            if (widgets.Count == 0) empty.Set();
        }
    }

    public void OnActionInvoked(WidgetActionInvokedArgs args) { }

    private void Schedule(WidgetContext context, bool? active)
    {
        lock (gate)
        {
            if (!widgets.TryGetValue(context.Id, out var widget))
            {
                widget = new WidgetInstance();
                widgets.Add(context.Id, widget);
                empty.Reset();
            }
            widget.Size = context.Size;
            if (active.HasValue) widget.Active = active.Value;
            widget.LastData = null;
            widget.Pending = true;
            widget.Revision++;
            timer.Change(TimeSpan.Zero, Refresh);
        }
    }

    private async Task UpdateAsync()
    {
        if (Interlocked.Exchange(ref updating, 1) != 0) return;
        try
        {
            (string Id, WidgetSize Size, int Revision)[] targets;
            lock (gate)
            {
                targets = widgets.Where(pair => pair.Value.Active || pair.Value.Pending)
                    .Select(pair => (pair.Key, pair.Value.Size, pair.Value.Revision)).ToArray();
                if (targets.Length == 0)
                {
                    timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    return;
                }
            }

            var snapshot = await ReadSnapshotAsync().ConfigureAwait(false);
            foreach (var target in targets)
            {
                string data = WidgetCard.CreateData(snapshot, target.Size == WidgetSize.Small);
                lock (gate)
                {
                    if (!widgets.TryGetValue(target.Id, out var widget) || widget.Revision != target.Revision ||
                        (!widget.Active && !widget.Pending)) continue;
                    if (widget.LastData == data)
                    {
                        widget.Pending = false;
                        continue;
                    }
                }

                WidgetManager.GetDefault().UpdateWidget(new WidgetUpdateRequestOptions(target.Id)
                {
                    Template = template,
                    Data = data,
                    IsPlaceholderContent = snapshot is null
                });

                lock (gate)
                {
                    if (widgets.TryGetValue(target.Id, out var widget) && widget.Revision == target.Revision)
                    {
                        widget.LastData = data;
                        widget.Pending = false;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException)
        {
            Trace.TraceWarning(ex.Message);
        }
        finally { Volatile.Write(ref updating, 0); }
    }

    internal static async Task<WidgetSnapshot?> ReadSnapshotAsync()
    {
        using var pipe = new NamedPipeClientStream(".", WidgetSnapshot.PipeName, PipeDirection.In,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(750);
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<WidgetSnapshot>(pipe, cancellationToken: timeout.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void WaitUntilRemoved() => empty.WaitOne();

    public void Dispose()
    {
        timer.Dispose();
        empty.Dispose();
    }

    private sealed class WidgetInstance
    {
        public int Revision { get; set; }
        public WidgetSize Size { get; set; }
        public bool Active { get; set; }
        public bool Pending { get; set; }
        public string? LastData { get; set; }
    }
}
