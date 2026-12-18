using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using UnderMineApi.DTOs;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

/// <summary>
/// Public read-only view of the configured display time zone. Clients use it to render
/// Unix timestamps in the same zone as the admin panel and the Telegram bot.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/timezone")]
[AllowAnonymous]
public sealed class TimeZoneController : ControllerBase
{
    private readonly ConfigCacheService _cache;

    public TimeZoneController(ConfigCacheService cache)
    {
        _cache = cache;
    }

    [HttpGet]
    public IActionResult Get()
    {
        var timeZoneId = TimeZoneResolver.NormalizeOrDefault(_cache.TimeZoneId);
        var zone = TimeZoneResolver.Resolve(timeZoneId);
        var now = DateTimeOffset.UtcNow;
        return Ok(new TimeZonePublicDto
        {
            TimeZone = timeZoneId,
            Offset = TimeZoneResolver.FormatOffset(zone, now),
            ServerTimeUnix = now.ToUnixTimeSeconds()
        });
    }
}
