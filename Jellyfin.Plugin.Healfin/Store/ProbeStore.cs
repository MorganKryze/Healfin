using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.Healfin.Probes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Healfin.Store;

/// <summary>Image coverage of one (library, item type, image type): items, items with the image, declared images missing on disk.</summary>
public sealed record ImageCount(string Library, string ItemType, string ImageType, int Items, int WithImage, int MissingFile);

/// <summary>
/// Healfin's own SQLite file (never jellyfin.db): the latest result of each probe, and its worst verdict of each day.
/// If the file cannot be used, every call becomes a no-op and results live in memory only. A result keeps its data and
/// detail: a nightly probe is not re-measured before the next night, and its detail must survive a restart.
/// </summary>
public sealed class ProbeStore(string path, ILogger<ProbeStore> log) : IDisposable
{
    public const int SchemaVersion = 5;

    private const string SchemaV1 = """
        BEGIN;
        CREATE TABLE latest (probe TEXT PRIMARY KEY, status TEXT NOT NULL, reason TEXT NOT NULL, at INTEGER NOT NULL);
        CREATE TABLE daily (probe TEXT NOT NULL, day TEXT NOT NULL, status TEXT NOT NULL, reason TEXT NOT NULL,
                            rank INTEGER NOT NULL, PRIMARY KEY (probe, day));
        PRAGMA user_version = 1;
        COMMIT;
        """;

    private const string SchemaV2 = """
        BEGIN;
        CREATE TABLE image_daily (day TEXT NOT NULL, library TEXT NOT NULL, item_type TEXT NOT NULL, image_type TEXT NOT NULL,
                                  items INTEGER NOT NULL, with_image INTEGER NOT NULL, missing_file INTEGER NOT NULL,
                                  PRIMARY KEY (day, library, item_type, image_type));
        PRAGMA user_version = 2;
        COMMIT;
        """;

    private const string SchemaV3 = """
        BEGIN;
        CREATE TABLE watched_daily (day TEXT NOT NULL, user_id TEXT NOT NULL, series TEXT NOT NULL, couples INTEGER NOT NULL,
                                    PRIMARY KEY (day, user_id, series));
        PRAGMA user_version = 3;
        COMMIT;
        """;

    private const string SchemaV4 = """
        BEGIN;
        CREATE TABLE plateau (probe TEXT PRIMARY KEY, concluded TEXT NOT NULL);
        PRAGMA user_version = 4;
        COMMIT;
        """;

    private const string SchemaV5 = """
        BEGIN;
        ALTER TABLE latest ADD COLUMN data TEXT;
        ALTER TABLE latest ADD COLUMN detail TEXT;
        PRAGMA user_version = 5;
        COMMIT;
        """;

    // Same shape as the API answers (camelCase), so a stored detail is served as it was measured.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ponytail: one connection behind one lock; the writes are a few rows a minute.
    private readonly Lock _gate = new();
    private SqliteConnection? _db;
    private bool _broken;

