using System.IO.Enumeration;
using Emby.Naming.Common;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// Disk ↔ database, per library root, seen from the server process (SPEC §4.1): video files on disk, video items in
/// the database, items whose file is gone (dead), files no item carries (absent), top-level folders without video,
/// and roots that are gone. Heavy: runs in the night window, only when the server is idle.
/// </summary>
public sealed class ReconcileProbe(IServiceProvider services, ProbeStore? store = null) : IProbe
{
    public const int Plateau = Probes.Plateau.Needed;
    private const int DetailCap = 500;

    private readonly Plateau _plateau = new(store, "reconcile");

    public string Id => "reconcile";

    // ponytail: once a night when steady; every 5 min while a change settles toward its plateau.
    public TimeSpan Cadence => _plateau.Settling ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(24);

    public bool Settling => _plateau.Settling;

    public bool Heavy => true;

    // Walks every library root: on spinning disks it competes with playback and scans.
    public bool NeedsIdle => true;

    public TimeSpan MaxDuration => TimeSpan.FromMinutes(30);

    public sealed record RootCount(string Root, bool Unreachable, int Files, int Items, int Dead, int Absent, int EmptyFolders)
    {
        /// <summary>Time spent on the root: says which one is slow (prod: 2.8 s to 977 s for the whole run).</summary>
        public long Ms { get; init; }
    }

    public sealed record Detail(IReadOnlyList<RootCount> Roots, IReadOnlyList<string> Dead, IReadOnlyList<string> Absent, IReadOnlyList<string> EmptyFolders);

    public async Task<ProbeResult> RunAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var extensions = (services.GetService<NamingOptions>() ?? new NamingOptions()).VideoFileExtensions
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var roots = services.Require<ILibraryManager>().GetVirtualFolders()
            .Where(f => HoldsVideo(f.CollectionType))
            .SelectMany(f => f.Locations)
            .Select(r => r.TrimEnd('/'))
            .Distinct()
            .ToList();

        var items = await ItemPathsAsync(extensions, cancellationToken).ConfigureAwait(false);
        var counts = new List<RootCount>();
        List<string> dead = [], absent = [], empty = [];
        foreach (var root in roots)
        {
            // A frozen network mount blocks inside the kernel, where no token reaches: give up on the root instead.
            // ponytail: the blocked thread stays parked until the mount answers; nothing better exists from managed code.
            var lists = (Dead: new List<string>(), Absent: new List<string>(), Empty: new List<string>());
            RootCount count;
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                count = await Task.Run(() => Reconcile(root, items, extensions, config.ReconcileIgnore, lists.Dead, lists.Absent, lists.Empty, cancellationToken), cancellationToken)
                    .WaitAsync(TimeSpan.FromMinutes(config.ReconcileRootTimeoutMinutes), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                counts.Add(new RootCount(root, true, 0, items.Count(p => p.StartsWith(root + "/", StringComparison.Ordinal)), 0, 0, 0) { Ms = Elapsed(started) });
                continue;
            }

            counts.Add(count with { Ms = Elapsed(started) });
            dead.AddRange(lists.Dead);
            absent.AddRange(lists.Absent);
            empty.AddRange(lists.Empty);
        }

