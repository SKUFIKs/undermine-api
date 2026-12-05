using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

/// <summary>
/// Receives chat messages from the authmod. The endpoint is anonymous from ASP.NET's
/// perspective but protected by <see cref="ServerChatAuthFilter"/> and a fixed token.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/v1.0/server-chat")]
[EnableRateLimiting(RateLimitingExtensions.ServerChatPolicy)]
[ServiceFilter(typeof(ServerChatAuthFilter))]
public class ServerChatController : ControllerBase
{
    private readonly ServerChatService _chat;

    public ServerChatController(ServerChatService chat)
    {
        _chat = chat;
    }

    [HttpPost]
    public async Task<IActionResult> Ingest(
        [FromBody] ServerChatIngestDto request,
        CancellationToken cancellationToken)
    {
        if (request == null ||
            !ModelState.IsValid ||
            request.ServerId <= 0 ||
            string.IsNullOrWhiteSpace(request.PlayerName) ||
            string.IsNullOrWhiteSpace(request.Message))
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = "INVALID_REQUEST",
                message = "serverId, playerName and message are required."
            });
        }

        var accepted = await _chat.AddAsync(request, cancellationToken);
        if (!accepted)
        {
            return NotFound(new
            {
                status = StatusCodes.Status404NotFound,
                error = "SERVER_NOT_FOUND",
                message = "The server id is not registered in the API."
            });
        }

        return Accepted();
    }
}
