using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

/// <summary>
/// Receives batched player statistics from the authmod. The endpoint is anonymous from
/// ASP.NET's perspective but protected by <see cref="PlayerStatsAuthFilter"/> with a
/// dedicated shared token, a separate rate-limit policy and a bounded body size.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v1.0/server-stats")]
[EnableRateLimiting(RateLimitingExtensions.PlayerStatsPolicy)]
[ServiceFilter(typeof(PlayerStatsAuthFilter))]
[RequestSizeLimit(2 * 1024 * 1024)]
public class ServerPlayerStatsController : ControllerBase
{
    private readonly PlayerStatsService _stats;

    public ServerPlayerStatsController(PlayerStatsService stats)
    {
        _stats = stats;
    }

    [HttpPost]
    public async Task<IActionResult> Ingest(
        [FromBody] PlayerStatsIngestDto? request,
        CancellationToken cancellationToken)
    {
        if (request == null || !ModelState.IsValid)
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = "INVALID_REQUEST",
                message = "Invalid statistics payload."
            });
        }

        var result = await _stats.IngestAsync(request, cancellationToken);
        if (result.Status == PlayerStatsIngestStatus.Accepted)
            return Accepted();

        if (result.Status == PlayerStatsIngestStatus.ServerNotFound)
        {
            return NotFound(new
            {
                status = StatusCodes.Status404NotFound,
                error = result.Error ?? "SERVER_NOT_FOUND",
                message = result.Message ?? "The server id is not registered in the API."
            });
        }

        return BadRequest(new
        {
            status = StatusCodes.Status400BadRequest,
            error = result.Error ?? "INVALID_REQUEST",
            message = result.Message ?? "Invalid statistics payload."
        });
    }
}
