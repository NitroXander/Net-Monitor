using Microsoft.Data.Sqlite;
using NetMonitor.Core;
using NetMonitor.Service.Capture;
using NetMonitor.Service.Monitoring;

namespace NetMonitor.Service.Storage;

/// <summary>
/// SQLite persistence. Traffic is stored per (minute, app, host) so memory use is independent of history length.
/// A single connection is shared and guarded by a lock; all queries are index-backed and short.
/// </summary>
internal sealed class UsageStore : IDisposable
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
        """;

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
        long hasCountry;
        lock (_lock)
        {
            using var info = Command("SELECT COUNT(*) FROM pragma_table_info('hosts') WHERE name = 'country'");
            hasCountry = (long)info.ExecuteScalar()!;
        }
        if (hasCountry == 0)
            Execute("ALTER TABLE hosts ADD COLUMN country TEXT");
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
            "SELECT h.ip, COALESCE(h.name, h.ip), NULL, SUM(u.bytes_in) AS i, SUM(u.bytes_out) AS o FROM usage u " +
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
            using var cmd = Command("SELECT key, name, path, first_seen, blocked FROM apps ORDER BY name COLLATE NOCASE");
            using var reader = cmd.ExecuteReader();
            var result = new List<AppInfo>();
            while (reader.Read())
            {
                result.Add(new AppInfo
                {
                    Key = reader.GetString(0),
                    Name = reader.GetString(1),
                    Path = reader.IsDBNull(2) ? null : reader.GetString(2),
                    FirstSeen = reader.GetInt64(3),
                    Blocked = reader.GetInt64(4) != 0,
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

    public void SetBlocked(string key, bool blocked)
    {
        lock (_lock)
        {
            using var cmd = Command("UPDATE apps SET blocked = $b WHERE key = $k", ("$b", blocked ? 1 : 0), ("$k", key));
            cmd.ExecuteNonQuery();
        }
    }

    public long AddAlert(string kind, string title, string detail, string? appKey)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO alerts(time, kind, title, detail, app_key) VALUES($t, $kind, $title, $d, $k) RETURNING id",
                ("$t", ByteFormat.UnixNow()), ("$kind", kind), ("$title", title), ("$d", detail), ("$k", appKey));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public List<AlertInfo> Alerts(long sinceId)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "SELECT id, time, kind, title, detail, app_key FROM alerts WHERE id > $s ORDER BY id DESC LIMIT 500",
                ("$s", sinceId));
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

    public void ClearAlerts() => Execute("DELETE FROM alerts");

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
                }
            }
        }
        return settings;
    }

    public void SaveSettings(ServiceSettings settings)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO settings(key, value) VALUES('alertOnNewApp', $a), ('retentionDays', $r) " +
                "ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                ("$a", settings.AlertOnNewApp ? "1" : "0"), ("$r", settings.RetentionDays.ToString()));
            cmd.ExecuteNonQuery();
        }
    }

    public void Prune(long olderThanUnix)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "DELETE FROM usage WHERE minute < $m; DELETE FROM alerts WHERE time < $t;",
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
