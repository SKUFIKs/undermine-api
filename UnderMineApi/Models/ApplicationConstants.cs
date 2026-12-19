namespace UnderMineApi.Models;

public static class ApplicationCampaignStatuses
{
    public const string Draft = "draft";
    public const string Open = "open";
    public const string Paused = "paused";
    public const string Closed = "closed";
    public const string Archived = "archived";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Draft, Open, Paused, Closed, Archived
    };
}

public static class ApplicationCampaignKinds
{
    public const string Recruitment = "recruitment";
    public const string Survey = "survey";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Recruitment, Survey
    };
}

public static class ApplicationStatuses
{
    public const string Pending = "pending";
    public const string InReview = "in_review";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
    public const string Completed = "completed";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Pending, InReview, Approved, Rejected, Withdrawn, Completed
    };

    public static readonly string[] Active = { Pending, InReview };
}

public static class ApplicationQuestionTypes
{
    public const string Text = "text";
    public const string Number = "number";
    public const string SingleChoice = "single_choice";
    public const string MultiChoice = "multi_choice";
    public const string Confirm = "confirm";
    public const string Rating = "rating";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Text, Number, SingleChoice, MultiChoice, Confirm, Rating
    };
}

public static class AccessGrantSourceTypes
{
    public const string Campaign = "campaign";
    public const string Manual = "manual";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Campaign, Manual
    };
}

public static class AccessGateDefaults
{
    public const string EnabledSettingKey = "AccessGateEnabled";
    public const string ProtectDownloadsSettingKey = "AccessGateProtectDownloads";
    public const string ProtectCleanArchivesSettingKey = "AccessGateProtectCleanArchives";
    public const string MessageSettingKey = "AccessGateMessage";

    public const int MaxMessageLength = 1000;

    public const string DefaultMessage =
        "Доступ ограничен. Подайте заявку через Telegram-бота командой /apply.";
}

public static class ApplicationAnnouncementDefaults
{
    public const int MaxTextLength = 3500;

    public static string DefaultText(
        string? campaignTitle,
        string? campaignKind = ApplicationCampaignKinds.Recruitment)
    {
        var title = string.IsNullOrWhiteSpace(campaignTitle) ? "UnderMine" : campaignTitle.Trim();
        if (string.Equals(campaignKind, ApplicationCampaignKinds.Survey, StringComparison.Ordinal))
            return $"Открыт опрос «{title}». Пройди опрос и поделись мнением!";
        return $"Открыт набор «{title}». Подавай заявку!";
    }
}
