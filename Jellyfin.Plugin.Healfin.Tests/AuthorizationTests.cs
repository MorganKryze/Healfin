using System.Reflection;
using Jellyfin.Plugin.Healfin.Api;
using Jellyfin.Plugin.Healfin.Probes;
using Jellyfin.Plugin.Healfin.Store;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Jellyfin.Plugin.Healfin.Tests.PolicyValidationTests;

namespace Jellyfin.Plugin.Healfin.Tests;

/// <summary>The authorization surface: every route needs an administrator, except the one token route.</summary>
[Collection("Plugin.Instance")]
public sealed class AuthorizationTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("healfin-auth-");

    public void Dispose()
    {
        Plugin.Instance?.SetSummaryTokenHash(null);
        _dir.Delete(true);
    }

    [Fact]
    public void EveryController_RequiresAnAdministrator_ButTheTokenRoute()
    {
        var controllers = typeof(Plugin).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract).ToList();
        Assert.Equal(["HealfinController", "SummaryTokenController"], controllers.Select(t => t.Name).Order());

        foreach (var c in controllers.Where(c => c != typeof(SummaryTokenController)))
        {
            Assert.Equal(Policies.RequiresElevation, c.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            Assert.Null(c.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.All(Actions(c), m => Assert.Null(m.GetCustomAttribute<AllowAnonymousAttribute>()));
        }

        var anonymous = Assert.Single(Actions(typeof(SummaryTokenController)));
        Assert.Equal("Summary/Token", Assert.IsType<HttpGetAttribute>(anonymous.GetCustomAttribute<HttpMethodAttribute>()).Template);
    }

    [Fact]
    public void TheTokenRoute_AnswersOnlyTheIssuedToken_UntilItIsRevoked()
    {
        var plugin = new Plugin(Fake<IApplicationPaths>.With(_dir.FullName), Fake<IXmlSerializer>.With(_dir.FullName));
        var runner = new ProbeRunner([], new ProbeStore(Path.Combine(_dir.FullName, "healfin.db"), NullLogger<ProbeStore>.Instance), TimeProvider.System,
            new ServiceCollection().BuildServiceProvider(), NullLogger<ProbeRunner>.Instance);
        var host = Fake<IServerApplicationHost>.With("12.4.0");
        var route = new SummaryTokenController(host, runner);

        Assert.IsType<UnauthorizedResult>(route.GetSummary(null).Result);           // none configured
        Assert.IsType<UnauthorizedResult>(route.GetSummary("guess").Result);

        var token = new HealfinController(host, runner).CreateSummaryToken().Value!;
        Assert.True(SummaryToken.Matches(token, plugin.Configuration.SummaryTokenHash));
        Assert.Null(route.GetSummary(token).Result);                                  // the summary itself
        Assert.Equal("unknown", route.GetSummary(token).Value!.Status);
        Assert.IsType<UnauthorizedResult>(route.GetSummary(token + "x").Result);

        var second = new HealfinController(host, runner).CreateSummaryToken().Value!;
        Assert.IsType<UnauthorizedResult>(route.GetSummary(token).Result);            // replaced
        Assert.Null(route.GetSummary(second).Result);

        Assert.IsType<NoContentResult>(new HealfinController(host, runner).RevokeSummaryToken());
        Assert.IsType<UnauthorizedResult>(route.GetSummary(second).Result);
    }

    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(m => m.GetCustomAttribute<HttpMethodAttribute>() is not null);
}