    public IReadOnlyList<(string Probe, ProbeResult Result, DateTimeOffset At)> LoadLatest()
    {
        lock (_gate)
        {
            var rows = new List<(string, ProbeResult, DateTimeOffset)>();
            if (Open() is not { } db)
            {
                return rows;
            }

            try
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT probe, status, reason, at, data, detail FROM latest";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var data = r.IsDBNull(4) ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(r.GetString(4), Json)?
                        .ToDictionary(kv => kv.Key, kv => Plain(kv.Value));
                    var result = new ProbeResult(Enum.Parse<Verdict>(r.GetString(1), ignoreCase: true), r.GetString(2), data)
                    {
                        Detail = r.IsDBNull(5) ? null : JsonSerializer.Deserialize<JsonElement>(r.GetString(5)),
                    };
                    rows.Add((r.GetString(0), result, DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3))));
                }
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Healfin store: could not load the latest results");
            }

            return rows;
        }
    }

    /// <summary>Daily worst verdicts of a probe, oldest first.</summary>
    public IReadOnlyList<(string Day, Verdict Status, string Reason)> History(string probe)
    {
        lock (_gate)
        {
            var rows = new List<(string, Verdict, string)>();
            if (Open() is not { } db)
            {
                return rows;
            }

            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT day, status, reason FROM daily WHERE probe = $p ORDER BY day";
            cmd.Parameters.AddWithValue("$p", probe);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add((r.GetString(0), Enum.Parse<Verdict>(r.GetString(1), ignoreCase: true), r.GetString(2)));
            }

            return rows;
        }
    }

    public void Save(string probe, ProbeResult result, DateTimeOffset at, int retentionDays)
    {
        lock (_gate)
        {
            if (Open() is not { } db)
            {
                return;
            }

            try
            {
                using var cmd = db.CreateCommand();
                // ponytail: the retention purge runs on every save; the daily table holds probes x days rows, a few thousand at most.
                cmd.CommandText = """
                    INSERT INTO latest VALUES ($p, $s, $r, $at, $data, $detail)
                      ON CONFLICT (probe) DO UPDATE SET status = excluded.status, reason = excluded.reason, at = excluded.at,
                        data = excluded.data, detail = excluded.detail;
                    INSERT INTO daily VALUES ($p, $day, $s, $r, $rank)
                      ON CONFLICT (probe, day) DO UPDATE SET status = excluded.status, reason = excluded.reason, rank = excluded.rank
                      WHERE excluded.rank >= daily.rank;
                    DELETE FROM daily WHERE day < $cutoff;
                    """;
                cmd.Parameters.AddWithValue("$p", probe);
                cmd.Parameters.AddWithValue("$s", result.Status.Wire());
                cmd.Parameters.AddWithValue("$r", result.Reason);
                cmd.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$data", result.Data is null ? DBNull.Value : JsonSerializer.Serialize(result.Data, Json));
                cmd.Parameters.AddWithValue("$detail", result.Detail is null ? DBNull.Value : JsonSerializer.Serialize(result.Detail, Json));
                cmd.Parameters.AddWithValue("$day", Day(at));
                cmd.Parameters.AddWithValue("$rank", result.Status.Rank());
                cmd.Parameters.AddWithValue("$cutoff", Day(at.AddDays(-retentionDays)));
                cmd.ExecuteNonQuery();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Healfin store: could not save the result of {Probe}", probe);
            }
        }
    }

    /// <summary>
    /// Keeps, per day and (library, item type, image type), the best coverage seen that day, then applies the retention.
    /// The best, not the last: a loss during the day must not erase the reference it is measured against.
    /// </summary>
    public void SaveImageDay(DateTimeOffset at, IReadOnlyCollection<ImageCount> rows, int retentionDays) =>
        Write("image coverage", at, retentionDays, "image_daily", rows, """
            INSERT INTO image_daily VALUES ($day, $a, $b, $c, $n, $w, $m)
              ON CONFLICT DO UPDATE SET items = excluded.items, with_image = excluded.with_image, missing_file = excluded.missing_file
              WHERE excluded.with_image > image_daily.with_image
            """, (cmd, r) =>
        {
            cmd.Parameters.AddWithValue("$a", r.Library);
            cmd.Parameters.AddWithValue("$b", r.ItemType);
            cmd.Parameters.AddWithValue("$c", r.ImageType);
            cmd.Parameters.AddWithValue("$n", r.Items);
            cmd.Parameters.AddWithValue("$w", r.WithImage);
            cmd.Parameters.AddWithValue("$m", r.MissingFile);
        });

    /// <summary>Per (library, item type, image type), the best day of the last <paramref name="days"/> days, today included.</summary>
    public IReadOnlyList<ImageCount> ImageBest(DateTimeOffset now, int days) =>
        Read($"SELECT library, item_type, image_type, items, max(with_image), missing_file FROM image_daily WHERE day >= $from GROUP BY 1, 2, 3",
            now.AddDays(1 - days), r => new ImageCount(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5)));

    /// <summary>All image rows, oldest day first.</summary>
    public IReadOnlyList<(string Day, ImageCount Count)> ImageDays() =>
        Read("SELECT * FROM image_daily WHERE day >= $from ORDER BY day, library, item_type, image_type", DateTimeOffset.MinValue,
            r => (r.GetString(0), new ImageCount(r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6))));

    /// <summary>Keeps, per day and (user, series), the most watched couples seen that day.</summary>
    public void SaveWatchedDay(DateTimeOffset at, IReadOnlyCollection<(string User, string Series, int Couples)> rows, int retentionDays) =>
        Write("watched counts", at, retentionDays, "watched_daily", rows, """
            INSERT INTO watched_daily VALUES ($day, $u, $s, $n)
              ON CONFLICT DO UPDATE SET couples = excluded.couples WHERE excluded.couples > watched_daily.couples
            """, (cmd, r) =>
        {
            cmd.Parameters.AddWithValue("$u", r.User);
            cmd.Parameters.AddWithValue("$s", r.Series);
            cmd.Parameters.AddWithValue("$n", r.Couples);
        });

    /// <summary>Per (user, series), the most couples of the last <paramref name="days"/> days, today included.</summary>
    public IReadOnlyList<(string User, string Series, int Couples)> WatchedBest(DateTimeOffset now, int days) =>
        Read("SELECT user_id, series, max(couples) FROM watched_daily WHERE day >= $from GROUP BY 1, 2", now.AddDays(1 - days),
            r => (r.GetString(0), r.GetString(1), r.GetInt32(2)));

    /// <summary>Hash of the last concluded reading of a probe, or null.</summary>
    public string? Concluded(string probe) =>
        Read("SELECT concluded FROM plateau WHERE probe = $p", DateTimeOffset.MinValue, r => r.GetString(0), ("$p", probe)).FirstOrDefault();

    public void SaveConcluded(string probe, string hash)
    {
        lock (_gate)
        {
            if (Open() is not { } db)
            {
                return;
            }

            try
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO plateau VALUES ($p, $h) ON CONFLICT (probe) DO UPDATE SET concluded = excluded.concluded";
                cmd.Parameters.AddWithValue("$p", probe);
                cmd.Parameters.AddWithValue("$h", hash);
                cmd.ExecuteNonQuery();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Healfin store: could not save the plateau of {Probe}", probe);
            }
        }
    }

    private void Write<T>(string what, DateTimeOffset at, int retentionDays, string table, IReadOnlyCollection<T> rows, string sql, Action<SqliteCommand, T> bind)
    {
        lock (_gate)
        {
            if (Open() is not { } db)
            {
                return;
            }

            try
            {
                using var tx = db.BeginTransaction();
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"DELETE FROM {table} WHERE day < $cutoff";
                cmd.Parameters.AddWithValue("$cutoff", Day(at.AddDays(-retentionDays)));
                cmd.ExecuteNonQuery();
                cmd.CommandText = sql;
                foreach (var row in rows)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$day", Day(at));
                    bind(cmd, row);
                    cmd.ExecuteNonQuery();
                }

                tx.Commit();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Healfin store: could not save the {What}", what);
            }
        }
    }

    private List<T> Read<T>(string sql, DateTimeOffset from, Func<SqliteDataReader, T> map, params (string Name, object Value)[] extra)
    {
        lock (_gate)
        {
            var rows = new List<T>();
            if (Open() is not { } db)
            {
                return rows;
            }

            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            if (sql.Contains("$from", StringComparison.Ordinal))
            {
                cmd.Parameters.AddWithValue("$from", from == DateTimeOffset.MinValue ? string.Empty : Day(from));
            }

            foreach (var (name, value) in extra)
            {
                cmd.Parameters.AddWithValue(name, value);
            }

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add(map(r));
            }

            return rows;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db?.Dispose();
            _db = null;
        }
    }

    // Back to the CLR types a probe puts in its data, so code reading a loaded result sees what a fresh one holds.
    private static object Plain(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when e.TryGetInt32(out var i) => i,
        JsonValueKind.Number when e.TryGetInt64(out var l) => l,
        JsonValueKind.Number => e.GetDouble(),
        _ => e.Clone(),
    };

    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private SqliteConnection? Open()
    {
        if (_db is not null || _broken)
        {
            return _db;
        }

        SqliteConnection? db = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version";
            var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > SchemaVersion)
            {
                throw new InvalidOperationException($"healfin.db schema {version} is newer than this build ({SchemaVersion})");
            }

            foreach (var (target, script) in new[] { (1, SchemaV1), (2, SchemaV2), (3, SchemaV3), (4, SchemaV4), (5, SchemaV5) })
            {
                if (version < target)
                {
                    cmd.CommandText = script;
                    cmd.ExecuteNonQuery();
                }
            }

            _db = db;
        }
        catch (Exception e)
        {
            db?.Dispose();
            _broken = true;
            log.LogError(e, "Healfin store unavailable at {Path}: results are kept in memory only", path);
        }

        return _db;
    }
}
