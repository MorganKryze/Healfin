using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.Healfin.Store;
using MediaBrowser.Model.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// The watched register, counted in (user, item) couples, never in UserData rows: an item carries one row per key
/// (SPEC §4.3, case E1). Compared per (user, series) with the best of the last 7 days; detached rows (deleted items,
/// kept for re-adoption) and couples that could never be re-adopted (GUID keys only) are reported. Heavy: night
/// window and idle only, one short projected read.
/// </summary>
public sealed class WatchedProbe(IServiceProvider services, ProbeStore store, TimeProvider time) : IProbe
{
    public const int Plateau = 3;
    public const string CleanupTaskKey = "CleanupUserDataTask";
    private const string Movies = "-";
    private const int DetailCap = 500;

    // Measured in 10.11 (infra kb) and 12.4 (SPEC F17): a deleted item's rows move to this sentinel item and get a RetentionDate.
    private static readonly Guid Detached = new("00000000-0000-0000-0000-000000000001");

    private string? _lastSignature;
    private int _sameReadings;
    private string? _concludedSignature;

    public string Id => "watched";

    public TimeSpan Cadence => _concludedSignature is not null && _lastSignature == _concludedSignature
        ? TimeSpan.FromHours(24)
        : TimeSpan.FromMinutes(5);

    public bool Heavy => true;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(10);

    public sealed record Row(Guid User, Guid Item, string Key, bool Played, int PlayCount, DateTime? RetentionDate);

    public sealed record Measure(IReadOnlyList<Row> Rows, IReadOnlyDictionary<Guid, Guid> SeriesOf, bool CleanupArmed);

    /// <summary>Couples of one user in one series ("-" for items outside a series): a count, or a loss.</summary>
    public sealed record SeriesCount(string User, string Series, int Couples);

    public sealed record Detail(
        IReadOnlyList<SeriesCount> Counts,
        IReadOnlyList<SeriesCount> Losses,
        IReadOnlyList<string> AtRisk,
        int DetachedRows,
        DateTime? DetachedNewest,
        DateTime? DetachedOldest);

    public async Task<ProbeResult> RunAsync(CancellationToken cancellationToken) =>
        Judge(await MeasureAsync(cancellationToken).ConfigureAwait(false), Plugin.Instance?.Configuration ?? new PluginConfiguration());

    public ProbeResult Judge(Measure m, PluginConfiguration config)
    {
        var now = time.GetUtcNow();
        var attached = m.Rows.Where(r => r.RetentionDate is null && r.Item != Detached).ToList();

        // A couple is seen if any of its rows says played, or played before (a rewatch in progress is no loss, case E6).
        var couples = attached.GroupBy(r => (r.User, r.Item)).Where(g => g.Any(r => r.Played || r.PlayCount > 0)).ToList();
        var counts = couples
            .GroupBy(g => (User: g.Key.User.ToString("N"), Series: m.SeriesOf.TryGetValue(g.Key.Item, out var s) ? s.ToString("N") : Movies))
            .Select(g => (g.Key.User, g.Key.Series, Couples: g.Count()))
            .OrderBy(c => c.User, StringComparer.Ordinal).ThenBy(c => c.Series, StringComparer.Ordinal)
            .ToList();

        // Only a GUID key: the couple dies with its item and could never be re-adopted (case E4).
        var atRisk = couples.Where(g => g.All(r => Guid.TryParse(r.Key, out _))).Select(g => $"{g.Key.User:N}/{g.Key.Item:N}").ToList();
        var detached = m.Rows.Where(r => r.RetentionDate is not null).ToList();
        var detachedPlayed = detached.Count(r => r.Played);
        var recentDetached = detached.Count(r => now.UtcDateTime - r.RetentionDate!.Value < TimeSpan.FromDays(90));

        var signature = string.Join('|', counts.Select(c => $"{c.User}/{c.Series}:{c.Couples}")) + $"|d{detached.Count}";
        _sameReadings = signature == _lastSignature ? _sameReadings + 1 : 1;
        _lastSignature = signature;

        var total = couples.Count;
        var data = new Dictionary<string, object>
        {
            ["couples"] = total, ["users"] = counts.Select(c => c.User).Distinct().Count(), ["atRisk"] = atRisk.Count,
            ["detachedRows"] = detached.Count, ["detachedPlayed"] = detachedPlayed, ["cleanupArmed"] = m.CleanupArmed,
            ["readings"] = _sameReadings,
        };

        if (signature != _concludedSignature)
        {
            if (_sameReadings < Plateau)
            {
                // During a rename or a rescan the register falls then comes back: nothing is concluded before the plateau.
                return new ProbeResult(Verdict.Unknown, $"settling {_sameReadings}/{Plateau}: {total} couples, conclude nothing yet", data);
            }

            _concludedSignature = signature;
        }

        store.SaveWatchedDay(now, counts, config.WatchedRetentionDays);
        var best = store.WatchedBest(now, config.LossWindowDays);
        var losses = best
            .Select(b => new SeriesCount(b.User, b.Series, b.Couples - counts.Where(c => c.User == b.User && c.Series == b.Series).Sum(c => c.Couples)))
            .Where(l => l.Couples > 0)
            .ToList();
        var lost = losses.Sum(l => l.Couples);
        var bestTotal = best.Sum(b => b.Couples);
        data["lost"] = lost;

        // The purge deletes detached rows after 90 days: armed while some are recent, it would destroy re-adoptable watched.
        var purgeThreat = m.CleanupArmed && recentDetached > 0;
        var status = lost >= config.WatchedFailLost || (bestTotal > 0 && lost * 100.0 / bestTotal >= config.WatchedFailPercent) ? Verdict.Fail
            : lost >= config.WatchedWarnLost || purgeThreat ? Verdict.Warn
            : Verdict.Ok;
        var reason = $"{total} couples, {lost} lost since best of {config.LossWindowDays} days, {atRisk.Count} at risk, {detached.Count} detached rows"
            + (purgeThreat ? ", user data cleanup armed" : string.Empty);
        var detail = new Detail(counts.Select(c => new SeriesCount(c.User, c.Series, c.Couples)).ToList(), losses, atRisk.Take(DetailCap).ToList(), detached.Count,
            detached.Max(r => r.RetentionDate), detached.Min(r => r.RetentionDate));
        return new ProbeResult(status, reason, data) { Detail = detail };
    }

    private async Task<Measure> MeasureAsync(CancellationToken cancellationToken)
    {
        var tasks = services.Require<ITaskManager>();
        var armed = tasks.ScheduledTasks.FirstOrDefault(t => t.ScheduledTask.Key == CleanupTaskKey)?.Triggers.Count > 0;

        var factory = services.Require<IDbContextFactory<JellyfinDbContext>>();
        var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            // Two short, projected, untracked reads.
            var rows = await context.UserData.AsNoTracking()
                .Select(u => new Row(u.UserId, u.ItemId, u.CustomDataKey, u.Played, u.PlayCount, u.RetentionDate))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var series = await context.BaseItems.AsNoTracking()
                .Where(b => b.SeriesId != null)
                .Select(b => new { b.Id, b.SeriesId })
                .ToDictionaryAsync(b => b.Id, b => b.SeriesId!.Value, cancellationToken)
                .ConfigureAwait(false);
            return new Measure(rows, series, armed);
        }
    }
}