        return Judge(counts, new Detail(counts, Cap(dead), Cap(absent), Cap(empty)), config);
    }

    /// <summary>Verdict with the plateau rule: a change of losses is only concluded after three identical readings.</summary>
    public ProbeResult Judge(IReadOnlyList<RootCount> counts, Detail detail, PluginConfiguration config)
    {
        var unreachable = counts.Count(c => c.Unreachable);
        int files = counts.Sum(c => c.Files), items = counts.Sum(c => c.Items);
        int dead = counts.Sum(c => c.Dead), absent = counts.Sum(c => c.Absent), empty = counts.Sum(c => c.EmptyFolders);

        var signature = string.Join('|', counts.Select(c => $"{c.Unreachable}:{c.Dead}:{c.Absent}"));

        var reason = unreachable > 0
            ? $"{unreachable} root(s) unreachable; {dead} dead, {absent} absent"
            : $"{dead} dead, {absent} absent";
        var data = new Dictionary<string, object>
        {
            ["files"] = files, ["items"] = items, ["dead"] = dead, ["absent"] = absent,
            ["emptyFolders"] = empty, ["rootsUnreachable"] = unreachable, ["readings"] = _plateau.Readings,
        };

        var troubled = unreachable + dead + absent > 0;
        if (!_plateau.Observe(signature, needsPlateau: troubled))
        {
            data["readings"] = _plateau.Readings;
            return new ProbeResult(Verdict.Unknown, $"settling {_plateau.Readings}/{Plateau}: {reason}", data) { Detail = detail };
        }

        var status = unreachable > 0 || Over(dead, items, config) || Over(absent, files, config) ? Verdict.Fail
            : dead >= config.ReconcileWarnCount || absent >= config.ReconcileWarnCount ? Verdict.Warn
            : Verdict.Ok;
        return new ProbeResult(status, reason, data) { Detail = detail };
    }

    /// <summary>
    /// Music, books and collections hold no video: walked, a music root read as one file and 810 "empty" artist
    /// folders, in 122 s (prod 2026-12-22).
    /// </summary>
    public static bool HoldsVideo(CollectionTypeOptions? type) =>
        type is not (CollectionTypeOptions.music or CollectionTypeOptions.books or CollectionTypeOptions.boxsets);

    private static long Elapsed(long started) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static bool Over(int count, int total, PluginConfiguration config) =>
        count >= config.ReconcileFailCount || (total > 0 && count * 100.0 / total >= config.ReconcileFailPercent);

    private static List<string> Cap(List<string> paths) => paths.Order(StringComparer.Ordinal).Take(DetailCap).ToList();

    /// <summary>Paths of the non-virtual video items: one short, projected, untracked read.</summary>
    private async Task<HashSet<string>> ItemPathsAsync(HashSet<string> extensions, CancellationToken cancellationToken)
    {
        var factory = services.Require<IDbContextFactory<JellyfinDbContext>>();
        var context = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (context.ConfigureAwait(false))
        {
            var paths = await context.BaseItems.AsNoTracking()
                .Where(b => b.Path != null && !b.IsVirtualItem)
                .Select(b => b.Path!)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            return paths.Where(p => extensions.Contains(Path.GetExtension(p))).ToHashSet(StringComparer.Ordinal);
        }
    }

    private static RootCount Reconcile(
        string root,
        HashSet<string> allItems,
        HashSet<string> extensions,
        string[] ignore,
        List<string> dead,
        List<string> absent,
        List<string> empty,
        CancellationToken cancellationToken)
    {
        var prefix = root + "/";
        var items = allItems.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).ToList();

        // A missing mount must read "the root is gone", never "every item is dead": checked before any enumeration.
        bool unreachable;
        try
        {
            unreachable = !Directory.Exists(root) || (items.Count > 0 && !Directory.EnumerateFileSystemEntries(root).Any());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            unreachable = true;
        }

        if (unreachable)
        {
            return new RootCount(root, true, 0, items.Count, 0, 0, 0);
        }

        var files = VideoFiles(root, extensions, ignore, cancellationToken);
        var rootDead = items.Where(p => !files.Contains(p) && !File.Exists(p)).ToList();
        var rootAbsent = files.Where(p => !allItems.Contains(p)).ToList();
        var rootEmpty = Directory.EnumerateDirectories(root)
            .Where(d => !files.Any(f => f.StartsWith(d + "/", StringComparison.Ordinal)) && !Ignored(d, ignore))
            .ToList();
        dead.AddRange(rootDead);
        absent.AddRange(rootAbsent);
        empty.AddRange(rootEmpty);
        return new RootCount(root, false, files.Count, items.Count, rootDead.Count, rootAbsent.Count, rootEmpty.Count);
    }

    /// <summary>Video files under a root, without following links, skipping hidden entries, ".ignore" folders and ignore globs.</summary>
    private static HashSet<string> VideoFiles(string root, HashSet<string> extensions, string[] ignore, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var files = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var dir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(Path.Combine(dir, ".ignore")) || Ignored(dir, ignore))
            {
                continue;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir, "*", options))
            {
                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*", options))
            {
                if (extensions.Contains(Path.GetExtension(file)) && !Ignored(file, ignore))
                {
                    files.Add(file);
                }
            }
        }

        return files;
    }

    private static bool Ignored(string path, string[] globs) =>
        globs.Any(g => FileSystemName.MatchesSimpleExpression(g, path, ignoreCase: true));
}
