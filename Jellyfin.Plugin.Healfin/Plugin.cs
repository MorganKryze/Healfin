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
