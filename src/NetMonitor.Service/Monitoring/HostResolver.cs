using System.Net;
using System.Threading.Channels;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Monitoring;

/// <summary>Resolves host names for newly seen remote addresses in the background (bounded queue, two workers).</summary>
internal sealed class HostResolver : IDisposable
{
    private readonly UsageStore _store;
    private readonly Channel<(long Id, string Ip)> _queue =
        Channel.CreateBounded<(long, string)>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _cts = new();

    public HostResolver(UsageStore store)
    {
        _store = store;
        for (var i = 0; i < 2; i++)
            _ = Task.Run(WorkAsync);
    }

    public bool Enabled { get; init; } = true;

    public void Enqueue(long hostId, string ip)
    {
        if (Enabled)
            _queue.Writer.TryWrite((hostId, ip));
    }

    private async Task WorkAsync()
    {
        try
        {
            await foreach (var (id, ip) in _queue.Reader.ReadAllAsync(_cts.Token))
            {
                var name = await ResolveAsync(ip, TimeSpan.FromSeconds(3), _cts.Token);
                if (name is not null)
                    _store.SetHostName(id, name);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static async Task<string?> ResolveAsync(string ip, TimeSpan timeout, CancellationToken cancel)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            cts.CancelAfter(timeout);
            var entry = await Dns.GetHostEntryAsync(ip, cts.Token);
            return string.IsNullOrEmpty(entry.HostName) || entry.HostName == ip ? null : entry.HostName;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _queue.Writer.TryComplete();
    }
}
