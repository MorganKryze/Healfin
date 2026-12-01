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

    /// <summary>images: warn from this many images lost (or declared and missing on disk).</summary>
    public int ImagesWarnLost { get; set; } = 1;

    /// <summary>images: fail from this many images lost in one (library, type, image type), or this many coverage points.</summary>
    public int ImagesFailLost { get; set; } = 100;

    public double ImagesFailPoints { get; set; } = 5.0;
}
