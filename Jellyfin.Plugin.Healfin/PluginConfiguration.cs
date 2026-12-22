using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Healfin;

/// <summary>Plugin settings (the expected policy).</summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Seconds to wait after the server start before any scheduled measure.</summary>
    public int GraceSeconds { get; set; } = 120;

    /// <summary>Days of daily history kept in healfin.db.</summary>
    public int RetentionDays { get; set; } = 400;

    /// <summary>A WAL above this size makes a restart NO-GO (its fold-back is a Healfin Actions step).</summary>
    public int WalNoGoMegabytes { get; set; } = 256;

    /// <summary>Scheduled heavy probes only start between these local hours (equal values: any time).</summary>
    public int WindowStartHour { get; set; } = 2;

    public int WindowEndHour { get; set; } = 6;

    /// <summary>reconcile: warn from this many dead or absent files (at the plateau).</summary>
    public int ReconcileWarnCount { get; set; } = 1;

    /// <summary>reconcile: fail from this many dead or absent files, or this share of the items or files.</summary>
    public int ReconcileFailCount { get; set; } = 100;

    public double ReconcileFailPercent { get; set; } = 1.0;

    /// <summary>reconcile: globs of paths never counted (e.g. */sample/*). Starts empty: the XML serializer appends to lists.</summary>
    public string[] ReconcileIgnore { get; set; } = [];

    /// <summary>reconcile: a root whose enumeration takes longer (frozen network mount) is reported unreachable.</summary>
    public int ReconcileRootTimeoutMinutes { get; set; } = 15;

    /// <summary>images and watched: a loss is measured against the best of this many days, so it stays red that long unless repaired.</summary>
    public int LossWindowDays { get; set; } = 7;

    /// <summary>watched: warn from this many (user, item) couples lost.</summary>
    public int WatchedWarnLost { get; set; } = 1;

    /// <summary>watched: fail from this many couples lost, or this share of the best count.</summary>
    public int WatchedFailLost { get; set; } = 100;

    public double WatchedFailPercent { get; set; } = 1.0;

    /// <summary>watched: days of per-(user, series) counts kept; only aggregates, never titles or names.</summary>
    public int WatchedRetentionDays { get; set; } = 90;

    /// <summary>checklist: addresses of the reverse proxies or relays in front of the server (empty: control off).</summary>
    public string[] RelayAddresses { get; set; } = [];

    /// <summary>checklist: controls turned off (plugins, gpu, defaultVersion, clientAddress, expectedSettings), e.g. a known, accepted warning.</summary>
    public string[] ChecklistOff { get; set; } = [];

    /// <summary>checklist: plugins whose known problem is accepted (by name, e.g. one waiting for an upstream build); the others are still judged.</summary>
    public string[] ExcusedPlugins { get; set; } = [];

    /// <summary>busy: scheduled tasks (name or key) that resume after a restart, e.g. a media segment detection; they and their ffmpeg never block GO.</summary>
    public string[] InterruptibleTasks { get; set; } = [];

    /// <summary>
    /// SHA-256 (hex) of the monitoring token that reads the summary only; empty: no token. Owned by the server: set by
    /// POST /Healfin/SummaryToken, cleared by DELETE; a configuration save keeps the one in place. The token itself is never stored.
    /// </summary>
    public string SummaryTokenHash { get; set; } = string.Empty;

    /// <summary>checklist: expected settings, e.g. "server.LogFileRetentionDays >= 14", "task RefreshLibrary scheduled" (empty: off).</summary>
    public string[] ExpectedSettings { get; set; } = [];

    /// <summary>images: warn from this many images lost (or declared and missing on disk).</summary>
    public int ImagesWarnLost { get; set; } = 1;

    /// <summary>images: fail from this many images lost in one (library, type, image type), or this many coverage points.</summary>
    public int ImagesFailLost { get; set; } = 100;

    public double ImagesFailPoints { get; set; } = 5.0;
}
