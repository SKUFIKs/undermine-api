using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

/// <summary>Paginated player statistics view for the admin panel.</summary>
[ApiController]
[Route("api/v1.0/admin/player-stats")]
[Authorize(Policy = Permissions.ServersView)]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminPlayerStatsController : ControllerBase
{
    private readonly PlayerStatsService _stats;

    public AdminPlayerStatsController(PlayerStatsService stats)
    {
        _stats = stats;
    }

    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] long? serverId,
        [FromQuery] string? query,
        [FromQuery] string? statType,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await _stats.GetAsync(serverId, query, statType, page, pageSize, cancellationToken);
        return Ok(result);
    }
}
