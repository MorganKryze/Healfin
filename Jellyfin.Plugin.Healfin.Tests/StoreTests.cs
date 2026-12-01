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
