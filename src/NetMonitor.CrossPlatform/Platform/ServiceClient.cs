using System.IO;
using System.Net.Sockets;

using System.Text;
using System.Text.Json;
using NetMonitor.Core;

namespace NetMonitor.App.Infrastructure;

/// <summary>Request/response client for the NetMonitor service pipe. Reconnects transparently.</summary>
public sealed class ServiceClient : IDisposable
{
    public const string NotRunningMessage = "The NetMonitor service is not running.";

    private readonly SemaphoreSlim _gate = new(1, 1);
    public static string SocketPath { get; set; } =
        Environment.GetEnvironmentVariable("NETMONITOR_SOCKET") is { Length: > 0 } custom ? custom : NetMonitor.Shared.Wire.DefaultSocket;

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
                bool sent = false;
                try
                {
                    using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    connect.CancelAfter(TimeSpan.FromSeconds(1));
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), connect.Token);
                    await using var stream = new NetworkStream(socket, ownsSocket: false);
                    request.IdleSeconds = LinuxDesktop.IdleSeconds();
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, 16384, leaveOpen: true);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true);
                    writer.NewLine = "\n";
                    sent = true;
                    await writer.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJson.Default.Request));
                    await writer.FlushAsync(cancel);
                    var line = await reader.ReadLineAsync(cancel) ?? throw new IOException("The service closed the connection.");
                    return JsonSerializer.Deserialize(line, ProtocolJson.Default.Response) ?? Response.Fail("Invalid response");
                }
                catch (UnauthorizedAccessException)
                {
                    return Response.Fail("Access denied. Add your user to the netmonitor group and sign in again.");
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
                {
                    return Response.Fail("Access denied. Add your user to the netmonitor group and sign in again.");
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                    return Response.Fail(NotRunningMessage);
                }
                catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or ObjectDisposedException or InvalidOperationException)
                {
                    // Do not repeat a change that may already have reached the service.
                    if (sent && !IsReadOnly(request.Op))
                        return Response.Fail("The connection to the NetMonitor service was interrupted.");
                }
            }
            return Response.Fail(NotRunningMessage);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsReadOnly(string op) => op is Ops.Live or Ops.Apps or Ops.Series or Ops.AppUsage or
        Ops.HostUsage or Ops.Alerts or Ops.Devices or Ops.GetSettings or Ops.GeoStatus or Ops.Map or
        Ops.AppStarts or Ops.DataUsage or Ops.Connections or Ops.ConnectionHistory or Ops.Protection or
        Ops.TrafficTypes or Ops.Totals or Ops.Firewall or Ops.Blocked or Ops.NetworkUsage;

    public void Dispose() { }
}
