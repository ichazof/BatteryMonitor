using System.IO.Pipes;
using System.Text.Json;

namespace BatteryMonitor;

internal sealed class WidgetPublisher : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task server;
    private byte[] payload = "null"u8.ToArray();

    public WidgetPublisher() => server = RunAsync(stop.Token);

    public void Publish(WidgetDevice[] devices) =>
        Volatile.Write(ref payload, JsonSerializer.SerializeToUtf8Bytes(new WidgetSnapshot(devices)));

    private async Task RunAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(WidgetSnapshot.PipeName, PipeDirection.Out, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                await pipe.WriteAsync(Volatile.Read(ref payload), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { await Task.Delay(1000, cancellation).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        server.GetAwaiter().GetResult();
        stop.Dispose();
    }
}
