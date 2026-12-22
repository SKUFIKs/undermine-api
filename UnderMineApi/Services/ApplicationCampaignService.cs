using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using UnderMineApi.Data;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

/// <summary>
/// CRUD for application campaigns and their question schemas. Runtime eligibility is enforced
/// by <see cref="ApplicationService"/>; this service keeps campaign definitions valid.
/// </summary>
public sealed class ApplicationCampaignService
{
    private static readonly Regex SlugPattern = new(
        "^[a-z0-9]+(?:-[a-z0-9]+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly AppDbContext _context;
    private readonly AdminAuditService _audit;
    private readonly ILogger<ApplicationCampaignService> _logger;
    private readonly ApplicationAnnouncementService? _announcements;

    public ApplicationCampaignService(
        AppDbContext context,
        AdminAuditService audit,
        ILogger<ApplicationCampaignService> logger,
        ApplicationAnnouncementService? announcements = null)
    {
        _context = context;
        _audit = audit;
        _logger = logger;
        _announcements = announcements;
    }

    public async Task<List<ApplicationCampaignDto>> ListCampaignsAsync(
        string? status,
        string? query,
        CancellationToken cancellationToken = default)
    {
        var campaignsQuery = _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .AsQueryable();

        var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (normalizedStatus.Length > 0)
        {
            if (!ApplicationCampaignStatuses.All.Contains(normalizedStatus))
                throw Invalid("Unknown campaign status.");
            campaignsQuery = campaignsQuery.Where(c => c.Status == normalizedStatus);
        }

        var campaigns = await campaignsQuery
            .ToListAsync(cancellationToken);

        var search = (query ?? string.Empty).Trim();
        if (search.Length > 0)
        {
            campaigns = campaigns.Where(c =>
                    c.Title.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    c.Slug.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        campaigns = campaigns
            .OrderByDescending(c => c.UpdatedAt)
            .ThenByDescending(c => c.Id)
            .ToList();

        var ids = campaigns.Select(c => c.Id).ToList();
        var appStats = await _context.RecruitmentApplications
            .AsNoTracking()
            .Where(a => ids.Contains(a.CampaignId))
            .GroupBy(a => a.CampaignId)
            .Select(g => new
            {
                CampaignId = g.Key,
                Total = g.Count(),
                Approved = g.Count(a => a.Status == ApplicationStatuses.Approved)
            })
            .ToListAsync(cancellationToken);
        var statsByCampaign = appStats.ToDictionary(x => x.CampaignId);

        return campaigns.Select(c =>
        {
            statsByCampaign.TryGetValue(c.Id, out var stats);
            return ToDto(
                c,
                stats?.Total ?? 0,
                stats?.Approved ?? 0,
                includeQuestions: false);
        }).ToList();
    }

    public async Task<ApplicationCampaignDto?> GetCampaignAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (campaign == null)
            return null;

        var total = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(a => a.CampaignId == id, cancellationToken);
        var approved = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(
                a => a.CampaignId == id && a.Status == ApplicationStatuses.Approved,
                cancellationToken);

        var answerCounts = await GetAnswerCountsAsync(
            campaign.Questions.Select(q => q.Id),
            cancellationToken);
        return ToDto(campaign, total, approved, includeQuestions: true, answerCounts);
    }

    public async Task<ApplicationCampaignDto> CreateCampaignAsync(
        ApplicationCampaignWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var now = DateTimeOffset.UtcNow;
        var normalActor = NormalizeActor(actor);
        var slug = NormalizeSlug(request.Slug);
        await EnsureSlugAvailableAsync(slug, exceptId: null, cancellationToken);

        var status = string.IsNullOrWhiteSpace(request.Status)
            ? ApplicationCampaignStatuses.Draft
            : NormalizeStatus(request.Status);
        if (status == ApplicationCampaignStatuses.Open)
            throw Invalid("An open campaign must contain at least one active question.");

        var campaign = new ApplicationCampaign
        {
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = normalActor
        };
        var kind = NormalizeKind(request.Kind);
        ApplyWrite(campaign, request, slug, status, kind, now);

        _context.ApplicationCampaigns.Add(campaign);
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            normalActor,
            "create_application_campaign",
            campaign.Id,
            $"status={campaign.Status}; grantsAccess={(campaign.GrantsAccess ? "true" : "false")}; requireLinked={(campaign.RequireLinkedAccount ? "true" : "false")}",
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} created application campaign {CampaignId}.",
            normalActor,
            campaign.Id);
        return ToDto(campaign, 0, 0, includeQuestions: true);
    }

