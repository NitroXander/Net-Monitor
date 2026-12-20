using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using NetMonitor.Core;

namespace NetMonitor.App.Infrastructure;

/// <summary>Request/response client for the NetMonitor service pipe. Reconnects transparently.</summary>
public sealed class ServiceClient : IDisposable
{
    public const string NotRunningMessage = "The NetMonitor service is not running.";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public async Task<Response> SendAsync(Request request, CancellationToken cancel = default)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (_pipe is not { IsConnected: true })
                        await ConnectAsync(cancel);

                    await _writer!.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJson.Default.Request));
                    await _writer.FlushAsync(cancel);
                    var line = await _reader!.ReadLineAsync(cancel) ?? throw new IOException("Pipe closed");
                    return JsonSerializer.Deserialize(line, ProtocolJson.Default.Response) ?? Response.Fail("Invalid response");
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidOperationException)
                {
                    Reset();
                }
            }
            return Response.Fail(NotRunningMessage);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ConnectAsync(CancellationToken cancel)
    {
        Reset();
        var pipe = new NamedPipeClientStream(".", Ipc.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(500, cancel);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
        _pipe = pipe;
        _reader = new StreamReader(pipe, Encoding.UTF8, false, 16384, leaveOpen: true);
        _writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true);
    }

    private void Reset()
    {
        // Disposing the writer flushes buffered text, which throws once the service has gone away.
        static void Quietly(IDisposable? disposable)
        {
            try { disposable?.Dispose(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }

        Quietly(_reader);
        Quietly(_writer);
        Quietly(_pipe);
        _reader = null;
        _writer = null;
        _pipe = null;
    }

    public void Dispose() => Reset();
}
