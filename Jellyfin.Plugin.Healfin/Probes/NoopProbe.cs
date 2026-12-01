#if DEBUG
namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>Debug builds only: a probe that measures nothing, the target of fault injection in the lab.</summary>
public sealed class NoopProbe : IProbe
{
    public string Id => "noop";

    public TimeSpan Cadence => TimeSpan.FromMinutes(1);

    public bool Heavy => false;

    public TimeSpan MaxDuration => TimeSpan.FromSeconds(10);

    public Task<ProbeResult> RunAsync(CancellationToken cancellationToken) => Task.FromResult(new ProbeResult(Verdict.Ok, "alive"));
}
#endif
