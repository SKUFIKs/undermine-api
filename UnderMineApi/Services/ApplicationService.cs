using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using UnderMineApi.Data;
using UnderMineApi.Domain.Entities;
using UnderMineApi.DTOs;
using UnderMineApi.Metrics;
using UnderMineApi.Models;
using UnderMineApi.Services.Telegram;

namespace UnderMineApi.Services;

/// <summary>
/// Owns application submission, eligibility, moderation decisions, transactional grants and
/// outbox notifications. Answer text, admin notes and decision comments are never written to
/// application logs or admin audit details.
/// </summary>
public sealed class ApplicationService
{
    private readonly AppDbContext _context;
    private readonly TelegramNotificationService? _notifications;
    private readonly ILogger<ApplicationService> _logger;

    public ApplicationService(
        AppDbContext context,
        ILogger<ApplicationService> logger,
        TelegramNotificationService? notifications = null)
    {
        _context = context;
        _logger = logger;
        _notifications = notifications;
    }

    public async Task<ApplicationListPageDto> ListAsync(
        long? campaignId,
        string? status,
        long? telegramId,
        long? userId,
        string? query,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var effectivePage = Math.Max(1, page);
        var effectivePageSize = Math.Clamp(pageSize > 0 ? pageSize : 20, 1, 100);
        var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedStatus.Length > 0 && !ApplicationStatuses.All.Contains(normalizedStatus))
            throw Invalid("Unknown application status.");

        var applications = await FilterApplicationsQuery(
                campaignId,
                normalizedStatus,
                telegramId,
                userId)
            .Include(a => a.Campaign)
            .Include(a => a.User)
            .ToListAsync(cancellationToken);

