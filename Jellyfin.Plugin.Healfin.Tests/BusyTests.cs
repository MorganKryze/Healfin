using Jellyfin.Plugin.Healfin.Probes;
using Xunit;
using Reading = Jellyfin.Plugin.Healfin.Probes.BusyProbe.Reading;

namespace Jellyfin.Plugin.Healfin.Tests;

public class BusyTests
{
    private static Reading Quiet(string source) => new(source, true, [], [], new Dictionary<string, object>());

    private static (Verdict, string, object, object) Decide(params Reading[] readings)
    {
        var r = BusyProbe.Decide(readings);
        return (r.Status, r.Reason, r.Data!["busy"], r.Data!["restartReady"]);
    }

    [Fact]
    public void AllSourcesQuiet_IsIdleAndGo() =>
        Assert.Equal((Verdict.Ok, "idle, GO", "idle", "GO"), Decide(Quiet("tasks"), Quiet("sessions")));

    [Fact]
    public void ARunningTask_IsBusyAndNoGo_ButStillHealthy() =>
        Assert.Equal(
            (Verdict.Ok, "busy, NO-GO: task Scan Media Library 42%", "busy", "NO-GO"),
            Decide(Quiet("sessions"), new Reading("tasks", true, ["task Scan Media Library 42%"], [], new Dictionary<string, object>())));

    [Fact]
    public void AnUnreadableSource_IsNeverGo() =>
        Assert.Equal(
            (Verdict.Unknown, "unknown, NO-GO: unknown refresh queue", "unknown", "NO-GO"),
            Decide(Quiet("tasks"), new Reading("refresh queue", false, [], [], new Dictionary<string, object>())));

    [Fact]
    public void ALargeWal_IsNoGoAndWarn_WhileIdle() =>
        Assert.Equal(
            (Verdict.Warn, "idle, NO-GO: WAL 300 MiB over 256 MiB", "idle", "NO-GO"),
            Decide(Quiet("tasks"), new Reading("database", true, [], ["WAL 300 MiB over 256 MiB"], new Dictionary<string, object>())));

    [Fact]
    public void SourceData_IsMergedIntoTheResult()
    {
        var r = BusyProbe.Decide([new Reading("database", true, [], [], new Dictionary<string, object> { ["walBytes"] = 42L })]);
        Assert.Equal(42L, r.Data!["walBytes"]);
        Assert.Empty((IEnumerable<string>)r.Data["reasons"]);
    }

    [Fact]
    public void AnInterruptibleTask_AndItsFfmpeg_LoadTheServer_ButLeaveItGo()
    {
        // Prod 2026-12-21/22: media segment detection (21 to 68 % in two days, two ffmpeg) held a NO-GO for 4 h, twice.
        var tasks = BusyProbe.JudgeTasks([("Detect and Analyze Media Segments", "MediaSegmentTask", "task Detect and Analyze Media Segments 45%")], ["detect and analyze media segments"]);
        var media = new Reading("media", true, [], [], new Dictionary<string, object>()) { Load = ["2 ffmpeg process(es)"] };
        Assert.Equal(
            (Verdict.Ok, "busy, GO (interruptible: task Detect and Analyze Media Segments 45%; 2 ffmpeg process(es))", "busy", "GO"),
            Decide(tasks, Quiet("sessions"), media));
    }

    [Fact]
    public void AnotherTask_StillBlocks_AndAKeyMatchesToo()
    {
        var tasks = BusyProbe.JudgeTasks([("Scan Media Library", "RefreshLibrary", "task Scan Media Library 10%"), ("Segments", "MediaSegmentTask", "task Segments 5%")], ["MediaSegmentTask"]);
        Assert.Equal(["task Scan Media Library 10%"], tasks.Busy);
        Assert.Equal(["task Segments 5%"], tasks.Load);
        Assert.Equal("NO-GO", BusyProbe.Decide([tasks]).Data!["restartReady"]);
    }
}
