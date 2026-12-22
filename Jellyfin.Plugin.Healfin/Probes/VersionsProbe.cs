using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// Version groups (SPEC §4.7): the invariants of the infra kb, each expected to hold for every group. A secondary
/// whose presentation key differs from its primary's shows the film twice in the grid; a secondary pointing to a
/// missing item is a broken group; a secondary titled unlike its primary is another film hidden in the group, gone from
/// the grid (a native group names every member after the film: prod 2026-12-01, 53 videos merged at the upgrade; lab
/// 2026-12-22, MergeVersions of two films). Each warns, with the film named in the detail; no threshold. A primary newer than
/// its secondary (higher rowid, after Radarr replaced the official file) made 10.11 search return the edition (infra
/// kb); in 12.4 search and grid return the primary (lab 2026-12-22, SPEC F23): it is counted, never judged.
/// Heavy: once a night, two short projected reads and one read-only query, so it does not wait for an idle server.
/// </summary>
public sealed class VersionsProbe(IServiceProvider services, ProbeStore? store = null) : IProbe
{
    public const int Plateau = Probes.Plateau.Needed;
    private const int DetailCap = 500;

    // rowid is not mapped by EF: a plain SELECT, never a write, never a PRAGMA (the pooled connection goes back to Jellyfin).
    // The 12.x migration stores PrimaryVersionId like Id (upper case, dashes); a script may still write 32 lower-case
    // hex digits: only the secondary side is normalised, so the join keeps the index on p.Id.
    private const string SearchOrderSql = """
        SELECT s.Id AS Value FROM BaseItems s JOIN BaseItems p ON p.Id = CASE WHEN length(s.PrimaryVersionId) = 32
          THEN upper(substr(s.PrimaryVersionId, 1, 8) || '-' || substr(s.PrimaryVersionId, 9, 4) || '-' || substr(s.PrimaryVersionId, 13, 4)
            || '-' || substr(s.PrimaryVersionId, 17, 4) || '-' || substr(s.PrimaryVersionId, 21, 12))
          ELSE upper(s.PrimaryVersionId) END
        WHERE s.PrimaryVersionId IS NOT NULL AND p.rowid > s.rowid
        """;

    private readonly Plateau _plateau = new(store, "versions");

    public string Id => "versions";

    public TimeSpan Cadence => _plateau.Settling ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(24);

    public bool Settling => _plateau.Settling;

    public bool Heavy => true;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(5);

    public sealed record Member(Guid Id, string? Name, string? Key);

    public sealed record Secondary(Guid Id, string? Name, string? Key, Guid Primary);

    public sealed record Measure(IReadOnlyList<Secondary> Secondaries, IReadOnlyDictionary<Guid, Member> Primaries, IReadOnlyList<Guid> SearchOrder);

    public sealed record Detail(IReadOnlyList<string> Hidden, IReadOnlyList<string> DivergentKeys, IReadOnlyList<string> Dangling, IReadOnlyList<string> SearchOrder);

    public async Task<ProbeResult> RunAsync(CancellationToken cancellationToken) => Judge(await MeasureAsync(cancellationToken).ConfigureAwait(false));

    public ProbeResult Judge(Measure m)
    {
        var secondaries = m.Secondaries.ToDictionary(s => s.Id);
        string Name(Secondary s) => $"{s.Name} ({s.Id:N} → {s.Primary:N})";

        var dangling = m.Secondaries.Where(s => !m.Primaries.ContainsKey(s.Primary)).ToList();
        var hidden = m.Secondaries.Where(s => m.Primaries.TryGetValue(s.Primary, out var p) && !string.Equals(s.Name?.Trim(), p.Name?.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var divergent = m.Secondaries.Where(s => m.Primaries.TryGetValue(s.Primary, out var p) && p.Key != s.Key).ToList();
        var searchOrder = m.SearchOrder.Where(secondaries.ContainsKey).Select(id => secondaries[id]).ToList();
        var groups = m.Secondaries.Select(s => s.Primary).Distinct().Count();

        var data = new Dictionary<string, object>
        {
            ["groups"] = groups, ["secondaries"] = m.Secondaries.Count, ["hidden"] = hidden.Count, ["divergentKeys"] = divergent.Count,
            ["dangling"] = dangling.Count, ["searchOrder"] = searchOrder.Count, ["readings"] = _plateau.Readings,
        };
        var broken = hidden.Count + divergent.Count + dangling.Count;
        var reason = broken == 0
            ? $"{groups} group(s) consistent"
            : string.Join(", ", new[]
            {
                hidden.Count > 0 ? $"{hidden.Count} film(s) hidden in another film's group" : null,
                divergent.Count > 0 ? $"{divergent.Count} shown twice (key differs)" : null,
                dangling.Count > 0 ? $"{dangling.Count} pointing to a missing item" : null,
            }.Where(x => x is not null));
        string Inside(Secondary s) => $"{s.Name} ({s.Id:N}) inside {m.Primaries[s.Primary].Name} ({s.Primary:N})";
        var detail = new Detail(Cap(hidden.Select(Inside)), Cap(divergent.Select(Name)), Cap(dangling.Select(Name)), Cap(searchOrder.Select(Name)));

        // A scan in progress rewrites groups: a broken reading is only concluded after three identical ones.
        var signature = string.Join('|', hidden.Concat(divergent).Concat(dangling).Select(s => s.Id.ToString("N")).Order(StringComparer.Ordinal));
        if (!_plateau.Observe($"{hidden.Count}:{divergent.Count}:{dangling.Count}|{signature}", needsPlateau: broken > 0))
        {
            data["readings"] = _plateau.Readings;
            return new ProbeResult(Verdict.Unknown, $"settling {_plateau.Readings}/{Plateau}: {reason}", data) { Detail = detail };
        }

        data["readings"] = _plateau.Readings;
        return new ProbeResult(broken == 0 ? Verdict.Ok : Verdict.Warn, reason, data) { Detail = detail };
    }

    private static List<string> Cap(IEnumerable<string> names) => names.Order(StringComparer.Ordinal).Take(DetailCap).ToList();

    private async Task<Measure> MeasureAsync(CancellationToken cancellationToken)
    {
        var factory = services.Require<IDbContextFactory<JellyfinDbContext>>();
        var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var secondaries = await context.BaseItems.AsNoTracking()
                .Where(b => b.PrimaryVersionId != null)
                .Select(b => new Secondary(b.Id, b.Name, b.PresentationUniqueKey, b.PrimaryVersionId!.Value))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var ids = secondaries.Select(s => s.Primary).Distinct().ToList();
            var primaries = await context.BaseItems.AsNoTracking()
                .Where(b => ids.Contains(b.Id))
                .Select(b => new Member(b.Id, b.Name, b.PresentationUniqueKey))
                .ToDictionaryAsync(b => b.Id, cancellationToken)
                .ConfigureAwait(false);
            var order = await context.Database.SqlQueryRaw<string>(SearchOrderSql).ToListAsync(cancellationToken).ConfigureAwait(false);
            return new Measure(secondaries, primaries, order.Select(Guid.Parse).ToList());
        }
    }
}
