using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class RunnerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("healfin-tests-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private ProbeRunner Runner(params IProbe[] probes) => new(
        probes,
        new ProbeStore(Path.Combine(_dir, "healfin.db"), NullLogger<ProbeStore>.Instance),
        _time,
        new ServiceCollection().BuildServiceProvider(),
        NullLogger<ProbeRunner>.Instance)
    {
        StableSince = _time.GetUtcNow(),
        IdleGate = _ => Task.FromResult(true),
    };

    [Fact]
    public async Task AHeavyProbe_WaitsWhileTheServerIsNotIdle()
    {
        var runs = 0;
        var runner = Runner(new FakeProbe("h", _ => { runs++; return Ok; }, heavy: true, needsIdle: true));
        runner.IdleGate = _ => Task.FromResult(false);
        Assert.Equal(RunOutcome.NotIdle, await runner.RunNowAsync("h", default));
        Assert.Equal(0, runs);

        runner.IdleGate = _ => Task.FromResult(true);
        Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("h", default));
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData(3, 0)]     // inside 02:00-06:00
    [InlineData(1, 60)]    // one hour before it opens
    [InlineData(6, 1200)]  // just closed: tomorrow 02:00
    public void TheNightWindow_DelaysScheduledHeavyRuns(int hour, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), ProbeRunner.UntilWindow(new DateTimeOffset(2026, 12, 1, hour, 0, 0, TimeSpan.Zero)));

    [Theory]
    [InlineData(3, null, 0)]        // never measured: due now
    [InlineData(3, 1.0, 0)]           // inside the window, last measure before it opened: due
    [InlineData(3, 2.5, 1380)]      // measured tonight: next opening, tomorrow 02:00
    [InlineData(14, 1.0, 0)]          // last night missed (measure from before 02:00): caught up in the day
    [InlineData(14, 4.0, 720)]        // measured last night: tonight 02:00
    [InlineData(1, -20.0, 60)]        // 01:00, measured yesterday at 05:00: the opening an hour away
    public void AHeavyProbe_IsDueOncePerNight_FromTheWindowOpening(int hour, double? lastHour, int minutes)
    {
        var now = new DateTimeOffset(2026, 12, 14, hour, 0, 0, TimeSpan.Zero);
        DateTimeOffset? last = lastHour is { } h ? new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero).AddHours(h) : null;
        Assert.Equal(TimeSpan.FromMinutes(minutes), ProbeRunner.UntilDue(now, last));
    }

    [Fact]
    public void ALongMeasure_DoesNotShiftTheNextNight()
    {
        // Prod 2026-12-11: 977 s from 04:17:55. The next run still starts at the opening, not 24 h after the end.
        var end = new DateTimeOffset(2026, 12, 11, 4, 34, 12, TimeSpan.Zero);
        Assert.Equal(end.Date.AddDays(1).AddHours(2), (end + ProbeRunner.UntilDue(end, end)).DateTime);
    }

    [Fact]
    public async Task ANightMissedForABusyServer_IsSaid_UntilTheCatchUpMeasures()
    {
        var runner = Runner(new FakeProbe("h", _ => Ok, heavy: true, needsIdle: true));
        await runner.RunNowAsync("h", default);                  // measured at 03:00
        _time.Advance(TimeSpan.FromHours(24) + TimeSpan.FromHours(4)); // next night, 07:00: window closed, nothing measured
        runner.IdleGate = _ => Task.FromResult(false);
        Assert.Equal(RunOutcome.NotIdle, await runner.RunNowAsync("h", default));
        Assert.Equal("fine; night missed, server busy, measured once idle", runner.View("h")!.Reason);

        runner.IdleGate = _ => Task.FromResult(true);
        await runner.RunNowAsync("h", default);
        Assert.Equal("fine", runner.View("h")!.Reason);
    }

    [Fact]
    public async Task ARefusalInTheDay_AfterTheNightWasMeasured_IsNoMissedNight()
    {
        var runner = Runner(new FakeProbe("h", _ => Ok, heavy: true, needsIdle: true));
        await runner.RunNowAsync("h", default);
        _time.Advance(TimeSpan.FromHours(10));
        runner.IdleGate = _ => Task.FromResult(false);
        await runner.RunNowAsync("h", default);
        Assert.Equal("fine", runner.View("h")!.Reason);
    }

    [Fact]
    public async Task OnlyAProbeThatNeedsIdle_WaitsForAnIdleServer()
    {
        var runs = 0;
        var runner = Runner(new FakeProbe("h", _ => { runs++; return Ok; }, heavy: true));
        runner.IdleGate = _ => Task.FromResult(false);
        Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("h", default));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task UnclassifiedError_IsUnknown_ThenDisabledAtTheThirdInARow()
    {
        var runner = Runner(new FakeProbe("p", _ => throw new InvalidOperationException("/secret/path")));

        Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("p", default));
        var view = runner.View("p")!;
        Assert.Equal((Verdict.Unknown, "error: InvalidOperationException", false), (view.Verdict, view.Reason, view.Disabled));

        await runner.RunNowAsync("p", default);
        Assert.Equal(RunOutcome.Disabled, await runner.RunNowAsync("p", default));
        view = runner.View("p")!;
        Assert.True(view.Disabled);
        Assert.Equal(Verdict.Unknown, view.Verdict);
        Assert.Equal("disabled: error: InvalidOperationException, 3 consecutive failures", view.Reason);
        Assert.Equal(RunOutcome.Disabled, await runner.RunNowAsync("p", default));
    }

    [Fact]
    public async Task ASuccess_ResetsTheErrorCount()
    {
        var fail = true;
        var runner = Runner(new FakeProbe("p", _ => fail ? throw new IOException() : Ok));
        await runner.RunNowAsync("p", default);
        await runner.RunNowAsync("p", default);
        fail = false;
        await runner.RunNowAsync("p", default);
        fail = true;
        await runner.RunNowAsync("p", default);
        await runner.RunNowAsync("p", default);
        Assert.False(runner.View("p")!.Disabled);
    }

    [Fact]
    public async Task MissingService_DisablesAtOnce()
    {
        var runner = Runner(new FakeProbe("p", _ => { new ServiceCollection().BuildServiceProvider().Require<IDisposable>(); return Ok; }));
        Assert.Equal(RunOutcome.Disabled, await runner.RunNowAsync("p", default));
        Assert.Equal("disabled: service IDisposable not registered", runner.View("p")!.Reason);
    }

    [Theory]
    [InlineData("SELECT b.NoSuchColumn FROM sqlite_master b", "disabled: schema mismatch on b.NoSuchColumn")]
    [InlineData("SELECT * FROM NoSuchTable", "disabled: schema mismatch on NoSuchTable")]
    public async Task SchemaMismatch_DisablesAtOnce_AndNamesTheColumn(string sql, string reason)
    {
        var runner = Runner(new FakeProbe("p", _ =>
        {
            using var db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteScalar();
            return Ok;
        }));
        Assert.Equal(RunOutcome.Disabled, await runner.RunNowAsync("p", default));
        Assert.Equal(reason, runner.View("p")!.Reason);
    }

    [Fact]
    public async Task WindowExceeded_KeepsTheLastResult_AndCountsNoError()
    {
        var hang = false;
        var runner = Runner(new FakeProbe("p", ct => hang ? Hang(ct) : Ok, maxDuration: TimeSpan.FromMilliseconds(50)));
        await runner.RunNowAsync("p", default);
        hang = true;
        for (var i = 0; i < ProbeRunner.MaxConsecutiveErrors; i++)
        {
            Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("p", default));
        }

        var view = runner.View("p")!;
        Assert.Equal((Verdict.Ok, "fine", false), (view.Verdict, view.Reason, view.Disabled));
    }

    [Fact]
    public async Task AResultOlderThanTwoCadences_IsStaleAndUnknown()
    {
        var runner = Runner(new FakeProbe("p", _ => Ok));
        await runner.RunNowAsync("p", default);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(Verdict.Ok, runner.Snapshot().Status);

        _time.Advance(TimeSpan.FromSeconds(1));
        var (status, probes) = runner.Snapshot();
        Assert.Equal(Verdict.Unknown, status);
        Assert.True(probes[0].Stale);
        Assert.Equal("stale: fine", probes[0].Reason);
    }

    [Fact]
    public async Task AHeavyProbeRunning_MakesAnotherHeavyRunBusy_ButNotALightOne()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource<ProbeResult>();
        var runner = Runner(
            new FakeProbe("heavy1", _ => { started.SetResult(); return release.Task.Result; }, heavy: true),
            new FakeProbe("heavy2", _ => Ok, heavy: true),
            new FakeProbe("light", _ => Ok));

        var first = runner.RunNowAsync("heavy1", default);
        await started.Task;

        Assert.Equal(RunOutcome.Busy, await runner.RunNowAsync("heavy2", default));
        Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("light", default));
        release.SetResult(Ok);
        Assert.Equal(RunOutcome.Ran, await first);
        Assert.Equal(RunOutcome.Ran, await runner.RunNowAsync("heavy2", default));
    }

    [Fact]
    public async Task Results_SurviveARestart()
    {
        await Runner(new FakeProbe("p", _ => Ok)).RunNowAsync("p", default);

        var again = Runner(new FakeProbe("p", _ => Ok));
        again.StableSince = null;
        using var cts = new CancellationTokenSource();
        await again.StartAsync(cts.Token);
        // The runner loads the kept results before waiting for the host; give it a moment, then stop it.
        for (var i = 0; i < 100 && again.View("p")!.MeasuredAt is null; i++)
        {
            await Task.Delay(10);
        }

        await again.StopAsync(default);
        // Before the server is stable nothing is concluded, but the kept result's age shows.
        var view = again.View("p")!;
        Assert.Equal((Verdict.Unknown, "starting"), (view.Verdict, view.Reason));
        Assert.Equal(_time.GetUtcNow(), view.MeasuredAt);
    }

    private static ProbeResult Ok => new(Verdict.Ok, "fine");

    private static ProbeResult Hang(CancellationToken ct)
    {
        Task.Delay(Timeout.Infinite, ct).GetAwaiter().GetResult();
        return Ok;
    }

    [Fact]
    public async Task WithoutAFreshMeasure_TheEntryCarriesTheUnmeasuredData()
    {
        var fail = false;
        var probe = new FakeProbe("p", _ => fail ? throw new IOException() : new ProbeResult(Verdict.Ok, "fine", new Dictionary<string, object> { ["restartReady"] = "GO" }))
        {
            Unmeasured = new Dictionary<string, object> { ["restartReady"] = "NO-GO" },
        };
        var runner = Runner(probe);
        Assert.Equal("NO-GO", runner.View("p")!.Data!["restartReady"]);

        await runner.RunNowAsync("p", default);
        Assert.Equal("GO", runner.View("p")!.Data!["restartReady"]);

        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("NO-GO", runner.View("p")!.Data!["restartReady"]);

        fail = true;
        await runner.RunNowAsync("p", default);
        Assert.Equal("NO-GO", runner.View("p")!.Data!["restartReady"]);
    }

    [Fact]
    public async Task AHeavyResult_StaysFreshOneNightLate_ThenTurnsStale()
    {
        // Prod 2026-12-14: a 31 h old result still read fresh with 48 h.
        var runner = Runner(new FakeProbe("h", _ => Ok, heavy: true));
        await runner.RunNowAsync("h", default);
        _time.Advance(TimeSpan.FromHours(29));
        Assert.False(runner.View("h")!.Stale);
        _time.Advance(TimeSpan.FromHours(2));
        Assert.True(runner.View("h")!.Stale);
    }

    private sealed class FakeProbe(string id, Func<CancellationToken, ProbeResult> run, bool heavy = false, TimeSpan? maxDuration = null, bool needsIdle = false) : IProbe
    {
        public IReadOnlyDictionary<string, object>? Unmeasured { get; init; }

        public string Id => id;

        public TimeSpan Cadence => TimeSpan.FromMinutes(1);

        public bool Heavy => heavy;

        public bool NeedsIdle => needsIdle;

        public TimeSpan MaxDuration => maxDuration ?? TimeSpan.FromSeconds(10);

        public Task<ProbeResult> RunAsync(CancellationToken cancellationToken) => Task.Run(() => run(cancellationToken), CancellationToken.None);
    }
}
