using UnderMineApi.Data;
using UnderMineApi.Models;
using UnderMineApi.Extensions;
using UnderMineApi.Metrics;
using Microsoft.AspNetCore.Http;

namespace UnderMineApi.Services
{
    public class AdminAuditService
    {
        private const int MaxActorLength = 100;
        private const int MaxActionLength = 100;

        private readonly AppDbContext _context;
        private readonly ILogger<AdminAuditService> _logger;
        private readonly IHttpContextAccessor _httpContextAccessor;

        public AdminAuditService(AppDbContext context, ILogger<AdminAuditService> logger, IHttpContextAccessor httpContextAccessor)
        {
            _context = context;
            _logger = logger;
            _httpContextAccessor = httpContextAccessor;
        }

        public async Task LogAsync(string actor, string action, string? targetType = null, long? targetId = null, string? details = null, CancellationToken cancellationToken = default)
        {
            try
            {
                var audit = new AdminAudit
                {
                    Actor = NormalizeField(actor, "system", MaxActorLength),
                    Action = NormalizeField(action, "unknown", MaxActionLength),
                    TargetType = targetType,
                    TargetId = targetId,
                    Details = details,
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                };

                _context.AdminAudits.Add(audit);
                await _context.SaveChangesAsync(cancellationToken);
                AppMetrics.AdminAction(action);
            }
            catch (Exception ex)
            {
                _logger.LogStructuredError(ex, "Failed to write admin audit", _httpContextAccessor.HttpContext);
                throw;
            }
        }

        internal static string NormalizeField(string? value, string fallback, int maxLength)
        {
            var cleaned = new string((value ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleaned.Length == 0)
                cleaned = fallback;

            return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
        }
    }
}
