using System.Text.Json;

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

public static class AccessGrantScopes
{
    public const string All = "all";
    public const string Portal = "portal";
    public const string Game = "game";
    public const string ClientDownloads = "client_downloads";
    public const string CleanArchives = "clean_archives";

    public static readonly IReadOnlyList<string> AllSurfaces = new[]
    {
        Portal, Game, ClientDownloads, CleanArchives
    };

    private static readonly IReadOnlySet<string> Known =
        AllSurfaces.ToHashSet(StringComparer.Ordinal);

    public static List<string> Normalize(IEnumerable<string>? requested, bool nullMeansAll)
    {
        if (requested == null)
            return nullMeansAll ? AllSurfaces.ToList() : new List<string>();

        var values = requested
            .Select(value => (value ?? string.Empty).Trim().ToLowerInvariant())
            .Where(value => value.Length > 0)
            .ToList();
        if (values.Contains(All, StringComparer.Ordinal))
            return AllSurfaces.ToList();

        var unknown = values.FirstOrDefault(value => !Known.Contains(value));
        if (unknown != null)
            throw new ArgumentException($"Unknown access scope: {unknown}.");

        var selected = AllSurfaces.Where(values.Contains).ToList();
        return selected;
    }

    public static string? Serialize(IEnumerable<string>? requested, bool nullMeansAll = false)
    {
        var normalized = Normalize(requested, nullMeansAll);
        if (normalized.Count == 0)
            return null;
        if (normalized.Count == AllSurfaces.Count)
            return JsonSerializer.Serialize(new[] { All });
        return JsonSerializer.Serialize(normalized);
    }

    public static List<string> ParseCampaign(string? json, bool grantsAccess)
    {
        if (string.IsNullOrWhiteSpace(json))
            return grantsAccess ? AllSurfaces.ToList() : new List<string>();
        return Parse(json, nullMeansAll: grantsAccess);
    }

    public static List<string> ParseGrant(string? json) =>
        Parse(json, nullMeansAll: true);

    public static bool GrantAllows(string? scopesJson, string? requiredScope)
    {
        if (string.IsNullOrWhiteSpace(requiredScope))
            return true;
        var scopes = ParseGrant(scopesJson);
        return scopes.Contains(All, StringComparer.Ordinal) ||
               scopes.Contains(requiredScope, StringComparer.Ordinal);
    }

    private static List<string> Parse(string? json, bool nullMeansAll)
    {
        if (string.IsNullOrWhiteSpace(json))
            return nullMeansAll ? AllSurfaces.ToList() : new List<string>();
        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(json);
            var normalized = Normalize(parsed, nullMeansAll: false);
            if (normalized.Count == 0 && nullMeansAll)
                return AllSurfaces.ToList();
            return normalized;
        }
        catch (JsonException)
        {
            return nullMeansAll ? AllSurfaces.ToList() : new List<string>();
        }
        catch (ArgumentException)
        {
            return nullMeansAll ? AllSurfaces.ToList() : new List<string>();
        }
    }
}

public static class UserPermissions
{
    public const string AuthRegister = "auth.register";
    public const string AuthLogin = "auth.login";
    public const string ServersList = "servers.list";
    public const string GameAuth = "game.auth";
    public const string DownloadLauncher = "downloads.launcher";
    public const string DownloadBuilds = "downloads.builds";
    public const string BotApply = "bot.apply";
    public const string BotSurvey = "bot.survey";
    public const string BotDownload = "bot.download";
    public const string BotServers = "bot.servers";
    public const string BotProfile = "bot.profile";
    public const string BotSettings = "bot.settings";
    public const string BotSupport = "bot.support";
    public const string BotUnlink = "bot.unlink";
    public const string BotHelp = "bot.help";

    public static readonly IReadOnlyList<string> All = new[]
    {
        AuthRegister,
        AuthLogin,
        ServersList,
        GameAuth,
        DownloadLauncher,
        DownloadBuilds,
        BotApply,
        BotSurvey,
        BotDownload,
        BotServers,
        BotProfile,
        BotSettings,
        BotSupport,
        BotUnlink,
        BotHelp
    };

