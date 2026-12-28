using System.Globalization;
using System.Text;

namespace NetPulse.Core;

public enum Period { Hourly, Daily, Weekly }

public sealed record UsagePoint(DateTime LocalStart, long Down, long Up);
public sealed record AppTotal(string Name, string Path, long Down, long Up);

/// <summary>
/// Hourly buckets in SQLite. Adds are kept in memory and written by Flush(), to limit disk writes.
/// Two series are stored: adapter totals (all traffic) and per-app bytes (only while ETW is running).
/// </summary>
public sealed class HistoryStore : IDisposable
{
    readonly Sqlite _db;
    readonly object _gate = new();
    readonly Dictionary<long, (long Down, long Up)> _totals = new();
    readonly Dictionary<(long Hour, string Name, string Path), (long Down, long Up)> _apps = new();

    public HistoryStore(string file)
    {
        _db = new Sqlite(file);
        _db.Run("CREATE TABLE IF NOT EXISTS totals(hour INTEGER PRIMARY KEY, down INTEGER NOT NULL, up INTEGER NOT NULL)");
        _db.Run("CREATE TABLE IF NOT EXISTS apps(hour INTEGER NOT NULL, name TEXT NOT NULL, path TEXT NOT NULL, " +
                "down INTEGER NOT NULL, up INTEGER NOT NULL, PRIMARY KEY(hour, name, path))");
        _db.Run("CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)");
        _db.Run("CREATE TABLE IF NOT EXISTS known(path TEXT PRIMARY KEY)");
    }

    static long HourOf(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds() / 3600;

    public void AddTotal(DateTime utc, long down, long up)
    {
        if (down + up == 0) return;
        lock (_gate)
        {
            var key = HourOf(utc);
            _totals.TryGetValue(key, out var v);
            _totals[key] = (v.Down + down, v.Up + up);
        }
    }

    public void AddApp(DateTime utc, string name, string path, long down, long up)
    {
        if (down + up == 0) return;
        lock (_gate)
        {
            var key = (HourOf(utc), name, path);
            _apps.TryGetValue(key, out var v);
            _apps[key] = (v.Down + down, v.Up + up);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_totals.Count == 0 && _apps.Count == 0) return;
            _db.Run("BEGIN IMMEDIATE");
            try
            {
                foreach (var (hour, v) in _totals)
                    _db.Run("INSERT INTO totals VALUES(?,?,?) ON CONFLICT(hour) DO UPDATE SET " +
                            "down=down+excluded.down, up=up+excluded.up", hour, v.Down, v.Up);
                foreach (var (k, v) in _apps)
                    _db.Run("INSERT INTO apps VALUES(?,?,?,?,?) ON CONFLICT(hour,name,path) DO UPDATE SET " +
                            "down=down+excluded.down, up=up+excluded.up", k.Hour, k.Name, k.Path, v.Down, v.Up);
                _db.Run("COMMIT");
                _totals.Clear();
                _apps.Clear();
            }
            catch
            {
                _db.Run("ROLLBACK");
                throw;
            }
        }
    }

    static DateTime Bucket(long hour, Period period, TimeZoneInfo zone, DayOfWeek weekStart)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(hour * 3600).UtcDateTime, zone);
        return period switch
        {
            Period.Hourly => new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0),
            Period.Daily => local.Date,
            _ => local.Date.AddDays(-((7 + (int)local.DayOfWeek - (int)weekStart) % 7))
        };
    }

    public List<UsagePoint> Query(Period period, DateTime sinceUtc, TimeZoneInfo? zone = null, DayOfWeek? weekStart = null)
    {
        zone ??= TimeZoneInfo.Local;
        var first = weekStart ?? CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        lock (_gate)
        {
            Flush();
            return _db.Run("SELECT hour, down, up FROM totals WHERE hour >= ? ORDER BY hour", HourOf(sinceUtc))
                .GroupBy(r => Bucket((long)r[0]!, period, zone, first))
                .Select(g => new UsagePoint(g.Key, g.Sum(r => (long)r[1]!), g.Sum(r => (long)r[2]!)))
                .OrderBy(p => p.LocalStart).ToList();
        }
    }

    public List<AppTotal> Apps(DateTime sinceUtc)
    {
        lock (_gate)
        {
            Flush();
            return _db.Run("SELECT name, path, SUM(down), SUM(up) FROM apps WHERE hour >= ? " +
                           "GROUP BY name, path ORDER BY SUM(down)+SUM(up) DESC", HourOf(sinceUtc))
                .Select(r => new AppTotal((string)r[0]!, (string)r[1]!, (long)r[2]!, (long)r[3]!)).ToList();
        }
    }

    public (long Down, long Up) TotalSince(DateTime sinceUtc)
    {
        lock (_gate)
        {
            var from = HourOf(sinceUtc);
            var row = _db.Run("SELECT COALESCE(SUM(down),0), COALESCE(SUM(up),0) FROM totals WHERE hour >= ?", from)[0];
            long down = (long)row[0]!, up = (long)row[1]!;
            foreach (var (hour, v) in _totals)
                if (hour >= from) { down += v.Down; up += v.Up; }
            return (down, up);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _totals.Clear();
            _apps.Clear();
            _db.Run("DELETE FROM totals");
            _db.Run("DELETE FROM apps");
            _db.Run("DELETE FROM meta");
            _db.Run("DELETE FROM known");
        }
    }

    public string? GetMeta(string key)
    {
        lock (_gate) return _db.Run("SELECT value FROM meta WHERE key=?", key).FirstOrDefault()?[0] as string;
    }

    public void SetMeta(string key, string value)
    {
        lock (_gate) _db.Run("INSERT OR REPLACE INTO meta VALUES(?,?)", key, value);
    }

    /// <returns>True if this path had not been recorded before.</returns>
    public bool AddKnown(string path)
    {
        lock (_gate)
        {
            if (_db.Run("SELECT 1 FROM known WHERE path=?", path).Count > 0) return false;
            _db.Run("INSERT INTO known VALUES(?)", path);
            return true;
        }
    }

    public static string CsvField(string value)
    {
        // A leading = + - @ would be run as a formula by spreadsheet programs.
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public string ExportCsv(DateTime sinceUtc)
    {
        lock (_gate)
        {
            Flush();
            var csv = new StringBuilder("type,local_hour,utc_offset,application,path,download_bytes,upload_bytes\r\n");
            void Row(string type, long hour, string name, string path, long down, long up)
            {
                var local = DateTimeOffset.FromUnixTimeSeconds(hour * 3600).ToLocalTime();
                csv.Append(CultureInfo.InvariantCulture,
                    $"{type},{local:yyyy-MM-dd HH:mm},{local:zzz},{CsvField(name)},{CsvField(path)},{down},{up}\r\n");
            }
            foreach (var r in _db.Run("SELECT hour,down,up FROM totals WHERE hour >= ? ORDER BY hour", HourOf(sinceUtc)))
                Row("adapter_total", (long)r[0]!, "", "", (long)r[1]!, (long)r[2]!);
            foreach (var r in _db.Run("SELECT hour,name,path,down,up FROM apps WHERE hour >= ? ORDER BY hour,name", HourOf(sinceUtc)))
                Row("application", (long)r[0]!, (string)r[1]!, (string)r[2]!, (long)r[3]!, (long)r[4]!);
            return csv.ToString();
        }
    }

    public void Dispose()
    {
        try { Flush(); }
        catch (IOException ex) { Log.Error("Final history write failed", ex); }
        _db.Dispose();
    }
}