    public async Task<ApplicationCampaignDto?> UpdateCampaignAsync(
        long id,
        ApplicationCampaignWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var campaign = await _context.ApplicationCampaigns
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (campaign == null)
            return null;

        EnsureNotArchived(campaign);
        var previousStatus = campaign.Status;

        var slug = NormalizeSlug(request.Slug);
        await EnsureSlugAvailableAsync(slug, id, cancellationToken);
        var status = string.IsNullOrWhiteSpace(request.Status)
            ? campaign.Status
            : NormalizeStatus(request.Status);
        var kind = string.IsNullOrWhiteSpace(request.Kind)
            ? campaign.Kind
            : NormalizeKind(request.Kind);
        if (!string.Equals(kind, campaign.Kind, StringComparison.Ordinal))
        {
            var hasApplications = await _context.RecruitmentApplications
                .AsNoTracking()
                .AnyAsync(a => a.CampaignId == campaign.Id, cancellationToken);
            if (hasApplications)
            {
                throw new ApplicationOperationException(
                    StatusCodes.Status409Conflict,
                    "CAMPAIGN_KIND_IMMUTABLE",
                    "Campaign kind cannot be changed after applications or responses exist.");
            }
        }
        if (status == ApplicationCampaignStatuses.Open &&
            !campaign.Questions.Any(q => q.IsActive))
        {
            throw Invalid("An open campaign must contain at least one active question.");
        }

        var now = DateTimeOffset.UtcNow;
        ApplyWrite(campaign, request, slug, status, kind, now);
        await _context.SaveChangesAsync(cancellationToken);

        var actorText = NormalizeActor(actor);
        await AuditAsync(
            actorText,
            "update_application_campaign",
            campaign.Id,
            $"status={campaign.Status}; grantsAccess={(campaign.GrantsAccess ? "true" : "false")}; requireLinked={(campaign.RequireLinkedAccount ? "true" : "false")}",
            cancellationToken);

        if (!string.Equals(previousStatus, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) &&
            string.Equals(campaign.Status, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) &&
            _announcements != null)
        {
            await _announcements.EnqueueOnOpenAsync(campaign, actorText, cancellationToken);
        }

        var total = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(a => a.CampaignId == id, cancellationToken);
        var approved = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(
                a => a.CampaignId == id && a.Status == ApplicationStatuses.Approved,
                cancellationToken);

        return ToDto(campaign, total, approved, includeQuestions: true);
    }

