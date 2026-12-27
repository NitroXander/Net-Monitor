using Microsoft.Data.Sqlite;
using NetMonitor.Core;
using NetMonitor.Service.Capture;
using NetMonitor.Service.Monitoring;

namespace NetMonitor.Service.Storage;

/// <summary>
/// SQLite persistence. Traffic is stored per (minute, app, host) so memory use is independent of history length.
/// A single connection is shared and guarded by a lock; all queries are index-backed and short.
/// </summary>
internal sealed partial class UsageStore : IDisposable
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA cache_size = -2048;
        PRAGMA temp_store = MEMORY;
        CREATE TABLE IF NOT EXISTS apps(
            id INTEGER PRIMARY KEY,
            key TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            path TEXT,
            first_seen INTEGER NOT NULL,
            blocked INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS hosts(
            id INTEGER PRIMARY KEY,
            ip TEXT NOT NULL UNIQUE,
            name TEXT);
        CREATE TABLE IF NOT EXISTS usage(
            minute INTEGER NOT NULL,
            app_id INTEGER NOT NULL,
            host_id INTEGER NOT NULL,
            bytes_in INTEGER NOT NULL,
            bytes_out INTEGER NOT NULL,
            PRIMARY KEY(minute, app_id, host_id)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_usage_app ON usage(app_id, minute);
        CREATE TABLE IF NOT EXISTS alerts(
            id INTEGER PRIMARY KEY,
            time INTEGER NOT NULL,
            kind TEXT NOT NULL,
            title TEXT NOT NULL,
            detail TEXT NOT NULL,
            app_key TEXT);
        CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS connections(
            id INTEGER PRIMARY KEY,
            app_id INTEGER NOT NULL,
            host_id INTEGER NOT NULL,
            remote_port INTEGER NOT NULL,
            local_port INTEGER NOT NULL,
            protocol INTEGER NOT NULL,
            first_seen INTEGER NOT NULL,
            last_seen INTEGER NOT NULL,
            bytes_in INTEGER NOT NULL,
            bytes_out INTEGER NOT NULL,
            flag TEXT);
        CREATE INDEX IF NOT EXISTS ix_connections_last ON connections(last_seen);
        CREATE TABLE IF NOT EXISTS profile_modes(
            profile TEXT NOT NULL,
            app_key TEXT NOT NULL,
            mode INTEGER NOT NULL,
            PRIMARY KEY(profile, app_key)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS devices(
            network TEXT NOT NULL,
            mac TEXT NOT NULL,
            ip TEXT NOT NULL,
            first_seen INTEGER NOT NULL,
            last_seen INTEGER NOT NULL,
            PRIMARY KEY(network, mac)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS blocked(
            id INTEGER PRIMARY KEY,
            time INTEGER NOT NULL,
            app_path TEXT,
            direction TEXT NOT NULL,
            remote_ip TEXT NOT NULL,
            remote_port INTEGER NOT NULL,
            local_port INTEGER NOT NULL,
            protocol TEXT NOT NULL,
            count INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_blocked_time ON blocked(time);
        CREATE TABLE IF NOT EXISTS networks(
            id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            last_seen INTEGER NOT NULL) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS network_usage(
            network TEXT NOT NULL,
            day INTEGER NOT NULL,
            bytes_in INTEGER NOT NULL,
            bytes_out INTEGER NOT NULL,
            PRIMARY KEY(network, day)) WITHOUT ROWID;
        """;

    private const string AppColumns =
        "key, name, path, first_seen, blocked, mode, temp_until, incognito, sha256, signer, vt_malicious, vt_total, vt_checked, vt_note";

    private readonly SqliteConnection _db;
    private readonly Lock _lock = new();

    public bool IsNew { get; }

    public UsageStore(string path)
    {
        IsNew = !File.Exists(path);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Execute(Schema);
        Migrate();
    }

    private void Migrate()
    {
        foreach (var (table, column, type) in new[]
                 {
                     ("hosts", "country", "TEXT"), ("hosts", "domain", "TEXT"), ("apps", "mode", "INTEGER NOT NULL DEFAULT 0"),
                     ("apps", "temp_until", "INTEGER NOT NULL DEFAULT 0"), ("apps", "temp_revert", "INTEGER NOT NULL DEFAULT 0"),
                     ("apps", "incognito", "INTEGER NOT NULL DEFAULT 0"), ("apps", "file_stamp", "TEXT"), ("apps", "sha256", "TEXT"),
                     ("apps", "signer", "TEXT"), ("apps", "vt_malicious", "INTEGER"), ("apps", "vt_total", "INTEGER NOT NULL DEFAULT 0"),
                     ("apps", "vt_checked", "INTEGER NOT NULL DEFAULT 0"), ("apps", "vt_note", "TEXT"),
                 })
        {
            long exists;
            lock (_lock)
            {
                using var info = Command($"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $c", ("$c", column));
                exists = (long)info.ExecuteScalar()!;
            }
            if (exists == 0)
            {
                Execute($"ALTER TABLE {table} ADD COLUMN {column} {type}");
                if (column == "mode")
                    Execute("UPDATE apps SET mode = 1 WHERE blocked = 1");
            }
        }
        // NAT64 addresses used to get no country; let the backfill look them up again.
        Execute("UPDATE hosts SET country = NULL WHERE country = '' AND ip LIKE '64:ff9b::%'");
        MigrateDataPlan();
    }

    public void WriteConnections(List<TrackedConnection> connections)
    {
        if (connections.Count == 0)
            return;
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = Command(
                "INSERT INTO connections(app_id, host_id, remote_port, local_port, protocol, first_seen, last_seen, bytes_in, bytes_out, flag) " +
                "VALUES($a, $h, $rp, $lp, $p, $f, $l, $i, $o, $flag)");
            cmd.Transaction = tx;
            var pa = cmd.Parameters.Add("$a", SqliteType.Integer);
            var ph = cmd.Parameters.Add("$h", SqliteType.Integer);
            var prp = cmd.Parameters.Add("$rp", SqliteType.Integer);
            var plp = cmd.Parameters.Add("$lp", SqliteType.Integer);
            var pp = cmd.Parameters.Add("$p", SqliteType.Integer);
            var pf = cmd.Parameters.Add("$f", SqliteType.Integer);
            var pl = cmd.Parameters.Add("$l", SqliteType.Integer);
            var pi = cmd.Parameters.Add("$i", SqliteType.Integer);
            var po = cmd.Parameters.Add("$o", SqliteType.Integer);
            var pflag = cmd.Parameters.Add("$flag", SqliteType.Text);
            cmd.Prepare();
            foreach (var c in connections)
            {
                pa.Value = c.AppId;
                ph.Value = c.HostId;
                prp.Value = (int)c.RemotePort;
                plp.Value = (int)c.LocalPort;
                pp.Value = (int)c.Protocol;
                pf.Value = c.First;
                pl.Value = c.Last;
                pi.Value = c.In;
                po.Value = c.Out;
                pflag.Value = (object?)c.Flag ?? DBNull.Value;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// Closed connections overlapping [from, to], newest first. <paramref name="text"/> matches app name or path,
    /// domain, host name, IP, country code or remote port.
    /// </summary>
    public List<ConnectionInfo> ConnectionHistory(long from, long to, string? text, int limit)
    {
        var search = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        var sql =
            "SELECT a.key, a.name, a.path, h.ip, COALESCE(h.domain, h.name), h.country, c.remote_port, c.local_port, c.protocol, " +
            "c.bytes_in, c.bytes_out, c.first_seen, c.last_seen, c.flag FROM connections c " +
            "JOIN apps a ON a.id = c.app_id JOIN hosts h ON h.id = c.host_id " +
            "WHERE c.last_seen >= $f AND c.first_seen <= $t " +
            (search is null ? "" :
                "AND (a.name LIKE $like OR a.path LIKE $like OR h.ip LIKE $like OR h.domain LIKE $like OR h.name LIKE $like " +
                "OR h.country = $upper OR CAST(c.remote_port AS TEXT) = $raw) ") +
            "ORDER BY c.last_seen DESC LIMIT $limit";
        lock (_lock)
        {
            using var cmd = Command(sql, ("$f", from), ("$t", to), ("$limit", limit),
                ("$like", search is null ? null : $"%{search}%"), ("$upper", search?.ToUpperInvariant()), ("$raw", search));
            using var reader = cmd.ExecuteReader();
            var result = new List<ConnectionInfo>();
            while (reader.Read())
            {
                result.Add(new ConnectionInfo
                {
                    AppKey = reader.GetString(0),
                    AppName = reader.GetString(1),
                    AppPath = reader.IsDBNull(2) ? null : reader.GetString(2),
                    Ip = reader.GetString(3),
                    Domain = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Country = reader.IsDBNull(5) ? null : reader.GetString(5),
                    RemotePort = reader.GetInt32(6),
                    LocalPort = reader.GetInt32(7),
                    Protocol = ConnectionTracker.ProtocolName((byte)reader.GetInt32(8)),
                    In = reader.GetInt64(9),
                    Out = reader.GetInt64(10),
                    First = reader.GetInt64(11),
                    Last = reader.GetInt64(12),
                    Flag = reader.IsDBNull(13) ? null : reader.GetString(13),
                });
            }
            return result;
        }
    }

    /// <summary>Bytes per protocol and remote port for closed connections overlapping [from, to].</summary>
    public List<(byte Protocol, int Port, long In, long Out)> ConnectionTraffic(long from, long to)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT protocol, remote_port, SUM(bytes_in), SUM(bytes_out) FROM connections " +
                "WHERE last_seen >= $f AND first_seen <= $t GROUP BY protocol, remote_port",
                ("$f", from), ("$t", to));
            using var reader = cmd.ExecuteReader();
            var result = new List<(byte, int, long, long)>();
            while (reader.Read())
                result.Add(((byte)reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetInt64(3)));
            return result;
        }
    }

    /// <summary>Bytes per remote address in [from, to].</summary>
    public List<(string Ip, long In, long Out)> HostTotals(long from, long to)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT h.ip, SUM(u.bytes_in), SUM(u.bytes_out) FROM usage u JOIN hosts h ON h.id = u.host_id " +
                "WHERE u.minute >= $f AND u.minute < $to GROUP BY u.host_id",
                ("$f", from / 60), ("$to", (to + 59) / 60));
            using var reader = cmd.ExecuteReader();
            var result = new List<(string, long, long)>();
            while (reader.Read())
                result.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
            return result;
        }
    }

    public Dictionary<string, int> ProfileModes(string profile)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT app_key, mode FROM profile_modes WHERE profile = $p", ("$p", profile));
            using var reader = cmd.ExecuteReader();
            var result = new Dictionary<string, int>();
            while (reader.Read())
                result[reader.GetString(0)] = reader.GetInt32(1);
            return result;
        }
    }

    /// <summary>Replaces the saved rules of a profile; only non-default modes are stored.</summary>
    public void SaveProfileModes(string profile, IEnumerable<(string Key, int Mode)> modes)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using (var delete = Command("DELETE FROM profile_modes WHERE profile = $p", ("$p", profile)))
            {
                delete.Transaction = tx;
                delete.ExecuteNonQuery();
            }
            using var insert = Command("INSERT INTO profile_modes(profile, app_key, mode) VALUES($p, $k, $m)");
            insert.Transaction = tx;
            var pp = insert.Parameters.Add("$p", SqliteType.Text);
            var pk = insert.Parameters.Add("$k", SqliteType.Text);
            var pm = insert.Parameters.Add("$m", SqliteType.Integer);
            pp.Value = profile;
            foreach (var (key, mode) in modes)
            {
                if (mode == AppModes.Allow)
                    continue;
                pk.Value = key;
                pm.Value = mode;
                insert.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void DeleteProfile(string profile)
    {
        lock (_lock)
        {
            using var cmd = Command("DELETE FROM profile_modes WHERE profile = $p", ("$p", profile));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Domain (or reverse-DNS name) and country for each host id.</summary>
    public Dictionary<long, (string? Name, string? Country)> HostLabels(IEnumerable<long> ids)
    {
        var result = new Dictionary<long, (string?, string?)>();
        var list = ids.Distinct().ToList();
        if (list.Count == 0)
            return result;
        lock (_lock)
        {
            using var cmd = Command($"SELECT id, COALESCE(domain, name), country FROM hosts WHERE id IN ({string.Join(',', list)})");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result[reader.GetInt64(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        return result;
    }

    /// <summary>Domain name the host was looked up by (from DNS client events).</summary>
    public void SetHostDomain(long id, string domain)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE hosts SET domain = $d WHERE id = $id AND (domain IS NULL OR domain <> $d)",
                ("$d", domain), ("$id", id));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Total bytes in both directions for whole minutes in [fromMinute, toMinute).</summary>
    public long TotalBytes(long fromMinute, long toMinute)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT COALESCE(SUM(bytes_in + bytes_out), 0) FROM usage WHERE minute >= $f AND minute < $t",
                ("$f", fromMinute), ("$t", toMinute));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    /// <summary>
    /// Per app: bytes in the last hour, and the average bytes per active hour over the preceding
    /// <paramref name="historyDays"/> days. Only apps first seen before the history window are included.
    /// </summary>
    public List<(string Key, string Name, string? Path, long LastHour, double HourlyAverage)> AppBaselines(long nowMinute, int historyDays)
    {
        const string sql = """
            WITH recent AS (
                SELECT app_id, SUM(bytes_in + bytes_out) AS bytes FROM usage
                WHERE minute >= $now - 60 GROUP BY app_id),
            history AS (
                SELECT app_id, SUM(bytes_in + bytes_out) * 1.0 / COUNT(DISTINCT minute / 60) AS avg_hour FROM usage
                WHERE minute >= $now - 60 - $days * 1440 AND minute < $now - 60 GROUP BY app_id)
            SELECT a.key, a.name, a.path, r.bytes, COALESCE(h.avg_hour, 0) FROM recent r
            JOIN apps a ON a.id = r.app_id LEFT JOIN history h ON h.app_id = r.app_id
            WHERE a.first_seen < $seen
            """;
        lock (_lock)
        {
            using var cmd = Command(sql, ("$now", nowMinute), ("$days", historyDays), ("$seen", (nowMinute - historyDays * 1440L) * 60));
            using var reader = cmd.ExecuteReader();
            var result = new List<(string, string, string?, long, double)>();
            while (reader.Read())
                result.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3), reader.GetDouble(4)));
            return result;
        }
    }

    /// <summary>Small persistent key/value state (alert bookkeeping) kept in the settings table under a "state." prefix.</summary>
    public string? GetState(string key)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT value FROM settings WHERE key = $k", ("$k", "state." + key));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetState(string key, string value)
    {
        lock (_lock)
        {
            using var cmd = Command("INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                ("$k", "state." + key), ("$v", value));
            cmd.ExecuteNonQuery();
        }
    }

    public void SetHostCountry(long id, string country)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE hosts SET country = $c WHERE id = $id", ("$c", country), ("$id", id));
            cmd.ExecuteNonQuery();
        }
    }

    public List<(long Id, string Ip)> HostsWithoutCountry(int limit)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT id, ip FROM hosts WHERE country IS NULL LIMIT $l", ("$l", limit));
            using var reader = cmd.ExecuteReader();
            var result = new List<(long, string)>();
            while (reader.Read())
                result.Add((reader.GetInt64(0), reader.GetString(1)));
            return result;
        }
    }

    public List<MapRow> MapUsage(long from, long to, string? appKey)
    {
        var sql =
            "SELECT h.country, a.key, SUM(u.bytes_in), SUM(u.bytes_out) FROM usage u " +
            "JOIN hosts h ON h.id = u.host_id JOIN apps a ON a.id = u.app_id " +
            "WHERE u.minute >= $f AND u.minute < $to AND h.country IS NOT NULL AND h.country NOT IN ('', 'LAN') " +
            (appKey is null ? "" : "AND a.key = $k ") +
            "GROUP BY h.country, u.app_id";
        lock (_lock)
        {
            using var cmd = Command(sql, ("$f", from / 60), ("$to", (to + 59) / 60), ("$k", appKey));
            using var reader = cmd.ExecuteReader();
            var result = new List<MapRow>();
            while (reader.Read())
                result.Add(new MapRow { Country = reader.GetString(0), AppKey = reader.GetString(1), In = reader.GetInt64(2), Out = reader.GetInt64(3) });
            return result;
        }
    }

    /// <summary>Minutes where an app had traffic after at least <paramref name="gapMinutes"/> of silence.</summary>
    public List<AppStart> AppStarts(long from, long to, int gapMinutes)
    {
        const string sql = """
            WITH m AS (
                SELECT app_id, minute FROM usage WHERE minute >= $f - $g AND minute < $to GROUP BY app_id, minute),
            s AS (
                SELECT app_id, minute, LAG(minute) OVER (PARTITION BY app_id ORDER BY minute) AS prev FROM m)
            SELECT s.minute * 60, a.key FROM s JOIN apps a ON a.id = s.app_id
            WHERE s.minute >= $f AND (s.prev IS NULL OR s.minute - s.prev > $g)
            ORDER BY s.minute LIMIT 1000
            """;
        lock (_lock)
        {
            using var cmd = Command(sql, ("$f", from / 60), ("$to", (to + 59) / 60), ("$g", Math.Max(1, gapMinutes)));
            using var reader = cmd.ExecuteReader();
            var result = new List<AppStart>();
            while (reader.Read())
                result.Add(new AppStart { Time = reader.GetInt64(0), AppKey = reader.GetString(1) });
            return result;
        }
    }

    public Dictionary<string, long> LoadAppIds()
    {
        lock (_lock)
        {
            var result = new Dictionary<string, long>();
            using var cmd = Command("SELECT key, id FROM apps");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result[reader.GetString(0)] = reader.GetInt64(1);
            return result;
        }
    }

    public Dictionary<string, long> LoadHostIds()
    {
        lock (_lock)
        {
            var result = new Dictionary<string, long>();
            using var cmd = Command("SELECT ip, id FROM hosts");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                result[reader.GetString(0)] = reader.GetInt64(1);
            return result;
        }
    }

    public long InsertApp(AppIdentity app, long now)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO apps(key, name, path, first_seen) VALUES($k, $n, $p, $t) " +
                "ON CONFLICT(key) DO UPDATE SET name = excluded.name RETURNING id",
                ("$k", app.Key), ("$n", app.Name), ("$p", app.Path), ("$t", now));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public long InsertHost(string ip)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO hosts(ip) VALUES($ip) ON CONFLICT(ip) DO UPDATE SET ip = excluded.ip RETURNING id",
                ("$ip", ip));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void SetHostName(long id, string name)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE hosts SET name = $n WHERE id = $id", ("$n", name), ("$id", id));
            cmd.ExecuteNonQuery();
        }
    }

    public void WriteUsage(long minute, Dictionary<(long AppId, long HostId), Counter> rows)
    {
        if (rows.Count == 0)
            return;
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = Command(
                "INSERT INTO usage(minute, app_id, host_id, bytes_in, bytes_out) VALUES($m, $a, $h, $i, $o) " +
                "ON CONFLICT(minute, app_id, host_id) DO UPDATE SET " +
                "bytes_in = bytes_in + excluded.bytes_in, bytes_out = bytes_out + excluded.bytes_out");
            cmd.Transaction = tx;
            var pm = cmd.Parameters.Add("$m", SqliteType.Integer);
            var pa = cmd.Parameters.Add("$a", SqliteType.Integer);
            var ph = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pi = cmd.Parameters.Add("$i", SqliteType.Integer);
            var po = cmd.Parameters.Add("$o", SqliteType.Integer);
            cmd.Prepare();
            pm.Value = minute;
            foreach (var ((appId, hostId), counter) in rows)
            {
                pa.Value = appId;
                ph.Value = hostId;
                pi.Value = counter.In;
                po.Value = counter.Out;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<SeriesPoint> Series(long from, long to, int bucketSeconds, string? appKey)
    {
        bucketSeconds = Math.Max(60, bucketSeconds);
        var sql = appKey is null
            ? "SELECT (minute * 60 / $b) * $b AS t, SUM(bytes_in), SUM(bytes_out) FROM usage " +
              "WHERE minute >= $f AND minute < $to GROUP BY t ORDER BY t"
            : "SELECT (u.minute * 60 / $b) * $b AS t, SUM(u.bytes_in), SUM(u.bytes_out) FROM usage u " +
              "JOIN apps a ON a.id = u.app_id WHERE a.key = $k AND u.minute >= $f AND u.minute < $to GROUP BY t ORDER BY t";
        lock (_lock)
        {
            using var cmd = Command(sql, ("$b", bucketSeconds), ("$f", from / 60), ("$to", (to + 59) / 60), ("$k", appKey));
            using var reader = cmd.ExecuteReader();
            var result = new List<SeriesPoint>();
            while (reader.Read())
                result.Add(new SeriesPoint { Time = reader.GetInt64(0), In = reader.GetInt64(1), Out = reader.GetInt64(2) });
            return result;
        }
    }

    public List<UsageRow> AppUsage(long from, long to)
    {
        const string sql =
            "SELECT a.key, a.name, a.path, SUM(u.bytes_in) AS i, SUM(u.bytes_out) AS o FROM usage u " +
            "JOIN apps a ON a.id = u.app_id WHERE u.minute >= $f AND u.minute < $to " +
            "GROUP BY u.app_id ORDER BY i + o DESC LIMIT 500";
        return ReadUsage(sql, from, to, null);
    }

    public List<UsageRow> HostUsage(long from, long to, string? appKey)
    {
        var sql =
            "SELECT h.ip, COALESCE(h.domain, h.name, h.ip), NULL, SUM(u.bytes_in) AS i, SUM(u.bytes_out) AS o FROM usage u " +
            "JOIN hosts h ON h.id = u.host_id " +
            (appKey is null ? "" : "JOIN apps a ON a.id = u.app_id AND a.key = $k ") +
            "WHERE u.minute >= $f AND u.minute < $to GROUP BY u.host_id ORDER BY i + o DESC LIMIT 500";
        return ReadUsage(sql, from, to, appKey);
    }

    private List<UsageRow> ReadUsage(string sql, long from, long to, string? appKey)
    {
        lock (_lock)
        {
            using var cmd = Command(sql, ("$f", from / 60), ("$to", (to + 59) / 60), ("$k", appKey));
            using var reader = cmd.ExecuteReader();
            var result = new List<UsageRow>();
            while (reader.Read())
            {
                result.Add(new UsageRow
                {
                    Key = reader.GetString(0),
                    Name = reader.GetString(1),
                    Path = reader.IsDBNull(2) ? null : reader.GetString(2),
                    In = reader.GetInt64(3),
                    Out = reader.GetInt64(4),
                });
            }
            return result;
        }
    }

    public List<AppInfo> Apps()
    {
        lock (_lock)
        {
            using var cmd = Command($"SELECT {AppColumns} FROM apps ORDER BY name COLLATE NOCASE");
            using var reader = cmd.ExecuteReader();
            var result = new List<AppInfo>();
            while (reader.Read())
                result.Add(ReadApp(reader));
            return result;
        }
    }

    public AppInfo? App(string key)
    {
        lock (_lock)
        {
            using var cmd = Command($"SELECT {AppColumns} FROM apps WHERE key = $k", ("$k", key));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadApp(reader) : null;
        }
    }

    private static AppInfo ReadApp(SqliteDataReader reader) => new()
    {
        Key = reader.GetString(0),
        Name = reader.GetString(1),
        Path = reader.IsDBNull(2) ? null : reader.GetString(2),
        FirstSeen = reader.GetInt64(3),
        Blocked = reader.GetInt64(4) != 0,
        Mode = reader.GetInt32(5),
        TempUntil = reader.GetInt64(6),
        Incognito = reader.GetInt64(7) != 0,
        Sha256 = reader.IsDBNull(8) ? null : reader.GetString(8),
        Signer = reader.IsDBNull(9) ? null : reader.GetString(9),
        VtMalicious = reader.IsDBNull(10) ? null : reader.GetInt32(10),
        VtTotal = reader.GetInt32(11),
        VtCheckedAt = reader.GetInt64(12),
        VtNote = reader.IsDBNull(13) ? null : reader.GetString(13),
    };

    /// <summary>Starts or ends (<paramref name="until"/> = 0) a temporary mode that reverts to <paramref name="revertMode"/>.</summary>
    public void SetTemp(string key, long until, int revertMode)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE apps SET temp_until = $u, temp_revert = $r WHERE key = $k", ("$u", until), ("$r", revertMode), ("$k", key));
            cmd.ExecuteNonQuery();
        }
    }

    public int TempRevertMode(string key)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT temp_revert FROM apps WHERE key = $k", ("$k", key));
            return cmd.ExecuteScalar() is long mode ? (int)mode : AppModes.Allow;
        }
    }

    public void ClearTemps() => Execute("UPDATE apps SET temp_until = 0 WHERE temp_until <> 0");

    /// <summary>Temporary modes that are over: ended before <paramref name="now"/>, or "until restart" when <paramref name="restart"/>.</summary>
    public List<(string Key, int RevertMode)> ExpiredTemps(long now, bool restart)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT key, temp_revert FROM apps WHERE (temp_until > 0 AND temp_until <= $n) OR ($r = 1 AND temp_until = -1)",
                ("$n", now), ("$r", restart ? 1 : 0));
            using var reader = cmd.ExecuteReader();
            var result = new List<(string, int)>();
            while (reader.Read())
                result.Add((reader.GetString(0), reader.GetInt32(1)));
            return result;
        }
    }

    public HashSet<long> IncognitoAppIds()
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT id FROM apps WHERE incognito = 1");
            using var reader = cmd.ExecuteReader();
            var result = new HashSet<long>();
            while (reader.Read())
                result.Add(reader.GetInt64(0));
            return result;
        }
    }

    /// <summary>Turns incognito on or off; turning it on also deletes the traffic and connections recorded for the app.</summary>
    public void SetIncognito(string key, bool on)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "UPDATE apps SET incognito = $on WHERE key = $k;" +
                (on ? "DELETE FROM usage WHERE app_id = (SELECT id FROM apps WHERE key = $k);" +
                      "DELETE FROM connections WHERE app_id = (SELECT id FROM apps WHERE key = $k);" : ""),
                ("$on", on ? 1 : 0), ("$k", key));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Size and time stamp, hash and signer last recorded for the app's file.</summary>
    public (string? Stamp, string? Sha256, string? Signer) AppFile(string key)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT file_stamp, sha256, signer FROM apps WHERE key = $k", ("$k", key));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return (null, null, null);
            return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2));
        }
    }

    /// <summary>Records the file's current hash; a new hash clears the VirusTotal result, which belonged to the old file.</summary>
    public void SetAppFile(string key, string stamp, string sha256, string? signer)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "UPDATE apps SET vt_malicious = CASE WHEN sha256 IS $h THEN vt_malicious END, " +
                "vt_total = CASE WHEN sha256 IS $h THEN vt_total ELSE 0 END, vt_checked = CASE WHEN sha256 IS $h THEN vt_checked ELSE 0 END, " +
                "vt_note = CASE WHEN sha256 IS $h THEN vt_note END, file_stamp = $s, sha256 = $h, signer = $g WHERE key = $k",
                ("$s", stamp), ("$h", sha256), ("$g", signer), ("$k", key));
            cmd.ExecuteNonQuery();
        }
    }

    public void SetVirusTotal(string key, string sha256, int? malicious, int total, long checkedAt, string? note)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "UPDATE apps SET vt_malicious = $m, vt_total = $t, vt_checked = $c, vt_note = $n WHERE key = $k AND sha256 = $h",
                ("$m", malicious), ("$t", total), ("$c", checkedAt), ("$n", note), ("$k", key), ("$h", sha256));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Marks the device as seen on the network; returns true the first time it is seen there.</summary>
    public bool TouchDevice(string network, string mac, string ip, long now)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO devices(network, mac, ip, first_seen, last_seen) VALUES($n, $m, $ip, $t, $t) " +
                "ON CONFLICT(network, mac) DO UPDATE SET ip = excluded.ip, last_seen = excluded.last_seen RETURNING first_seen",
                ("$n", network), ("$m", mac), ("$ip", ip), ("$t", now));
            return (long)cmd.ExecuteScalar()! == now;
        }
    }

    /// <param name="day">Start of the local day (Unix seconds).</param>
    public void AddNetworkUsage(string network, string name, long day, long bytesIn, long bytesOut)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using (var cmd = Command(
                       "INSERT INTO networks(id, name, last_seen) VALUES($n, $name, $t) " +
                       "ON CONFLICT(id) DO UPDATE SET name = excluded.name, last_seen = excluded.last_seen",
                       ("$n", network), ("$name", name), ("$t", ByteFormat.UnixNow())))
            {
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            using (var cmd = Command(
                       "INSERT INTO network_usage(network, day, bytes_in, bytes_out) VALUES($n, $d, $i, $o) " +
                       "ON CONFLICT(network, day) DO UPDATE SET bytes_in = bytes_in + excluded.bytes_in, bytes_out = bytes_out + excluded.bytes_out",
                       ("$n", network), ("$d", day), ("$i", bytesIn), ("$o", bytesOut)))
            {
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>Traffic per network for the local days starting in [fromDay, toDay).</summary>
    public List<UsageRow> NetworkUsage(long fromDay, long toDay)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT u.network, COALESCE(n.name, u.network), SUM(u.bytes_in) AS i, SUM(u.bytes_out) AS o FROM network_usage u " +
                "LEFT JOIN networks n ON n.id = u.network WHERE u.day >= $f AND u.day < $t GROUP BY u.network ORDER BY i + o DESC",
                ("$f", fromDay), ("$t", toDay));
            using var reader = cmd.ExecuteReader();
            var result = new List<UsageRow>();
            while (reader.Read())
                result.Add(new UsageRow { Key = reader.GetString(0), Name = reader.GetString(1), In = reader.GetInt64(2), Out = reader.GetInt64(3) });
            return result;
        }
    }

    public void AddBlocked(IEnumerable<BlockedInfo> rows)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using var cmd = Command(
                "INSERT INTO blocked(time, app_path, direction, remote_ip, remote_port, local_port, protocol, count) " +
                "VALUES($t, $a, $d, $ip, $rp, $lp, $p, $c)");
            cmd.Transaction = tx;
            var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
            var pa = cmd.Parameters.Add("$a", SqliteType.Text);
            var pd = cmd.Parameters.Add("$d", SqliteType.Text);
            var pip = cmd.Parameters.Add("$ip", SqliteType.Text);
            var prp = cmd.Parameters.Add("$rp", SqliteType.Integer);
            var plp = cmd.Parameters.Add("$lp", SqliteType.Integer);
            var pp = cmd.Parameters.Add("$p", SqliteType.Text);
            var pc = cmd.Parameters.Add("$c", SqliteType.Integer);
            foreach (var row in rows)
            {
                pt.Value = row.Time;
                pa.Value = (object?)row.AppPath ?? DBNull.Value;
                pd.Value = row.Direction;
                pip.Value = row.RemoteIp;
                prp.Value = row.RemotePort;
                plp.Value = row.LocalPort;
                pp.Value = row.Protocol;
                pc.Value = row.Count;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public List<BlockedInfo> Blocked(long from, long to, int limit)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT time, app_path, direction, remote_ip, remote_port, local_port, protocol, count FROM blocked " +
                "WHERE time >= $f AND time <= $t ORDER BY time DESC, id DESC LIMIT $l",
                ("$f", from), ("$t", to), ("$l", limit));
            using var reader = cmd.ExecuteReader();
            var result = new List<BlockedInfo>();
            while (reader.Read())
            {
                result.Add(new BlockedInfo
                {
                    Time = reader.GetInt64(0),
                    AppPath = reader.IsDBNull(1) ? null : reader.GetString(1),
                    Direction = reader.GetString(2),
                    RemoteIp = reader.GetString(3),
                    RemotePort = reader.GetInt32(4),
                    LocalPort = reader.GetInt32(5),
                    Protocol = reader.GetString(6),
                    Count = reader.GetInt32(7),
                });
            }
            return result;
        }
    }

    public string? AppPath(string key)
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT path FROM apps WHERE key = $k", ("$k", key));
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetBlocked(string key, bool blocked) => SetMode(key, blocked ? AppModes.Block : AppModes.Allow);

    /// <summary>Stores the firewall mode; "blocked" stays as the simple flag older views use.</summary>
    public void SetMode(string key, int mode)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE apps SET mode = $m, blocked = $b WHERE key = $k",
                ("$m", mode), ("$b", mode == AppModes.Block ? 1 : 0), ("$k", key));
            cmd.ExecuteNonQuery();
        }
    }

    public long AddAlert(string kind, string title, string detail, string? appKey)
    {
        lock (_lock)
        {
            // Ids keep growing after "Clear all" so clients can track what they have already seen.
            using var cmd = Command(
                "INSERT INTO alerts(id, time, kind, title, detail, app_key) VALUES(" +
                "MAX(COALESCE((SELECT MAX(id) FROM alerts), 0), COALESCE((SELECT CAST(value AS INTEGER) FROM settings WHERE key = 'state.alerts.lastId'), 0)) + 1, " +
                "$t, $kind, $title, $d, $k) RETURNING id",
                ("$t", ByteFormat.UnixNow()), ("$kind", kind), ("$title", title), ("$d", detail), ("$k", appKey));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public List<AlertInfo> Alerts(long sinceId)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT id, time, kind, title, detail, app_key FROM alerts WHERE id IN (" +
                "SELECT id FROM (SELECT id FROM alerts WHERE id > $s ORDER BY id DESC LIMIT 500) " +
                "UNION SELECT id FROM (SELECT id FROM alerts WHERE id > $s AND kind = $k AND time >= $t ORDER BY id DESC LIMIT 100)) " +
                "ORDER BY id DESC",
                ("$s", sinceId), ("$k", AlertKinds.DataLimit), ("$t", ByteFormat.UnixNow() - 31 * 86400));
            using var reader = cmd.ExecuteReader();
            var result = new List<AlertInfo>();
            while (reader.Read())
            {
                result.Add(new AlertInfo
                {
                    Id = reader.GetInt64(0),
                    Time = reader.GetInt64(1),
                    Kind = reader.GetString(2),
                    Title = reader.GetString(3),
                    Detail = reader.GetString(4),
                    AppKey = reader.IsDBNull(5) ? null : reader.GetString(5),
                });
            }
            return result;
        }
    }

    public void ClearAlerts()
    {
        lock (_lock)
        {
            using (var max = Command("SELECT MAX(id) FROM alerts"))
            {
                if (max.ExecuteScalar() is long last)
                {
                    using var save = Command("INSERT INTO settings(key, value) VALUES('state.alerts.lastId', $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                        ("$v", last.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    save.ExecuteNonQuery();
                }
            }
            using var delete = Command("DELETE FROM alerts");
            delete.ExecuteNonQuery();
        }
    }

    public ServiceSettings LoadSettings()
    {
        var settings = new ServiceSettings();
        lock (_lock)
        {
            using var cmd = Command("SELECT key, value FROM settings");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var value = reader.GetString(1);
                switch (reader.GetString(0))
                {
                    case "alertOnNewApp": settings.AlertOnNewApp = value == "1"; break;
                    case "retentionDays" when int.TryParse(value, out var days): settings.RetentionDays = days; break;
                    case "askToConnect": settings.AskToConnect = value == "1"; break;
                    case "alertIdleUpload": settings.AlertIdleUpload = value == "1"; break;
                    case "alertUnusualTraffic": settings.AlertUnusualTraffic = value == "1"; break;
                    case "alertSystemChanges": settings.AlertSystemChanges = value == "1"; break;
                    case "dailyLimitMb" when long.TryParse(value, out var daily): settings.DailyLimitMb = daily; break;
                    case "monthlyLimitMb" when long.TryParse(value, out var monthly): settings.MonthlyLimitMb = monthly; break;
                    case "dataWarningPercent" when int.TryParse(value, out var warning): settings.DataWarningPercent = warning; break;
                    case "dataResetDay" when int.TryParse(value, out var resetDay): settings.DataResetDay = Math.Clamp(resetDay, 1, 28); break;
                    case "dataExcludeLan": settings.DataExcludeLan = value == "1"; break;
                    case "alertDnsBypass": settings.AlertDnsBypass = value == "1"; break;
                    case "blockAds": settings.BlockAds = value == "1"; break;
                    case "blockMalware": settings.BlockMalware = value == "1"; break;
                    case "blockedDomains": settings.BlockedDomains = SplitList(value); break;
                    case "blockedCountries": settings.BlockedCountries = SplitList(value); break;
                    case "alertNewDevice": settings.AlertNewDevice = value == "1"; break;
                    case "alertNetworkChanges": settings.AlertNetworkChanges = value == "1"; break;
                    case "alertAppChanges": settings.AlertAppChanges = value == "1"; break;
                    case "logBlocked": settings.LogBlocked = value == "1"; break;
                    case "virusTotalApiKey": settings.VirusTotalApiKey = value.Length > 0 ? value : null; break;
                    case "virusTotalAuto": settings.VirusTotalAuto = value == "1"; break;
                }
            }
        }
        return settings;
    }

    public void SaveSettings(ServiceSettings settings)
    {
        lock (_lock)
        {
            static string Bit(bool value) => value ? "1" : "0";
            using var cmd = Command(
                "INSERT INTO settings(key, value) VALUES('alertOnNewApp', $a), ('retentionDays', $r), ('askToConnect', $ask), " +
                "('alertIdleUpload', $idle), ('alertUnusualTraffic', $unusual), ('alertSystemChanges', $sys), " +
                "('dailyLimitMb', $day), ('monthlyLimitMb', $month), ('alertDnsBypass', $dns), ('blockAds', $ads), " +
                "('blockMalware', $malware), ('blockedDomains', $domains), ('blockedCountries', $countries), " +
                "('alertNewDevice', $device), ('alertNetworkChanges', $network), ('alertAppChanges', $appChanges), " +
                "('logBlocked', $logBlocked), ('virusTotalApiKey', $vtKey), ('virusTotalAuto', $vtAuto) " +
                "ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                ("$a", Bit(settings.AlertOnNewApp)), ("$r", settings.RetentionDays.ToString()), ("$ask", Bit(settings.AskToConnect)),
                ("$idle", Bit(settings.AlertIdleUpload)), ("$unusual", Bit(settings.AlertUnusualTraffic)),
                ("$sys", Bit(settings.AlertSystemChanges)), ("$day", settings.DailyLimitMb.ToString()),
                ("$month", settings.MonthlyLimitMb.ToString()), ("$dns", Bit(settings.AlertDnsBypass)),
                ("$ads", Bit(settings.BlockAds)), ("$malware", Bit(settings.BlockMalware)),
                ("$domains", string.Join('\n', settings.BlockedDomains)), ("$countries", string.Join('\n', settings.BlockedCountries)),
                ("$device", Bit(settings.AlertNewDevice)), ("$network", Bit(settings.AlertNetworkChanges)),
                ("$appChanges", Bit(settings.AlertAppChanges)), ("$logBlocked", Bit(settings.LogBlocked)),
                ("$vtKey", settings.VirusTotalApiKey ?? ""), ("$vtAuto", Bit(settings.VirusTotalAuto)));
            cmd.ExecuteNonQuery();
            SaveSetting("dataWarningPercent", settings.DataWarningPercent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting("dataResetDay", settings.DataResetDay.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting("dataExcludeLan", Bit(settings.DataExcludeLan));
        }
    }

    private static List<string> SplitList(string value) =>
        [.. value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public void Prune(long olderThanUnix)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "DELETE FROM usage WHERE minute < $m; DELETE FROM alerts WHERE time < $t; DELETE FROM connections WHERE last_seen < $t; " +
                "DELETE FROM blocked WHERE time < $t;",
                ("$m", olderThanUnix / 60), ("$t", olderThanUnix));
            cmd.ExecuteNonQuery();
        }
    }

    private void Execute(string sql)
    {
        lock (_lock)
        {
            using var cmd = Command(sql);
            cmd.ExecuteNonQuery();
        }
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            if (sql.Contains(name, StringComparison.Ordinal))
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        return cmd;
    }

    public void Dispose()
    {
        lock (_lock)
            _db.Dispose();
    }
}
