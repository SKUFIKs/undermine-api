using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

/// <summary>Paginated in-game chat view for the admin panel.</summary>
[ApiController]
[Route("api/v1.0/admin/chat")]
[Authorize(Policy = Permissions.ServersView)]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminChatController : ControllerBase
{
    private readonly ServerChatService _chat;

    public AdminChatController(ServerChatService chat)
    {
        _chat = chat;
    }

    [HttpGet]
    public async Task<IActionResult> Get(
        [FromQuery] long? serverId,
        [FromQuery] string? query,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var result = await _chat.GetAsync(serverId, query, page, pageSize, cancellationToken);
        return Ok(result);
    }
}
