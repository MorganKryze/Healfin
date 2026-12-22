using Jellyfin.Plugin.Healfin.Probes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using RootCount = Jellyfin.Plugin.Healfin.Probes.ReconcileProbe.RootCount;

namespace Jellyfin.Plugin.Healfin.Tests;

public class ReconcileTests
{
    private static readonly PluginConfiguration Config = new();

    private static ProbeResult Judge(ReconcileProbe probe, params RootCount[] roots) =>
        probe.Judge(roots, new ReconcileProbe.Detail(roots, [], [], []), Config);

    private static ReconcileProbe Probe() => new(new ServiceCollection().BuildServiceProvider());

    [Fact]
    public void ACleanLibrary_IsOkAtOnce() =>
        Assert.Equal(Verdict.Ok, Judge(Probe(), new RootCount("/m", false, 10, 10, 0, 0, 0)).Status);

    [Fact]
    public void ALoss_IsOnlyConcludedAtTheThirdIdenticalReading_AndResettles()
    {
        var probe = Probe();
        var lossy = new RootCount("/m", false, 999, 1000, 1, 0, 0);
        var first = Judge(probe, lossy);
        Assert.Equal((Verdict.Unknown, "settling 1/3: 1 dead, 0 absent"), (first.Status, first.Reason));
        Assert.Equal(TimeSpan.FromMinutes(5), probe.Cadence);
        Assert.Equal(Verdict.Unknown, Judge(probe, lossy).Status);
        Assert.Equal((Verdict.Warn, "1 dead, 0 absent"), (Judge(probe, lossy).Status, Judge(probe, lossy).Reason));
        Assert.Equal(TimeSpan.FromHours(24), probe.Cadence);

        // A different count restarts the plateau; a return to clean is ok at once.
        Assert.Equal(Verdict.Unknown, Judge(probe, lossy with { Dead = 2 }).Status);
        Assert.Equal(Verdict.Ok, Judge(probe, new RootCount("/m", false, 10, 10, 0, 0, 0)).Status);
        Assert.Equal(TimeSpan.FromHours(24), probe.Cadence);
    }

    [Fact]
    public void AGoneRoot_Fails_AndIsNotCountedAsDeadItems()
    {
        var probe = Probe();
        var gone = new RootCount("/m", true, 0, 40000, 0, 0, 0);
        ProbeResult r = null!;
        for (var i = 0; i < ReconcileProbe.Plateau; i++)
        {
            r = Judge(probe, gone);
        }

        Assert.Equal((Verdict.Fail, "1 root(s) unreachable; 0 dead, 0 absent"), (r.Status, r.Reason));
    }

    [Theory]
    [InlineData(99, 100000, Verdict.Warn)]   // under 100 and under 1 %
    [InlineData(100, 100000, Verdict.Fail)]  // 100
    [InlineData(5, 400, Verdict.Fail)]       // 1.25 %
    public void Thresholds_AreACountAndAShare(int dead, int items, Verdict expected)
    {
        var probe = Probe();
        var roots = new RootCount("/m", false, items - dead, items, dead, 0, 0);
        ProbeResult r = null!;
        for (var i = 0; i < ReconcileProbe.Plateau; i++)
        {
            r = Judge(probe, roots);
        }

        Assert.Equal(expected, r.Status);
    }

    [Theory]
    [InlineData(MediaBrowser.Model.Entities.CollectionTypeOptions.music, false)]
    [InlineData(MediaBrowser.Model.Entities.CollectionTypeOptions.books, false)]
    [InlineData(MediaBrowser.Model.Entities.CollectionTypeOptions.boxsets, false)]
    [InlineData(MediaBrowser.Model.Entities.CollectionTypeOptions.movies, true)]
    [InlineData(MediaBrowser.Model.Entities.CollectionTypeOptions.homevideos, true)]
    [InlineData(null, true)] // mixed content: walked
    public void OnlyLibrariesThatHoldVideo_AreWalked(MediaBrowser.Model.Entities.CollectionTypeOptions? type, bool walked) =>
        Assert.Equal(walked, ReconcileProbe.HoldsVideo(type));
}
