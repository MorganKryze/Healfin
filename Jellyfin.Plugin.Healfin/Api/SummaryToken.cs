using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Healfin.Probes;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Healfin.Api;

/// <summary>
/// The monitoring token: 256 random bits that read the summary and nothing else, so a monitor no longer holds an
/// administrator key (SPEC §7 Q1). Only its SHA-256 is kept; it is compared in constant time.
/// </summary>
public static class SummaryToken
{
    public const string Header = "X-Healfin-Token";

    public static string New() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>No token configured, no token sent, or another token: false. Never throws on bad input.</summary>
    public static bool Matches(string? presented, string? storedHash)
    {
        if (string.IsNullOrEmpty(presented) || string.IsNullOrEmpty(storedHash) || storedHash.Length != 64)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(presented)), Encoding.ASCII.GetBytes(storedHash.ToUpperInvariant()));
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// The only route without a Jellyfin session: the summary (counts and reasons, no path, no name: SPEC §3.6) for the
/// holder of the monitoring token, sent in the X-Healfin-Token header, never in the URL (it would land in logs).
/// </summary>
[ApiController]
[Route("Healfin")]
[AllowAnonymous]
[Produces(MediaTypeNames.Application.Json)]
public sealed class SummaryTokenController(IServerApplicationHost host, ProbeRunner runner) : ControllerBase
{
    /// <summary>The summary, for the monitoring token. 401 without a token, with a wrong one, or when none is configured.</summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [HttpGet("Summary/Token")]
    public ActionResult<HealfinSummary> GetSummary([FromHeader(Name = SummaryToken.Header)] string? token) =>
        SummaryToken.Matches(token, Plugin.Instance?.Configuration.SummaryTokenHash) ? HealfinSummary.Of(runner, host) : Unauthorized();
}
