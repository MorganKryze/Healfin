using System.Text.Json;
using Jellyfin.Plugin.Healfin.Api;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public class SummaryTests
{
    [Fact]
    public void EmptySummary_IsUnknown_WithCamelCaseKeys_AndAnEmptyProbeList()
    {
        var now = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        var json = JsonSerializer.Serialize(Summary.Empty("0.1.0.0", "12.4.0", now));
        var root = JsonDocument.Parse(json).RootElement;

        Assert.Equal("unknown", root.GetProperty("status").GetString());
        Assert.Equal("Healfin", root.GetProperty("plugin").GetProperty("name").GetString());
        Assert.Equal("0.1.0.0", root.GetProperty("plugin").GetProperty("version").GetString());
        Assert.Equal("12.4.0", root.GetProperty("server").GetProperty("version").GetString());
        Assert.Equal(now, root.GetProperty("generatedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("probes").ValueKind);
        Assert.Equal(0, root.GetProperty("probes").GetArrayLength());
    }
}