    public async Task<bool> DeleteCampaignAsync(
        long id,
        string actor,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        if (_context.Database.IsNpgsql())
        {
            await _context.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))",
                new object[] { $"applications:campaign:{id}" },
                cancellationToken);
        }

        var campaign = await _context.ApplicationCampaigns
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (campaign == null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var applicationIds = await _context.RecruitmentApplications
            .AsNoTracking()
            .Where(a => a.CampaignId == id)
            .Select(a => a.Id)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var grants = await _context.AccessGrants
            .Where(g => g.RevokedAt == null &&
                        (g.CampaignId == id ||
                         (g.ApplicationId.HasValue && applicationIds.Contains(g.ApplicationId.Value))))
            .ToListAsync(cancellationToken);
        foreach (var grant in grants)
            grant.RevokedAt = now;
        if (grants.Count > 0)
            await _context.SaveChangesAsync(cancellationToken);

        var deletedApplications = await _context.RecruitmentApplications
            .Where(a => a.CampaignId == id)
            .ExecuteDeleteAsync(cancellationToken);
        await _context.ApplicationCampaigns
            .Where(c => c.Id == id)
            .ExecuteDeleteAsync(cancellationToken);

        await _audit.LogAsync(
            NormalizeActor(actor),
            "delete_application_campaign",
            "application_campaign",
            id,
            $"deleted=true; kind={campaign.Kind}; status={campaign.Status}; applications={deletedApplications}; revokedGrants={grants.Count}",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<ApplicationCampaignDto> CloneCampaignAsync(
        long id,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var source = await _context.ApplicationCampaigns
            .AsNoTracking()
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (source == null)
            throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "CAMPAIGN_NOT_FOUND",
                "Application campaign not found.");

        var now = DateTimeOffset.UtcNow;
        var actorText = NormalizeActor(actor);
        var slug = await BuildAvailableCloneSlugAsync(source.Slug, cancellationToken);
        var clone = new ApplicationCampaign
        {
            Slug = slug,
            Title = Truncate($"{source.Title} (copy)", 200),
            Description = source.Description,
            Status = ApplicationCampaignStatuses.Draft,
            Kind = source.Kind,
            GrantsAccess = source.GrantsAccess,
            PermissionsJson = source.PermissionsJson,
            RequireLinkedAccount = source.RequireLinkedAccount,
            MaxApproved = source.MaxApproved,
            AllowResubmitAfterReject = source.AllowResubmitAfterReject,
            ResubmitCooldownHours = source.ResubmitCooldownHours,
            WelcomeMessage = source.WelcomeMessage,
            ApprovedMessage = source.ApprovedMessage,
            RejectedMessage = source.RejectedMessage,
            CompletionMessage = source.CompletionMessage,
            AnnounceOnOpen = source.AnnounceOnOpen,
            AnnouncementChatIdsJson = source.AnnouncementChatIdsJson,
            AnnouncementText = source.AnnouncementText,
            StartsAt = source.StartsAt,
            EndsAt = source.EndsAt,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = actorText
        };

        foreach (var question in source.Questions.OrderBy(q => q.SortOrder).ThenBy(q => q.Id))
        {
            clone.Questions.Add(new ApplicationQuestion
            {
                SortOrder = question.SortOrder,
                Title = question.Title,
                HelpText = question.HelpText,
                QuestionType = question.QuestionType,
                IsRequired = question.IsRequired,
                IsActive = question.IsActive,
                ConfigJson = question.ConfigJson
            });
        }

        _context.ApplicationCampaigns.Add(clone);
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            actorText,
            "clone_application_campaign",
            clone.Id,
            $"sourceCampaignId={source.Id}; kind={clone.Kind}; questions={clone.Questions.Count}",
            cancellationToken);

        _logger.LogInformation(
            "Admin {Actor} cloned application campaign {SourceId} to {CampaignId}.",
            actorText,
            source.Id,
            clone.Id);
        return ToDto(clone, 0, 0, includeQuestions: true);
    }

    public async Task<ApplicationCampaignDto?> SetStatusAsync(
        long id,
        string? status,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var campaign = await _context.ApplicationCampaigns
            .Include(c => c.Questions)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (campaign == null)
            return null;

        EnsureNotArchived(campaign);
        var previousStatus = campaign.Status;
        var normalized = NormalizeStatus(status);
        if (normalized == ApplicationCampaignStatuses.Open &&
            !campaign.Questions.Any(q => q.IsActive))
        {
            throw Invalid("An open campaign must contain at least one active question.");
        }

        campaign.Status = normalized;
        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        var actorText = NormalizeActor(actor);
        await AuditAsync(
            actorText,
            "set_application_campaign_status",
            campaign.Id,
            $"status={normalized}",
            cancellationToken);

        if (!string.Equals(previousStatus, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) &&
            string.Equals(normalized, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) &&
            _announcements != null)
        {
            await _announcements.EnqueueOnOpenAsync(campaign, actorText, cancellationToken);
        }

        var total = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(a => a.CampaignId == id, cancellationToken);
        var approved = await _context.RecruitmentApplications
            .AsNoTracking()
            .CountAsync(
                a => a.CampaignId == id && a.Status == ApplicationStatuses.Approved,
                cancellationToken);
        return ToDto(campaign, total, approved, includeQuestions: true);
    }

    public async Task<List<ApplicationQuestionDto>> GetQuestionsAsync(
        long campaignId,
        CancellationToken cancellationToken = default)
    {
        var exists = await _context.ApplicationCampaigns
            .AsNoTracking()
            .AnyAsync(c => c.Id == campaignId, cancellationToken);
        if (!exists)
        {
            throw new ApplicationOperationException(
                StatusCodes.Status404NotFound,
                "CAMPAIGN_NOT_FOUND",
                "Application campaign not found.");
        }

        var questions = await _context.ApplicationQuestions
            .AsNoTracking()
            .Where(q => q.CampaignId == campaignId)
            .OrderBy(q => q.SortOrder)
            .ThenBy(q => q.Id)
            .ToListAsync(cancellationToken);

        var answerCounts = await GetAnswerCountsAsync(
            questions.Select(q => q.Id),
            cancellationToken);
        return questions
            .Select(q => ToQuestionDto(q, answerCounts.GetValueOrDefault(q.Id)))
            .ToList();
    }

    public async Task<ApplicationQuestionDto> CreateQuestionAsync(
        long campaignId,
        ApplicationQuestionWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var campaign = await _context.ApplicationCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw CampaignNotFound();
        EnsureNotArchived(campaign);

        var (title, helpText, type) = ValidateQuestionText(request);
        var (config, configJson) = ApplicationAnswerValidator.NormalizeConfig(type, request.Config);
        var sortOrder = request.SortOrder ?? await GetNextSortOrderAsync(campaignId, cancellationToken);
        if (sortOrder < 0)
            throw Invalid("sortOrder cannot be negative.");

        var question = new ApplicationQuestion
        {
            CampaignId = campaignId,
            SortOrder = sortOrder,
            Title = title,
            HelpText = helpText,
            QuestionType = type,
            IsRequired = request.IsRequired,
            IsActive = request.IsActive,
            ConfigJson = configJson
        };

        _context.ApplicationQuestions.Add(question);
        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            NormalizeActor(actor),
            "create_application_question",
            question.Id,
            $"campaignId={campaignId}; type={type}; sortOrder={sortOrder}; required={(question.IsRequired ? "true" : "false")}; active={(question.IsActive ? "true" : "false")}",
            cancellationToken);

        return ToQuestionDto(question, config, answerCount: 0);
    }

    public async Task<ApplicationQuestionDto?> UpdateQuestionAsync(
        long campaignId,
        long questionId,
        ApplicationQuestionWriteDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw Invalid("Request body is required.");

        var campaign = await _context.ApplicationCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw CampaignNotFound();
        EnsureNotArchived(campaign);

        var question = await _context.ApplicationQuestions
            .FirstOrDefaultAsync(q => q.Id == questionId && q.CampaignId == campaignId, cancellationToken);
        if (question == null)
            return null;

        var (title, helpText, type) = ValidateQuestionText(request);
        var (config, configJson) = ApplicationAnswerValidator.NormalizeConfig(type, request.Config);
        var sortOrder = request.SortOrder ?? question.SortOrder;
        if (sortOrder < 0)
            throw Invalid("sortOrder cannot be negative.");

        if (string.Equals(campaign.Status, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) &&
            question.IsActive &&
            !request.IsActive)
        {
            var otherActive = await _context.ApplicationQuestions
                .AsNoTracking()
                .AnyAsync(q => q.CampaignId == campaignId && q.Id != questionId && q.IsActive, cancellationToken);
            if (!otherActive)
                throw Invalid("An open campaign must contain at least one active question.");
        }

        question.SortOrder = sortOrder;
        question.Title = title;
        question.HelpText = helpText;
        question.QuestionType = type;
        question.IsRequired = request.IsRequired;
        question.IsActive = request.IsActive;
        question.ConfigJson = configJson;
        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            NormalizeActor(actor),
            "update_application_question",
            question.Id,
            $"campaignId={campaignId}; type={type}; sortOrder={sortOrder}; required={(question.IsRequired ? "true" : "false")}; active={(question.IsActive ? "true" : "false")}",
            cancellationToken);

        return ToQuestionDto(question, config, answerCount: 0);
    }

    public async Task<ApplicationQuestionDeleteResultDto?> DeleteQuestionAsync(
        long campaignId,
        long questionId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var campaign = await _context.ApplicationCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw CampaignNotFound();
        EnsureNotArchived(campaign);

        var question = await _context.ApplicationQuestions
            .FirstOrDefaultAsync(q => q.Id == questionId && q.CampaignId == campaignId, cancellationToken);
        if (question == null)
            return null;

        if (question.IsActive)
        {
            var otherActive = await _context.ApplicationQuestions
                .AsNoTracking()
                .AnyAsync(q => q.CampaignId == campaignId && q.Id != questionId && q.IsActive, cancellationToken);
            if (string.Equals(campaign.Status, ApplicationCampaignStatuses.Open, StringComparison.Ordinal) && !otherActive)
                throw Invalid("An open campaign must contain at least one active question.");
        }

        var hasAnswers = await _context.ApplicationAnswers
            .AsNoTracking()
            .AnyAsync(a => a.QuestionId == questionId, cancellationToken);

        if (hasAnswers)
        {
            question.IsActive = false;
        }
        else
        {
            _context.ApplicationQuestions.Remove(question);
        }

        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            NormalizeActor(actor),
            hasAnswers ? "deactivate_application_question" : "delete_application_question",
            questionId,
            $"campaignId={campaignId}; hasAnswers={(hasAnswers ? "true" : "false")}",
            cancellationToken);
        return new ApplicationQuestionDeleteResultDto
        {
            Id = questionId,
            Deleted = !hasAnswers,
            Deactivated = hasAnswers,
            HasAnswers = hasAnswers,
            Message = hasAnswers
                ? "Question has existing answers and was hidden instead of deleted."
                : "Question deleted."
        };
    }

    public async Task<ApplicationQuestionDto?> RestoreQuestionAsync(
        long campaignId,
        long questionId,
        string actor,
        CancellationToken cancellationToken = default)
    {
        var campaign = await _context.ApplicationCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw CampaignNotFound();
        EnsureNotArchived(campaign);

        var question = await _context.ApplicationQuestions
            .FirstOrDefaultAsync(q => q.Id == questionId && q.CampaignId == campaignId, cancellationToken);
        if (question == null)
            return null;

        question.IsActive = true;
        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            NormalizeActor(actor),
            "restore_application_question",
            questionId,
            $"campaignId={campaignId}",
            cancellationToken);

        var answerCount = await _context.ApplicationAnswers
            .AsNoTracking()
            .CountAsync(a => a.QuestionId == questionId, cancellationToken);
        return ToQuestionDto(question, answerCount);
    }

    public async Task<List<ApplicationQuestionDto>> ReorderQuestionsAsync(
        long campaignId,
        ApplicationQuestionsReorderDto request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null || request.QuestionIds == null || request.QuestionIds.Count == 0)
            throw Invalid("questionIds are required.");

        var campaign = await _context.ApplicationCampaigns
            .FirstOrDefaultAsync(c => c.Id == campaignId, cancellationToken)
            ?? throw CampaignNotFound();
        EnsureNotArchived(campaign);

        var questions = await _context.ApplicationQuestions
            .Where(q => q.CampaignId == campaignId)
            .ToListAsync(cancellationToken);
        var requestedIds = request.QuestionIds;
        if (requestedIds.Any(id => id <= 0) ||
            requestedIds.Distinct().Count() != requestedIds.Count ||
            requestedIds.Count != questions.Count ||
            !questions.Select(q => q.Id).ToHashSet().SetEquals(requestedIds))
        {
            throw Invalid("questionIds must contain every question in the campaign exactly once.");
        }

        for (var i = 0; i < requestedIds.Count; i++)
        {
            var question = questions.First(q => q.Id == requestedIds[i]);
            question.SortOrder = i;
        }

        campaign.UpdatedAt = DateTimeOffset.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await AuditAsync(
            NormalizeActor(actor),
            "reorder_application_questions",
            campaignId,
            $"count={questions.Count}",
            cancellationToken);

        var answerCounts = await GetAnswerCountsAsync(
            questions.Select(q => q.Id),
            cancellationToken);
        return questions
            .OrderBy(q => q.SortOrder)
            .ThenBy(q => q.Id)
            .Select(q => ToQuestionDto(q, answerCounts.GetValueOrDefault(q.Id)))
            .ToList();
    }

    private void ApplyWrite(
        ApplicationCampaign campaign,
        ApplicationCampaignWriteDto request,
        string slug,
        string status,
        string kind,
        DateTimeOffset now)
    {
        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length is < 1 or > 200)
            throw Invalid("Title is required and must be at most 200 characters.");

        var description = NormalizeOptionalText(request.Description, 10000, "Description");
        var welcome = NormalizeOptionalText(request.WelcomeMessage, 4000, "Welcome message");
        var approvedMessage = NormalizeOptionalText(request.ApprovedMessage, 4000, "Approved message");
        var rejectedMessage = NormalizeOptionalText(request.RejectedMessage, 4000, "Rejected message");
        var completionMessage = NormalizeOptionalText(request.CompletionMessage, 4000, "Completion message");
        var announcementText = ApplicationAnnouncementService.NormalizeAnnouncementText(request.AnnouncementText);
        var announcementChatIdsJson = ApplicationAnnouncementService.SerializeChatIds(request.AnnouncementChatIds);

        if (request.MaxApproved is <= 0)
            throw Invalid("maxApproved must be positive or omitted.");

        var cooldown = request.ResubmitCooldownHours ?? 0;
        if (cooldown is < 0 or > 8760)
            throw Invalid("resubmitCooldownHours must be between 0 and 8760.");

        var startsAt = request.StartsAt?.ToUniversalTime();
        var endsAt = request.EndsAt?.ToUniversalTime();
        if (startsAt.HasValue && endsAt.HasValue && endsAt <= startsAt)
            throw Invalid("endsAt must be after startsAt.");

        campaign.Slug = slug;
        campaign.Title = title;
        campaign.Description = description;
        campaign.Status = status;
        campaign.Kind = kind;
        var isRecruitment = string.Equals(kind, ApplicationCampaignKinds.Recruitment, StringComparison.Ordinal);
        var permissions = isRecruitment
            ? ResolveCampaignPermissions(request)
            : new List<string>();
        campaign.GrantsAccess = permissions.Count > 0;
        campaign.PermissionsJson = UserPermissions.Serialize(permissions);
        campaign.RequireLinkedAccount = request.RequireLinkedAccount;
        campaign.MaxApproved = isRecruitment ? request.MaxApproved : null;
        campaign.AllowResubmitAfterReject = isRecruitment && request.AllowResubmitAfterReject;
        campaign.ResubmitCooldownHours = isRecruitment ? cooldown : 0;
        campaign.WelcomeMessage = welcome;
        campaign.ApprovedMessage = isRecruitment ? approvedMessage : null;
        campaign.RejectedMessage = isRecruitment ? rejectedMessage : null;
        campaign.CompletionMessage = completionMessage;
        campaign.AnnounceOnOpen = request.AnnounceOnOpen;
        campaign.AnnouncementChatIdsJson = announcementChatIdsJson;
        campaign.AnnouncementText = announcementText;
        campaign.StartsAt = startsAt;
        campaign.EndsAt = endsAt;
        campaign.UpdatedAt = now;
    }

    private static (string Title, string? HelpText, string Type) ValidateQuestionText(
        ApplicationQuestionWriteDto request)
    {
        var title = (request.Title ?? string.Empty).Trim();
        if (title.Length is < 1 or > 300)
            throw Invalid("Question title is required and must be at most 300 characters.");

        var help = NormalizeOptionalText(request.HelpText, 2000, "Help text");
        var type = (request.QuestionType ?? string.Empty).Trim().ToLowerInvariant();
        if (!ApplicationQuestionTypes.All.Contains(type))
            throw Invalid("Unknown question type.");
        return (title, help, type);
    }

    private async Task<int> GetNextSortOrderAsync(long campaignId, CancellationToken cancellationToken)
    {
        var max = await _context.ApplicationQuestions
            .AsNoTracking()
            .Where(q => q.CampaignId == campaignId)
            .Select(q => (int?)q.SortOrder)
            .MaxAsync(cancellationToken);
        return max.HasValue ? max.Value + 1 : 0;
    }

    private async Task EnsureSlugAvailableAsync(
        string slug,
        long? exceptId,
        CancellationToken cancellationToken)
    {
        var exists = await _context.ApplicationCampaigns
            .AsNoTracking()
            .AnyAsync(c => c.Slug == slug && (!exceptId.HasValue || c.Id != exceptId.Value), cancellationToken);
        if (exists)
        {
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "CAMPAIGN_SLUG_TAKEN",
                "A campaign with this slug already exists.");
        }
    }

    private async Task<string> BuildAvailableCloneSlugAsync(
        string sourceSlug,
        CancellationToken cancellationToken)
    {
        var baseSlug = Truncate($"{sourceSlug}-copy", 75).TrimEnd('-');
        for (var n = 1; n <= 1000; n++)
        {
            var candidate = n == 1 ? baseSlug : $"{baseSlug}-{n}";
            var exists = await _context.ApplicationCampaigns
                .AsNoTracking()
                .AnyAsync(c => c.Slug == candidate, cancellationToken);
            if (!exists)
                return candidate;
        }

        return $"{baseSlug[..Math.Min(baseSlug.Length, 63)]}-{Guid.NewGuid():N}"[..80];
    }

    private async Task AuditAsync(
        string actor,
        string action,
        long targetId,
        string details,
        CancellationToken cancellationToken)
    {
        await _audit.LogAsync(
            actor,
            action,
            action.Contains("question", StringComparison.Ordinal)
                ? "application_question"
                : "application_campaign",
            targetId,
            details,
            cancellationToken);
    }

    private static string NormalizeSlug(string? raw)
    {
        var slug = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (slug.Length is < 1 or > 80 || !SlugPattern.IsMatch(slug))
            throw Invalid("Slug must use lowercase latin letters, digits and single hyphens.");
        return slug;
    }

    private static string NormalizeStatus(string? raw)
    {
        var status = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (!ApplicationCampaignStatuses.All.Contains(status))
            throw Invalid("Unknown campaign status.");
        return status;
    }

    private static string NormalizeKind(string? raw)
    {
        var kind = string.IsNullOrWhiteSpace(raw)
            ? ApplicationCampaignKinds.Recruitment
            : raw.Trim().ToLowerInvariant();
        if (!ApplicationCampaignKinds.All.Contains(kind))
            throw Invalid("Unknown campaign kind.");
        return kind;
    }

    private static List<string> ResolveCampaignPermissions(ApplicationCampaignWriteDto request)
    {
        try
        {
            if (request.Permissions != null)
                return UserPermissions.Normalize(request.Permissions, nullMeansAll: false);
            return request.GrantsAccess
                ? UserPermissions.All.ToList()
                : new List<string>();
        }
        catch (ArgumentException ex)
        {
            throw Invalid(ex.Message);
        }
    }

    private static void EnsureNotArchived(ApplicationCampaign campaign)
    {
        if (string.Equals(campaign.Status, ApplicationCampaignStatuses.Archived, StringComparison.Ordinal))
        {
            throw new ApplicationOperationException(
                StatusCodes.Status409Conflict,
                "CAMPAIGN_ARCHIVED",
                "An archived campaign cannot be modified.");
        }
    }

    private static string? NormalizeOptionalText(string? value, int maxLength, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var cleaned = value.Trim();
        if (cleaned.Length > maxLength)
            throw Invalid($"{field} must be at most {maxLength} characters.");
        return cleaned;
    }

    private static string NormalizeActor(string? actor)
    {
        var cleaned = LogSanitizer.Clean(actor).Trim();
        return cleaned.Length == 0
            ? "system"
            : cleaned.Length <= 100 ? cleaned : cleaned[..100];
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static ApplicationCampaignDto ToDto(
        ApplicationCampaign campaign,
        int applicationCount,
        int approvedCount,
        bool includeQuestions,
        IReadOnlyDictionary<long, int>? answerCounts = null) => new()
    {
        Id = campaign.Id,
        Slug = campaign.Slug,
        Title = campaign.Title,
        Description = campaign.Description,
        Status = campaign.Status,
        Kind = campaign.Kind,
        GrantsAccess = campaign.GrantsAccess,
        Permissions = UserPermissions.ParseStored(campaign.PermissionsJson, campaign.GrantsAccess),
        RequireLinkedAccount = campaign.RequireLinkedAccount,
        MaxApproved = campaign.MaxApproved,
        AllowResubmitAfterReject = campaign.AllowResubmitAfterReject,
        ResubmitCooldownHours = campaign.ResubmitCooldownHours,
        WelcomeMessage = campaign.WelcomeMessage,
        ApprovedMessage = campaign.ApprovedMessage,
        RejectedMessage = campaign.RejectedMessage,
        CompletionMessage = campaign.CompletionMessage,
        AnnounceOnOpen = campaign.AnnounceOnOpen,
        AnnouncementChatIds = ApplicationAnnouncementService.ParseChatIds(campaign.AnnouncementChatIdsJson),
        AnnouncementText = campaign.AnnouncementText,
        AnnouncedAt = campaign.AnnouncedAt,
        StartsAt = campaign.StartsAt,
        EndsAt = campaign.EndsAt,
        CreatedAt = campaign.CreatedAt,
        UpdatedAt = campaign.UpdatedAt,
        CreatedBy = campaign.CreatedBy,
        QuestionCount = campaign.Questions?.Count ?? 0,
        ApplicationCount = applicationCount,
        ApprovedCount = approvedCount,
        Questions = includeQuestions
            ? (campaign.Questions ?? new())
                .OrderBy(q => q.SortOrder)
                .ThenBy(q => q.Id)
                .Select(q => ToQuestionDto(
                    q,
                    answerCounts != null && answerCounts.TryGetValue(q.Id, out var count) ? count : 0))
                .ToList()
            : null
    };

    private async Task<Dictionary<long, int>> GetAnswerCountsAsync(
        IEnumerable<long> questionIds,
        CancellationToken cancellationToken)
    {
        var ids = questionIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<long, int>();

        return await _context.ApplicationAnswers
            .AsNoTracking()
            .Where(a => a.QuestionId.HasValue && ids.Contains(a.QuestionId.Value))
            .GroupBy(a => a.QuestionId!.Value)
            .Select(g => new { QuestionId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(item => item.QuestionId, item => item.Count, cancellationToken);
    }

    private static ApplicationQuestionDto ToQuestionDto(
        ApplicationQuestion question,
        int answerCount) =>
        ToQuestionDto(
            question,
            ApplicationAnswerValidator.ParseConfig(question.ConfigJson),
            answerCount);

    private static ApplicationQuestionDto ToQuestionDto(
        ApplicationQuestion question,
        ApplicationQuestionConfigDto config,
        int answerCount = 0) => new()
    {
        Id = question.Id,
        CampaignId = question.CampaignId,
        SortOrder = question.SortOrder,
        Title = question.Title,
        HelpText = question.HelpText,
        QuestionType = question.QuestionType,
        IsRequired = question.IsRequired,
        IsActive = question.IsActive,
        AnswerCount = answerCount,
        Config = config
    };

    private static ApplicationOperationException Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "APPLICATION_VALIDATION_FAILED", message);

    private static ApplicationOperationException CampaignNotFound() =>
        new(StatusCodes.Status404NotFound, "CAMPAIGN_NOT_FOUND", "Application campaign not found.");
}
