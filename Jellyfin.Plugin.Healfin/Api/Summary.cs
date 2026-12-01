using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Healfin.Api;

public sealed record PluginInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

public sealed record ServerInfo(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("stableSince")] DateTimeOffset? StableSince);

/// <summary>Body of GET /Healfin/Summary. Always carries <c>status</c> and the full probe list, so an empty page never reads as healthy.</summary>
public sealed record Summary(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("plugin")] PluginInfo Plugin,
    [property: JsonPropertyName("server")] ServerInfo Server,
    [property: JsonPropertyName("generatedAt")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("probes")] IReadOnlyList<object> Probes)
{
    // ponytail: no probes yet, so the verdict is "unknown" (never "ok"); the probe record type arrives with the runner.
    public static Summary Empty(string pluginVersion, string serverVersion, DateTimeOffset now) =>
        new("unknown", new PluginInfo("Healfin", pluginVersion), new ServerInfo(serverVersion, null), now, []);
}
