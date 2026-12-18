using System.Security.Claims;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/access-gate")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public sealed class AdminAccessGateController : ControllerBase
{
    private readonly IAccessGateService _gate;

    public AdminAccessGateController(IAccessGateService gate)
    {
        _gate = gate;
    }

    private string Actor =>
        LogSanitizer.Clean(
            User?.Identity?.Name ??
            User?.FindFirst(ClaimTypes.Name)?.Value ??
            "system");

    [HttpGet("settings")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> GetSettings(CancellationToken cancellationToken = default)
    {
        return Ok(await _gate.GetSettingsAsync(cancellationToken));
    }

    [HttpPut("settings")]
    [Authorize(Policy = Permissions.SettingsManagePolicy)]
    public async Task<IActionResult> UpdateSettings(
        [FromBody] AccessGateSettingsUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _gate.UpdateSettingsAsync(request, Actor, cancellationToken));
        }
        catch (AccessGateException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("grants")]
    [Authorize(Policy = Permissions.ApplicationsView)]
    public async Task<IActionResult> ListGrants(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? status = null,
        [FromQuery] string? sourceType = null,
        [FromQuery] string? query = null,
        CancellationToken cancellationToken = default)
    {
        return Ok(await _gate.ListGrantsAsync(
            page, pageSize, status, sourceType, query, cancellationToken));
    }

    [HttpPost("grants")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> CreateGrant(
        [FromBody] AccessGrantCreateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _gate.CreateGrantAsync(request, Actor, cancellationToken));
        }
        catch (AccessGateException ex)
        {
            return Error(ex);
        }
    }

    [HttpPatch("grants/{id:long}")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> UpdateGrant(
        long id,
        [FromBody] AccessGrantUpdateDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _gate.UpdateGrantAsync(id, request, Actor, cancellationToken));
        }
        catch (AccessGateException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("grants/{id:long}/revoke")]
    [Authorize(Policy = Permissions.ApplicationsManage)]
    public async Task<IActionResult> RevokeGrant(
        long id,
        [FromBody] AccessGrantRevokeDto? request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return Ok(await _gate.RevokeGrantAsync(
                id, request ?? new AccessGrantRevokeDto(), Actor, cancellationToken));
        }
        catch (AccessGateException ex)
        {
            return Error(ex);
        }
    }

    private IActionResult Error(AccessGateException ex) =>
        StatusCode(ex.StatusCode, new
        {
            status = ex.StatusCode,
            error = ex.ErrorCode,
            message = ex.Message
        });
}
