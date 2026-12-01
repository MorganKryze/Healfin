using System.Globalization;
using Jellyfin.Plugin.Healfin.Probes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Healfin.Store;

/// <summary>
/// Healfin's own SQLite file (never jellyfin.db): the latest result of each probe, and its worst verdict of each day.
/// If the file cannot be used, every call becomes a no-op and results live in memory only.
/// ponytail: a result's Data is not kept; it describes live state and is re-measured once the server is stable.
/// </summary>
public sealed class ProbeStore(string path, ILogger<ProbeStore> log) : IDisposable
{
    public const int SchemaVersion = 1;

    private const string Schema = """
        BEGIN;
        CREATE TABLE latest (probe TEXT PRIMARY KEY, status TEXT NOT NULL, reason TEXT NOT NULL, at INTEGER NOT NULL);
        CREATE TABLE daily (probe TEXT NOT NULL, day TEXT NOT NULL, status TEXT NOT NULL, reason TEXT NOT NULL,
                            rank INTEGER NOT NULL, PRIMARY KEY (probe, day));
        PRAGMA user_version = 1;
        COMMIT;
        """;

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
                cmd.CommandText = "SELECT probe, status, reason, at FROM latest";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var result = new ProbeResult(Enum.Parse<Verdict>(r.GetString(1), ignoreCase: true), r.GetString(2));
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
                    INSERT INTO latest VALUES ($p, $s, $r, $at)
                      ON CONFLICT (probe) DO UPDATE SET status = excluded.status, reason = excluded.reason, at = excluded.at;
                    INSERT INTO daily VALUES ($p, $day, $s, $r, $rank)
                      ON CONFLICT (probe, day) DO UPDATE SET status = excluded.status, reason = excluded.reason, rank = excluded.rank
                      WHERE excluded.rank >= daily.rank;
                    DELETE FROM daily WHERE day < $cutoff;
                    """;
                cmd.Parameters.AddWithValue("$p", probe);
                cmd.Parameters.AddWithValue("$s", result.Status.Wire());
                cmd.Parameters.AddWithValue("$r", result.Reason);
                cmd.Parameters.AddWithValue("$at", at.ToUnixTimeMilliseconds());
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

    public void Dispose()
    {
        lock (_gate)
        {
            _db?.Dispose();
            _db = null;
        }
    }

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

            if (version < 1)
            {
                cmd.CommandText = Schema;
                cmd.ExecuteNonQuery();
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
