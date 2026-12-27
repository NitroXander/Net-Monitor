using System.Globalization;
using System.Net;
using NetMonitor.Service.Geo;

namespace NetMonitor.Service.Storage;

internal sealed partial class UsageStore
{
    /// <summary>
    /// Daily totals for the data plan. Unlike the detailed history, these include incognito traffic and survive
    /// history being shortened or deleted. No app or host is recorded here.
    /// </summary>
    private void MigrateDataPlan()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS plan_usage(day TEXT PRIMARY KEY, bytes INTEGER NOT NULL, lan_bytes INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS rate_limits(
                app_key TEXT NOT NULL,
                incoming INTEGER NOT NULL,
                bits INTEGER NOT NULL,
                PRIMARY KEY(app_key, incoming)) WITHOUT ROWID;
            """);
        if (GetState("plan.migrated") == "1")
            return;

        lock (_lock)
        {
            var days = new Dictionary<string, (long Bytes, long Lan)>();
            var local = new Dictionary<string, bool>();
            var cutoff = DateTimeOffset.UtcNow.AddDays(-70).ToUnixTimeSeconds() / 60;
            using (var cmd = Command(
                       "SELECT u.minute, h.ip, u.bytes_in + u.bytes_out FROM usage u JOIN hosts h ON h.id = u.host_id WHERE u.minute >= $c",
                       ("$c", cutoff)))
            using (var reader = cmd.ExecuteReader())
            {
                long lastMinute = long.MinValue;
                var day = "";
                while (reader.Read())
                {
                    var minute = reader.GetInt64(0);
                    if (minute != lastMinute)
                    {
                        lastMinute = minute;
                        day = DateTimeOffset.FromUnixTimeSeconds(minute * 60).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    }
                    var ip = reader.GetString(1);
                    if (!local.TryGetValue(ip, out var lan))
                        local[ip] = lan = IPAddress.TryParse(ip, out var address) && GeoIpDatabase.IsLocal(address);
                    var bytes = reader.GetInt64(2);
                    var t = days.GetValueOrDefault(day);
                    days[day] = (t.Bytes + bytes, t.Lan + (lan ? bytes : 0));
                }
            }
            using var tx = _db.BeginTransaction();
            foreach (var (day, t) in days)
            {
                using var cmd = Command("INSERT OR REPLACE INTO plan_usage(day, bytes, lan_bytes) VALUES($d, $b, $l)",
                    ("$d", day), ("$b", t.Bytes), ("$l", t.Lan));
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }
            using (var mark = Command("INSERT INTO settings(key, value) VALUES('state.plan.migrated', '1') ON CONFLICT(key) DO UPDATE SET value = '1'"))
            {
                mark.Transaction = tx;
                mark.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void AddPlanUsage(string day, long bytes, long lanBytes)
    {
        lock (_lock)
        {
            using var cmd = Command(
                "INSERT INTO plan_usage(day, bytes, lan_bytes) VALUES($d, $b, $l) " +
                "ON CONFLICT(day) DO UPDATE SET bytes = bytes + excluded.bytes, lan_bytes = lan_bytes + excluded.lan_bytes",
                ("$d", day), ("$b", bytes), ("$l", lanBytes));
            cmd.ExecuteNonQuery();
        }
    }

    public long PlanUsage(string fromDay, string toDay, bool excludeLan)
    {
        lock (_lock)
        {
            using var cmd = Command(
                excludeLan
                    ? "SELECT COALESCE(SUM(bytes - lan_bytes), 0) FROM plan_usage WHERE day >= $f AND day <= $t"
                    : "SELECT COALESCE(SUM(bytes), 0) FROM plan_usage WHERE day >= $f AND day <= $t",
                ("$f", fromDay), ("$t", toDay));
            return (long)cmd.ExecuteScalar()!;
        }
    }

    public void PrunePlanUsage(string beforeDay)
    {
        lock (_lock)
        {
            using var cmd = Command("DELETE FROM plan_usage WHERE day < $d", ("$d", beforeDay));
            cmd.ExecuteNonQuery();
        }
    }

    private void SaveSetting(string key, string value)
    {
        lock (_lock)
        {
            using var cmd = Command("INSERT INTO settings(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                ("$k", key), ("$v", value));
            cmd.ExecuteNonQuery();
        }
    }

    public List<(string AppKey, bool Incoming, long Bits)> RateLimits()
    {
        lock (_lock)
        {
            using var cmd = Command("SELECT app_key, incoming, bits FROM rate_limits");
            using var reader = cmd.ExecuteReader();
            var result = new List<(string, bool, long)>();
            while (reader.Read())
                result.Add((reader.GetString(0), reader.GetInt64(1) != 0, reader.GetInt64(2)));
            return result;
        }
    }

    public void SetRateLimit(string appKey, bool incoming, long bits)
    {
        lock (_lock)
        {
            using var cmd = bits > 0
                ? Command("INSERT INTO rate_limits(app_key, incoming, bits) VALUES($k, $i, $b) ON CONFLICT(app_key, incoming) DO UPDATE SET bits = excluded.bits",
                    ("$k", appKey), ("$i", incoming ? 1 : 0), ("$b", bits))
                : Command("DELETE FROM rate_limits WHERE app_key = $k AND incoming = $i",
                    ("$k", appKey), ("$i", incoming ? 1 : 0));
            cmd.ExecuteNonQuery();
        }
    }
}
