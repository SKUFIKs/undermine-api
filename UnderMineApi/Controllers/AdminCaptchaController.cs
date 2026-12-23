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
[Route("api/v{version:apiVersion}/admin/captcha")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public sealed class AdminCaptchaController : ControllerBase
{
    private readonly CaptchaSettingsService _captcha;

    public AdminCaptchaController(CaptchaSettingsService captcha)
    {
        _captcha = captcha;
    }

    private string Actor =>
        LogSanitizer.Clean(User?.Identity?.Name
            ?? User?.FindFirst(ClaimTypes.Name)?.Value
            ?? "system");

    [HttpGet("settings")]
    [Authorize(Policy = Permissions.AdminAreaPolicy)]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken = default)
    {
        return Ok(await _captcha.GetAsync(cancellationToken));
    }

    [HttpPut("settings")]
    [Authorize(Policy = Permissions.SettingsManagePolicy)]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] CaptchaSettingsUpdateDto? request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _captcha.UpdateAsync(request, Actor, cancellationToken));
        }
        catch (CaptchaSettingsException ex)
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
