using Jellyfin.Plugin.Healfin.Api;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
#if DEBUG
using System.Collections.Concurrent;
#endif

namespace Jellyfin.Plugin.Healfin.Probes;

public enum RunOutcome
{
    Ran,
    NotFound,
    Busy,
    Disabled,
    NotIdle,
}

/// <summary>
/// Schedules the probes and keeps their last results. Arms only at server start, waits for a grace delay, then runs
/// each probe on its cadence. Nothing it does may throw into the server: every failure becomes a verdict (SPEC §3.2).
/// </summary>
public sealed class ProbeRunner : BackgroundService
{
    public const int MaxConsecutiveErrors = 3;

    private readonly Dictionary<string, Slot> _slots;
    private readonly SemaphoreSlim _heavy = new(1, 1);
    private readonly ProbeStore _store;
    private readonly TimeProvider _time;
    private readonly IServiceProvider _services;
    private readonly ILogger<ProbeRunner> _log;

    public ProbeRunner(IEnumerable<IProbe> probes, ProbeStore store, TimeProvider time, IServiceProvider services, ILogger<ProbeRunner> log)
    {
        _slots = probes.ToDictionary(p => p.Id, p => new Slot(p));
        _store = store;
        _time = time;
        _services = services;
        _log = log;
        IdleGate = BusyIsIdleAsync;
    }

