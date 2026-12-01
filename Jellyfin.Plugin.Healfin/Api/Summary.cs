using System.Text.Json.Serialization;
using Jellyfin.Plugin.Healfin.Probes;

namespace Jellyfin.Plugin.Healfin.Api;

public sealed record PluginInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

/// <summary>Jellyfin's serializer omits null properties (fact F8): stableSince is absent until the server is stable.</summary>
public sealed record ServerInfo(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("stableSince")] DateTimeOffset? StableSince);

public sealed record ProbeView(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonIgnore] Verdict Verdict,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("measuredAt")] DateTimeOffset? MeasuredAt,
    [property: JsonPropertyName("stale")] bool Stale,
    [property: JsonPropertyName("disabled")] bool Disabled)
{
    [JsonPropertyName("status")]
    public string Status => Verdict.Wire();

    /// <summary>Probe-specific fields (e.g. restartReady), flattened into the entry while the result is fresh.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? Data { get; init; }
}

/// <summary>Body of GET /Healfin/Summary. Always carries <c>status</c> and the full probe list, so an empty page never reads as healthy.</summary>
public sealed record Summary(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("plugin")] PluginInfo Plugin,
    [property: JsonPropertyName("server")] ServerInfo Server,
    [property: JsonPropertyName("generatedAt")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("probes")] IReadOnlyList<ProbeView> Probes);
