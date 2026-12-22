using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Healfin;

/// <summary>Registers the plugin's services with the server. Constructors stay trivial: a throw here would stop the server.</summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => new ProbeStore(
            Path.Combine(sp.GetRequiredService<IApplicationPaths>().DataPath, "healfin", "healfin.db"),
            sp.GetRequiredService<ILogger<ProbeStore>>()));
        services.AddSingleton<ProbeRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<ProbeRunner>());
        services.AddSingleton<IProbe, BusyProbe>();
        services.AddSingleton<IProbe, ReconcileProbe>();
        services.AddSingleton<IProbe, ImagesProbe>();
        services.AddSingleton<IProbe, WatchedProbe>();
        services.AddSingleton<IProbe, ChecklistProbe>();
        services.AddSingleton<IProbe, VersionsProbe>();
        services.AddSingleton<IProbe, DatabaseProbe>();
#if DEBUG
        services.AddSingleton<IProbe, NoopProbe>();
#endif
    }
}
