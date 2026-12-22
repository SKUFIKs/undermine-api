using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Extensions;
using UnderMineApi.Services;
using UnderMineApi.Services.Interfaces;
using UnderMineApi.Models;
using UnderMineApi.Metrics;
using UnderMineApi.Services.Security;

namespace UnderMineApi.Controllers
{
    [ApiController]
    [Route("api/v1.0/builds")]
    [EnableRateLimiting(RateLimitingExtensions.AdminPolicy)]
    public class BuildsController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly ILogger<BuildsController> _logger;
        private readonly IConfiguration _config;
        private readonly S3StorageService _s3Storage;
        private readonly AdminAuditService _audit;
        private readonly VersionCatalogService _versions;
        private readonly BuildBundleQueue _bundleQueue;
        private readonly IAccessGateService? _accessGate;

        public BuildsController(
            AppDbContext context,
            ILogger<BuildsController> logger,
            IConfiguration config,
            S3StorageService s3Storage,
            AdminAuditService audit,
            VersionCatalogService versions,
            BuildBundleQueue bundleQueue,
            IAccessGateService? accessGate = null)
        {
            _context = context;
            _logger = logger;
            _config = config;
            _s3Storage = s3Storage;
            _audit = audit;
            _versions = versions;
            _bundleQueue = bundleQueue;
            _accessGate = accessGate;
        }

