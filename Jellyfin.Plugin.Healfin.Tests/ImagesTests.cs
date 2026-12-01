using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class ImagesTests : IDisposable
{
    private static readonly PluginConfiguration Config = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("healfin-tests-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero));
    private readonly ProbeStore _store;
    private readonly ImagesProbe _probe;

    public ImagesTests()
    {
        _store = new ProbeStore(Path.Combine(_dir, "healfin.db"), NullLogger<ProbeStore>.Instance);
        _probe = new ImagesProbe(new ServiceCollection().BuildServiceProvider(), _store, _time);
    }

    public void Dispose()
    {
        _store.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static ImagesProbe.Measure Movies(int items, int withPrimary, int missing = 0) => new(
        [new ImageCount("lib1", "Movie", "Primary", items, withPrimary, missing), new ImageCount("lib1", "Movie", "Backdrop", items, items, 0)],
        0, 0, [], [], []);

    private ProbeResult AtPlateau(ImagesProbe.Measure m)
    {
        ProbeResult r = null!;
        for (var i = 0; i < ImagesProbe.Plateau; i++)
        {
            r = _probe.Judge(m, Config);
        }

        return r;
    }

    [Fact]
    public void ANewCoverage_IsOnlyConcludedAtThePlateau_AndTheFirstOneIsTheBaseline()
    {
        Assert.Equal(Verdict.Unknown, _probe.Judge(Movies(4, 4), Config).Status);
        Assert.Equal(Verdict.Unknown, _probe.Judge(Movies(4, 4), Config).Status);
        var r = _probe.Judge(Movies(4, 4), Config);
        Assert.Equal((Verdict.Ok, "8/8 images, 0 lost since best of 7 days, 0 missing on disk"), (r.Status, r.Reason));
        Assert.Equal(TimeSpan.FromHours(24), _probe.Cadence);
    }

    [Fact]
    public void ALostImage_SameDay_IsJudgedAgainstTheDaysBest_EvenAfterARestart()
    {
        AtPlateau(Movies(4, 4));
        var restarted = new ImagesProbe(new ServiceCollection().BuildServiceProvider(), _store, _time);
        ProbeResult r = null!;
        for (var i = 0; i < ImagesProbe.Plateau; i++)
        {
            r = restarted.Judge(Movies(4, 3), Config);
        }

        Assert.Equal((Verdict.Fail, "7/8 images, 1 lost since best of 7 days, 0 missing on disk"), (r.Status, r.Reason)); // 25 points
        Assert.Equal(Verdict.Ok, AtPlateau(Movies(4, 4)).Status);
        Assert.Equal(Verdict.Ok, AtPlateau(Movies(4, 4)).Status);
    }

    [Fact]
    public void AfterARestart_UnchangedDataConcludesAtOnce_ButAChangeStillWaitsForItsPlateau()
    {
        AtPlateau(Movies(4, 4));
        var restarted = new ImagesProbe(new ServiceCollection().BuildServiceProvider(), _store, _time);
        Assert.Equal(Verdict.Ok, restarted.Judge(Movies(4, 4), Config).Status);
        Assert.False(restarted.Settling);

        var changed = restarted.Judge(Movies(5, 5), Config);
        Assert.Equal(Verdict.Unknown, changed.Status);
        Assert.True(restarted.Settling);
        Assert.Equal(TimeSpan.FromMinutes(5), restarted.Cadence);
    }

    [Fact]
    public void ASmallLossInABigLibrary_Warns()
    {
        AtPlateau(Movies(10000, 10000));
        Assert.Equal(Verdict.Warn, AtPlateau(Movies(10000, 9990)).Status);
        Assert.Equal(Verdict.Fail, AtPlateau(Movies(10000, 9890)).Status);
    }

    [Fact]
    public void NewItemsWithoutImages_AreNotALoss()
    {
        AtPlateau(Movies(4, 4));
        Assert.Equal(Verdict.Ok, AtPlateau(Movies(400, 4)).Status);
    }

    [Fact]
    public void DeletedItemsTakingTheirImages_AreNotALoss_ButAWipeAmongDeletionsIs()
    {
        AtPlateau(Movies(10, 10));
        Assert.Equal(Verdict.Ok, AtPlateau(Movies(8, 8)).Status);   // two films deleted with their images
        Assert.Equal(Verdict.Fail, AtPlateau(Movies(7, 5)).Status);  // one more deleted, two images wiped
    }

    [Fact]
    public void ADeclaredImageMissingOnDisk_Warns() =>
        Assert.Equal(Verdict.Warn, AtPlateau(Movies(4, 4, missing: 1)).Status);

    [Fact]
    public void ASimulatedWeek_KeepsOneRowPerDayLibraryTypeAndImageType_AndAnUnrepairedLossStaysRedSevenDays()
    {
        AtPlateau(Movies(4, 4));
        _time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(Verdict.Unknown, _probe.Judge(Movies(4, 3), Config).Status);
        Assert.Equal("1 lost since best of 7 days", AtPlateau(Movies(4, 3)).Reason.Split(", ")[1]);

        Assert.Equal(
            [
                ("2026-12-01", "lib1", "Movie", "Backdrop"), ("2026-12-01", "lib1", "Movie", "Primary"),
                ("2026-12-02", "lib1", "Movie", "Backdrop"), ("2026-12-02", "lib1", "Movie", "Primary"),
            ],
            _store.ImageDays().Select(d => (d.Day, d.Count.Library, d.Count.ItemType, d.Count.ImageType)));

        _time.Advance(TimeSpan.FromDays(5)); // 2026-12-07: day 1 still in the window
        Assert.Equal(Verdict.Fail, _probe.Judge(Movies(4, 3), Config).Status);
        _time.Advance(TimeSpan.FromDays(1)); // 2026-12-08: day 1 has left it
        Assert.Equal(Verdict.Ok, _probe.Judge(Movies(4, 3), Config).Status);
    }
}
