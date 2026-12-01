using System.Text.Json;
using Jellyfin.Plugin.Healfin.Api;
using Jellyfin.Plugin.Healfin.Probes;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public class SummaryTests
{
    [Fact]
    public void Summary_HasCamelCaseKeys_AndLowercaseVerdicts()
    {
        var now = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var probe = new ProbeView("busy", Verdict.Warn, "alive", now, false, false) { Data = new() { ["restartReady"] = "NO-GO" } };
        var json = JsonSerializer.Serialize(new Summary("warn", new PluginInfo("Healfin", "0.1.0.0"), new ServerInfo("12.4.0", now), now, [probe]));
        var root = JsonDocument.Parse(json).RootElement;

        Assert.Equal("warn", root.GetProperty("status").GetString());
        Assert.Equal("Healfin", root.GetProperty("plugin").GetProperty("name").GetString());
        Assert.Equal("12.4.0", root.GetProperty("server").GetProperty("version").GetString());
        Assert.Equal(now, root.GetProperty("server").GetProperty("stableSince").GetDateTimeOffset());
        Assert.Equal(now, root.GetProperty("generatedAt").GetDateTimeOffset());
        var p = Assert.Single(root.GetProperty("probes").EnumerateArray());
        Assert.Equal("busy", p.GetProperty("id").GetString());
        Assert.Equal("NO-GO", p.GetProperty("restartReady").GetString());
        Assert.Equal("warn", p.GetProperty("status").GetString());
        Assert.False(p.TryGetProperty("verdict", out _));
        Assert.False(p.GetProperty("disabled").GetBoolean());
    }

    [Theory]
    [InlineData(Verdict.Unknown)]
    [InlineData(Verdict.Unknown, Verdict.Off)]
    [InlineData(Verdict.Unknown, Verdict.Ok, Verdict.Unknown)]
    [InlineData(Verdict.Ok, Verdict.Ok, Verdict.Off)]
    [InlineData(Verdict.Warn, Verdict.Ok, Verdict.Warn, Verdict.Unknown)]
    [InlineData(Verdict.Fail, Verdict.Warn, Verdict.Fail, Verdict.Off)]
    public void Worst_IsFailWarnUnknownOk_AndIgnoresOff(Verdict expected, params Verdict[] verdicts) =>
        Assert.Equal(expected, Verdicts.Worst(verdicts));
}
