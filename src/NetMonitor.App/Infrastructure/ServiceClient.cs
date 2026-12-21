using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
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

    private static readonly SemaphoreSlim s_prompt = new(1, 1);

    /// <summary>The settings password, kept in memory after the user enters it and sent with changes.</summary>
    public static string? Password { get; set; }

    /// <summary>Asks the user for the settings password (message explains why); null when they cancel.</summary>
    public static Func<string, Task<string?>>? PromptPassword { get; set; }

    public async Task<Response> SendAsync(Request request, CancellationToken cancel = default)
    {
        var attach = Ops.NeedsPassword(request.Op);
        while (true)
        {
            var sent = Password;
            if (attach)
                request.Password = sent;
            var response = await SendOnceAsync(request, cancel);
            if (!response.Locked || !attach || PromptPassword is null)
                return response;
            await s_prompt.WaitAsync(cancel);
            try
            {
                // Another request may have asked while this one waited.
                if (Password != sent)
                    continue;
                var entered = await PromptPassword(sent is null
                    ? "NetMonitor's settings are locked. Enter the password to make this change."
                    : "That password isn't right. Try again.");
                if (entered is null)
                    return response;
                Password = entered;
            }
            finally
            {
                s_prompt.Release();
            }
        }
    }

    private async Task<Response> SendOnceAsync(Request request, CancellationToken cancel)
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

                    request.IdleSeconds = UserIdleSeconds();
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

    /// <summary>Seconds since the last mouse or keyboard input in this session, so the service can spot uploads while the user is away.</summary>
    private static int UserIdleSeconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
            return -1;
        return (int)(unchecked((uint)Environment.TickCount - info.Time) / 1000);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public void Dispose() => Reset();
}
