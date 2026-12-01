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
        Assert.Equal((Verdict.Ok, "8/8 images, 0 lost since none, 0 missing on disk"), (r.Status, r.Reason));
        Assert.Equal(TimeSpan.FromHours(24), _probe.Cadence);
    }

    [Fact]
    public void ALostImage_SameDay_IsJudgedAgainstThePreviousPlateau()
    {
        AtPlateau(Movies(4, 4));
        var r = AtPlateau(Movies(4, 3));
        Assert.Equal((Verdict.Fail, "7/8 images, 1 lost since previous plateau, 0 missing on disk"), (r.Status, r.Reason)); // 25 points
        Assert.Equal(Verdict.Ok, AtPlateau(Movies(4, 4)).Status);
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
    public void ADeclaredImageMissingOnDisk_Warns() =>
        Assert.Equal(Verdict.Warn, AtPlateau(Movies(4, 4, missing: 1)).Status);

    [Fact]
    public void ASimulatedDay_KeepsOneRowPerDayLibraryTypeAndImageType_AndComparesWithYesterday()
    {
        AtPlateau(Movies(4, 4));
        _time.Advance(TimeSpan.FromDays(1));
        var r = _probe.Judge(Movies(4, 3), Config);
        Assert.Equal(Verdict.Unknown, r.Status);
        r = AtPlateau(Movies(4, 3));
        Assert.Equal("1 lost since 2026-12-01", r.Reason.Split(", ")[1]);

        Assert.Equal(
            [
                ("2026-12-01", "lib1", "Movie", "Backdrop"), ("2026-12-01", "lib1", "Movie", "Primary"),
                ("2026-12-02", "lib1", "Movie", "Backdrop"), ("2026-12-02", "lib1", "Movie", "Primary"),
            ],
            _store.ImageDays().Select(d => (d.Day, d.Count.Library, d.Count.ItemType, d.Count.ImageType)));
    }
}
