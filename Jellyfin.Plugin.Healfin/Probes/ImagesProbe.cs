using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Healfin.Store;
using MediaBrowser.Controller;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// Image coverage per (library, item type, image type), the best of each day kept (SPEC §4.2). Alerts on images lost
/// against the best of the last 7 days, so an unrepaired loss stays red for a week, and on declared local images
/// missing on disk.
/// A new coverage is only concluded after three identical readings. Heavy: night window and idle only.
/// </summary>
public sealed class ImagesProbe(IServiceProvider services, ProbeStore store, TimeProvider time) : IProbe
{
    public const int Plateau = 3;
    private const int DetailCap = 500;

    // ponytail: fixed table of what each type usually carries; make it configurable when a library proves it wrong.
    private static readonly Dictionary<string, ImageInfoImageType[]> Tracked = new()
    {
        ["Movie"] = [ImageInfoImageType.Primary, ImageInfoImageType.Backdrop],
        ["Series"] = [ImageInfoImageType.Primary, ImageInfoImageType.Backdrop],
        ["Season"] = [ImageInfoImageType.Primary],
        ["Episode"] = [ImageInfoImageType.Primary],
        ["BoxSet"] = [ImageInfoImageType.Primary],
    };

    private string? _lastSignature;
    private int _sameReadings;
    private string? _concludedSignature;

    public string Id => "images";

    public TimeSpan Cadence => _concludedSignature is not null && _lastSignature == _concludedSignature
        ? TimeSpan.FromHours(24)
        : TimeSpan.FromMinutes(5);

    public bool Heavy => true;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(30);

    public sealed record Measure(IReadOnlyList<ImageCount> Counts, int DarkSeasons, int SecondaryWithoutPrimary, IReadOnlyList<string> MissingFiles, IReadOnlyList<Guid> DarkSeasonIds, IReadOnlyList<Guid> SecondaryIds);

    public sealed record Detail(string Baseline, IReadOnlyList<ImageCount> Counts, IReadOnlyList<ImageCount> BaselineCounts, IReadOnlyList<string> MissingFiles, IReadOnlyList<Guid> DarkSeasons, IReadOnlyList<Guid> SecondaryVersionsWithoutPrimary);

    public async Task<ProbeResult> RunAsync(CancellationToken cancellationToken) =>
        Judge(await MeasureAsync(cancellationToken).ConfigureAwait(false), Plugin.Instance?.Configuration ?? new PluginConfiguration());

    public ProbeResult Judge(Measure m, PluginConfiguration config)
    {
        var now = time.GetUtcNow();
        var signature = string.Join('|', m.Counts.Select(c => $"{c.Library}/{c.ItemType}/{c.ImageType}:{c.Items}:{c.WithImage}:{c.MissingFile}"));
        _sameReadings = signature == _lastSignature ? _sameReadings + 1 : 1;
        _lastSignature = signature;

        var with = m.Counts.Sum(c => c.WithImage);
        var tracked = m.Counts.Sum(c => c.Items);
        var data = new Dictionary<string, object>
        {
            ["images"] = with, ["expected"] = tracked, ["missingOnDisk"] = m.Counts.Sum(c => c.MissingFile),
            ["darkSeasons"] = m.DarkSeasons, ["secondaryWithoutPrimary"] = m.SecondaryWithoutPrimary, ["readings"] = _sameReadings,
        };

        if (signature != _concludedSignature)
        {
            if (_sameReadings < Plateau)
            {
                return new ProbeResult(Verdict.Unknown, $"settling {_sameReadings}/{Plateau}: {with}/{tracked} images", data);
            }

            _concludedSignature = signature;
        }

        // Saved first: the very first plateau is its own baseline. The store keeps each day's best, so a loss is
        // measured against the best of the window even across restarts.
        store.SaveImageDay(now, m.Counts, config.RetentionDays);
        var baseline = store.ImageBest(now, config.LossWindowDays);
        var baselineName = $"best of {config.LossWindowDays} days";

        var lost = 0;
        var failed = false;
        foreach (var cur in m.Counts)
        {
            if (baseline.FirstOrDefault(b => (b.Library, b.ItemType, b.ImageType) == (cur.Library, cur.ItemType, cur.ImageType)) is not { } b)
            {
                continue;
            }

            // Lost images are counted in absolute numbers: a new library without images yet is not a loss. Deleted items
            // take their images with them: that is not a loss either (measured at step 9), so their drop is taken off.
            // ponytail: counts, not item sets; a wipe hidden by as many deletions of image-less items goes unseen.
            var gone = Math.Max(0, b.WithImage - cur.WithImage - Math.Max(0, b.Items - cur.Items));
            var points = Coverage(b) - Coverage(cur);
            lost += gone;
            failed |= gone >= config.ImagesFailLost || (gone > 0 && points >= config.ImagesFailPoints);
        }

        var missing = m.Counts.Sum(c => c.MissingFile);
        data["lost"] = lost;
        data["baseline"] = baselineName;
        var status = failed || missing >= config.ImagesFailLost ? Verdict.Fail
            : lost >= config.ImagesWarnLost || missing > 0 ? Verdict.Warn
            : Verdict.Ok;
        var reason = $"{with}/{tracked} images, {lost} lost since {baselineName}, {missing} missing on disk";
        var detail = new Detail(baselineName, m.Counts, baseline, m.MissingFiles, m.DarkSeasonIds, m.SecondaryIds);
        return new ProbeResult(status, reason, data) { Detail = detail };
    }

