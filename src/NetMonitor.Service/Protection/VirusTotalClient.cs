using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using NetMonitor.Core;
using NetMonitor.Service.Monitoring;
using NetMonitor.Service.Storage;

namespace NetMonitor.Service.Protection;

/// <summary>
/// Looks up app file hashes on VirusTotal with the user's own API key. Only the SHA-256 is sent, never the file.
/// Requests are spaced for the free tier (4 per minute, 500 per day).
/// </summary>
internal sealed class VirusTotalClient : IDisposable
{
    public const int AlertThreshold = 3;
    private static readonly TimeSpan Spacing = TimeSpan.FromSeconds(15.5);
    private static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(30);
    private const int DailyLimit = 480;

    private readonly UsageStore _store;
    private readonly AppFileChecker _files;
    private readonly Func<ServiceSettings> _settings;
    private readonly HttpClient _http = new() { BaseAddress = new Uri("https://www.virustotal.com/api/v3/"), Timeout = TimeSpan.FromSeconds(30) };
    private readonly ConcurrentQueue<string> _manual = new();
    private readonly ConcurrentQueue<string> _auto = new();
    private readonly ConcurrentDictionary<string, byte> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private DateTime _lastRequest = DateTime.MinValue;
    private DateOnly _day;
    private int _today;
    private string? _rejectedKey;

    public VirusTotalClient(UsageStore store, AppFileChecker files, Func<ServiceSettings> settings)
    {
        _store = store;
        _files = files;
        _settings = settings;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor (open source)");
        files.Checked += (key, _) => EnqueueIfNew(key);
        _ = Task.Run(LoopAsync);
    }

    private string? ApiKey => _settings().VirusTotalApiKey is { Length: > 0 } key && key != _rejectedKey ? key : null;

    public bool IsPending(string key) => _pending.ContainsKey(key);

    /// <summary>Queues apps that were never looked up (after a file check, or when a key is added).</summary>
    public void EnqueueIfNew(string key)
    {
        if (!_settings().VirusTotalAuto || ApiKey is null)
            return;
        if (_store.App(key) is not { Sha256: not null, Path: { } path } app || AppFileChecker.IsWindowsFile(path))
            return;
        if (app.VtCheckedAt == 0 || DateTimeOffset.FromUnixTimeSeconds(app.VtCheckedAt) < DateTimeOffset.UtcNow - RecheckAfter)
            Enqueue(key, manual: false);
    }

    public void EnqueueAll()
    {
        foreach (var app in _store.Apps())
            EnqueueIfNew(app.Key);
    }

    public void Enqueue(string key, bool manual)
    {
        if (!_pending.TryAdd(key, 0))
            return;
        (manual ? _manual : _auto).Enqueue(key);
        _signal.Release();
    }

    private async Task LoopAsync()
    {
        var cancel = _cts.Token;
        try
        {
            while (true)
            {
                await _signal.WaitAsync(cancel);
                if (!_manual.TryDequeue(out var key) && !_auto.TryDequeue(out key))
                    continue;
                var retry = false;
                try
                {
                    retry = await LookupAsync(key, cancel);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warn($"VirusTotal lookup for {key} failed: {ex.GetType().Name} {ex.Message}");
                }
                if (retry)
                {
                    _auto.Enqueue(key);
                    _signal.Release();
                }
                else
                {
                    _pending.TryRemove(key, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Returns true when the lookup should be retried later (quota reached).</summary>
    private async Task<bool> LookupAsync(string key, CancellationToken cancel)
    {
        if (await Task.Run(() => _files.Check(key), cancel) is not { } sha || _store.App(key) is not { } app)
            return false;
        if (ApiKey is not { } apiKey)
        {
            _store.SetVirusTotal(key, sha, null, 0, 0, _settings().VirusTotalApiKey is null
                ? "Add your VirusTotal API key in Settings > Protect" : "VirusTotal rejected the API key");
            return false;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != _day)
            (_day, _today) = (today, 0);
        if (_today >= DailyLimit)
        {
            _store.SetVirusTotal(key, sha, null, 0, 0, "Daily VirusTotal limit reached; try again tomorrow");
            return false;
        }
        var wait = _lastRequest + Spacing - DateTime.UtcNow;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, cancel);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"files/{sha}");
        request.Headers.Add("x-apikey", apiKey);
        using var response = await _http.SendAsync(request, cancel);
        _lastRequest = DateTime.UtcNow;
        _today++;
        var now = ByteFormat.UnixNow();
        switch (response.StatusCode)
        {
            case HttpStatusCode.OK:
                var (malicious, total) = ParseStats(await response.Content.ReadAsStringAsync(cancel));
                _store.SetVirusTotal(key, sha, malicious, total, now, null);
                if (malicious >= AlertThreshold && _store.GetState("vt.alert." + sha) is null)
                {
                    _store.SetState("vt.alert." + sha, now.ToString());
                    _store.AddAlert(AlertKinds.VirusTotal, $"{app.Name} is flagged by {malicious} of {total} antivirus engines",
                        $"VirusTotal results for its file (SHA-256 {sha[..16]}…). Block it on the Firewall Protect tab if you don't trust it. {app.Path}",
                        key);
                }
                break;
            case HttpStatusCode.NotFound:
                _store.SetVirusTotal(key, sha, null, 0, now, "Not known to VirusTotal");
                break;
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                _rejectedKey = apiKey;
                _store.SetVirusTotal(key, sha, null, 0, 0, "VirusTotal rejected the API key");
                Log.Warn("VirusTotal rejected the API key");
                break;
            case HttpStatusCode.TooManyRequests:
                _store.SetVirusTotal(key, sha, null, 0, 0, "VirusTotal quota reached; will retry");
                _lastRequest = DateTime.UtcNow + TimeSpan.FromSeconds(60);
                return true;
            default:
                _store.SetVirusTotal(key, sha, null, 0, 0, $"VirusTotal error {(int)response.StatusCode}");
                break;
        }
        return false;
    }

    private static (int Malicious, int Total) ParseStats(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || !data.TryGetProperty("attributes", out var attributes) ||
            !attributes.TryGetProperty("last_analysis_stats", out var stats))
            return (0, 0);
        int Get(string name) => stats.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
        var malicious = Get("malicious");
        return (malicious, malicious + Get("suspicious") + Get("undetected") + Get("harmless"));
    }

    /// <summary>Called when settings are saved: a new key gets another chance and unchecked apps are queued.</summary>
    public void OnSettingsChanged()
    {
        if (_settings().VirusTotalApiKey != _rejectedKey)
            _rejectedKey = null;
        EnqueueAll();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _http.Dispose();
    }
}
