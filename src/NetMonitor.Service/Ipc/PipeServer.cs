using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NetMonitor.Core;

namespace NetMonitor.Service.Ipc;

/// <summary>Line-delimited JSON request/response server on a local named pipe.</summary>
internal sealed class PipeServer : IDisposable
{
    private const int Listeners = 4;
    private const int MaxInstances = 8;

    private readonly Func<Request, CancellationToken, Task<Response>> _handler;
    private readonly CancellationTokenSource _cts = new();

    public PipeServer(Func<Request, CancellationToken, Task<Response>> handler) => _handler = handler;

    public void Start()
    {
        for (var i = 0; i < Listeners; i++)
            _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var cancel = _cts.Token;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await using var pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(cancel);
                await ServeAsync(pipe, cancel);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
            }
            catch (Exception ex)
            {
                Log.Error("Pipe connection failed", ex);
                await Task.Delay(500, CancellationToken.None);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancel)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
        await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 16384, leaveOpen: true);

        while (await reader.ReadLineAsync(cancel) is { } line)
        {
            Response response;
            Request? request = null;
            try
            {
                request = JsonSerializer.Deserialize(line, ProtocolJson.Default.Request);
                response = request is null ? Response.Fail("Empty request") : await _handler(request, cancel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only the operation name: requests can carry the settings password.
                Log.Error($"Request failed: {request?.Op ?? "(unreadable)"}", ex);
                response = Response.Fail(string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(response, ProtocolJson.Default.Response));
            await writer.FlushAsync(cancel);
        }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            Core.Ipc.PipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public void Dispose() => _cts.Cancel();
}
