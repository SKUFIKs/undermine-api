using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers;

/// <summary>
/// Admin support workflow for launcher/Minecraft crash reports: filter by player/device/status,
/// read metadata, download attachments, change the triage status and delete resolved reports.
/// The binary payload is never included in list/detail responses.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/admin/reports")]
[Authorize]
[EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
public class AdminReportsController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly AdminAuditService _audit;
    private readonly ClientReportService _reports;
    private readonly ILogger<AdminReportsController> _logger;

    public AdminReportsController(
        AppDbContext context,
        AdminAuditService audit,
        ClientReportService reports,
        ILogger<AdminReportsController> logger)
    {
        _context = context;
        _audit = audit;
        _reports = reports;
        _logger = logger;
    }

    private string GetActor() =>
        LogSanitizer.Clean(User?.Identity?.Name
            ?? User?.FindFirst(ClaimTypes.Name)?.Value
            ?? "system");

    [HttpGet]
    [Authorize(Policy = Permissions.ReportsView)]
    public async Task<IActionResult> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? status = null,
        [FromQuery] string? kind = null,
        [FromQuery] string? query = null,
        [FromQuery] long? userId = null,
        [FromQuery] int days = 0,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var pageResult = await _reports.ListAsync(
                status, page, pageSize, kind, query, userId, days, cancellationToken);
            return Ok(pageResult);
        }
        catch (ClientReportException ex)
        {
            return BadRequest(new { Error = ex.Code, Message = ex.Message });
        }
    }

    [HttpGet("{id:long}")]
    [Authorize(Policy = Permissions.ReportsView)]
    public async Task<IActionResult> Get(long id, CancellationToken cancellationToken = default)
    {
        var report = await _reports.GetDetailsAsync(id, cancellationToken);

        if (report == null)
            return NotFound(new { Error = "REPORT_NOT_FOUND", Message = "Report not found." });

        return Ok(report);
    }

    /// <summary>
    /// Downloads one attachment. The Content-Disposition filename is generated server-side from
    /// the report id and file kind, so a malicious client filename can never escape the header.
    /// </summary>
    [HttpGet("{id:long}/files/{fileId:long}")]
    [Authorize(Policy = Permissions.ReportsView)]
    public async Task<IActionResult> DownloadFile(
        long id,
        long fileId,
        CancellationToken cancellationToken = default)
    {
        var file = await _context.ClientReportFiles
            .AsNoTracking()
            .Where(f => f.Id == fileId && f.ReportId == id)
            .Select(f => new { f.Kind, f.Data })
            .FirstOrDefaultAsync(cancellationToken);

        if (file == null)
            return NotFound(new { Error = "FILE_NOT_FOUND", Message = "Report file not found." });

        Response.Headers["Cache-Control"] = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";

        var safeKind = file.Kind.Replace("_", "-");
        var downloadName = $"report-{id}-{safeKind}.log";

        return File(file.Data, "text/plain; charset=utf-8", downloadName);
    }

    [HttpPatch("{id:long}")]
    [Authorize(Policy = Permissions.ReportsManage)]
    public async Task<IActionResult> Update(
        long id,
        [FromBody] UpdateClientReportDto request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var updated = await _reports.UpdateAsync(
                id,
                request.Status,
                request.AdminNote,
                request.AdminReply,
                GetActor(),
                viaTelegram: false,
                maxNoteLength: 4000,
                maxReplyLength: 2000,
                cancellationToken: cancellationToken);
            if (updated == null)
                return NotFound(new { Error = "REPORT_NOT_FOUND", Message = "Report not found." });

            return Ok(new
            {
                Message = "Report updated.",
                Status = updated.Status,
                AdminReply = updated.AdminReply,
                AdminReplyAt = updated.AdminReplyAt,
                AdminReplyBy = updated.AdminReplyBy,
                TelegramLinked = updated.TelegramLinked,
                NotificationQueued = updated.NotificationQueued,
                NotificationReason = updated.NotificationReason
            });
        }
        catch (ClientReportException ex)
        {
            return BadRequest(new { Error = ex.Code, Message = ex.Message });
        }
    }

    [HttpDelete("{id:long}")]
    [Authorize(Policy = Permissions.ReportsManage)]
    public async Task<IActionResult> Delete(long id, CancellationToken cancellationToken = default)
    {
        var report = await _context.ClientReports
            .FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

        if (report == null)
            return NotFound(new { Error = "REPORT_NOT_FOUND", Message = "Report not found." });

        var actor = GetActor();

        _context.ClientReports.Remove(report);
        await _context.SaveChangesAsync(cancellationToken);

        await _audit.LogAsync(
            actor,
            "delete_client_report",
            "client_report",
            id,
            cancellationToken: cancellationToken);

        _logger.LogInformation("Admin {Actor} deleted report {ReportId}.", actor, id);

        return Ok(new { Message = "Report deleted." });
    }

    /// <summary>Small summary used by the admin panel header: totals by status and last 24h.</summary>
    [HttpGet("stats")]
    [Authorize(Policy = Permissions.ReportsView)]
    public async Task<IActionResult> Stats(CancellationToken cancellationToken = default)
    {
        var byStatus = await _context.ClientReports
            .AsNoTracking()
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var since = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        var last24h = await _context.ClientReports
            .AsNoTracking()
            .CountAsync(r => r.CreatedAt >= since, cancellationToken);

        var total = byStatus.Sum(x => x.Count);

        return Ok(new
        {
            Total = total,
            New = byStatus.FirstOrDefault(x => x.Status == "new")?.Count ?? 0,
            Investigating = byStatus.FirstOrDefault(x => x.Status == "investigating")?.Count ?? 0,
            Resolved = byStatus.FirstOrDefault(x => x.Status == "resolved")?.Count ?? 0,
            Last24h = last24h
        });
    }
}
