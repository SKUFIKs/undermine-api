using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/settings")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public sealed class AdminSettingsController : ControllerBase
{
    private readonly TimeZoneSettingsService _timeZone;

    public AdminSettingsController(TimeZoneSettingsService timeZone)
    {
        _timeZone = timeZone;
    }

    private string Actor =>
        LogSanitizer.Clean(
            User?.Identity?.Name ??
            User?.FindFirst(ClaimTypes.Name)?.Value ??
            "system");

    [HttpGet("timezone")]
    [Authorize(Policy = Permissions.AdminAreaPolicy)]
    public async Task<IActionResult> GetTimeZone(CancellationToken cancellationToken = default)
    {
        return Ok(await _timeZone.GetAsync(cancellationToken));
    }

    [HttpPut("timezone")]
    [Authorize(Policy = Permissions.SettingsManagePolicy)]
    public async Task<IActionResult> UpdateTimeZone(
        [FromBody] TimeZoneSettingsUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _timeZone.UpdateAsync(request?.TimeZone, Actor, cancellationToken));
        }
        catch (TimeZoneSettingsException ex)
        {
            return BadRequest(new
            {
                status = StatusCodes.Status400BadRequest,
                error = ex.ErrorCode,
                message = ex.Message
            });
        }
    }
}
