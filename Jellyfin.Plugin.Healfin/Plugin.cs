using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Healfin;

/// <summary>Read-only operational health checks for Jellyfin.</summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Healfin";

    public override Guid Id => Guid.Parse("bfee0977-b440-423d-a408-9b0413d8e3a4");

    public override string Description => "Read-only operational health checks for Jellyfin.";

    /// <summary>Refuses, before anything is saved, a policy the configuration page would refuse.</summary>
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        // One lock with SetSummaryTokenHash: a save that copied the hash before a revoke must not bring it back.
        lock (_token)
        {
            if (configuration is PluginConfiguration policy)
            {
                // The page sends back the hash it loaded: a token generated since must survive the save.
                policy.SummaryTokenHash = Configuration.SummaryTokenHash;
                var faults = PolicyFaults(policy);
                if (faults.Count > 0)
                {
                    throw new ArgumentException("Invalid policy: " + string.Join(", ", faults), nameof(configuration));
                }
            }

            base.UpdateConfiguration(configuration);
        }
    }

    /// <summary>The properties breaking the rules of the configuration page's validate(), each named once.</summary>
    internal static IReadOnlyList<string> PolicyFaults(PluginConfiguration c)
    {
        var faults = new List<string>();
        void Int(string name, int value, int min, int max = int.MaxValue)
        {
            if (value < min || value > max) faults.Add(name);
        }

        void Percent(string name, double value)
        {
            // written so that NaN fails too
            if (!(double.IsFinite(value) && value >= 0 && value <= 100)) faults.Add(name);
        }

        void Pair(string name, int fail, int warn)
        {
            if (fail < warn && !faults.Contains(name)) faults.Add(name);
        }

        Int(nameof(c.GraceSeconds), c.GraceSeconds, 0, 3600);
        Int(nameof(c.WindowStartHour), c.WindowStartHour, 0, 23);
        Int(nameof(c.WindowEndHour), c.WindowEndHour, 0, 23);
        Int(nameof(c.LossWindowDays), c.LossWindowDays, 1, 90);
        Int(nameof(c.RetentionDays), c.RetentionDays, 1, 3650);
        Int(nameof(c.WalNoGoMegabytes), c.WalNoGoMegabytes, 1);
        Int(nameof(c.ReconcileWarnCount), c.ReconcileWarnCount, 1);
        Int(nameof(c.ReconcileFailCount), c.ReconcileFailCount, 1);
        Int(nameof(c.ReconcileRootTimeoutMinutes), c.ReconcileRootTimeoutMinutes, 1, 120);
        Int(nameof(c.ImagesWarnLost), c.ImagesWarnLost, 1);
        Int(nameof(c.ImagesFailLost), c.ImagesFailLost, 1);
        Int(nameof(c.WatchedWarnLost), c.WatchedWarnLost, 1);
        Int(nameof(c.WatchedFailLost), c.WatchedFailLost, 1);
        Int(nameof(c.WatchedRetentionDays), c.WatchedRetentionDays, 1, 3650);
        Percent(nameof(c.ReconcileFailPercent), c.ReconcileFailPercent);
        Percent(nameof(c.ImagesFailPoints), c.ImagesFailPoints);
        Percent(nameof(c.WatchedFailPercent), c.WatchedFailPercent);
        Pair(nameof(c.ReconcileFailCount), c.ReconcileFailCount, c.ReconcileWarnCount);
        Pair(nameof(c.ImagesFailLost), c.ImagesFailLost, c.ImagesWarnLost);
        Pair(nameof(c.WatchedFailLost), c.WatchedFailLost, c.WatchedWarnLost);
        return faults;
    }

    /// <summary>Sets (or clears, with null) the monitoring token's hash and saves, bypassing the page's save.</summary>
    internal void SetSummaryTokenHash(string? hash)
    {
        lock (_token)
        {
            var before = Configuration.SummaryTokenHash;
            Configuration.SummaryTokenHash = hash ?? string.Empty;
            try
            {
                SaveConfiguration();
            }
            catch
            {
                // Not on disk, so not in memory either: a revoke that failed must not look done until the next start.
                Configuration.SummaryTokenHash = before;
                throw;
            }
        }
    }

    private readonly Lock _token = new();

    /// <summary>The native configuration page: no script is injected into the web client.</summary>
    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        // Pinned in the dashboard menu (12.x reads EnableInMainMenu, DisplayName and MenuIcon, a Material icon name).
        new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
            EnableInMainMenu = true,
            DisplayName = "Healfin",
            MenuIcon = "monitor_heart",
        },
    ];
}
