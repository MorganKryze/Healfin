using System.Diagnostics;
using System.Reflection;
using Jellyfin.Database.Implementations;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// Is the server busy, and is a restart safe now? Closed by default: GO needs every source to have answered and none
/// to object (SPEC §4.4). Cheap: no database query, only in-memory state and a stat of the database files.
/// </summary>
public sealed class BusyProbe(IServiceProvider services) : IProbe
{
    private const long MiB = 1024 * 1024;
    private string? _dbPath;

    public string Id => "busy";

    public TimeSpan Cadence => TimeSpan.FromSeconds(30);

    public bool Heavy => false;

    public TimeSpan MaxDuration => TimeSpan.FromSeconds(10);

    public IReadOnlyDictionary<string, object> Unmeasured { get; } =
        new Dictionary<string, object> { ["busy"] = "unknown", ["restartReady"] = "NO-GO" };

    /// <summary>What one source said. <c>Busy</c> blocks a restart and means "not idle"; <c>NoGo</c> only blocks a restart.</summary>
    public sealed record Reading(string Source, bool Answered, IReadOnlyList<string> Busy, IReadOnlyList<string> NoGo, IReadOnlyDictionary<string, object> Data)
    {
        /// <summary>Work that keeps the server from being idle yet may be cut by a restart (an interruptible task and its ffmpeg).</summary>
        public IReadOnlyList<string> Load { get; init; } = [];
    }

    public Task<ProbeResult> RunAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var tasks = Read("tasks", () => Tasks(config.InterruptibleTasks));
        var sessions = Read("sessions", Sessions);
        // ffmpeg with no transcoding session while an interruptible task runs is that task's (prod 2026-12-21/22:
        // media segment detection held two ffmpeg and a NO-GO for 4 h, two nights running).
        // ponytail: an unreported transcode at the same moment would hide behind the task; its output file in the
        // transcode directory still counts as an open media file.
        var explained = tasks.Load.Count > 0 && sessions.Data.GetValueOrDefault("transcoding") is 0;
        return Task.FromResult(Decide(
        [
            tasks,
            sessions,
            Read("media", () => Media(explained)),
            Read("refresh queue", RefreshQueue),
            Read("database", () => Database(config.WalNoGoMegabytes)),
        ]));
    }

    public static ProbeResult Decide(IReadOnlyList<Reading> readings)
    {
        var unanswered = readings.Where(r => !r.Answered).Select(r => $"unknown {r.Source}").ToList();
        var busy = readings.SelectMany(r => r.Busy).ToList();
        var load = readings.SelectMany(r => r.Load).ToList();
        var noGo = unanswered.Concat(busy).Concat(readings.SelectMany(r => r.NoGo)).ToList();
        var state = busy.Count + load.Count > 0 ? "busy" : unanswered.Count > 0 ? "unknown" : "idle";
        var go = noGo.Count == 0 ? "GO" : "NO-GO";

        var data = readings.SelectMany(r => r.Data).ToDictionary(kv => kv.Key, kv => kv.Value);
        data["busy"] = state;
        data["restartReady"] = go;
        data["reasons"] = noGo;
        data["interruptible"] = load;

        var status = unanswered.Count > 0 ? Verdict.Unknown
            : readings.Any(r => r.NoGo.Count > 0) ? Verdict.Warn
            : Verdict.Ok;
        var reason = noGo.Count > 0 ? $"{state}, NO-GO: {string.Join("; ", noGo)}"
            : load.Count > 0 ? $"{state}, GO (interruptible: {string.Join("; ", load)})"
            : $"{state}, GO";
        return new ProbeResult(status, reason, data);
    }

#if DEBUG
    /// <summary>Debug builds only: the source that fails on purpose (test 4.4-5).</summary>
    internal static volatile string? BrokenSource;