    // Bot commands remain usable only when every listed permission is present.
    public static readonly IReadOnlyDictionary<string, string[]> BotCommandRequirements =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["download"] = new[] { BotDownload, DownloadLauncher },
            ["apply"] = new[] { BotApply },
            ["survey"] = new[] { BotSurvey },
            ["servers"] = new[] { BotServers, ServersList },
            ["profile"] = new[] { BotProfile },
            ["settings"] = new[] { BotSettings },
            ["support"] = new[] { BotSupport },
            ["unlink"] = new[] { BotUnlink },
            ["help"] = new[] { BotHelp }
        };

    private static readonly IReadOnlySet<string> Known =
        All.ToHashSet(StringComparer.Ordinal);

    public static List<string> Normalize(IEnumerable<string>? requested, bool nullMeansAll)
    {
        if (requested == null)
            return nullMeansAll ? All.ToList() : new List<string>();
        var values = requested
            .Select(value => (value ?? string.Empty).Trim().ToLowerInvariant())
            .Where(value => value.Length > 0)
            .ToList();
        if (values.Contains("all", StringComparer.Ordinal))
            return All.ToList();
        var unknown = values.FirstOrDefault(value => !Known.Contains(value));
        if (unknown != null)
            throw new ArgumentException($"Unknown user permission: {unknown}.");
        return All.Where(values.Contains).ToList();
    }

    public static string? Serialize(IEnumerable<string>? requested, bool nullMeansAll = false)
    {
        var normalized = Normalize(requested, nullMeansAll);
        if (normalized.Count == 0)
            return null;
        if (normalized.Count == All.Count)
            return JsonSerializer.Serialize(new[] { "all" });
        return JsonSerializer.Serialize(normalized);
    }

    public static List<string> ParseStored(string? json, bool nullMeansAll)
    {
        if (string.IsNullOrWhiteSpace(json))
            return nullMeansAll ? All.ToList() : new List<string>();
        try
        {
            var raw = JsonSerializer.Deserialize<List<string>>(json);
            if (raw == null)
                return nullMeansAll ? All.ToList() : new List<string>();
            return FromStored(raw, nullMeansAll: false);
        }
        catch (JsonException)
        {
            return nullMeansAll ? All.ToList() : new List<string>();
        }
    }

    public static List<string> FromStored(IEnumerable<string>? raw, bool nullMeansAll)
    {
        if (raw == null)
            return nullMeansAll ? All.ToList() : new List<string>();
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            var value = (item ?? string.Empty).Trim().ToLowerInvariant();
            switch (value)
            {
                case "":
                    continue;
                case "all":
                    return All.ToList();
                case AccessGrantScopes.Portal:
                    result.Add(AuthLogin);
                    break;
                case AccessGrantScopes.Game:
                    result.Add(GameAuth);
                    result.Add(ServersList);
                    break;
                case AccessGrantScopes.ClientDownloads:
                    result.Add(DownloadLauncher);
                    result.Add(BotDownload);
                    break;
                case AccessGrantScopes.CleanArchives:
                    result.Add(DownloadBuilds);
                    break;
                default:
                    if (Known.Contains(value))
                        result.Add(value);
                    break;
            }
        }
        if (result.Count == 0 && nullMeansAll)
            return All.ToList();
        return All.Where(result.Contains).ToList();
    }
}

public static class AccessGateDefaults
{
    public const string EnabledSettingKey = "AccessGateEnabled";
    public const string ProtectDownloadsSettingKey = "AccessGateProtectDownloads";
    public const string ProtectCleanArchivesSettingKey = "AccessGateProtectCleanArchives";
    public const string MessageSettingKey = "AccessGateMessage";
    public const string DefaultPermissionsSettingKey = "DefaultUserPermissions";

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
