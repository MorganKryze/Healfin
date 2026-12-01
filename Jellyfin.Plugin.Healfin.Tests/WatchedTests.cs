using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Row = Jellyfin.Plugin.Healfin.Probes.WatchedProbe.Row;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class WatchedTests : IDisposable
{
    private static readonly PluginConfiguration Config = new();
    private static readonly Guid Alice = Guid.NewGuid(), Bob = Guid.NewGuid(), Show = Guid.NewGuid();
    private static readonly Guid Sentinel = new("00000000-0000-0000-0000-000000000001");
    private readonly string _dir = Directory.CreateTempSubdirectory("healfin-tests-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
    private readonly ProbeStore _store;
    private readonly WatchedProbe _probe;

    public WatchedTests()
    {
        _store = new ProbeStore(Path.Combine(_dir, "healfin.db"), NullLogger<ProbeStore>.Instance);
        _probe = new WatchedProbe(new ServiceCollection().BuildServiceProvider(), _store, _time);
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    // An episode watched by a user: one row per key, as Jellyfin writes them (GUID key + provider keys).
    private static IEnumerable<Row> Watched(Guid user, Guid item, bool anchored = true, bool played = true, int playCount = 1)
    {
        yield return new Row(user, item, item.ToString(), played, playCount, null);
        if (anchored)
        {
            yield return new Row(user, item, "tt1234567001001", played, playCount, null);
        }
    }

    private static WatchedProbe.Measure Measure(IEnumerable<Row> rows, IReadOnlyDictionary<Guid, Guid>? series = null, bool armed = false) =>
        new(rows.ToList(), series ?? new Dictionary<Guid, Guid>(), armed);

    private ProbeResult AtPlateau(WatchedProbe.Measure m)
    {
        ProbeResult r = null!;
        for (var i = 0; i < WatchedProbe.Plateau; i++)
        {
            r = _probe.Judge(m, Config);
        }

        return r;
    }

    [Fact]
    public void Couples_NotRows_AreCounted_AndARewatchIsNotALoss()
    {
        Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid(), e3 = Guid.NewGuid();
        var r = AtPlateau(Measure(Watched(Alice, e1).Concat(Watched(Alice, e2, played: false)).Concat(Watched(Bob, e1)).Concat(Watched(Bob, e3, played: false, playCount: 0))));
        Assert.Equal((Verdict.Ok, 3, 2), (r.Status, (int)r.Data!["couples"], (int)r.Data["users"]));
    }

    [Fact]
    public void ACoupleWithOnlyAGuidKey_IsAtRisk()
    {
        var r = AtPlateau(Measure(Watched(Alice, Guid.NewGuid()).Concat(Watched(Alice, Guid.NewGuid(), anchored: false))));
        Assert.Equal(1, (int)r.Data!["atRisk"]);
    }

    [Fact]
    public void DetachedRows_AreReported_ButNotCountedAsCouples()
    {
        var rows = Watched(Alice, Guid.NewGuid()).Append(new Row(Alice, Sentinel, "tt7654321001001", true, 1, new DateTime(2026, 11, 30)));
        var r = AtPlateau(Measure(rows));
        Assert.Equal((1, 1, 1), ((int)r.Data!["couples"], (int)r.Data["detachedRows"], (int)r.Data["detachedPlayed"]));
        Assert.Equal(Verdict.Ok, r.Status);
        Assert.Equal(Verdict.Warn, AtPlateau(Measure(rows, armed: true)).Status); // the purge would destroy re-adoptable watched
    }

    [Fact]
    public void ALoss_IsOnlyConcludedAtThePlateau_PerUserAndSeries_AndStaysRedAWeek()
    {
        Guid e1 = Guid.NewGuid(), e2 = Guid.NewGuid(), movie = Guid.NewGuid();
        var seriesOf = new Dictionary<Guid, Guid> { [e1] = Show, [e2] = Show };
        AtPlateau(Measure(Watched(Alice, e1).Concat(Watched(Alice, e2)).Concat(Watched(Alice, movie)).Concat(Watched(Bob, movie)), seriesOf));

        // Alice loses an episode while Bob watches a new film: the net count hides nothing.
        var after = Measure(Watched(Alice, e1).Concat(Watched(Alice, movie)).Concat(Watched(Bob, movie)).Concat(Watched(Bob, Guid.NewGuid())), seriesOf);
        var first = _probe.Judge(after, Config);
        Assert.Equal((Verdict.Unknown, "settling 1/3: 4 couples, conclude nothing yet"), (first.Status, first.Reason));
        var r = AtPlateau(after);
        Assert.Equal(Verdict.Fail, r.Status); // 1 of 4: 25 %
        var loss = Assert.Single(((WatchedProbe.Detail)r.Detail!).Losses);
        Assert.Equal((Alice.ToString("N"), Show.ToString("N"), 1), (loss.User, loss.Series, loss.Couples));

        _time.Advance(TimeSpan.FromDays(7));
        Assert.Equal(Verdict.Ok, _probe.Judge(after, Config).Status);
    }
}
