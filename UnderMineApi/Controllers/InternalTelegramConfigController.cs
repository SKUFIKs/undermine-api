using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public sealed class InternalTelegramConfigController : ControllerBase
{
    private readonly ConfigCacheService _cache;

    public InternalTelegramConfigController(ConfigCacheService cache)
    {
        _cache = cache;
    }

    [HttpGet("config")]
    public IActionResult GetConfig() => Ok(new TelegramBotConfigDto
    {
        TimeZone = _cache.TimeZoneId
    });
}
