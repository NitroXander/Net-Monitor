using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using NetMonitor.Core;

namespace NetMonitor.Service.Geo;

/// <summary>
/// Offline IP-to-country lookup backed by the free DB-IP "IP to Country Lite" database (CC BY 4.0),
/// imported into an indexed SQLite file so lookups cost almost no memory.
/// </summary>
internal sealed class GeoIpDatabase : IDisposable
{
    public const string LocalNetwork = "LAN";
    private const int RefreshAfterDays = 35;

    private readonly string _path;
    private readonly Lock _lock = new();
    private SqliteConnection? _db;
    private SqliteCommand? _lookup;
    private volatile bool _downloading;
    private string? _error;

    public event Action? Updated;

    public GeoIpDatabase(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "geo.db");
        if (File.Exists(_path))
            Open();
    }

    public bool Available => _db is not null;

    public GeoInfo Status => new()
    {
        Available = Available,
        Downloading = _downloading,
        Error = _error,
        UpdatedAt = Available ? new DateTimeOffset(File.GetLastWriteTimeUtc(_path)).ToUnixTimeSeconds() : 0,
    };

    public bool NeedsRefresh => Available && File.GetLastWriteTimeUtc(_path) < DateTime.UtcNow.AddDays(-RefreshAfterDays);

    /// <summary>Returns an ISO country code, <see cref="LocalNetwork"/> for private addresses, "" when unknown, or null when no database is installed.</summary>
    public string? Lookup(IPAddress address)
    {
        address = UnwrapNat64(address);
        if (IsPrivate(address))
            return LocalNetwork;

        lock (_lock)
        {
            if (_lookup is null)
                return null;
            var key = Key(address);
            _lookup.Parameters[0].Value = key;
            using var reader = _lookup.ExecuteReader();
            if (!reader.Read())
                return "";
            var end = (byte[])reader.GetValue(1);
            return end.AsSpan().SequenceCompareTo(key) >= 0 ? reader.GetString(0) : "";
        }
    }

    /// <summary>Address ranges ("start-end") assigned to a country, or null when no database is installed.</summary>
    public List<string>? Ranges(string country)
    {
        lock (_lock)
        {
            if (_db is null)
                return null;
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT start, end FROM ranges WHERE cc = $c ORDER BY start";
            cmd.Parameters.AddWithValue("$c", country);
            using var reader = cmd.ExecuteReader();
            var result = new List<string>();
            while (reader.Read())
                result.Add($"{ToAddress((byte[])reader.GetValue(0))}-{ToAddress((byte[])reader.GetValue(1))}");
            return result;
        }

        static IPAddress ToAddress(byte[] key)
        {
            var address = new IPAddress(key);
            return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }
    }

    public void StartDownload()
    {
        if (_downloading)
            return;
        _downloading = true;
        _error = null;
        _ = Task.Run(async () =>
        {
            try
            {
                await DownloadAsync();
                Updated?.Invoke();
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                Log.Error("GeoIP download failed", ex);
            }
            finally
            {
                _downloading = false;
            }
        });
    }

    private async Task DownloadAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NetMonitor/1.0");

        HttpResponseMessage? response = null;
        foreach (var month in new[] { DateTime.UtcNow, DateTime.UtcNow.AddMonths(-1) })
        {
            response = await http.GetAsync($"https://download.db-ip.com/free/dbip-country-lite-{month:yyyy-MM}.csv.gz", HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode)
                break;
            response.Dispose();
            response = null;
        }
        if (response is null)
            throw new InvalidOperationException("The DB-IP country database could not be downloaded.");

        var temp = _path + ".tmp";
        File.Delete(temp);
        var rows = 0;
        using (response)
        await using (var gzip = new GZipStream(await response.Content.ReadAsStreamAsync(), CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
        {
            db.Open();
            using (var create = db.CreateCommand())
            {
                create.CommandText = "PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF; " +
                                     "CREATE TABLE ranges(start BLOB PRIMARY KEY, end BLOB NOT NULL, cc TEXT NOT NULL) WITHOUT ROWID;";
                create.ExecuteNonQuery();
            }

            using var tx = db.BeginTransaction();
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT OR IGNORE INTO ranges(start, end, cc) VALUES($s, $e, $c)";
            var ps = insert.Parameters.Add("$s", SqliteType.Blob);
            var pe = insert.Parameters.Add("$e", SqliteType.Blob);
            var pc = insert.Parameters.Add("$c", SqliteType.Text);
            insert.Prepare();

            while (await reader.ReadLineAsync() is { } line)
            {
                var parts = line.Split(',');
                if (parts.Length < 3 || !IPAddress.TryParse(parts[0], out var start) || !IPAddress.TryParse(parts[1], out var end))
                    continue;
                ps.Value = Key(start);
                pe.Value = Key(end);
                pc.Value = parts[2].Trim();
                insert.ExecuteNonQuery();
                rows++;
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();

        lock (_lock)
        {
            Close();
            File.Move(temp, _path, overwrite: true);
            Open();
        }
        Log.Info($"GeoIP database installed ({rows:N0} ranges)");
    }

    private void Open()
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        _db.Open();
        using (var pragma = _db.CreateCommand())
        {
            pragma.CommandText = "PRAGMA cache_size = -512;";
            pragma.ExecuteNonQuery();
        }
        _lookup = _db.CreateCommand();
        _lookup.CommandText = "SELECT cc, end FROM ranges WHERE start <= $k ORDER BY start DESC LIMIT 1";
        _lookup.Parameters.Add("$k", SqliteType.Blob);
        _lookup.Prepare();
    }

    private void Close()
    {
        _lookup?.Dispose();
        _db?.Dispose();
        _lookup = null;
        _db = null;
    }

    /// <summary>NAT64 (64:ff9b::/96, used by IPv6-only mobile and fibre networks) carries an IPv4 address in its last 4 bytes.</summary>
    private static IPAddress UnwrapNat64(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address;
        Span<byte> b = stackalloc byte[16];
        address.TryWriteBytes(b, out _);
        return b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].IndexOfAnyExcept((byte)0) < 0
            ? new IPAddress(b[12..])
            : address;
    }

    private static byte[] Key(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ? address.MapToIPv6() : address).GetAddressBytes();

    /// <summary>True for addresses on the local network (private, link-local, loopback, multicast).</summary>
    public static bool IsLocal(IPAddress address) => IsPrivate(UnwrapNat64(address));

    private static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 127 || b[0] >= 224
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168)
                   || (b[0] == 169 && b[1] == 254)
                   || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        var v6 = address.GetAddressBytes();
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || (v6[0] & 0xFE) == 0xFC;
    }

    public void Dispose()
    {
        lock (_lock)
            Close();
    }
}
