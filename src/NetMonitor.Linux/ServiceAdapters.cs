using System.Text.Json;
using Microsoft.Data.Sqlite;
using NetMonitor.Core;
using NetMonitor.Linux;
using NetMonitor.Service.Capture;
using NetMonitor.Service.Monitoring;
using NetMonitor.Service.Storage;
using NetMonitor.Shared;

namespace NetMonitor.Service.Ipc
{
    // The Linux daemon serves the runtime through its own Unix domain socket.
    internal sealed class PipeServer(Func<NetMonitor.Core.Request, CancellationToken, Task<NetMonitor.Core.Response>> handler) : IDisposable
    {
        public Func<NetMonitor.Core.Request, CancellationToken, Task<NetMonitor.Core.Response>> Handler { get; } = handler;
        public void Start() { }
        public void Dispose() { }
    }
}

namespace NetMonitor.Service
{
    internal sealed partial class ServiceRuntime
    {
        public async Task<NetMonitor.Core.Response> HandleLinuxAsync(NetMonitor.Core.Request request, CancellationToken cancel)
        {
            if (request.Op == Ops.SetSettings && request.Settings is { } settings)
            {
                if (settings.BlockedDomains is null || settings.BlockedCountries is null ||
                    settings.BlockedDomains.Any(d => d is null) || settings.BlockedCountries.Any(c => c is null))
                    return NetMonitor.Core.Response.Fail("Invalid settings.");
            }
            if (request.Op is Ops.Series or Ops.AppUsage or Ops.HostUsage or Ops.Map or Ops.AppStarts or
                Ops.ConnectionHistory or Ops.Blocked or Ops.NetworkUsage or Ops.TrafficTypes or Ops.Totals)
            {
                if (request.From < 0 || request.To < 0 || request.From > 253402300000L || request.To > 253402300000L)
                    return NetMonitor.Core.Response.Fail("Invalid time range.");
            }
            if (request.Op == Ops.Connections)
            {
                var response = await _pipe.Handler(request, cancel);
                if (response.Ok && response.Connections is { } connections)
                    AddOpenSockets(connections);
                return response;
            }
            return await _pipe.Handler(request, cancel);
        }

        /// <summary>Includes connected sockets that have not transferred data recently.</summary>
        private void AddOpenSockets(List<ConnectionInfo> connections)
        {
            var table = LinuxPlatform.Scanner.Refresh(maxAgeMs: 1000);
            var apps = _store.Apps().ToDictionary(a => a.Key, StringComparer.Ordinal);
            var existing = new HashSet<(string, string, int, string)>(
                connections.Select(c => (c.AppKey, c.Ip, c.RemotePort, c.Protocol)));
            var now = ByteFormat.UnixNow();
            foreach (var socket in table.All)
            {
                if (connections.Count >= 5000) break;
                if (socket.RemotePort == 0 || socket.Process is not { } process) continue;
                if (System.Net.IPAddress.IsLoopback(socket.Remote)) continue;
                if (apps.TryGetValue(process.Key, out var app) && app.Incognito) continue;
                var protocol = socket.Protocol == 6 ? "TCP" : "UDP";
                var ip = socket.Remote.ToString();
                if (!existing.Add((process.Key, ip, socket.RemotePort, protocol))) continue;
                var identity = LinuxPlatform.Identity(process);
                connections.Add(new ConnectionInfo
                {
                    AppKey = process.Key,
                    AppName = app?.Name ?? identity.Name,
                    AppPath = identity.Path,
                    Ip = ip,
                    Domain = LinuxPlatform.Dns?.DomainOf(ip),
                    Country = _geo.Lookup(socket.Remote),
                    RemotePort = socket.RemotePort,
                    LocalPort = socket.LocalPort,
                    Protocol = protocol,
                    First = now,
                    Last = now,
                    Active = socket.State == "Established" || socket.State == "Connected"
                });
            }
        }
    }

    internal static class ServiceUpdater
    {
        private static int _busy;