        var search = (query ?? string.Empty).Trim();
        if (search.Length > 0)
        {
            long? parsedTelegram = long.TryParse(search, out var parsed) ? parsed : null;
            applications = applications.Where(a =>
                    (parsedTelegram.HasValue && a.TelegramId == parsedTelegram.Value) ||
                    (!string.IsNullOrEmpty(a.TelegramUsername) &&
                     a.TelegramUsername.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.User?.Username) &&
                     a.User!.Username.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.Campaign?.Title) &&
                     a.Campaign!.Title.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        applications = applications
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToList();

        var total = applications.Count;
        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)effectivePageSize);
        var items = applications
            .Skip((effectivePage - 1) * effectivePageSize)
            .Take(effectivePageSize)
            .Select(ToListItem)
            .ToList();

        return new ApplicationListPageDto
        {
            Items = items,
            Total = total,
            Page = effectivePage,
            PageSize = effectivePageSize,
            TotalPages = totalPages
        };
    }

    public async Task<ApplicationDetailDto?> GetDetailsAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        var application = await _context.RecruitmentApplications
            .AsNoTracking()
            .Include(a => a.Campaign)
            .Include(a => a.User)
            .Include(a => a.Answers)
                .ThenInclude(answer => answer.Question)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (application == null)
            return null;

        var item = ToListItem(application);
        return new ApplicationDetailDto
        {
            Id = item.Id,
            CampaignId = item.CampaignId,
            CampaignKind = item.CampaignKind,
            CampaignSlug = item.CampaignSlug,
            CampaignTitle = item.CampaignTitle,
            TelegramId = item.TelegramId,
            TelegramUsername = item.TelegramUsername,
            UserId = item.UserId,
            Username = item.Username,
            Status = item.Status,
            CreatedAt = item.CreatedAt,
            ReviewedAt = item.ReviewedAt,
            ReviewedBy = item.ReviewedBy,
            AdminNote = application.AdminNote,
            DecisionComment = application.DecisionComment,
            CampaignGrantsAccess = application.Campaign?.GrantsAccess ?? false,
            Answers = application.Answers
                .OrderBy(a => a.SortOrder)
                .ThenBy(a => a.Id)
                .Select(a => new ApplicationAnswerDto
                {
                    QuestionId = a.QuestionId,
                    SortOrder = a.SortOrder,
                    QuestionTitle = a.QuestionTitleSnapshot,
                    QuestionType = a.Question?.QuestionType,
                    AnswerText = a.AnswerText,
                    Value = ParseJsonValue(a.AnswerJson)
                })
                .ToList()
        };
    }

    public async Task<ApplicationListItemDto?> ReviewAsync(
        long id,
        ApplicationReviewDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var application = await _context.RecruitmentApplications
            .Include(a => a.Campaign)
            .Include(a => a.User)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (application == null)
            return null;

        if (application.Status is not (ApplicationStatuses.Pending or ApplicationStatuses.InReview))
        {
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "APPLICATION_INVALID_STATUS",
                "Only an open application can be moved to review.");
        }

        if (request?.AdminNote != null)
            application.AdminNote = NormalizeOptionalText(request.AdminNote, 4000, "adminNote");

        var priorStatus = application.Status;
        application.Status = ApplicationStatuses.InReview;
        var actorText = NormalizeActor(actor);
        application.ReviewedBy = actorText;

        _context.AdminAudits.Add(CreateAudit(
            actorText,
            "review_application",
            "application",
            application.Id,
            $"campaignId={application.CampaignId}; fromStatus={priorStatus}; toStatus={ApplicationStatuses.InReview}"));

        await _context.SaveChangesAsync(cancellationToken);
        AppMetrics.AdminAction("review_application");
        return ToListItem(application);
    }

    public async Task<bool> UpdateNoteAsync(
        long id,
        ApplicationNoteUpdateDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var application = await _context.RecruitmentApplications
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (application == null)
            return false;

        var note = request?.AdminNote == null
            ? null
            : NormalizeOptionalText(request.AdminNote, 4000, "adminNote");
        application.AdminNote = note;

        var actorText = NormalizeActor(actor);
        _context.AdminAudits.Add(CreateAudit(
            actorText,
            "update_application_note",
            "application",
            application.Id,
            $"campaignId={application.CampaignId}; status={application.Status}; noteLength={note?.Length ?? 0}"));

        await _context.SaveChangesAsync(cancellationToken);
        AppMetrics.AdminAction("update_application_note");
        return true;
    }

    public async Task<ApplicationDecisionResponseDto?> DecideAsync(
        long id,
        ApplicationDecisionDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var decision = NormalizeDecision(request.Decision);
        var comment = request.Comment == null
            ? null
            : NormalizeOptionalText(request.Comment, 4000, "comment");
        var adminNote = request.AdminNote == null
            ? null
            : NormalizeOptionalText(request.AdminNote, 4000, "adminNote");
        var actorText = NormalizeActor(actor);

        var snapshot = await _context.RecruitmentApplications
            .AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new { a.Id, a.CampaignId })
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot == null)
            return null;

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await AcquireCampaignLockAsync(snapshot.CampaignId, cancellationToken);

        var application = await _context.RecruitmentApplications
            .Include(a => a.Campaign)
            .FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (application == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        if (application.Campaign == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "CAMPAIGN_NOT_FOUND",
                "The application campaign no longer exists.");
        }

        if (application.Status is not (ApplicationStatuses.Pending or ApplicationStatuses.InReview))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "APPLICATION_INVALID_STATUS",
                "The application has already been processed.");
        }

        var campaign = application.Campaign;
        if (decision == ApplicationStatuses.Approved && campaign.MaxApproved.HasValue)
        {
            var approvedCount = await _context.RecruitmentApplications
                .AsNoTracking()
                .CountAsync(
                    a => a.CampaignId == campaign.Id && a.Status == ApplicationStatuses.Approved,
                    cancellationToken);
            if (approvedCount >= campaign.MaxApproved.Value)
            {
                await transaction.RollbackAsync(cancellationToken);
                throw new ApplicationOperationException(
                    StatusCodes.Status409Conflict,
                    "APPLICATION_LIMIT_REACHED",
                    "The campaign has reached its approved application limit.");
            }
        }

        var now = DateTimeOffset.UtcNow;
        application.Status = decision;
        application.ReviewedAt = now;
        application.ReviewedBy = actorText;
        if (comment != null)
            application.DecisionComment = comment;
        if (adminNote != null)
            application.AdminNote = adminNote;

        AccessGrant? createdGrant = null;
        if (campaign.GrantsAccess)
        {
            if (decision == ApplicationStatuses.Approved)
            {
                var linked = await FindLinkedAccountAsync(application.UserId, application.TelegramId, cancellationToken);
                if (linked != null)
                    application.UserId = linked.Id;

                var permissions = UserPermissions.ParseStored(
                    campaign.PermissionsJson,
                    campaign.GrantsAccess);
                var grant = new AccessGrant
                {
                    TelegramId = application.TelegramId > 0 ? application.TelegramId : null,
                    UserId = application.UserId,
                    SourceType = AccessGrantSourceTypes.Campaign,
                    PermissionsJson = UserPermissions.Serialize(permissions),
                    CampaignId = campaign.Id,
                    ApplicationId = application.Id,
                    GrantedBy = actorText,
                    Reason = "Campaign application approved",
                    CreatedAt = now
                };
                _context.AccessGrants.Add(grant);
                createdGrant = grant;
            }
            else
            {
                var grants = await _context.AccessGrants
                    .Where(g => g.ApplicationId == application.Id && g.RevokedAt == null)
                    .ToListAsync(cancellationToken);
                foreach (var grant in grants)
                    grant.RevokedAt = now;
            }
        }

        var action = decision == ApplicationStatuses.Approved
            ? "approve_application"
            : "reject_application";
        _context.AdminAudits.Add(CreateAudit(
            actorText,
            action,
            "application",
            application.Id,
            $"campaignId={campaign.Id}; status={decision}; grantsAccess={(campaign.GrantsAccess ? "true" : "false")}"));

        await _context.SaveChangesAsync(cancellationToken);
        var grantId = createdGrant?.Id;

        var notificationQueued = false;
        if (_notifications != null)
        {
            var result = decision == ApplicationStatuses.Approved
                ? await _notifications.NotifyApplicationApprovedAsync(application, campaign, cancellationToken)
                : await _notifications.NotifyApplicationRejectedAsync(application, campaign, cancellationToken);
            notificationQueued = result.Queued;
        }

        await transaction.CommitAsync(cancellationToken);
        AppMetrics.AdminAction(action);

        _logger.LogInformation(
            "Admin {Actor} set application {ApplicationId} to {Decision} (campaign {CampaignId}, grant {GrantId}).",
            actorText,
            application.Id,
            decision,
            campaign.Id,
            grantId);

        return new ApplicationDecisionResponseDto
        {
            Id = application.Id,
            Status = application.Status,
            GrantId = grantId,
            NotificationQueued = notificationQueued
        };
    }

    public async Task<byte[]> ExportCsvAsync(
        long? campaignId,
        string? status,
        long? telegramId,
        long? userId,
        string? query,
        CancellationToken cancellationToken = default)
    {
        var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedStatus.Length > 0 && !ApplicationStatuses.All.Contains(normalizedStatus))
            throw Invalid("Unknown application status.");

        var applications = await FilterApplicationsQuery(
                campaignId,
                normalizedStatus,
                telegramId,
                userId)
            .Include(a => a.Campaign)
            .Include(a => a.User)
            .Include(a => a.Answers)
                .ThenInclude(answer => answer.Question)
            .ToListAsync(cancellationToken);

        var search = (query ?? string.Empty).Trim();
        if (search.Length > 0)
        {
            long? parsedTelegram = long.TryParse(search, out var parsed) ? parsed : null;
            applications = applications.Where(a =>
                    (parsedTelegram.HasValue && a.TelegramId == parsedTelegram.Value) ||
                    (!string.IsNullOrEmpty(a.TelegramUsername) &&
                     a.TelegramUsername.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.User?.Username) &&
                     a.User!.Username.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(a.Campaign?.Title) &&
                     a.Campaign!.Title.Contains(search, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        applications = applications
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToList();

        var csv = new StringBuilder();
        csv.AppendLine("id,campaign_id,campaign_slug,campaign_title,telegram_id,telegram_username,user_id,username,status,created_at,reviewed_at,reviewed_by,decision_comment,admin_note,answers");
        foreach (var app in applications)
        {
            var answers = string.Join(
                " | ",
                app.Answers
                    .OrderBy(a => a.SortOrder)
                    .ThenBy(a => a.Id)
                    .Select(a => $"{a.QuestionTitleSnapshot}: {a.AnswerText}"));

            csv.AppendLine(string.Join(",",
                CsvCell(app.Id.ToString(CultureInfo.InvariantCulture)),
                CsvCell(app.CampaignId.ToString(CultureInfo.InvariantCulture)),
                CsvCell(app.Campaign?.Slug ?? string.Empty),
                CsvCell(app.Campaign?.Title ?? string.Empty),
                CsvCell(app.TelegramId.ToString(CultureInfo.InvariantCulture)),
                CsvCell(app.TelegramUsername ?? string.Empty),
                CsvCell(app.UserId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
                CsvCell(app.User?.Username ?? string.Empty),
                CsvCell(app.Status),
                CsvCell(app.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
                CsvCell(app.ReviewedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty),
                CsvCell(app.ReviewedBy ?? string.Empty),
                CsvCell(app.DecisionComment ?? string.Empty),
                CsvCell(app.AdminNote ?? string.Empty),
                CsvCell(answers)));
        }

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(csv.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public async Task<ApplicationCampaignSummaryDto> GetCampaignSummaryAsync(
        long campaignId,
        int textLimit = 50,
        CancellationToken cancellationToken = default)
    {
        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "CAMPAIGN_NOT_FOUND",
                "Application campaign not found.");

        var applications = await _context.RecruitmentApplications
            .AsNoTracking()
            .Include(a => a.User)
            .Include(a => a.Answers)
            .Where(a => a.CampaignId == campaignId)
            .ToListAsync(cancellationToken);
        // SQLite cannot ORDER BY DateTimeOffset, so ordering is done in memory.
        applications = applications
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToList();

        var summary = new ApplicationCampaignSummaryDto
        {
            CampaignId = campaign.Id,
            Kind = campaign.Kind,
            Title = campaign.Title,
            TotalResponses = applications.Count,
            PendingCount = applications.Count(a => a.Status == ApplicationStatuses.Pending),
            InReviewCount = applications.Count(a => a.Status == ApplicationStatuses.InReview),
            ApprovedCount = applications.Count(a => a.Status == ApplicationStatuses.Approved),
            RejectedCount = applications.Count(a => a.Status == ApplicationStatuses.Rejected),
            CompletedCount = applications.Count(a => a.Status == ApplicationStatuses.Completed),
            WithdrawnCount = applications.Count(a => a.Status == ApplicationStatuses.Withdrawn),
            LastResponseAt = applications.Count == 0
                ? null
                : applications.Max(a => a.CreatedAt)
        };

        // Withdrawn recruitment applications stay in top-level counts but must not distort
        // answer distributions, averages, medians or the text response feed.
        var analyticsApplications = applications
            .Where(a => a.Status != ApplicationStatuses.Withdrawn)
            .ToList();
        var answerLookup = analyticsApplications
            .SelectMany(app => app.Answers
                .Where(answer => answer.QuestionId.HasValue)
                .Select(answer => (Application: app, Answer: answer)))
            .GroupBy(item => item.Answer.QuestionId!.Value)
            .ToDictionary(group => group.Key, group => group.ToList());
        var effectiveTextLimit = Math.Clamp(textLimit > 0 ? textLimit : 50, 1, 100);

        foreach (var question in campaign.Questions
                     .OrderBy(q => q.SortOrder)
                     .ThenBy(q => q.Id))
        {
            var entries = answerLookup.TryGetValue(question.Id, out var questionEntries)
                ? questionEntries
                : new List<(RecruitmentApplication Application, ApplicationAnswer Answer)>();
            var parsed = entries
                .Select(item => new ParsedSummaryAnswer(
                    item.Application,
                    item.Answer.AnswerText,
                    ParseJsonValue(item.Answer.AnswerJson)))
                .Where(item => item.Value.HasValue &&
                               item.Value.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                .ToList();

            var itemSummary = new ApplicationQuestionSummaryDto
            {
                QuestionId = question.Id,
                SortOrder = question.SortOrder,
                Title = question.Title,
                QuestionType = question.QuestionType,
                IsActive = question.IsActive,
                AnsweredCount = parsed.Count
            };
            var config = ApplicationAnswerValidator.ParseConfig(question.ConfigJson);

            switch (question.QuestionType)
            {
                case ApplicationQuestionTypes.Text:
                {
                    var responses = parsed
                        .Select(item => new ApplicationTextResponseDto
                        {
                            ApplicationId = item.Application.Id,
                            TelegramId = item.Application.TelegramId,
                            TelegramUsername = item.Application.TelegramUsername,
                            UserId = item.Application.UserId,
                            Username = item.Application.User?.Username,
                            Value = item.Value!.Value.ValueKind == JsonValueKind.String
                                ? item.Value.Value.GetString() ?? item.AnswerText
                                : item.AnswerText,
                            SubmittedAt = item.Application.CreatedAt
                        })
                        .OrderByDescending(item => item.SubmittedAt)
                        .ThenByDescending(item => item.ApplicationId)
                        .ToList();
                    itemSummary.Text = new ApplicationTextSummaryDto
                    {
                        Count = responses.Count,
                        Responses = responses.Take(effectiveTextLimit).ToList()
                    };
                    break;
                }

                case ApplicationQuestionTypes.Number:
                {
                    var numbers = new List<decimal>();
                    foreach (var item in parsed)
                    {
                        if (item.Value!.Value.ValueKind == JsonValueKind.Number &&
                            item.Value.Value.TryGetDecimal(out var number))
                        {
                            numbers.Add(number);
                        }
                    }
                    itemSummary.Number = BuildNumberSummary(numbers);
                    break;
                }

                case ApplicationQuestionTypes.SingleChoice:
                {
                    var counts = SeedOptionCounts(config);
                    foreach (var item in parsed)
                    {
                        if (item.Value!.Value.ValueKind == JsonValueKind.String)
                        {
                            var key = item.Value.Value.GetString() ?? string.Empty;
                            counts[key] = counts.GetValueOrDefault(key) + 1;
                        }
                    }
                    itemSummary.Distribution = BuildDistribution(counts, config, parsed.Count);
                    break;
                }

                case ApplicationQuestionTypes.MultiChoice:
                {
                    var counts = SeedOptionCounts(config);
                    foreach (var item in parsed)
                    {
                        if (item.Value!.Value.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var selected in item.Value.Value.EnumerateArray())
                        {
                            if (selected.ValueKind != JsonValueKind.String)
                                continue;
                            var key = selected.GetString() ?? string.Empty;
                            counts[key] = counts.GetValueOrDefault(key) + 1;
                        }
                    }
                    itemSummary.Distribution = BuildDistribution(counts, config, parsed.Count);
                    break;
                }

                case ApplicationQuestionTypes.Confirm:
                {
                    var counts = new Dictionary<string, int>(StringComparer.Ordinal)
                    {
                        ["true"] = 0,
                        ["false"] = 0
                    };
                    foreach (var item in parsed)
                    {
                        if (item.Value!.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            counts[item.Value.Value.GetBoolean() ? "true" : "false"]++;
                    }
                    itemSummary.Distribution = BuildConfirmDistribution(counts, parsed.Count);
                    break;
                }

                case ApplicationQuestionTypes.Rating:
                {
                    var max = (int)(config.Max ?? 5);
                    var counts = Enumerable.Range(1, max)
                        .ToDictionary(value => value.ToString(CultureInfo.InvariantCulture), value => 0);
                    var ratings = new List<int>();
                    foreach (var item in parsed)
                    {
                        if (item.Value!.Value.ValueKind == JsonValueKind.Number &&
                            item.Value.Value.TryGetInt32(out var rating) &&
                            rating >= 1 && rating <= max)
                        {
                            ratings.Add(rating);
                            var key = rating.ToString(CultureInfo.InvariantCulture);
                            counts[key] = counts.GetValueOrDefault(key) + 1;
                        }
                    }
                    itemSummary.Distribution = BuildDistribution(counts, config, parsed.Count);
                    if (ratings.Count > 0)
                    {
                        itemSummary.Average = RoundDecimal(
                            ratings.Sum() / (decimal)ratings.Count);
                    }
                    break;
                }
            }

            summary.Questions.Add(itemSummary);
        }

        return summary;
    }

    public async Task<TelegramOpenCampaignsDto> GetOpenCampaignsAsync(
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        EnsurePositiveTelegramId(telegramId);

        var linked = await FindLinkedAccountAsync(null, telegramId, cancellationToken);
        var banned = await IsBannedAsync(linked?.Id, cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var campaigns = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Where(c => c.Status == ApplicationCampaignStatuses.Open)
            .ToListAsync(cancellationToken);
        campaigns = campaigns
            .Where(c => (!c.StartsAt.HasValue || c.StartsAt.Value <= now) &&
                        (!c.EndsAt.HasValue || c.EndsAt.Value > now))
            .OrderByDescending(c => c.UpdatedAt)
            .ThenByDescending(c => c.Id)
            .ToList();

        var response = new TelegramOpenCampaignsDto();
        foreach (var campaign in campaigns)
        {
            var availability = await EvaluateAvailabilityAsync(
                campaign, telegramId, linked, banned, cancellationToken);
            response.Campaigns.Add(ToOpenDto(campaign, availability));
        }

        return response;
    }

    public async Task<TelegramApplicationAvailabilityDto> GetApplicationAvailabilityAsync(
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var campaigns = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Where(c => c.Status == ApplicationCampaignStatuses.Open)
            .Select(c => new { c.Kind, c.StartsAt, c.EndsAt })
            .ToListAsync(cancellationToken);
        var active = campaigns
            .Where(c => (!c.StartsAt.HasValue || c.StartsAt.Value <= now) &&
                        (!c.EndsAt.HasValue || c.EndsAt.Value > now))
            .ToList();
        var surveyCount = active.Count(c =>
            string.Equals(c.Kind, ApplicationCampaignKinds.Survey, StringComparison.Ordinal));
        var recruitmentCount = active.Count - surveyCount;
        return new TelegramApplicationAvailabilityDto
        {
            HasRecruitment = recruitmentCount > 0,
            HasSurvey = surveyCount > 0,
            HasAny = active.Count > 0,
            RecruitmentCount = recruitmentCount,
            SurveyCount = surveyCount,
            CheckedAt = now
        };
    }

    public async Task<TelegramApplicationCampaignDto?> GetCampaignForTelegramAsync(
        long campaignId,
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        EnsurePositiveTelegramId(telegramId);
        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken);
        if (campaign == null ||
            campaign.Status is ApplicationCampaignStatuses.Draft or ApplicationCampaignStatuses.Archived)
        {
            return null;
        }

        var linked = await FindLinkedAccountAsync(null, telegramId, cancellationToken);
        var banned = await IsBannedAsync(linked?.Id, cancellationToken);
        var availability = await EvaluateAvailabilityAsync(
            campaign, telegramId, linked, banned, cancellationToken);

        return new TelegramApplicationCampaignDto
        {
            Id = campaign.Id,
            Slug = campaign.Slug,
            Title = campaign.Title,
            Description = campaign.Description,
            Kind = campaign.Kind,
            CompletionMessage = campaign.CompletionMessage,
            WelcomeMessage = campaign.WelcomeMessage,
            Status = campaign.Status,
            RequireLinkedAccount = campaign.RequireLinkedAccount,
            StartsAt = campaign.StartsAt,
            EndsAt = campaign.EndsAt,
            Questions = campaign.Questions
                .Where(q => q.IsActive)
                .OrderBy(q => q.SortOrder)
                .ThenBy(q => q.Id)
                .Select(ToQuestionDto)
                .ToList(),
            Availability = ToOpenDto(campaign, availability)
        };
    }

    public async Task<TelegramApplicationSubmitResponseDto> SubmitAsync(
        TelegramApplicationSubmitDto request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");
        EnsurePositiveTelegramId(request.TelegramId);
        if (request.CampaignId <= 0)
            throw Invalid("campaignId must be positive.");
        if (request.Answers == null)
            throw Invalid("answers must be an array.");

        var telegramUsername = NormalizeTelegramUsername(request.TelegramUsername);
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await AcquireCampaignLockAsync(request.CampaignId, cancellationToken);

        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == request.CampaignId, cancellationToken)
            ?? throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "CAMPAIGN_NOT_FOUND",
                "Application campaign not found.");

        var linked = await FindLinkedAccountAsync(null, request.TelegramId, cancellationToken);
        var banned = await IsBannedAsync(linked?.Id, cancellationToken);
        if (banned)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ApplicationOperationException(
                StatusCodes.Status403Forbidden,
                "ACCOUNT_BANNED",
                "This account is banned.");
        }

        var availability = await EvaluateAvailabilityAsync(
            campaign, request.TelegramId, linked, banned, cancellationToken);
        if (!availability.CanApply)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw AvailabilityException(availability);
        }

        var activeQuestions = campaign.Questions
            .Where(q => q.IsActive)
            .OrderBy(q => q.SortOrder)
            .ThenBy(q => q.Id)
            .ToList();
        var activeById = activeQuestions.ToDictionary(q => q.Id);
        var provided = new Dictionary<long, JsonElement?>();
        foreach (var answer in request.Answers)
        {
            if (answer == null || answer.QuestionId <= 0)
                throw ValidationError("Every answer must reference a positive questionId.");
            if (!activeById.ContainsKey(answer.QuestionId))
                throw ValidationError($"Question {answer.QuestionId} is not active in this campaign.");
            if (provided.ContainsKey(answer.QuestionId))
                throw ValidationError($"Question {answer.QuestionId} was answered more than once.");
            provided[answer.QuestionId] = answer.Value;
        }

        var answerRows = new List<ApplicationAnswer>();
        foreach (var question in activeQuestions)
        {
            var hasAnswer = provided.TryGetValue(question.Id, out var value);
            if (!hasAnswer)
            {
                if (question.IsRequired)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    throw ValidationError($"Question {question.Id} requires an answer.");
                }
                continue;
            }

            ApplicationAnswerValidator.ValidateAnswer(
                question,
                configOverride: null,
                value,
                out var answerText,
                out var answerJson);

            if (answerJson == "null")
                continue;

            answerRows.Add(new ApplicationAnswer
            {
                QuestionId = question.Id,
                SortOrder = question.SortOrder,
                QuestionTitleSnapshot = question.Title,
                AnswerText = answerText,
                AnswerJson = answerJson
            });
        }

        var now = DateTimeOffset.UtcNow;
        var linkedUsername = linked?.Username;
        var isSurvey = string.Equals(
            campaign.Kind,
            ApplicationCampaignKinds.Survey,
            StringComparison.Ordinal);
        var application = new RecruitmentApplication
        {
            CampaignId = campaign.Id,
            TelegramId = request.TelegramId,
            TelegramUsername = telegramUsername ?? linked?.TelegramUsername,
            UserId = linked?.Id,
            Status = isSurvey ? ApplicationStatuses.Completed : ApplicationStatuses.Pending,
            CreatedAt = now,
            Answers = answerRows
        };

        _context.RecruitmentApplications.Add(application);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _context.Entry(application).State = EntityState.Detached;
            await transaction.RollbackAsync(cancellationToken);
            if (isSurvey)
            {
                throw new ApplicationOperationException(
                    StatusCodes.Status409Conflict,
                    "APPLICATION_ALREADY_COMPLETED",
                    "A response to this survey has already been submitted.");
            }
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "APPLICATION_ALREADY_ACTIVE",
                "An active application for this campaign already exists.");
        }

        var actor = $"telegram:{request.TelegramId.ToString(CultureInfo.InvariantCulture)}";
        var auditAction = isSurvey ? "submit_survey_response" : "submit_application";
        _context.AdminAudits.Add(CreateAudit(
            actor,
            auditAction,
            "application",
            application.Id,
            $"campaignId={campaign.Id}; kind={campaign.Kind}; telegramId={request.TelegramId}; answers={answerRows.Count}"));
        await _context.SaveChangesAsync(cancellationToken);

        if (!isSurvey && _notifications != null)
        {
            await _notifications.NotifyApplicationSubmittedAsync(
                application,
                campaign,
                linkedUsername,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        AppMetrics.AdminAction(auditAction);

        if (isSurvey)
        {
            _logger.LogInformation(
                "Telegram user {TelegramId} completed survey response {ApplicationId} for campaign {CampaignId}.",
                request.TelegramId,
                application.Id,
                campaign.Id);
        }
        else
        {
            _logger.LogInformation(
                "Telegram user {TelegramId} submitted application {ApplicationId} for campaign {CampaignId}.",
                request.TelegramId,
                application.Id,
                campaign.Id);
        }

        return new TelegramApplicationSubmitResponseDto
        {
            ApplicationId = application.Id,
            Status = application.Status,
            Kind = campaign.Kind,
            CompletionMessage = campaign.CompletionMessage
        };
    }

    public async Task<TelegramApplicationSubmitResponseDto?> WithdrawAsync(
        long id,
        long telegramId,
        CancellationToken cancellationToken = default)
    {
        EnsurePositiveTelegramId(telegramId);
        var snapshot = await _context.RecruitmentApplications
            .AsNoTracking()
            .Where(a => a.Id == id && a.TelegramId == telegramId)
            .Select(a => new { a.CampaignId })
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot == null)
            return null;

        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        await AcquireCampaignLockAsync(snapshot.CampaignId, cancellationToken);

        var application = await _context.RecruitmentApplications
            .FirstOrDefaultAsync(
                a => a.Id == id && a.TelegramId == telegramId,
                cancellationToken);
        if (application == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        if (application.Status is not (ApplicationStatuses.Pending or ApplicationStatuses.InReview))
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "APPLICATION_INVALID_STATUS",
                "Only an active application can be withdrawn.");
        }

        application.Status = ApplicationStatuses.Withdrawn;
        application.ReviewedAt = DateTimeOffset.UtcNow;
        application.ReviewedBy = null;
        _context.AdminAudits.Add(CreateAudit(
            $"telegram:{telegramId.ToString(CultureInfo.InvariantCulture)}",
            "withdraw_application",
            "application",
            application.Id,
            $"campaignId={application.CampaignId}; status={application.Status}"));

        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        AppMetrics.AdminAction("withdraw_application");

        return new TelegramApplicationSubmitResponseDto
        {
            ApplicationId = application.Id,
            Status = application.Status
        };
    }

    private IQueryable<RecruitmentApplication> FilterApplicationsQuery(
        long? campaignId,
        string status,
        long? telegramId,
        long? userId)
    {
        var query = _context.RecruitmentApplications.AsNoTracking().AsQueryable();
        if (campaignId is > 0)
            query = query.Where(a => a.CampaignId == campaignId.Value);
        if (status.Length > 0)
            query = query.Where(a => a.Status == status);
        if (telegramId is > 0)
            query = query.Where(a => a.TelegramId == telegramId.Value);
        if (userId is > 0)
            query = query.Where(a => a.UserId == userId.Value);
        return query;
    }

    private async Task<CampaignAvailability> EvaluateAvailabilityAsync(
        ApplicationCampaign campaign,
        long telegramId,
        UserAccount? linked,
        bool banned,
        CancellationToken cancellationToken)
    {
        var applications = await _context.RecruitmentApplications
            .AsNoTracking()
            .Where(a => a.CampaignId == campaign.Id && a.TelegramId == telegramId)
            .Select(a => new { a.Id, a.Status, a.CreatedAt, a.ReviewedAt, a.DecisionComment })
            .ToListAsync(cancellationToken);
        applications = applications
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .ToList();

        var active = applications.FirstOrDefault(a => ApplicationStatuses.Active.Contains(a.Status));
        var approved = applications.Any(a => a.Status == ApplicationStatuses.Approved);
        var completed = applications.FirstOrDefault(a => a.Status == ApplicationStatuses.Completed);
        var latest = applications.FirstOrDefault();
        var isSurvey = string.Equals(
            campaign.Kind,
            ApplicationCampaignKinds.Survey,
            StringComparison.Ordinal);
        var approvedCount = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(
                a => a.CampaignId == campaign.Id && a.Status == ApplicationStatuses.Approved,
                cancellationToken);
        var currentApplication = latest == null
            ? null
            : new TelegramCurrentApplicationDto
            {
                Id = latest.Id,
                Status = latest.Status,
                DecisionComment = latest.DecisionComment,
                ReviewedAt = latest.ReviewedAt
            };
        var now = DateTimeOffset.UtcNow;
        var grantsAccess = !isSurvey && campaign.GrantsAccess;
        var maxApproved = isSurvey ? null : campaign.MaxApproved;

        CampaignAvailability Deny(
            string reason,
            long? activeId = null,
            string? activeStatus = null,
            DateTimeOffset? cooldownEndsAt = null) =>
            new(
                false,
                reason,
                activeId,
                activeStatus,
                cooldownEndsAt,
                grantsAccess,
                maxApproved,
                isSurvey ? 0 : approvedCount,
                currentApplication);

        if (banned)
            return Deny("ACCOUNT_BANNED", active?.Id, active?.Status);

        if (!string.Equals(campaign.Status, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) ||
            campaign.StartsAt.HasValue && campaign.StartsAt.Value > now ||
            campaign.EndsAt.HasValue && campaign.EndsAt.Value <= now)
        {
            return Deny("CAMPAIGN_NOT_OPEN", active?.Id, active?.Status);
        }

        if (isSurvey)
        {
            if (completed != null)
                return Deny("APPLICATION_ALREADY_COMPLETED", completed.Id, completed.Status);

            if (campaign.RequireLinkedAccount && linked == null)
                return Deny("ACCOUNT_NOT_LINKED");

            return new CampaignAvailability(
                true,
                null,
                null,
                null,
                null,
                false,
                null,
                0,
                currentApplication);
        }

        if (approved)
            return Deny("APPLICATION_ALREADY_APPROVED", active?.Id, active?.Status);

        if (active != null)
            return Deny("APPLICATION_ALREADY_ACTIVE", active.Id, active.Status);

        if (campaign.MaxApproved.HasValue && approvedCount >= campaign.MaxApproved.Value)
            return Deny("APPLICATION_LIMIT_REACHED");

        if (campaign.RequireLinkedAccount && linked == null)
            return Deny("ACCOUNT_NOT_LINKED");

        if (latest != null && latest.Status == ApplicationStatuses.Rejected)
        {
            if (!campaign.AllowResubmitAfterReject)
                return Deny("RESUBMIT_NOT_ALLOWED");

            if (campaign.ResubmitCooldownHours > 0)
            {
                var reference = latest.ReviewedAt ?? latest.CreatedAt;
                var cooldownEnds = reference.AddHours(campaign.ResubmitCooldownHours);
                if (now < cooldownEnds)
                    return Deny("RESUBMIT_COOLDOWN", cooldownEndsAt: cooldownEnds);
            }
        }

        return new CampaignAvailability(
            true,
            null,
            null,
            null,
            null,
            grantsAccess,
            maxApproved,
            approvedCount,
            currentApplication);
    }

    private async Task<UserAccount?> FindLinkedAccountAsync(
        long? userId,
        long? telegramId,
        CancellationToken cancellationToken)
    {
        if (userId is > 0)
        {
            var byId = await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId.Value, cancellationToken);
            if (byId != null)
                return byId;
        }

        if (telegramId is > 0)
        {
            return await _context.McAuthAccounts
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.TelegramId == telegramId.Value, cancellationToken);
        }

        return null;
    }

    private async Task<bool> IsBannedAsync(long? userId, CancellationToken cancellationToken)
    {
        if (!userId.HasValue)
            return false;
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return await _context.UserBans
            .AsNoTracking()
            .AnyAsync(
                b => b.UserId == userId.Value &&
                     b.IsActive &&
                     (b.ExpiresAt == null || b.ExpiresAt > nowUnix),
                cancellationToken);
    }

    private async Task AcquireCampaignLockAsync(long campaignId, CancellationToken cancellationToken)
    {
        if (!_context.Database.IsNpgsql())
            return;

        await _context.Database.ExecuteSqlRawAsync(
            "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
            new object[] { $"applications:campaign:{campaignId}" },
            cancellationToken);
    }

    private static TelegramOpenCampaignDto ToOpenDto(
        ApplicationCampaign campaign,
        CampaignAvailability availability) => new()
    {
        Id = campaign.Id,
        Slug = campaign.Slug,
        Title = campaign.Title,
        Description = campaign.Description,
        Kind = campaign.Kind,
        CompletionMessage = campaign.CompletionMessage,
        WelcomeMessage = campaign.WelcomeMessage,
        RequireLinkedAccount = campaign.RequireLinkedAccount,
        CanApply = availability.CanApply,
        BlockedReason = availability.BlockedReason,
        ActiveApplicationId = availability.ActiveApplicationId,
        ActiveApplicationStatus = availability.ActiveApplicationStatus,
        CooldownEndsAt = availability.CooldownEndsAt,
        GrantsAccess = campaign.GrantsAccess,
        MaxApproved = campaign.MaxApproved,
        ApprovedCount = availability.ApprovedCount,
        CurrentApplication = availability.CurrentApplication
    };

    private static ApplicationQuestionDto ToQuestionDto(ApplicationQuestion question) => new()
    {
        Id = question.Id,
        CampaignId = question.CampaignId,
        SortOrder = question.SortOrder,
        Title = question.Title,
        HelpText = question.HelpText,
        QuestionType = question.QuestionType,
        IsRequired = question.IsRequired,
        IsActive = question.IsActive,
        Config = ApplicationAnswerValidator.ParseConfig(question.ConfigJson)
    };

    private static ApplicationListItemDto ToListItem(RecruitmentApplication application) => new()
    {
        Id = application.Id,
        CampaignId = application.CampaignId,
        CampaignKind = application.Campaign?.Kind ?? ApplicationCampaignKinds.Recruitment,
        CampaignSlug = application.Campaign?.Slug ?? string.Empty,
        CampaignTitle = application.Campaign?.Title ?? string.Empty,
        TelegramId = application.TelegramId,
        TelegramUsername = application.TelegramUsername,
        UserId = application.UserId,
        Username = application.User?.Username,
        Status = application.Status,
        CreatedAt = application.CreatedAt,
        ReviewedAt = application.ReviewedAt,
        ReviewedBy = application.ReviewedBy
    };

    private static JsonElement? ParseJsonValue(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, int> SeedOptionCounts(ApplicationQuestionConfigDto config)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var option in config.Options ?? new List<ApplicationQuestionOptionDto>())
            counts.TryAdd(option.Value, 0);
        return counts;
    }

    private static List<ApplicationAnswerDistributionItemDto> BuildDistribution(
        IReadOnlyDictionary<string, int> counts,
        ApplicationQuestionConfigDto config,
        int answeredCount)
    {
        var labels = (config.Options ?? new List<ApplicationQuestionOptionDto>())
            .GroupBy(option => option.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Label, StringComparer.Ordinal);
        return counts.Select(pair => new ApplicationAnswerDistributionItemDto
        {
            Value = pair.Key,
            Label = labels.TryGetValue(pair.Key, out var label) && !string.IsNullOrWhiteSpace(label)
                ? label
                : pair.Key,
            Count = pair.Value,
            Percent = answeredCount > 0
                ? RoundDecimal(pair.Value * 100m / answeredCount)
                : 0m
        }).ToList();
    }

    private static List<ApplicationAnswerDistributionItemDto> BuildConfirmDistribution(
        IReadOnlyDictionary<string, int> counts,
        int answeredCount) =>
        new[]
        {
            new ApplicationAnswerDistributionItemDto
            {
                Value = "true",
                Label = "Да",
                Count = counts.GetValueOrDefault("true"),
                Percent = answeredCount > 0
                    ? RoundDecimal(counts.GetValueOrDefault("true") * 100m / answeredCount)
                    : 0m
            },
            new ApplicationAnswerDistributionItemDto
            {
                Value = "false",
                Label = "Нет",
                Count = counts.GetValueOrDefault("false"),
                Percent = answeredCount > 0
                    ? RoundDecimal(counts.GetValueOrDefault("false") * 100m / answeredCount)
                    : 0m
            }
        }.ToList();

    private static ApplicationNumberSummaryDto BuildNumberSummary(List<decimal> numbers)
    {
        if (numbers.Count == 0)
            return new ApplicationNumberSummaryDto();

        var sorted = numbers.OrderBy(value => value).ToList();
        var middle = sorted.Count / 2;
        var median = sorted.Count % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2m;
        return new ApplicationNumberSummaryDto
        {
            Count = numbers.Count,
            Min = sorted[0],
            Max = sorted[^1],
            Average = RoundDecimal(numbers.Average()),
            Median = RoundDecimal(median)
        };
    }

    private static decimal RoundDecimal(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string? NormalizeTelegramUsername(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var cleaned = raw.Trim().TrimStart('@');
        if (cleaned.Length == 0)
            return null;
        if (cleaned.Length > 64 || cleaned.Any(char.IsControl))
            throw ValidationError("telegramUsername must be at most 64 printable characters.");
        return cleaned;
    }

    private static string NormalizeDecision(string? raw)
    {
        var decision = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return decision switch
        {
            "approved" or "approve" => ApplicationStatuses.Approved,
            "rejected" or "reject" => ApplicationStatuses.Rejected,
            _ => throw Invalid("decision must be approved or rejected.")
        };
    }

    private static void EnsurePositiveTelegramId(long telegramId)
    {
        if (telegramId <= 0)
            throw Invalid("telegramId must be positive.");
    }

    private static ApplicationOperationException AvailabilityException(CampaignAvailability availability)
    {
        var (status, message) = availability.BlockedReason switch
        {
            "ACCOUNT_BANNED" => (StatusCodes.Status403Forbidden, "This account is banned."),
            "APPLICATION_ALREADY_APPROVED" => (StatusCodes.Status409Conflict, "An approved application for this campaign already exists."),
            "APPLICATION_ALREADY_ACTIVE" => (StatusCodes.Status409Conflict, "An active application for this campaign already exists."),
            "APPLICATION_ALREADY_COMPLETED" => (StatusCodes.Status409Conflict, "A response to this survey has already been submitted."),
            "APPLICATION_LIMIT_REACHED" => (StatusCodes.Status409Conflict, "The campaign has reached its approved application limit."),
            "RESUBMIT_NOT_ALLOWED" => (StatusCodes.Status409Conflict, "Re-submission after rejection is not allowed for this campaign."),
            "RESUBMIT_COOLDOWN" => (StatusCodes.Status409Conflict, "The re-submission cooldown has not elapsed yet."),
            "ACCOUNT_NOT_LINKED" => (StatusCodes.Status409Conflict, "A linked game account is required for this campaign."),
            _ => (StatusCodes.Status409Conflict, "Applications for this campaign are not currently accepted.")
        };
        return new ApplicationOperationException(status, availability.BlockedReason ?? "CAMPAIGN_NOT_OPEN", message);
    }

    private static AdminAudit CreateAudit(
        string actor,
        string action,
        string targetType,
        long targetId,
        string details) => new()
    {
        Actor = AdminAuditService.NormalizeField(actor, "system", 100),
        Action = AdminAuditService.NormalizeField(action, "unknown", 100),
        TargetType = targetType,
        TargetId = targetId,
        Details = details,
        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    };

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }

    private static string? NormalizeOptionalText(string? value, int maxLength, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = value.Trim();
        if (cleaned.Length > maxLength)
            throw ValidationError($"{field} must be at most {maxLength} characters.");
        return cleaned;
    }

    private static string CsvCell(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && (text[0] is '=' or '+' or '-' or '@' or '\t' or '\r'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } ||
        (ex.InnerException?.GetType().Name == "SqliteException" &&
         ex.InnerException.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));

    private static ApplicationOperationException Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "INVALID_REQUEST", message);

    private static ApplicationOperationException ValidationError(string message) =>
        new(StatusCodes.Status400BadRequest, "APPLICATION_VALIDATION_FAILED", message);

    private sealed record CampaignAvailability(
        bool CanApply,
        string? BlockedReason,
        long? ActiveApplicationId,
        string? ActiveApplicationStatus,
        DateTimeOffset? CooldownEndsAt,
        bool GrantsAccess,
        int? MaxApproved,
        int ApprovedCount,
        TelegramCurrentApplicationDto? CurrentApplication);

    private sealed record ParsedSummaryAnswer(
        RecruitmentApplication Application,
        string AnswerText,
        JsonElement? Value);
}
