using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class StoreTests : IDisposable
{
    private static readonly DateTimeOffset Day1 = new(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("healfin-tests-").FullName;

    private string DbPath => Path.Combine(_dir, "sub", "healfin.db");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ProbeStore Open() => new(DbPath, NullLogger<ProbeStore>.Instance);

    [Fact]
    public void Latest_SurvivesReopening_AndSchemaIsVersioned()
    {
        using (var store = Open())
        {
            store.Save("p", new ProbeResult(Verdict.Warn, "drift"), Day1, 400);
            store.Save("p", new ProbeResult(Verdict.Ok, "fine"), Day1.AddMinutes(1), 400);
        }

        using var again = Open();
        var (probe, result, at) = Assert.Single(again.LoadLatest());
        Assert.Equal(("p", Verdict.Ok, "fine", Day1.AddMinutes(1)), (probe, result.Status, result.Reason, at));
        Assert.Equal(ProbeStore.SchemaVersion, UserVersion());
    }

    [Fact]
    public void DataAndDetail_SurviveARestart()
    {
        using (var store = Open())
        {
            var data = new Dictionary<string, object> { ["dead"] = 0, ["absent"] = 1, ["busy"] = "idle", ["armed"] = true };
            store.Save("p", new ProbeResult(Verdict.Warn, "0 dead, 1 absent", data) { Detail = new { Absent = new[] { "/media/a.mkv" } } }, Day1, 400);
        }

        using var again = Open();
        var (_, result, _) = Assert.Single(again.LoadLatest());
        Assert.Equal(1, result.Data!["absent"]);
        Assert.Equal("idle", result.Data["busy"]);
        Assert.Equal(true, result.Data["armed"]);
        Assert.Equal("""{"absent":["/media/a.mkv"]}""", System.Text.Json.JsonSerializer.Serialize(result.Detail));
    }

    [Fact]
    public void AVersion4File_IsUpgraded_AndKeepsItsLatestResults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        using (var db = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE latest (probe TEXT PRIMARY KEY, status TEXT NOT NULL, reason TEXT NOT NULL, at INTEGER NOT NULL);
                CREATE TABLE daily (probe TEXT NOT NULL, day TEXT NOT NULL, status TEXT NOT NULL, reason TEXT NOT NULL, rank INTEGER NOT NULL, PRIMARY KEY (probe, day));
                CREATE TABLE image_daily (day TEXT, library TEXT, item_type TEXT, image_type TEXT, items INTEGER, with_image INTEGER, missing_file INTEGER, PRIMARY KEY (day, library, item_type, image_type));
                CREATE TABLE watched_daily (day TEXT, user_id TEXT, series TEXT, couples INTEGER, PRIMARY KEY (day, user_id, series));
                CREATE TABLE plateau (probe TEXT PRIMARY KEY, concluded TEXT NOT NULL);
                INSERT INTO latest VALUES ('p', 'ok', 'fine', 0);
                PRAGMA user_version = 4;
                """;
            cmd.ExecuteNonQuery();
        }

        using var store = Open();
        var (_, result, _) = Assert.Single(store.LoadLatest());
        Assert.Equal(("fine", null), (result.Reason, result.Data));
        Assert.Equal(ProbeStore.SchemaVersion, UserVersion());
    }

    [Fact]
    public void Daily_KeepsTheWorstVerdictOfTheDay()
    {
        using var store = Open();
        store.Save("p", new ProbeResult(Verdict.Ok, "fine"), Day1, 400);
        store.Save("p", new ProbeResult(Verdict.Fail, "lost"), Day1.AddHours(1), 400);
        store.Save("p", new ProbeResult(Verdict.Ok, "fine again"), Day1.AddHours(2), 400);
        store.Save("p", new ProbeResult(Verdict.Ok, "next day"), Day1.AddDays(1), 400);

        Assert.Equal([("2026-12-01", Verdict.Fail, "lost"), ("2026-12-02", Verdict.Ok, "next day")], store.History("p"));
    }

    [Fact]
    public void Retention_PurgesOlderDays()
    {
        using var store = Open();
        store.Save("p", new ProbeResult(Verdict.Ok, "old"), Day1, 2);
        store.Save("p", new ProbeResult(Verdict.Ok, "kept"), Day1.AddDays(2), 2);
        store.Save("p", new ProbeResult(Verdict.Ok, "now"), Day1.AddDays(4), 2);

        Assert.Equal(["2026-12-03", "2026-12-05"], store.History("p").Select(h => h.Day));
    }

    [Fact]
    public void ANewerSchema_LeavesTheStoreUnusable_WithoutThrowing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        using (var db = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99";
            cmd.ExecuteNonQuery();
        }

        using var store = Open();
        store.Save("p", new ProbeResult(Verdict.Ok, "fine"), Day1, 400);
        Assert.Empty(store.LoadLatest());
        Assert.Equal(99, UserVersion());
    }

    private long UserVersion()
    {
        using var db = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)cmd.ExecuteScalar()!;
    }
}