        public static async Task<NetMonitor.Core.Response> ApplyAsync(NetMonitor.Core.Request request)
        {
            const string install = "/opt/netmonitor";
            if (!UpdatePackage.SameDirectory(AppContext.BaseDirectory, install) || InstalledService.ExecutablePath() is null)
                return NetMonitor.Core.Response.Fail("This NetMonitor service is not running as the installed Linux service.");
            if (request.AppKey is null || !UpdatePackage.SameDirectory(request.AppKey, install))
                return NetMonitor.Core.Response.Fail("The app and the installed NetMonitor service are in different folders.");
            var tag = request.Text;
            if (UpdatePackage.ParseVersion(tag) is not { } version || version <= UpdatePackage.CurrentVersion)
                return NetMonitor.Core.Response.Fail("The update must be newer than the installed version.");
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return NetMonitor.Core.Response.Fail("An update is already being installed.");

            string? stage = null;
            try
            {
                if (new DirectoryInfo(install).LinkTarget is not null)
                    throw new InvalidOperationException("The installation folder is a link, so NetMonitor cannot update it automatically.");
                Cleanup(install);
                stage = Path.Combine(install, UpdatePackage.StagingPrefix + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                var release = await UpdatePackage.GetReleaseAsync(tag!, timeout.Token);
                // Always download as the service; never open a user-supplied path with root privileges.
                var debian = release.AssetName.EndsWith(".deb", StringComparison.Ordinal);
                var package = Path.Combine(stage, debian ? "update.deb" : "update.tar.gz");
                await UpdatePackage.DownloadAsync(release, package, null, timeout.Token);
                UpdatePackage.Extract(package, Path.Combine(stage, "new"), release.Version);
                if (!debian) File.Delete(package);

                using var process = UpdateRunner.Start(stage, install, release.Version, service: true);
                var status = Path.Combine(stage, "status.txt");
                File.SetUnixFileMode(status, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                await process.WaitForExitAsync();
                if (process.ExitCode != 0)
                    throw new IOException("Could not start the update helper.");
                Log.Info($"Installing NetMonitor {release.Version}");
                return new NetMonitor.Core.Response { UpdateStatusPath = status };
            }
            catch (Exception ex)
            {
                Log.Error("Update failed", ex);
                if (stage is not null) UpdatePackage.TryDeleteDirectory(stage);
                Interlocked.Exchange(ref _busy, 0);
                return NetMonitor.Core.Response.Fail(ex is OperationCanceledException ? "Preparing the update timed out." : ex.Message);
            }
        }

        public static void Cleanup(string? install = null)
        {
            try
            {
                install ??= AppContext.BaseDirectory;
                foreach (var dir in Directory.EnumerateDirectories(install, UpdatePackage.StagingPrefix + "*"))
                {
                    if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromHours(1)) continue;
                    UpdatePackage.TryDeleteDirectory(dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warn("Could not clean up previous updates: " + ex.Message);
            }
        }
    }
}

namespace NetMonitor.Linux
{
    /// <summary>Moves data from the earlier Linux preview into the shared desktop database.</summary>
    internal static class LegacyMigration
    {
        public static void Run(string directory)
        {
            var path = Path.Combine(directory, "netmonitor.db");
            if (!File.Exists(path)) return;
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='state'";
                if (Convert.ToInt64(cmd.ExecuteScalar()) == 0) return;
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                cmd.ExecuteNonQuery();
            }

            var legacy = Path.Combine(directory, "netmonitor-preview.db");
            if (File.Exists(legacy))
                legacy = Path.Combine(directory, $"netmonitor-preview-{Guid.NewGuid():N}.db");
            File.Move(path, legacy);
            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(path + suffix)) File.Move(path + suffix, legacy + suffix);

            try
            {
                using var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                old.Open();
                using var store = new UsageStore(path);
                SavedState state = new();
                using (var cmd = old.CreateCommand())
                {
                    cmd.CommandText = "SELECT json FROM state WHERE id=1";
                    if (cmd.ExecuteScalar() is string json)
                        state = JsonSerializer.Deserialize(json, JsonContext.Default.SavedState) ?? new SavedState();
                }
                var now = ByteFormat.UnixNow();
                var apps = new Dictionary<string, long>(StringComparer.Ordinal);
                var hosts = new Dictionary<string, long>(StringComparer.Ordinal);
                long App(string key)
                {
                    if (apps.TryGetValue(key, out var id)) return id;
                    var name = state.Apps.GetValueOrDefault(key) ?? (key == "unknown" ? "Unknown" : Path.GetFileName(key));
                    return apps[key] = store.InsertApp(new AppIdentity(key, name, key.StartsWith('/') ? key : null), now);
                }
                long Host(string ip, string? host, string? country)
                {
                    if (hosts.TryGetValue(ip, out var id)) return id;
                    id = hosts[ip] = store.InsertHost(ip);
                    if (!string.IsNullOrEmpty(host)) store.SetHostDomain(id, host);
                    if (!string.IsNullOrEmpty(country)) store.SetHostCountry(id, country);
                    return id;
                }
                foreach (var key in state.Apps.Keys) App(key);
                foreach (var rule in state.Rules)
                {
                    App(rule.App);
                    var mode = rule.Inbound == Modes.Block && rule.Outbound == Modes.Block ? AppModes.Block
                        : rule.Inbound == Modes.Block ? AppModes.BlockInbound
                        : rule.Outbound == Modes.Block ? AppModes.BlockOutbound
                        : rule.Inbound == Modes.Local || rule.Outbound == Modes.Local ? AppModes.LocalOnly : AppModes.Allow;
                    if (rule.ExpiresAt > 0 && rule.ExpiresAt <= now) continue;
                    store.SetMode(rule.App, mode);
                    if (rule.ExpiresAt > 0) store.SetTemp(rule.App, rule.ExpiresAt, AppModes.Allow);
                    if (rule.DownloadLimit > 0) store.SetRateLimit(rule.App, true, rule.DownloadLimit);
                    if (rule.UploadLimit > 0) store.SetRateLimit(rule.App, false, rule.UploadLimit);
                }
                var s = state.Settings;
                store.SaveSettings(new ServiceSettings
                {
                    AskToConnect = s.AskToConnect,
                    RetentionDays = s.RetentionDays,
                    DailyLimitMb = s.DailyLimit / (1024 * 1024),
                    MonthlyLimitMb = s.MonthlyLimit / (1024 * 1024),
                    DataWarningPercent = s.WarningPercent,
                    DataResetDay = s.BillingDay,
                    DataExcludeLan = s.ExcludeLocal,
                    AlertOnNewApp = s.NotifyNewApps,
                    AlertUnusualTraffic = s.NotifyUnusualTraffic
                });
                store.SetState("firewall.enabled", s.FirewallEnabled ? "1" : "0");
                store.SetState("firewall.blockAll", s.BlockAll ? "1" : "0");

                using (var cmd = old.CreateCommand())
                {
                    cmd.CommandText = "SELECT minute, app, remote, country, local, host, rx, tx FROM usage ORDER BY minute";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var minute = r.GetInt64(0);
                        var rx = r.GetInt64(6);
                        var tx = r.GetInt64(7);
                        var app = App(r.GetString(1));
                        var host = Host(r.GetString(2), r.GetString(5), r.GetString(3));
                        store.WriteUsage(minute / 60, new() { [(app, host)] = new Counter { In = rx, Out = tx } });
                        var day = DateTimeOffset.FromUnixTimeSeconds(minute).ToLocalTime().ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                        store.AddPlanUsage(day, rx + tx, r.GetInt64(4) != 0 ? rx + tx : 0);
                    }
                }
                using (var cmd = old.CreateCommand())
                {
                    cmd.CommandText = "SELECT kind, message FROM alerts ORDER BY id";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var kind = r.GetString(0) switch
                        {
                            "new-app" => AlertKinds.NewApp,
                            "approval" => AlertKinds.AskToConnect,
                            "data-plan" => AlertKinds.DataLimit,
                            "traffic" => AlertKinds.Unusual,
                            "system" => AlertKinds.Hosts,
                            _ => AlertKinds.Network
                        };
                        store.AddAlert(kind, "NetMonitor", r.GetString(1), null);
                    }
                }
                foreach (var hidden in s.HiddenApps)
                {
                    App(hidden);
                    store.SetIncognito(hidden, true);
                }
                NetMonitor.Service.Log.Info("Migrated data from the earlier Linux preview.");
            }
            catch
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                    if (File.Exists(path + suffix)) File.Delete(path + suffix);
                File.Move(legacy, path);
                throw;
            }
        }
    }
}