        /// <summary>
        /// Creates a new build and queues it for background processing.
        /// </summary>
        [HttpPost]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<ActionResult<BuildResponse>> CreateBuild(
            [FromBody] CreateBuildRequest request,
            CancellationToken ct)
        {
            var actor = LogSanitizer.Clean(User.FindFirst(ClaimTypes.Name)?.Value ?? "system");

            _logger.LogInformation("Admin {Actor} creating build: {Name} ({McVersion}, {Loader})",
                actor, LogSanitizer.Clean(request.Name), LogSanitizer.Clean(request.McVersion), LogSanitizer.Clean(request.Loader));

            // Best-effort validation against the live version catalog. If the upstream metadata
            // is temporarily unavailable we keep the old behaviour (accept the request) instead
            // of blocking build creation.
            try
            {
                var catalog = await _versions.GetMinecraftVersionsAsync(
                    request.Loader, includePrerelease: true, ct);

                if (!catalog.Versions.Any(v =>
                        string.Equals(v.Version, request.McVersion.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return BadRequest(new
                    {
                        Error = "UNKNOWN_MC_VERSION",
                        Message = $"Minecraft version '{request.McVersion}' is not offered by loader '{request.Loader}'."
                    });
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not validate Minecraft version {Version} for loader {Loader}; continuing",
                    LogSanitizer.Clean(request.McVersion), LogSanitizer.Clean(request.Loader));
            }

            var build = new BuildInstance
            {
                Name = request.Name,
                McVersion = request.McVersion,
                LoaderType = request.Loader.ToLowerInvariant(),
                LoaderVersion = request.LoaderVersion,
                Status = "pending",
                BuildId = Guid.NewGuid().ToString("N"),
                BuildPresetId = request.BuildPresetId
            };

            _context.BuildInstances.Add(build);
            await _context.SaveChangesAsync(ct);

            _logger.LogInformation("Build {BuildId} created and queued", build.BuildId);

            await _audit.LogAsync(
                actor, "create_build", "build", build.Id,
                $"{build.Name} ({build.McVersion}, {build.LoaderType})", ct);

            AppMetrics.BuildEvent("created", "standard");

            return Ok(new BuildResponse
            {
                Id = build.Id,
                Name = build.Name,
                McVersion = build.McVersion,
                LoaderType = build.LoaderType,
                LoaderVersion = build.LoaderVersion,
                BuildPresetId = build.BuildPresetId,
                Status = build.Status,
                BuildId = build.BuildId,
                CreatedAt = build.CreatedAt,
                UpdatedAt = build.UpdatedAt
            });
        }

        private static readonly string[] KnownStatuses =
            { "pending", "downloading", "hashing", "completed", "failed" };

        /// <summary>
        /// Lists builds with pagination, optional status filter and name search.
        /// GET /builds?page=1&amp;pageSize=20&amp;status=failed&amp;query=tech
        /// </summary>
        [HttpGet]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<ActionResult<PagedResponse<BuildResponse>>> ListBuilds(
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? status = null,
            [FromQuery] string? query = null,
            CancellationToken ct = default)
        {
            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 1, 100);

            if (!string.IsNullOrWhiteSpace(status))
            {
                status = status.Trim().ToLowerInvariant();
                if (!KnownStatuses.Contains(status))
                {
                    return BadRequest(new
                    {
                        Error = "INVALID_STATUS",
                        Message = $"Unknown build status '{status}'. Use one of: {string.Join(", ", KnownStatuses)}."
                    });
                }
            }
            else
            {
                status = null;
            }

            var buildsQuery = _context.BuildInstances.AsNoTracking();

            if (status != null)
                buildsQuery = buildsQuery.Where(b => b.Status == status);

            if (!string.IsNullOrWhiteSpace(query))
            {
                var term = query.Trim();
                if (term.Length > 100)
                    term = term[..100];

                buildsQuery = buildsQuery.Where(b => EF.Functions.ILike(b.Name, $"%{term}%"));
            }

            var totalCount = await buildsQuery.CountAsync(ct);
            var totalPages = totalCount == 0
                ? 0
                : (int)Math.Ceiling(totalCount / (double)pageSize);

            if (totalPages > 0 && page > totalPages)
                page = totalPages;

            var builds = await buildsQuery
                .OrderByDescending(b => b.CreatedAt)
                .ThenByDescending(b => b.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(b => new BuildResponse
                {
                    Id = b.Id,
                    Name = b.Name,
                    McVersion = b.McVersion,
                    LoaderType = b.LoaderType,
                    LoaderVersion = b.LoaderVersion,
                    BuildType = b.ModpackImport == null ? "Standard" : "ModpackImport",
                    Status = b.Status,
                    BuildId = b.BuildId,
                    ErrorMessage = b.ErrorMessage,
                    CreatedAt = b.CreatedAt,
                    UpdatedAt = b.UpdatedAt,
                    CompletedAt = b.CompletedAt,
                    FileCount = b.Files.Count,
                    TotalSize = b.Files.Sum(f => f.Size),
                    ProgressPercent = b.ProgressPercent,
                    CurrentStep = b.CurrentStep,
                    CurrentFile = b.CurrentFile,
                    BytesDownloaded = b.BytesDownloaded,
                    TotalBytes = b.TotalBytes,
                    DownloadSpeed = b.DownloadSpeed,
                    DownloadedFiles = b.DownloadedFiles,
                    TotalFiles = b.TotalFiles
                })
                .ToListAsync(ct);

            return Ok(new PagedResponse<BuildResponse>
            {
                Items = builds,
                TotalCount = totalCount,
                Page = page,
                PageSize = pageSize,
                TotalPages = totalPages
            });
        }

        /// <summary>
        /// Gets build status by ID.
        /// </summary>
        [HttpGet("{id:long}")]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<ActionResult<BuildResponse>> GetBuild(long id, CancellationToken ct)
        {
            // Project instead of Include(b => b.Files): a materialized join would ship the
            // 1+ MB manifest_json column once per file row (4000+ files -> gigabytes and
            // 15-30s responses). Aggregates are computed in SQL instead.
            var response = await _context.BuildInstances
                .AsNoTracking()
                .Where(b => b.Id == id)
                .Select(b => new BuildResponse
                {
                    Id = b.Id,
                    Name = b.Name,
                    McVersion = b.McVersion,
                    LoaderType = b.LoaderType,
                    LoaderVersion = b.LoaderVersion,
                    BuildPresetId = b.BuildPresetId,
                    BuildType = b.ModpackImport == null ? "Standard" : "ModpackImport",
                    Status = b.Status,
                    BuildId = b.BuildId,
                    ErrorMessage = b.ErrorMessage,
                    CreatedAt = b.CreatedAt,
                    UpdatedAt = b.UpdatedAt,
                    CompletedAt = b.CompletedAt,
                    FileCount = b.Files.Count,
                    TotalSize = b.Files.Sum(f => f.Size),
                    ProgressPercent = b.ProgressPercent,
                    CurrentStep = b.CurrentStep,
                    CurrentFile = b.CurrentFile,
                    BytesDownloaded = b.BytesDownloaded,
                    TotalBytes = b.TotalBytes,
                    DownloadSpeed = b.DownloadSpeed,
                    DownloadedFiles = b.DownloadedFiles,
                    TotalFiles = b.TotalFiles
                })
                .FirstOrDefaultAsync(ct);

            if (response == null)
                return NotFound();

            return Ok(response);
        }

        /// <summary>
        /// Returns a build's processing log. With afterId=0 the most recent lines are
        /// returned (chronological order); pass the previously received latest log id to
        /// only get the newer lines while a build is running.
        /// </summary>
        [HttpGet("{id:long}/logs")]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<ActionResult<object>> GetBuildLogs(
            long id, CancellationToken ct, [FromQuery] long afterId = 0, [FromQuery] int limit = 200)
        {
            var exists = await _context.BuildInstances.AnyAsync(b => b.Id == id, ct);
            if (!exists)
                return NotFound(new { Error = "BUILD_NOT_FOUND" });

            limit = Math.Clamp(limit, 1, 500);

            var query = _context.BuildLogs
                .AsNoTracking()
                .Where(l => l.BuildInstanceId == id && l.Id > afterId);

            List<BuildLog> rows;
            if (afterId == 0)
            {
                // Newest lines first for the initial fetch, then flipped to chronological order.
                rows = await query.OrderByDescending(l => l.Id).Take(limit).ToListAsync(ct);
                rows.Reverse();
            }
            else
            {
                rows = await query.OrderBy(l => l.Id).Take(limit).ToListAsync(ct);
            }

            var logs = rows.Select(l => new BuildLogResponse
            {
                Id = l.Id,
                Level = l.Level,
                Message = l.Message,
                CreatedAt = l.CreatedAt
            }).ToList();

            return Ok(new
            {
                Logs = logs,
                LatestId = logs.Count > 0 ? logs[^1].Id : afterId
            });
        }

        /// <summary>
        /// Deletes a build (database rows, local cache directory and uploaded objects).
        /// Builds that are currently being processed cannot be deleted.
        /// </summary>
        [HttpDelete("{id:long}")]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<IActionResult> DeleteBuild(long id, CancellationToken ct)
        {
            var build = await _context.BuildInstances
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == id, ct);

            if (build == null)
                return NotFound(new { Error = "BUILD_NOT_FOUND" });

            if (build.Status == "downloading" || build.Status == "hashing")
            {
                return Conflict(new
                {
                    Error = "BUILD_IN_PROGRESS",
                    Message = "The build is being processed right now. Wait for it to finish."
                });
            }

            var actor = User.FindFirst(ClaimTypes.Name)?.Value ?? "system";
            _logger.LogWarning("Admin {Actor} deleting build {BuildId} ({Name}, status {Status})",
                actor, build.BuildId, build.Name, build.Status);

            var s3Keys = await _context.BuildFiles
                .AsNoTracking()
                .Where(f => f.BuildInstanceId == id && f.S3Key != null)
                .Select(f => f.S3Key!)
                .Distinct()
                .ToListAsync(ct);

            var fileRows = await _context.BuildFiles
                .Where(f => f.BuildInstanceId == id)
                .ToListAsync(ct);
            _context.BuildFiles.RemoveRange(fileRows);

            var entity = await _context.BuildInstances.FirstOrDefaultAsync(b => b.Id == id, ct);
            if (entity == null)
                return NotFound(new { Error = "BUILD_NOT_FOUND" });

            _context.BuildInstances.Remove(entity);
            await _context.SaveChangesAsync(ct);

            // IDs are never reused: deleted build ids stay retired so audit entries, logs and
            // external references cannot point at a different build later.

            // Local files: best effort - the worker may still hold them if it just crashed.
            try
            {
                var buildDir = Path.Combine(_config["Build:RootPath"] ?? "builds", build.BuildId);
                if (Directory.Exists(buildDir))
                    Directory.Delete(buildDir, recursive: true);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete local directory for build {BuildId}", build.BuildId);
            }

            // Staged .mrpack of a modpack import: no longer referenced by any row.
            try
            {
                var staging = ModpackImportService.GetStagingPath(_config, build.BuildId);
                if (System.IO.File.Exists(staging))
                    System.IO.File.Delete(staging);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete staged modpack for build {BuildId}", build.BuildId);
            }

            // Uploaded objects: best effort, they are only referenced by this build. Delete the
            // whole prefix (not just build_files keys) so empty directory markers created by the
            // admin file editor are removed as well.
            try
            {
                await _s3Storage.DeletePrefixAsync($"builds/{build.BuildId}/", ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete S3 prefix for build {BuildId}", build.BuildId);
            }

            // Clean archives for third-party launchers live in a separate S3 namespace.
            try
            {
                await _s3Storage.DeletePrefixAsync(
                    CleanBuildArchiveService.GetBuildStoragePrefix(build.BuildId), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete clean archive prefix for build {BuildId}", build.BuildId);
            }

            _logger.LogInformation("Build {BuildId} deleted by {Actor} ({FileCount} files)", build.BuildId, actor, s3Keys.Count);

            await _audit.LogAsync(actor, "delete_build", "build", id, build.BuildId, ct);

            var buildType = ModpackImportInfo.Parse(build.ModpackImport) != null ? "modpack" : "standard";
            AppMetrics.BuildEvent("deleted", buildType);

            return Ok(new { Message = "Build deleted", FileCount = s3Keys.Count });
        }

        /// <summary>
        /// Gets the client manifest for a build (public endpoint for launcher).
        /// </summary>
        /// <summary>
        /// Queues a background repack of an existing completed build. The endpoint returns
        /// immediately; the single bundle worker does the ZIP work to avoid API CPU spikes.
        /// </summary>
        [HttpPost("{id:long}/repack")]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<IActionResult> RepackBuild(long id, CancellationToken ct)
        {
            var status = await _context.BuildInstances
                .AsNoTracking()
                .Where(b => b.Id == id)
                .Select(b => b.Status)
                .FirstOrDefaultAsync(ct);

            if (status == null)
                return NotFound(new { Error = "BUILD_NOT_FOUND" });

            if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                return Conflict(new { Error = "BUILD_NOT_COMPLETED" });

            var queued = _bundleQueue.Enqueue(id);
            var actor = LogSanitizer.Clean(User.FindFirst(ClaimTypes.Name)?.Value ?? "system");
            await _audit.LogAsync(actor, "repack_build", "build", id, "bundle repack queued", ct);

            return Accepted(new
            {
                Message = queued
                    ? "Build repack queued."
                    : "Build repack is already queued."
            });
        }

        /// <summary>Queues bundle repacks for every completed build.</summary>
        [HttpPost("repack-all")]
        [Authorize(Policy = Permissions.BuildsUpload)]
        public async Task<IActionResult> RepackAllBuilds(CancellationToken ct)
        {
            var ids = await _context.BuildInstances
                .AsNoTracking()
                .Where(b => b.Status == "completed")
                .OrderBy(b => b.Id)
                .Select(b => b.Id)
                .ToListAsync(ct);

            var queued = ids.Count(_bundleQueue.Enqueue);
            var actor = LogSanitizer.Clean(User.FindFirst(ClaimTypes.Name)?.Value ?? "system");
            await _audit.LogAsync(actor, "repack_all_builds", "build", null,
                $"{queued} of {ids.Count} builds queued", ct);

            return Accepted(new
            {
                Message = $"Queued {queued} build(s) for repack.",
                Queued = queued,
                Total = ids.Count
            });
        }

        [HttpGet("{buildId}/manifest")]
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.ApiPolicy)]
        public async Task<ActionResult<ClientManifestResponse>> GetClientManifest(string buildId, CancellationToken ct)
        {
            if (_accessGate is { IsEnabled: true })
            {
                var rawUserId = User.FindFirstValue("UserId")
                                ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
                long? userId = long.TryParse(rawUserId, out var parsed) && parsed > 0 ? parsed : null;
                var gate = await _accessGate.CheckAsync(
                    userId,
                    null,
                    UserPermissions.DownloadBuilds,
                    ct);
                if (!gate.Allowed)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        status = StatusCodes.Status403Forbidden,
                        error = gate.ErrorCode ?? "ACCESS_GATE_REQUIRED",
                        message = gate.Message ?? _accessGate.Message
                    });
                }
            }
            var build = await _context.BuildInstances
                .AsNoTracking()
                .Where(b => b.BuildId == buildId && b.Status == "completed")
                .Select(b => new { b.BuildId, b.Status, b.ManifestJson })
                .FirstOrDefaultAsync(ct);

            if (build == null)
                return NotFound(new { Error = "BUILD_NOT_FOUND_OR_NOT_READY" });

            if (string.IsNullOrEmpty(build.ManifestJson))
                return StatusCode(500, new { Error = "MANIFEST_NOT_GENERATED" });

            var manifest = System.Text.Json.JsonSerializer.Deserialize<ClientManifestResponse>(build.ManifestJson);
            if (manifest == null)
                return StatusCode(500, new { Error = "MANIFEST_DESERIALIZE_ERROR" });

            return Ok(BuildManifestService.NormalizeClientPolicies(manifest));
        }
    }
}