    private static double Coverage(ImageCount c) => c.Items == 0 ? 100 : c.WithImage * 100.0 / c.Items;

    private async Task<Measure> MeasureAsync(CancellationToken cancellationToken)
    {
        var types = Tracked.Keys.Select(t => t).ToList();
        var factory = services.Require<IDbContextFactory<JellyfinDbContext>>();
        var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        List<(Guid Id, string Type, Guid Library, Guid? Season, Guid? Series, Guid? PrimaryVersion)> items;
        List<(Guid Item, ImageInfoImageType Type, string? Path)> images;
        await using (context.ConfigureAwait(false))
        {
            // Two short, projected, untracked reads. Type holds the full CLR name: filtered on its last segment below.
            var rows = await context.BaseItems.AsNoTracking()
                .Where(b => !b.IsVirtualItem && b.TopParentId != null)
                .Select(b => new { b.Id, b.Type, b.TopParentId, b.SeasonId, b.SeriesId, b.PrimaryVersionId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            items = rows
                .Select(r => (r.Id, Type: r.Type[(r.Type.LastIndexOf('.') + 1)..], Library: r.TopParentId!.Value, r.SeasonId, r.SeriesId, r.PrimaryVersionId))
                .Where(r => Tracked.ContainsKey(r.Type))
                .ToList();

            var imageRows = await context.BaseItemImageInfos.AsNoTracking()
                .Select(i => new { i.ItemId, i.ImageType, i.Path })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            images = imageRows.Select(i => (i.ItemId, i.ImageType, (string?)i.Path)).ToList();
        }

        var host = services.Require<IServerApplicationHost>();
        var byItem = images.ToLookup(i => i.Item);
        var counts = new List<ImageCount>();
        var missingFiles = new List<string>();
        foreach (var group in items.GroupBy(i => (i.Library, i.Type)).OrderBy(g => g.Key.Library).ThenBy(g => g.Key.Type, StringComparer.Ordinal))
        {
            foreach (var imageType in Tracked[group.Key.Type])
            {
                int with = 0, missing = 0;
                foreach (var item in group)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (byItem[item.Id].FirstOrDefault(i => i.Type == imageType) is not { Path: { } path })
                    {
                        continue;
                    }

                    with++;
                    var local = host.ExpandVirtualPath(path);
                    if (!local.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !File.Exists(local))
                    {
                        missing++;
                        missingFiles.Add(local);
                    }
                }

                counts.Add(new ImageCount(group.Key.Library.ToString("N"), group.Key.Type, imageType.ToString(), group.Count(), with, missing));
            }
        }

        bool HasPrimary(Guid id) => byItem[id].Any(i => i.Type == ImageInfoImageType.Primary);

        // A season none of whose episodes has an image, while a sibling season has some (case C10).
        var seasons = items.Where(i => i.Type == "Episode" && i.Season is not null)
            .GroupBy(i => (i.Series, Season: i.Season!.Value))
            .Select(g => (g.Key.Series, g.Key.Season, Lit: g.Any(e => HasPrimary(e.Id))))
            .ToList();
        var dark = seasons.Where(s => !s.Lit && seasons.Any(o => o.Series == s.Series && o.Lit)).Select(s => s.Season).ToList();

        // A secondary version without its own Primary (case D8).
        var secondary = items.Where(i => i.PrimaryVersion is not null && !HasPrimary(i.Id)).Select(i => i.Id).ToList();

        return new Measure(counts, dark.Count, secondary.Count, missingFiles.Order(StringComparer.Ordinal).Take(DetailCap).ToList(), dark.Take(DetailCap).ToList(), secondary.Take(DetailCap).ToList());
    }
}
