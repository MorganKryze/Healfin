using System.Net.Mime;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Healfin.Api;

/// <summary>Administrators only: API keys are sent as <c>Authorization: MediaBrowser Token="…"</c>.</summary>
[ApiController]
[Route("Healfin")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public sealed class SummaryController(IServerApplicationHost host) : ControllerBase
{
    /// <summary>Last kept results. Measures nothing and never touches the Jellyfin database.</summary>
    [HttpGet("Summary")]
    public ActionResult<Summary> GetSummary() =>
        Summary.Empty(
            typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0",
            host.ApplicationVersionString,
            DateTimeOffset.UtcNow);
}
