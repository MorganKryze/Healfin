using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Healfin.Probes;

public enum Verdict
{
    Ok,
    Warn,
    Fail,
    Unknown,
    Off,
}

/// <summary>What one probe run concluded. The runner stamps the time. <c>Data</c> appears in the probe's entry while fresh.</summary>
public sealed record ProbeResult(Verdict Status, string Reason, IReadOnlyDictionary<string, object>? Data = null)
{
    /// <summary>Full result (paths included): only served by the admin detail route, never by the summary. Kept in healfin.db, on the server.</summary>
    public object? Detail { get; init; }
}

/// <summary>One isolated measurement. It may throw: the runner turns any failure into a verdict, never into a server error.</summary>
public interface IProbe
{
    string Id { get; }

    TimeSpan Cadence { get; }

    /// <summary>Heavy probes run one at a time, once a night from the window opening (a missed night is caught up).</summary>
    bool Heavy { get; }

    /// <summary>Waits for an idle server (no task, no playback) before measuring: only for probes that load the media disks.</summary>
    bool NeedsIdle => false;

    /// <summary>Past this, the run is cancelled and the previous result is kept.</summary>
    TimeSpan MaxDuration { get; }

    /// <summary>A change waits for its plateau: the scheduler re-measures on the probe's cadence, outside the night window too.</summary>
    bool Settling => false;

    /// <summary>Past this age a result is stale and reads unknown. Default: two cadences; heavy probes run nightly, so one night
    /// late plus the window (prod 2026-12-14: 48 h kept a 31 h old result fresh).</summary>
    TimeSpan StaleAfter => Heavy ? TimeSpan.FromHours(30) : 2 * Cadence;

    /// <summary>The entry's data while there is no fresh measure (starting, stale, failed, disabled): an absence is a value, never a missing field.</summary>
    IReadOnlyDictionary<string, object>? Unmeasured => null;

    Task<ProbeResult> RunAsync(CancellationToken cancellationToken);
}

/// <summary>Thrown by a probe that cannot work on this server: the probe is disabled until the next start.</summary>
public sealed class ProbeDisabledException(string reason) : Exception(reason);

public static class Verdicts
{
    public static string Wire(this Verdict verdict) => verdict.ToString().ToLowerInvariant();

    /// <summary>fail > warn > unknown > ok; off never counts.</summary>
    public static int Rank(this Verdict verdict) => verdict switch
    {
        Verdict.Fail => 3,
        Verdict.Warn => 2,
        Verdict.Unknown => 1,
        Verdict.Ok => 0,
        _ => -1,
    };

    /// <summary>Worst of the active verdicts. Nothing active means nothing measured: unknown, never ok.</summary>
    public static Verdict Worst(IEnumerable<Verdict> verdicts)
    {
        var active = verdicts.Where(v => v != Verdict.Off).ToList();
        return active.Count == 0 ? Verdict.Unknown : active.MaxBy(Rank);
    }

    /// <summary>Resolves a server service by hand (fact F7): a missing one disables the probe instead of failing the server.</summary>
    public static T Require<T>(this IServiceProvider services)
        where T : class
        => services.GetService<T>() ?? throw new ProbeDisabledException($"service {typeof(T).Name} not registered");
}
