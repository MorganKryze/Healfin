using Jellyfin.Plugin.Healfin.Probes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Jellyfin.Plugin.Healfin.Probes.VersionsProbe;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class VersionsTests
{
    private static readonly Guid Film = Guid.NewGuid(), Edition = Guid.NewGuid(), Other = Guid.NewGuid(), Gone = Guid.NewGuid();

    private static VersionsProbe Probe() => new(new ServiceCollection().BuildServiceProvider());

    private static Measure Groups(string editionKey = "k1", Guid? primary = null, params Guid[] searchOrder) => new(
        [new Secondary(Edition, "Film", editionKey, primary ?? Film)],
        new Dictionary<Guid, Member> { [Film] = new(Film, "Film", "k1"), [Other] = new(Other, "Other", "k2") },
        searchOrder);

    private static ProbeResult AtPlateau(VersionsProbe probe, Measure m)
    {
        ProbeResult r = probe.Judge(m);
        for (var i = 1; i < VersionsProbe.Plateau; i++) { r = probe.Judge(m); }
        return r;
    }

    [Fact]
    public void ConsistentGroups_AreOk_AtOnce()
    {
        var r = Probe().Judge(Groups());
        Assert.Equal((Verdict.Ok, "1 group(s) consistent"), (r.Status, r.Reason));
    }

    [Fact]
    public void EachBrokenInvariant_Warns_WithTheFilmNamed_AfterThePlateau()
    {
        var probe = Probe();
        var broken = Groups("k-other", null, Edition);
        Assert.Equal(Verdict.Unknown, probe.Judge(broken).Status); // a scan may be rewriting groups
        var r = AtPlateau(probe, broken);
        Assert.Equal((Verdict.Warn, "1 shown twice (key differs)"), (r.Status, r.Reason));
        var d = Assert.IsType<Detail>(r.Detail);
        Assert.Equal([$"Film ({Edition:N} → {Film:N})"], d.DivergentKeys);
        Assert.Equal(d.DivergentKeys, d.SearchOrder);

        var dangling = AtPlateau(Probe(), Groups(primary: Gone));
        Assert.Equal((Verdict.Warn, "1 pointing to a missing item"), (dangling.Status, dangling.Reason));
        Assert.Equal(1, dangling.Data!["dangling"]);
        Assert.Equal(VersionsProbe.Plateau, dangling.Data["readings"]); // the readings of this result, not the previous one
    }

    [Fact]
    public void AnotherFilmMergedIntoAGroup_IsHidden_AndNamed()
    {
        // Lab 2026-12-22: MergeVersions of two films keeps keys consistent, yet the second leaves the grid.
        var m = new Measure([new Secondary(Other, "Lab Movie (2019)", "k1", Film)], new Dictionary<Guid, Member> { [Film] = new(Film, "Film", "k1") }, []);
        var r = AtPlateau(Probe(), m);
        Assert.Equal((Verdict.Warn, "1 film(s) hidden in another film's group"), (r.Status, r.Reason));
        Assert.Equal([$"Lab Movie (2019) ({Other:N}) inside Film ({Film:N})"], Assert.IsType<Detail>(r.Detail).Hidden);
        Assert.Equal(Verdict.Ok, Probe().Judge(Groups()).Status); // same title, other casing or spaces: a native group
    }

    [Fact]
    public void APrimaryNewerThanItsEdition_IsCounted_NeverJudged()
    {
        // 12.4 search and grid return the primary anyway (lab 2026-12-22): nothing for the viewer to see.
        var r = Probe().Judge(Groups(searchOrder: Edition));
        Assert.Equal((Verdict.Ok, "1 group(s) consistent", 1), (r.Status, r.Reason, (int)r.Data!["searchOrder"]));
    }
}
