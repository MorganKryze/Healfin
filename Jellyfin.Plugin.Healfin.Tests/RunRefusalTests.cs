using Jellyfin.Plugin.Healfin.Api;
using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

/// <summary>
/// The page tells a refused measure apart by the body of the 409: the controller and the page ship in one DLL, so the
/// bodies are named once in the controller and the embedded page must recognize each of them.
/// </summary>
public sealed class RunRefusalTests : IDisposable
{
    private const string PageResource = "Jellyfin.Plugin.Healfin.Configuration.configPage.html";

    private readonly string _dir = Directory.CreateTempSubdirectory("healfin-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task RunProbe_RefusesBeforeStartupWithTheBodyThePageRecognises()
    {
        var runner = new ProbeRunner(
            [],
            new ProbeStore(Path.Combine(_dir, "healfin.db"), NullLogger<ProbeStore>.Instance),
            TimeProvider.System,
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<ProbeRunner>.Instance);

        // The controller never reads the host on this route.
        var result = await new HealfinController(null!, runner).RunProbe("busy", default);

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(HealfinController.NotStableBody, conflict.Value);
    }

    [Fact]
    public void Page_RecognisesEveryRunRefusalBody()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(PageResource)!;
        using var reader = new StreamReader(stream);
        var page = reader.ReadToEnd();

        Assert.Contains(HealfinController.NotStableBody, page, StringComparison.Ordinal);
        Assert.Contains(HealfinController.BusyBody, page, StringComparison.Ordinal);
        Assert.Contains(HealfinController.NotIdleBody, page, StringComparison.Ordinal);
        Assert.Contains("value.disabled === true", page, StringComparison.Ordinal);
    }
}