#endif

    private static Reading Read(string source, Func<Reading> read)
    {
        try
        {
#if DEBUG
            if (source == BrokenSource)
            {
                throw new InvalidOperationException("injected fault");
            }
#endif
            return read();
        }
        catch (Exception)
        {
            // Closed by default: an unreadable source is a NO-GO, never a silent GO.
            return new Reading(source, false, [], [], new Dictionary<string, object>());
        }
    }

    private Reading Tasks(string[] interruptible)
    {
        var running = services.Require<ITaskManager>().ScheduledTasks.Where(t => t.State != TaskState.Idle)
            .Select(t => (t.Name, t.ScheduledTask.Key, Text: t.State == TaskState.Running && t.CurrentProgress is { } p ? $"task {t.Name} {p:0}%" : $"task {t.Name} {t.State.ToString().ToLowerInvariant()}"))
            .ToList();
        return JudgeTasks(running, interruptible);
    }

    /// <summary>A task named (or keyed) in InterruptibleTasks resumes after a restart: it loads the server but never blocks GO.</summary>
    public static Reading JudgeTasks(IReadOnlyList<(string Name, string Key, string Text)> running, string[] interruptible)
    {
        bool Cuttable((string Name, string Key, string Text) t) =>
            interruptible.Any(i => string.Equals(i.Trim(), t.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(i.Trim(), t.Key, StringComparison.OrdinalIgnoreCase));
        return new Reading("tasks", true, running.Where(t => !Cuttable(t)).Select(t => t.Text).ToList(), [], new Dictionary<string, object> { ["tasksRunning"] = running.Count })
        {
            Load = running.Where(Cuttable).Select(t => t.Text).ToList(),
        };
    }

    private Reading Sessions()
    {
        var playing = services.Require<ISessionManager>().Sessions.Where(s => s.NowPlayingItem is not null).ToList();
        var transcoding = playing.Count(s => s.TranscodingInfo is not null);
        var busy = playing.Count == 0 ? [] : new List<string> { $"{playing.Count} playing ({transcoding} transcoding)" };
        return new Reading("sessions", true, busy, [], new Dictionary<string, object> { ["playing"] = playing.Count, ["transcoding"] = transcoding });
    }

    /// <summary>
    /// Playback nobody reports (a download, an external player, a file served by a plugin) leaves no session behind:
    /// it shows as a file held open by the server process under a library root or the transcode directory (a transcoded
    /// output is still being sent after ffmpeg exits), or as a running ffmpeg. Linux only (/proc); elsewhere the source
    /// is unknown and GO is impossible.
    /// </summary>
    private Reading Media(bool ffmpegExplained)
    {
        var config = services.Require<IConfigurationManager>();
        // Not GetTranscodePath(): it creates the directory when missing.
        var transcodes = config.GetEncodingOptions().TranscodingTempPath is { Length: > 0 } path
            ? path
            : Path.Combine(config.CommonApplicationPaths.CachePath, "transcodes");
        var roots = services.Require<ILibraryManager>().GetVirtualFolders()
            .SelectMany(f => f.Locations)
            .Append(transcodes)
            .Select(r => r.TrimEnd('/') + "/")
            .ToList();
        var open = 0;
        foreach (var fd in new DirectoryInfo("/proc/self/fd").EnumerateFileSystemInfos())
        {
            string? target;
            try
            {
                target = fd.LinkTarget;
            }
            catch (IOException)
            {
                continue; // closed between the listing and the read
            }

            if (target is not null && roots.Any(r => target.StartsWith(r, StringComparison.Ordinal)))
            {
                open++;
            }
        }

        var ffmpegs = Process.GetProcessesByName("ffmpeg");
        var ffmpeg = ffmpegs.Length;
        foreach (var p in ffmpegs)
        {
            p.Dispose();
        }

        var busy = new List<string>();
        if (open > 0)
        {
            busy.Add($"{open} media file(s) open");
        }

        var load = new List<string>();
        if (ffmpeg > 0)
        {
            (ffmpegExplained ? load : busy).Add($"{ffmpeg} ffmpeg process(es)");
        }

        return new Reading("media", true, busy, [], new Dictionary<string, object> { ["openMediaFiles"] = open, ["ffmpegProcesses"] = ffmpeg }) { Load = load };
    }

    private Reading RefreshQueue()
    {
        var manager = services.Require<IProviderManager>();
        // Measured in 12.4 (SPEC F12): GetRefreshQueue() lists the items waiting, never the one being refreshed.
        var queued = manager.GetRefreshQueue().Count;

        // ponytail: the item in progress is only visible through a private flag, read by reflection (never locked, never
        // written). A renamed field throws: the source turns unknown and GO becomes impossible, never silently wrong.
        var processing = (bool)manager.GetType()
            .GetField("_isProcessingRefreshQueue", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(manager)!;

        var busy = queued == 0 && !processing ? [] : new List<string> { $"refresh queue: {queued} queued{(processing ? ", processing" : string.Empty)}" };
        return new Reading("refresh queue", true, busy, [], new Dictionary<string, object>
        {
            ["refreshQueued"] = queued,
            ["refreshProcessing"] = processing,
        });
    }

    private Reading Database(int walLimitMegabytes)
    {
        _dbPath ??= DatabasePath();
        var main = new FileInfo(_dbPath);
        if (!main.Exists)
        {
            throw new FileNotFoundException("database file not found");
        }

        var wal = new FileInfo(_dbPath + "-wal");
        var walBytes = wal.Exists ? wal.Length : 0;
        var noGo = walBytes > walLimitMegabytes * MiB ? new List<string> { $"WAL {walBytes / MiB} MiB over {walLimitMegabytes} MiB" } : [];
        return new Reading("database", true, [], noGo, new Dictionary<string, object>
        {
            ["walBytes"] = walBytes,
            ["dbModifiedAt"] = new DateTimeOffset(main.LastWriteTimeUtc, TimeSpan.Zero),
        });
    }

    /// <summary>Read from the connection string of a context of the server's pooled factory: no connection opened, no query.</summary>
    private string DatabasePath()
    {
        using var context = services.Require<IDbContextFactory<JellyfinDbContext>>().CreateDbContext();
        return new SqliteConnectionStringBuilder(context.Database.GetConnectionString()).DataSource;
    }
}
