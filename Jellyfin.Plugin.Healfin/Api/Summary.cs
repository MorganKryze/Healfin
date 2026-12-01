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
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("plugin")] PluginInfo Plugin,
    [property: JsonPropertyName("server")] ServerInfo Server,
    [property: JsonPropertyName("generatedAt")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("probes")] IReadOnlyList<ProbeView> Probes)
{
    /// <summary>
    /// Every probe that is not ok, worst first, with its reason (what an alert should say): a dead probe must not hide
    /// behind a warning that ranks above it.
    /// </summary>
    public static string ReasonOf(Verdict status, IReadOnlyList<ProbeView> probes)
    {
        var active = probes.Count(p => p.Verdict != Verdict.Off);
        var notOk = probes.Where(p => p.Verdict is not (Verdict.Ok or Verdict.Off)).OrderByDescending(p => p.Verdict.Rank());
        return status == Verdict.Ok
            ? $"{active} probe(s) ok"
            : active == 0 ? "no active probe" : string.Join("; ", notOk.Select(p => $"{p.Id}: {p.Reason}"));
    }
}