    // Closed by default: no busy probe, a failed measure or anything but "idle" keeps heavy probes off.
    private async Task<bool> BusyIsIdleAsync(CancellationToken cancellationToken)
    {
        if (!_slots.TryGetValue("busy", out var busy))
        {
            return false;
        }

        try
        {
            var result = await busy.Probe.RunAsync(cancellationToken).ConfigureAwait(false);
            return result.Data?.GetValueOrDefault("busy") as string == "idle";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Set once the grace delay after the server start has elapsed; no scheduled measure runs before.</summary>
    public DateTimeOffset? StableSince { get; internal set; }

    public DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Probes that need an idle server only start when this says so. Default: a fresh busy measure says "idle".</summary>
    internal Func<CancellationToken, Task<bool>> IdleGate { get; set; }

    /// <summary>Full last result of a probe, paths included (admin detail route).</summary>
    public object? Detail(string id) => _slots.TryGetValue(id, out var s) ? s.Last?.Detail : null;

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _log.LogInformation("Healfin: probe runner armed with {Count} probe(s)", _slots.Count);
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Global status and one view per probe, from the kept results. Measures nothing.</summary>
    public (Verdict Status, IReadOnlyList<HealfinProbeView> Probes) Snapshot()
    {
        var now = Now;
        var views = _slots.Values.Select(s => s.View(now, StableSince is not null)).ToList();
        return (Verdicts.Worst(views.Select(v => v.Verdict)), views);
    }

    public HealfinProbeView? View(string id) => _slots.TryGetValue(id, out var s) ? s.View(Now, StableSince is not null) : null;

    /// <summary>"Measure now": never waits for a running probe, answers Busy instead.</summary>
    public async Task<RunOutcome> RunNowAsync(string id, CancellationToken cancellationToken)
    {
        if (!_slots.TryGetValue(id, out var slot))
        {
            return RunOutcome.NotFound;
        }

        var outcome = await RunAsync(slot, wait: false, cancellationToken).ConfigureAwait(false);
        if (outcome == RunOutcome.Ran && slot.Woken.CurrentCount == 0)
        {
            slot.Woken.Release(); // the scheduled loop re-plans from this measure (a plateau it started is followed up)
        }

        return outcome;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            foreach (var (id, result, at) in _store.LoadLatest())
            {
                if (_slots.TryGetValue(id, out var slot))
                {
                    (slot.Last, slot.LastAt) = (result, at);
                }
            }

            await WaitForHostStartedAsync(stoppingToken).ConfigureAwait(false);
            var grace = TimeSpan.FromSeconds(Math.Max(0, Config.GraceSeconds));
            _log.LogInformation("Healfin: host started, probes wait {Grace} s", grace.TotalSeconds);
            await Task.Delay(grace, _time, stoppingToken).ConfigureAwait(false);
            StableSince = Now;
            _log.LogInformation("Healfin: server stable, probes start");
            await Task.WhenAll(_slots.Values.Select(s => LoopAsync(s, stoppingToken))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            // An exception leaving ExecuteAsync would stop the whole host.
            _log.LogError(e, "Healfin: probe runner stopped");
        }
    }

    private async Task WaitForHostStartedAsync(CancellationToken stoppingToken)
    {
        if (_services.GetService<IHostApplicationLifetime>() is not { } lifetime)
        {
            return;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task LoopAsync(Slot slot, CancellationToken stoppingToken)
    {
        while (slot.DisabledReason is null)
        {
            // A heavy probe measures once per night, from the window opening, whatever the previous run took (prod
            // 2026-12-14: 24 h after the end drifted from 04:14 to 05:06 in six nights). Confirmations of a plateau
            // under way do not wait.
            if (slot.Probe.Heavy && !slot.Probe.Settling && UntilDue(LocalNow, slot.LastAt) is var wait && wait > TimeSpan.Zero)
            {
                await SleepAsync(slot, wait, stoppingToken).ConfigureAwait(false);
                continue;
            }

#if DEBUG
            var outcome = Paused ? RunOutcome.Ran : await RunAsync(slot, wait: true, stoppingToken).ConfigureAwait(false);
#else
            var outcome = await RunAsync(slot, wait: true, stoppingToken).ConfigureAwait(false);
#endif
            // ponytail: a heavy probe looks again in 5 min (not idle, settling, or done: then it sleeps until the next night).
            await SleepAsync(slot, Rest(slot), stoppingToken).ConfigureAwait(false);
        }
    }

    private static TimeSpan Rest(Slot slot) => slot.Probe.Heavy ? TimeSpan.FromMinutes(5) : slot.Probe.Cadence;

    private DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(Now, _time.LocalTimeZone);

    // Once per missed night, in the log and on the page: nothing measured before the window closed.
    private void NotePostponed(Slot slot)
    {
        slot.Postponed++;
        if (!slot.Missed && slot.Probe.Heavy && UntilWindow(LocalNow) > TimeSpan.Zero && UntilDue(LocalNow, slot.LastAt) == TimeSpan.Zero)
        {
            slot.Missed = true;
            _log.LogWarning("Healfin: night window closed before probe {Probe} could measure ({Count} postponement(s), server not idle); it runs once the server is idle", slot.Probe.Id, slot.Postponed);
        }
    }

    /// <summary>Sleeps; a measure asked for by hand restarts the sleep from it (5 min for a heavy probe, its cadence otherwise).</summary>
    private static async Task SleepAsync(Slot slot, TimeSpan first, CancellationToken stoppingToken)
    {
        var next = first;
        while (await slot.Woken.WaitAsync(next, stoppingToken).ConfigureAwait(false))
        {
            next = Rest(slot);
        }
    }

    /// <summary>
    /// Zero while tonight's measure is due: nothing measured since the window last opened, inside the window or after it
    /// (a missed night is caught up as soon as possible). Otherwise the time left before the window next opens.
    /// ponytail: a DST change shifts one opening by an hour.
    /// </summary>
    public static TimeSpan UntilDue(DateTimeOffset localNow, DateTimeOffset? last)
    {
        var opening = new DateTimeOffset(localNow.Date.AddHours(Config.WindowStartHour), localNow.Offset);
        if (opening > localNow)
        {
            opening = opening.AddDays(-1);
        }

        return last is null || last < opening ? TimeSpan.Zero : opening.AddDays(1) - localNow;
    }

    /// <summary>Time left before the night window opens; zero inside it. Equal hours mean no window. Past the window, a
    /// due measure is a missed night.</summary>
    public static TimeSpan UntilWindow(DateTimeOffset localNow)
    {
        var config = Config;
        int start = config.WindowStartHour, end = config.WindowEndHour, hour = localNow.Hour;
        var inside = start == end || (start < end ? hour >= start && hour < end : hour >= start || hour < end);
        if (inside)
        {
            return TimeSpan.Zero;
        }

        var opening = localNow.Date.AddHours(start);
        if (opening <= localNow.DateTime)
        {
            opening = opening.AddDays(1);
        }

        return opening - localNow.DateTime;
    }

    private async Task<RunOutcome> RunAsync(Slot slot, bool wait, CancellationToken cancellationToken)
    {
        if (slot.DisabledReason is not null)
        {
            return RunOutcome.Disabled;
        }

        if (!await AcquireAsync(slot.Running, wait, cancellationToken).ConfigureAwait(false))
        {
            return RunOutcome.Busy;
        }

        try
        {
            var heavy = slot.Probe.Heavy;
            if (heavy && !await AcquireAsync(_heavy, wait, cancellationToken).ConfigureAwait(false))
            {
                return RunOutcome.Busy;
            }

            if (slot.Probe.NeedsIdle && !await IdleGate(cancellationToken).ConfigureAwait(false))
            {
                _heavy.Release();
                _log.LogInformation("Healfin: probe {Probe} postponed, server not idle", slot.Probe.Id);
                NotePostponed(slot);
                return RunOutcome.NotIdle;
            }

            try
            {
                await MeasureAsync(slot, cancellationToken).ConfigureAwait(false);
                return slot.DisabledReason is null ? RunOutcome.Ran : RunOutcome.Disabled;
            }
            finally
            {
                if (heavy)
                {
                    _heavy.Release();
                }
            }
        }
        finally
        {
            slot.Running.Release();
        }
    }

    private static async Task<bool> AcquireAsync(SemaphoreSlim gate, bool wait, CancellationToken cancellationToken)
    {
        if (!wait)
        {
            return gate.Wait(0, CancellationToken.None);
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task MeasureAsync(Slot slot, CancellationToken cancellationToken)
    {
        var id = slot.Probe.Id;
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(slot.Probe.MaxDuration);
        try
        {
#if DEBUG
            ThrowInjectedFault(id, window);
#endif
            var started = _time.GetTimestamp();
            var result = await slot.Probe.RunAsync(window.Token).ConfigureAwait(false);
            slot.Errors = 0;
            Record(slot, result);
            if (slot.Probe.Heavy)
            {
                _log.LogInformation("Healfin: probe {Probe} {Status} in {Ms} ms", id, result.Status.Wire(), (long)_time.GetElapsedTime(started).TotalMilliseconds);
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested)
        {
            // Server stopping or window exceeded: keep the last result; freshness turns it stale in time.
            _log.LogWarning("Healfin: probe {Probe} cancelled, last result kept", id);
        }
        catch (ProbeDisabledException e)
        {
            Disable(slot, e.Message);
        }
        catch (SqliteException e) when (SchemaMismatch(e) is { } what)
        {
            Disable(slot, $"schema mismatch on {what}");
        }
        catch (Exception e)
        {
            // Only the type name reaches the summary: a message may carry a path.
            var reason = $"error: {e.GetType().Name}";
            _log.LogWarning(e, "Healfin: probe {Probe} failed ({Count} in a row)", id, slot.Errors + 1);
            if (++slot.Errors >= MaxConsecutiveErrors)
            {
                Disable(slot, $"{reason}, {slot.Errors} consecutive failures");
            }
            else
            {
                Record(slot, new ProbeResult(Verdict.Unknown, reason));
            }
        }
    }

    /// <summary>"SQLite Error 1: 'no such column: b.Path'." → "b.Path".</summary>
    public static string? SchemaMismatch(SqliteException e)
    {
        const string column = "no such column: ", table = "no such table: ";
        var msg = e.Message;
        var at = msg.IndexOf(column, StringComparison.Ordinal) is var c and >= 0 ? c + column.Length
            : msg.IndexOf(table, StringComparison.Ordinal) is var t and >= 0 ? t + table.Length : -1;
        return at < 0 ? null : msg[at..].TrimEnd('.', '\'');
    }

    private void Disable(Slot slot, string reason)
    {
        slot.DisabledReason = $"disabled: {reason}";
        _log.LogWarning("Healfin: probe {Probe} {Reason} (until the next server start)", slot.Probe.Id, slot.DisabledReason);
        Record(slot, new ProbeResult(Verdict.Unknown, slot.DisabledReason));
    }

    private void Record(Slot slot, ProbeResult result)
    {
        var at = Now;
        (slot.Last, slot.LastAt, slot.Postponed, slot.Missed) = (result, at, 0, false);
        _store.Save(slot.Probe.Id, result, at, Config.RetentionDays);
    }

#if DEBUG
    /// <summary>Debug builds only: scheduled runs are skipped while set (test 4.6-3).</summary>
    internal volatile bool Paused;

    private readonly ConcurrentDictionary<string, string> _faults = new();

    private static readonly string[] FaultModes = ["missing", "schema", "error", "cancel", "none"];

    /// <summary>Debug builds only: forces one failure case on a named probe (SPEC §3.2). "none" clears it.</summary>
    public bool InjectFault(string id, string mode)
    {
        if (!_slots.ContainsKey(id) || !FaultModes.Contains(mode))
        {
            return false;
        }

        if (mode == "none")
        {
            _faults.TryRemove(id, out _);
        }
        else
        {
            _faults[id] = mode;
        }

        return true;
    }

    // Each mode raises the real exception the real failure would raise, so the classification above is what is tested.
    private void ThrowInjectedFault(string id, CancellationTokenSource window)
    {
        if (!_faults.TryGetValue(id, out var mode))
        {
            return;
        }

        switch (mode)
        {
            case "missing":
                _services.Require<NeverRegistered>();
                break;
            case "schema":
                using (var db = new SqliteConnection("Data Source=:memory:"))
                {
                    db.Open();
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "SELECT b.NoSuchColumn FROM sqlite_master b";
                    cmd.ExecuteScalar();
                }

                break;
            case "error":
                throw new InvalidOperationException("injected fault");
            case "cancel":
                window.Cancel();
                window.Token.ThrowIfCancellationRequested();
                break;
        }
    }

    private sealed class NeverRegistered;
#endif

    private sealed class Slot(IProbe probe)
    {
        public IProbe Probe { get; } = probe;

        public SemaphoreSlim Running { get; } = new(1, 1);

        // ponytail: real-time wait (not the injected clock); only the scheduled loop uses it, never the tests.
        public SemaphoreSlim Woken { get; } = new(0, 1);

        public ProbeResult? Last { get; set; }

        public DateTimeOffset? LastAt { get; set; }

        public int Errors { get; set; }

        public string? DisabledReason { get; set; }

        public int Postponed { get; set; }

        public bool Missed { get; set; }

        public HealfinProbeView View(DateTimeOffset now, bool stable)
        {
            var unmeasured = Probe.Unmeasured?.ToDictionary();

            // Until the server is stable, nothing is concluded: a result kept from before the restart only shows its age.
            if (!stable || Last is null || LastAt is not { } at)
            {
                return new HealfinProbeView(Probe.Id, Verdict.Unknown, stable ? "not measured yet" : "starting", LastAt, false, DisabledReason is not null) { Data = unmeasured };
            }

            if (DisabledReason is not null)
            {
                return new HealfinProbeView(Probe.Id, Verdict.Unknown, DisabledReason, at, false, true) { Data = unmeasured };
            }

            // A result past its age means the probe no longer runs: it must not keep the page green. Not the cadence
            // itself: a heavy probe re-measures every 5 min while settling, yet only runs in the night window.
            var stale = now - at > Probe.StaleAfter;
            return stale
                ? new HealfinProbeView(Probe.Id, Verdict.Unknown, $"stale: {Last.Reason}", at, true, false) { Data = unmeasured }
                : new HealfinProbeView(Probe.Id, Last.Status, Missed ? $"{Last.Reason}; night missed, server busy, measured once idle" : Last.Reason, at, false, false) { Data = Last.Data?.ToDictionary() ?? unmeasured };
        }
    }
}
