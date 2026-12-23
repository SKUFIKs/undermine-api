using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.Extensions;
using UnderMineApi.Middleware;
using UnderMineApi.Services;

namespace UnderMineApi.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/internal/v1/telegram")]
[EnableRateLimiting(RateLimitingExtensions.InternalBotPolicy)]
[ServiceFilter(typeof(InternalBotAuthFilter))]
public sealed class InternalTelegramCaptchaController : ControllerBase
{
    private readonly CaptchaSettingsService _captcha;

    public InternalTelegramCaptchaController(CaptchaSettingsService captcha)
    {
        _captcha = captcha;
    }

    [HttpGet("captcha/settings")]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken = default)
    {
        return Ok(await _captcha.GetAsync(cancellationToken));
    }
}
