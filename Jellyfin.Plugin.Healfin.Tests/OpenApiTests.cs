using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class OpenApiTests
{
    // Swashbuckle names a schema by the bare type name: a Healfin type named like a server type (PluginInfo did)
    // makes /api-docs/openapi.json answer 500 for the whole server (lab, 2026-12-14).
    [Fact]
    public void NoPublicType_SharesItsNameWithAServerType()
    {
        var server = new[] { typeof(MediaBrowser.Model.Plugins.PluginInfo), typeof(MediaBrowser.Controller.IServerApplicationHost) }
            .SelectMany(t => t.Assembly.GetExportedTypes())
            .Select(t => t.Name)
            .ToHashSet();
        var clashes = typeof(Plugin).Assembly.GetExportedTypes().Where(t => server.Contains(t.Name)).Select(t => t.FullName);
        Assert.Empty(clashes);
    }
}
