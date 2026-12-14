using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.Healfin.Probes;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Healfin.Api;

/// <summary>Administrators only: API keys are sent as <c>Authorization: MediaBrowser Token="…"</c>.</summary>
[ApiController]
[Route("Healfin")]
[Authorize(Policy = Policies.RequiresElevation)]
[Produces(MediaTypeNames.Application.Json)]
public sealed class HealfinController(IServerApplicationHost host, ProbeRunner runner) : ControllerBase
{
    /// <summary>Last kept results (see HealfinSummary.Of).</summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [HttpGet("Summary")]
    public ActionResult<HealfinSummary> GetSummary() => HealfinSummary.Of(runner, host);

    /// <summary>
    /// Creates a new monitoring token, which reads the summary only (GET /Healfin/Summary/Token). Answered once: only
    /// its hash is kept. Replaces the previous token.
    /// </summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [HttpPost("SummaryToken")]
    public ActionResult<string> CreateSummaryToken()
    {
        if (Plugin.Instance is not { } plugin)
        {
            return Problem("plugin not loaded");
        }

        var token = SummaryToken.New();
        plugin.SetSummaryTokenHash(SummaryToken.Hash(token));
        return token;
    }

    /// <summary>Revokes the monitoring token: the token route answers 401 from now on.</summary>
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [HttpDelete("SummaryToken")]
    public IActionResult RevokeSummaryToken()
    {
        Plugin.Instance?.SetSummaryTokenHash(null);
        return NoContent();
    }

    /// <summary>Last result of one probe with its full detail (paths included). Never leaves the server's admins.</summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [HttpGet("Probes/{id}")]
    public IActionResult GetProbe(string id) =>
        runner.View(id) is { } view ? new JsonResult(new { probe = view, detail = runner.Detail(id) }, CamelCase) : NotFound();

    private static readonly JsonSerializerOptions CamelCase = new(JsonSerializerDefaults.Web);

    /// <summary>The after-upgrade checklist, control by control.</summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [HttpGet("Checklist")]
    public IActionResult GetChecklist() => GetProbe("checklist");

    // The 409 bodies of Run: the admin page tells the refusals apart by these exact strings.
    internal const string NotStableBody = "server not stable yet";
    internal const string BusyBody = "a probe is already running";
    internal const string NotIdleBody = "server not idle: heavy probes wait";

    /// <summary>Measure now. 409 while the server is starting, while the probe (or another heavy one) runs, or once it is disabled.</summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [HttpPost("Probes/{id}/Run")]
    public async Task<ActionResult<HealfinProbeView>> RunProbe(string id, CancellationToken cancellationToken)
    {
        if (runner.StableSince is null)
        {
            return Conflict(NotStableBody);
        }

        return await runner.RunNowAsync(id, cancellationToken).ConfigureAwait(false) switch
        {
            RunOutcome.NotFound => NotFound(),
            RunOutcome.Busy => Conflict(BusyBody),
            RunOutcome.NotIdle => Conflict(NotIdleBody),
            RunOutcome.Disabled => Conflict(runner.View(id)),
            _ => runner.View(id)!,
        };
    }

#if DEBUG
    /// <summary>Debug builds only: stop (or resume) the scheduled runs, to prove that results turn stale (test 4.6-3).</summary>
    [HttpPost("Debug/Pause")]
    public IActionResult Pause([FromQuery] bool paused)
    {
        runner.Paused = paused;
        return NoContent();
    }

    /// <summary>
    /// Debug builds only: force a failure case (missing, schema, error, cancel; none clears) on a probe, or, for busy,
    /// make one of its sources fail (?source=tasks|sessions|media|refresh queue|database|none).
    /// </summary>
    [HttpPost("Debug/Fault/{id}")]
    public IActionResult InjectFault(string id, [FromQuery] string? mode, [FromQuery] string? source)
    {
        if (id == "busy" && source is not null)
        {
            BusyProbe.BrokenSource = source == "none" ? null : source;
            return NoContent();
        }

        return mode is not null && runner.InjectFault(id, mode) ? NoContent() : BadRequest();
    }
#endif
}
