package api

import (
	"context"
	"encoding/json"
	"io"
	"time"
)

// IssueCodeRequest asks UnderMineApi to issue a one-time code for a deep-link challenge.
type IssueCodeRequest struct {
	LinkToken        string `json:"linkToken"`
	TelegramID       int64  `json:"telegramId"`
	TelegramUsername string `json:"telegramUsername,omitempty"`
}

// IssueCodeResponse is returned after the API validates the deep link and binds the Telegram ID.
type IssueCodeResponse struct {
	Code             string    `json:"code"`
	ExpiresAt        time.Time `json:"expiresAt"`
	ExpiresInSeconds int       `json:"expiresInSeconds"`
	Username         string    `json:"username"`
	RealName         string    `json:"realName"`
	Purpose          string    `json:"purpose"`
}

// UserProfile is the read-only player profile exposed by the internal bot API.
type UserProfile struct {
	UserID               int64          `json:"userId"`
	Username             string         `json:"username"`
	RealName             string         `json:"realName"`
	UUID                 string         `json:"uuid"`
	Role                 string         `json:"role"`
	RegisteredAt         *int64         `json:"registeredAt"`
	LastLoginAt          *int64         `json:"lastLoginAt"`
	IsBanned             bool           `json:"isBanned"`
	BanReason            *string        `json:"banReason"`
	BanExpiresAt         *time.Time     `json:"banExpiresAt"`
	TotalBansCount       int            `json:"totalBansCount"`
	TelegramLinkedAt     *time.Time     `json:"telegramLinkedAt"`
	VerificationRequired bool           `json:"verificationRequired"`
	Statistics           UserStatistics `json:"statistics"`
}

// UserStatistics contains the player's aggregate game statistics.
type UserStatistics struct {
	PlayTime        int64 `json:"playTime"`
	Murders         int64 `json:"murders"`
	Deaths          int64 `json:"deaths"`
	PlayTimeSeconds int64 `json:"playTimeSeconds"`
	DistanceMeters  int64 `json:"distanceMeters"`
	MobKills        int64 `json:"mobKills"`
	PlayerKills     int64 `json:"playerKills"`
	DamageDealt     int64 `json:"damageDealt"`
	DamageTaken     int64 `json:"damageTaken"`
	HasServerStats  bool  `json:"hasServerStats"`
}

// BotConfig is the runtime configuration exposed by the internal bot API.
type BotConfig struct {
	TimeZone string `json:"timeZone"`
}

// CaptchaSettings is the runtime join-request captcha configuration.
type CaptchaSettings struct {
	Enabled          bool    `json:"enabled"`
	ProtectedChatIDs []int64 `json:"protectedChatIds"`
	TimeoutSec       int     `json:"timeoutSec"`
	MaxAttempts      int     `json:"maxAttempts"`
	OptionsCount     int     `json:"optionsCount"`
}

// TelegramKnownChatSyncRequest reports a group/channel membership change for the bot.
type TelegramKnownChatSyncRequest struct {
	ChatID                int64   `json:"chatId"`
	ChatType              string  `json:"chatType"`
	Title                 string  `json:"title"`
	Username              *string `json:"username,omitempty"`
	BotStatus             string  `json:"botStatus"`
	DefaultThreadID       *int    `json:"defaultThreadId,omitempty"`
	IsAnnouncementEnabled *bool   `json:"isAnnouncementEnabled,omitempty"`
	IsSupportGroup        bool    `json:"isSupportGroup"`
}

// TelegramKnownChat is the stored representation of a known bot chat.
type TelegramKnownChat struct {
	ChatID                int64   `json:"chatId"`
	ChatType              string  `json:"chatType"`
	Title                 string  `json:"title"`
	Username              *string `json:"username,omitempty"`
	BotStatus             string  `json:"botStatus"`
	DefaultThreadID       *int    `json:"defaultThreadId,omitempty"`
	IsAnnouncementEnabled bool    `json:"isAnnouncementEnabled"`
	UpdatedAt             int64   `json:"updatedAt"`
}

// errorEnvelope mirrors the unified error contract of UnderMineApi.
type errorEnvelope struct {
	Status    int    `json:"status"`
	Error     string `json:"error"`
	Message   string `json:"message"`
	RequestID string `json:"request_id"`
}

// DownloadsResponse is the public client download catalog returned by the internal API.
type DownloadsResponse struct {
	Enabled           bool               `json:"enabled"`
	DisabledMessage   string             `json:"disabledMessage"`
	AccessGateBlocked bool               `json:"accessGateBlocked"`
	Platforms         []DownloadPlatform `json:"platforms"`
}

// DownloadPlatform groups enabled artifacts for one operating system or the manual build.
type DownloadPlatform struct {
	Platform  string             `json:"platform"`
	Notes     string             `json:"notes"`
	Artifacts []DownloadArtifact `json:"artifacts"`
}

// DownloadArtifact is one downloadable file with its public HTTPS URL.
type DownloadArtifact struct {
	Variant         string  `json:"variant"`
	Title           string  `json:"title"`
	Version         string  `json:"version"`
	DownloadURL     string  `json:"downloadUrl"`
	MirrorURL       *string `json:"mirrorUrl"`
	FileName        *string `json:"fileName"`
	SizeBytes       *int64  `json:"sizeBytes"`
	Sha256          *string `json:"sha256"`
	DescriptionHTML string  `json:"descriptionHtml"`
	ServerName      string  `json:"serverName"`
	BuildName       string  `json:"buildName"`
	GameVersion     string  `json:"gameVersion"`
	LoaderType      string  `json:"loaderType"`
	LoaderVersion   string  `json:"loaderVersion"`
}

// TelegramOpenCampaignsResponse is the bot-facing list of open application campaigns.
type TelegramOpenCampaignsResponse struct {
	Campaigns []TelegramOpenCampaign `json:"campaigns"`
}

// ApplicationAvailability is the global bot-menu snapshot of active campaign kinds.
type ApplicationAvailability struct {
	HasRecruitment   bool       `json:"hasRecruitment"`
	HasSurvey        bool       `json:"hasSurvey"`
	HasAny           bool       `json:"hasAny"`
	RecruitmentCount int        `json:"recruitmentCount"`
	SurveyCount      int        `json:"surveyCount"`
	CheckedAt        *time.Time `json:"checkedAt"`
}

// TelegramCurrentApplication describes the player's latest application in a campaign.
type TelegramCurrentApplication struct {
	ID              int64      `json:"id"`
	Status          string     `json:"status"`
	DecisionComment *string    `json:"decisionComment"`
	ReviewedAt      *time.Time `json:"reviewedAt"`
}

// TelegramOpenCampaign is the availability snapshot for one open campaign.
type TelegramOpenCampaign struct {
	ID                      int64                       `json:"id"`
	Slug                    string                      `json:"slug"`
	Title                   string                      `json:"title"`
	Description             *string                     `json:"description"`
	Kind                    string                      `json:"kind"`
	CompletionMessage       *string                     `json:"completionMessage"`
	WelcomeMessage          *string                     `json:"welcomeMessage"`
	RequireLinkedAccount    bool                        `json:"requireLinkedAccount"`
	CanApply                bool                        `json:"canApply"`
	BlockedReason           *string                     `json:"blockedReason"`
	ActiveApplicationID     *int64                      `json:"activeApplicationId"`
	ActiveApplicationStatus *string                     `json:"activeApplicationStatus"`
	CooldownEndsAt          *time.Time                  `json:"cooldownEndsAt"`
	GrantsAccess            bool                        `json:"grantsAccess"`
	CurrentApplication      *TelegramCurrentApplication `json:"currentApplication"`
}

// TelegramApplicationQuestionOption is one selectable answer option.
type TelegramApplicationQuestionOption struct {
	Value string `json:"value"`
	Label string `json:"label"`
}

// TelegramApplicationQuestionConfig contains validation limits and choice options.
type TelegramApplicationQuestionConfig struct {
	MinLength   *int                                `json:"minLength"`
	MaxLength   *int                                `json:"maxLength"`
	Min         *float64                            `json:"min"`
	Max         *float64                            `json:"max"`
	IntegerOnly *bool                               `json:"integerOnly"`
	MinSelected *int                                `json:"minSelected"`
	MaxSelected *int                                `json:"maxSelected"`
	Options     []TelegramApplicationQuestionOption `json:"options"`
	MinLabel    *string                             `json:"minLabel"`
	MaxLabel    *string                             `json:"maxLabel"`
}

// TelegramApplicationQuestion is one question in a campaign.
type TelegramApplicationQuestion struct {
	ID           int64                             `json:"id"`
	CampaignID   int64                             `json:"campaignId"`
	SortOrder    int                               `json:"sortOrder"`
	Title        string                            `json:"title"`
	HelpText     *string                           `json:"helpText"`
	QuestionType string                            `json:"questionType"`
	IsRequired   bool                              `json:"isRequired"`
	IsActive     bool                              `json:"isActive"`
	Config       TelegramApplicationQuestionConfig `json:"config"`
}

// TelegramApplicationCampaignResponse is the full campaign card with active questions.
type TelegramApplicationCampaignResponse struct {
	ID                   int64                         `json:"id"`
	Slug                 string                        `json:"slug"`
	Title                string                        `json:"title"`
	Description          *string                       `json:"description"`
	Kind                 string                        `json:"kind"`
	CompletionMessage    *string                       `json:"completionMessage"`
	WelcomeMessage       *string                       `json:"welcomeMessage"`
	Status               string                        `json:"status"`
	RequireLinkedAccount bool                          `json:"requireLinkedAccount"`
	StartsAt             *time.Time                    `json:"startsAt"`
	EndsAt               *time.Time                    `json:"endsAt"`
	Questions            []TelegramApplicationQuestion `json:"questions"`
	Availability         TelegramOpenCampaign          `json:"availability"`
}

// TelegramApplicationAnswer is one submitted question answer.
type TelegramApplicationAnswer struct {
	QuestionID int64 `json:"questionId"`
	Value      any   `json:"value"`
}

// TelegramApplicationSubmitRequest creates a recruitment application.
type TelegramApplicationSubmitRequest struct {
	TelegramID       int64                       `json:"telegramId"`
	TelegramUsername string                      `json:"telegramUsername,omitempty"`
	CampaignID       int64                       `json:"campaignId"`
	Answers          []TelegramApplicationAnswer `json:"answers"`
}

// TelegramApplicationWithdrawRequest withdraws an active application.
type TelegramApplicationWithdrawRequest struct {
	TelegramID int64 `json:"telegramId"`
}

// TelegramApplicationSubmitResponse confirms submission or withdrawal.
type TelegramApplicationSubmitResponse struct {
	ApplicationID     int64   `json:"applicationId"`
	Status            string  `json:"status"`
	Kind              string  `json:"kind"`
	CompletionMessage *string `json:"completionMessage"`
}

// AdminDownloadsStatus is the compact status shown by the /admin screen.
type AdminDownloadsStatus struct {
	Enabled              bool   `json:"enabled"`
	DisabledMessage      string `json:"disabledMessage"`
	ActivePlatformsCount int    `json:"activePlatformsCount"`
}

// ToggleDownloadsRequest changes the global client download switch.
type ToggleDownloadsRequest struct {
	ActorTelegramID int64  `json:"actorTelegramId"`
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage,omitempty"`
}

// ToggleDownloadsResponse confirms the new global switch state.
type ToggleDownloadsResponse struct {
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage"`
}

// SupportStatus is returned by GET /api/internal/v1/telegram/support/status.
type SupportStatus struct {
	SupportEnabled      bool `json:"supportEnabled"`
	OpenTicketID        *int `json:"openTicketId"`
	CooldownSecondsLeft int  `json:"cooldownSecondsLeft"`
}

// SupportUserProfile is the brief player card embedded into support tickets.
type SupportUserProfile struct {
	Linked       bool       `json:"linked"`
	UserID       *int64     `json:"userId"`
	Username     *string    `json:"username"`
	RealName     *string    `json:"realName"`
	Role         *string    `json:"role"`
	PlayTime     int64      `json:"playTime"`
	IsBanned     bool       `json:"isBanned"`
	BanReason    *string    `json:"banReason"`
	BanExpiresAt *time.Time `json:"banExpiresAt"`
}

// CreateSupportTicketRequest is sent when a player submits a support ticket.
type CreateSupportTicketRequest struct {
	TelegramID       int64  `json:"telegramId"`
	TelegramUsername string `json:"telegramUsername,omitempty"`
	MessageText      string `json:"messageText"`
	HasAttachment    bool   `json:"hasAttachment"`
}

// CreateSupportTicketResponse contains the new ticket id and player profile.
type CreateSupportTicketResponse struct {
	TicketID  int                `json:"ticketId"`
	Status    string             `json:"status"`
	CreatedAt time.Time          `json:"createdAt"`
	User      SupportUserProfile `json:"user"`
}

// SupportGroupMessageRequest stores the admin-group card location for a ticket.
type SupportGroupMessageRequest struct {
	GroupChatID    int64 `json:"groupChatId"`
	GroupMessageID int   `json:"groupMessageId"`
}

// SupportGroupMessageResponse confirms the stored card location.
type SupportGroupMessageResponse struct {
	TicketID       int   `json:"ticketId"`
	GroupChatID    int64 `json:"groupChatId"`
	GroupMessageID int   `json:"groupMessageId"`
}

// AppendSupportUserMessageRequest appends a player follow-up to an active ticket.
type AppendSupportUserMessageRequest struct {
	TelegramID    int64  `json:"telegramId"`
	MessageText   string `json:"messageText"`
	HasAttachment bool   `json:"hasAttachment"`
}

// AppendSupportUserMessageResponse returns the updated ticket and group card ids.
type AppendSupportUserMessageResponse struct {
	TicketID                int                   `json:"ticketId"`
	Status                  string                `json:"status"`
	ConsecutiveUserMessages int                   `json:"consecutiveUserMessages"`
	MessageID               int64                 `json:"messageId"`
	GroupChatID             *int64                `json:"groupChatId"`
	GroupMessageID          *int                  `json:"groupMessageId"`
	UpdatedAt               time.Time             `json:"updatedAt"`
	Ticket                  *SupportTicketDetails `json:"ticket,omitempty"`
}

// SupportTicketMessage is one message in a support ticket thread.
type SupportTicketMessage struct {
	ID            int64     `json:"id"`
	SenderRole    string    `json:"senderRole"`
	SenderName    *string   `json:"senderName"`
	MessageText   string    `json:"messageText"`
	HasAttachment bool      `json:"hasAttachment"`
	Delivered     bool      `json:"delivered"`
	CreatedAt     time.Time `json:"createdAt"`
}

// SupportTicketDetails is the full ticket card returned to admins.
type SupportTicketDetails struct {
	ID                      int                    `json:"id"`
	TelegramID              int64                  `json:"telegramId"`
	TelegramUsername        *string                `json:"telegramUsername"`
	Status                  string                 `json:"status"`
	GroupChatID             *int64                 `json:"groupChatId"`
	GroupMessageID          *int                   `json:"groupMessageId"`
	LastAdminName           *string                `json:"lastAdminName"`
	ConsecutiveUserMessages int                    `json:"consecutiveUserMessages"`
	CreatedAt               time.Time              `json:"createdAt"`
	UpdatedAt               time.Time              `json:"updatedAt"`
	ClosedAt                *time.Time             `json:"closedAt"`
	User                    SupportUserProfile     `json:"user"`
	Messages                []SupportTicketMessage `json:"messages"`
}

// AdminReplySupportTicketRequest stores an admin reply and delivery flag.
type AdminReplySupportTicketRequest struct {
	ActorTelegramID int64  `json:"actorTelegramId"`
	MessageText     string `json:"messageText"`
	HasAttachment   bool   `json:"hasAttachment"`
	Delivered       *bool  `json:"delivered,omitempty"`
}

// AdminReplySupportTicketResponse supplies the player Telegram id for delivery.
type AdminReplySupportTicketResponse struct {
	TicketID       int       `json:"ticketId"`
	MessageID      int64     `json:"messageId"`
	Status         string    `json:"status"`
	Delivered      bool      `json:"delivered"`
	UserTelegramID int64     `json:"userTelegramId"`
	GroupChatID    *int64    `json:"groupChatId"`
	GroupMessageID *int      `json:"groupMessageId"`
	LastAdminName  *string   `json:"lastAdminName"`
	UpdatedAt      time.Time `json:"updatedAt"`
}

// CloseSupportTicketRequest closes a ticket as an acting admin.
type CloseSupportTicketRequest struct {
	ActorTelegramID int64 `json:"actorTelegramId"`
}

// CloseSupportTicketResponse contains ids needed to notify the player and update the card.
type CloseSupportTicketResponse struct {
	TicketID       int       `json:"ticketId"`
	Status         string    `json:"status"`
	ClosedAt       time.Time `json:"closedAt"`
	UserTelegramID int64     `json:"userTelegramId"`
	GroupChatID    *int64    `json:"groupChatId"`
	GroupMessageID *int      `json:"groupMessageId"`
	LastAdminName  *string   `json:"lastAdminName"`
}

// SupportDeliveryUpdateRequest changes the delivered flag of an admin reply.
type SupportDeliveryUpdateRequest struct {
	ActorTelegramID int64 `json:"actorTelegramId"`
	Delivered       bool  `json:"delivered"`
}

// SupportDeliveryUpdateResponse confirms the delivery flag update.
type SupportDeliveryUpdateResponse struct {
	TicketID  int   `json:"ticketId"`
	MessageID int64 `json:"messageId"`
	Delivered bool  `json:"delivered"`
}

// ServersResponse is the public active-server list returned to the bot.
type ServersResponse struct {
	Servers []ServerInfo `json:"servers"`
}

// TelegramCommandAccess is the effective bot command policy for one Telegram account.
type TelegramCommandAccess struct {
	Role             string   `json:"role"`
	DisabledCommands []string `json:"disabledCommands"`
}

// ServerInfo is a public server status item with no internal endpoints or errors.
type ServerInfo struct {
	ServerID      int64  `json:"serverId"`
	ServerName    string `json:"serverName"`
	GameVersion   string `json:"gameVersion"`
	LoaderType    string `json:"loaderType"`
	IsOnline      bool   `json:"isOnline"`
	PlayersOnline *int   `json:"playersOnline"`
	PlayersMax    *int   `json:"playersMax"`
	LatencyMs     *int   `json:"latencyMs"`
	UptimeSeconds *int64 `json:"uptimeSeconds"`
	LastCheckedAt *int64 `json:"lastCheckedAt"`
}

// UnlinkUserResponse confirms successful Telegram unlinking.
type UnlinkUserResponse struct {
	Success              bool   `json:"success"`
	Username             string `json:"username"`
	RealName             string `json:"realName"`
	VerificationRequired bool   `json:"verificationRequired"`
}

// LeaseNotificationsRequest asks the API for a batch of notifications.
type LeaseNotificationsRequest struct {
	Limit        int `json:"limit"`
	LeaseSeconds int `json:"leaseSeconds"`
}

// NotificationItem is one leased outbox row with its raw JSON payload.
type NotificationItem struct {
	ID        int64           `json:"id"`
	ChatID    int64           `json:"chatId"`
	EventType string          `json:"eventType"`
	Payload   json.RawMessage `json:"payload"`
	Attempts  int             `json:"attempts"`
	CreatedAt time.Time       `json:"createdAt"`
}

// LeaseNotificationsResponse contains the leased notification batch.
type LeaseNotificationsResponse struct {
	Items []NotificationItem `json:"items"`
}

// NotificationAckResult reports the delivery outcome for one leased notification.
type NotificationAckResult struct {
	ID                int64  `json:"id"`
	Outcome           string `json:"outcome"`
	RetryAfterSeconds int    `json:"retryAfterSeconds,omitempty"`
	Error             string `json:"error,omitempty"`
}

// AckNotificationsRequest acknowledges a processed batch.
type AckNotificationsRequest struct {
	Results []NotificationAckResult `json:"results"`
}

// AckNotificationsResponse reports how many leased rows were updated.
type AckNotificationsResponse struct {
	Processed int `json:"processed"`
}

// NotificationPrefs is the player's personal notification subscription state.
type NotificationPrefs struct {
	Username        string `json:"username"`
	RealName        string `json:"realName"`
	LoginNewIP      bool   `json:"loginNewIp"`
	PasswordChanged bool   `json:"passwordChanged"`
	BanEvents       bool   `json:"banEvents"`
	IsBotBlocked    bool   `json:"isBotBlocked"`
}

// UpdateNotificationPrefsRequest updates only the supplied subscription flags.
type UpdateNotificationPrefsRequest struct {
	LoginNewIP      *bool `json:"loginNewIp,omitempty"`
	PasswordChanged *bool `json:"passwordChanged,omitempty"`
	BanEvents       *bool `json:"banEvents,omitempty"`
}

// AdminMe is the bot admin menu capability and state snapshot.
type AdminMe struct {
	UserID                 int64    `json:"userId"`
	Username               string   `json:"username"`
	RealName               string   `json:"realName"`
	Role                   string   `json:"role"`
	Permissions            []string `json:"permissions"`
	MaintenanceEnabled     bool     `json:"maintenanceEnabled"`
	ClientDownloadsEnabled bool     `json:"clientDownloadsEnabled"`
	NewReportsCount        *int     `json:"newReportsCount"`
}

// AdminReportFile is attachment metadata without binary data.
type AdminReportFile struct {
	ID          int64  `json:"id"`
	Kind        string `json:"kind"`
	FileName    string `json:"fileName"`
	ContentType string `json:"contentType"`
	Size        int64  `json:"size"`
	Sha256      string `json:"sha256"`
	CreatedAt   int64  `json:"createdAt"`
}

// AdminReportListItem is one crash-report row in the admin list.
type AdminReportListItem struct {
	ID               int64   `json:"id"`
	UserID           *int64  `json:"userId"`
	Username         *string `json:"username"`
	DeviceID         string  `json:"deviceId"`
	Kind             string  `json:"kind"`
	Title            string  `json:"title"`
	LauncherVersion  *string `json:"launcherVersion"`
	MinecraftVersion *string `json:"minecraftVersion"`
	Loader           *string `json:"loader"`
	ServerName       *string `json:"serverName"`
	Status           string  `json:"status"`
	CreatedAt        int64   `json:"createdAt"`
	FileCount        int     `json:"fileCount"`
	TotalBytes       int64   `json:"totalBytes"`
}

// AdminReportPage is the paginated crash-report list.
type AdminReportPage struct {
	Items      []AdminReportListItem `json:"items"`
	TotalCount int                   `json:"totalCount"`
	Page       int                   `json:"page"`
	PageSize   int                   `json:"pageSize"`
	TotalPages int                   `json:"totalPages"`
}

// AdminReportDetails is the full report card without binary attachments.
type AdminReportDetails struct {
	ID               int64             `json:"id"`
	UserID           *int64            `json:"userId"`
	Username         *string           `json:"username"`
	DeviceID         string            `json:"deviceId"`
	Kind             string            `json:"kind"`
	Title            string            `json:"title"`
	Summary          string            `json:"summary"`
	LauncherVersion  *string           `json:"launcherVersion"`
	MinecraftVersion *string           `json:"minecraftVersion"`
	Loader           *string           `json:"loader"`
	ServerName       *string           `json:"serverName"`
	Os               *string           `json:"os"`
	IP               *string           `json:"ip"`
	Status           string            `json:"status"`
	AdminNote        *string           `json:"adminNote"`
	AdminReply       *string           `json:"adminReply"`
	AdminReplyAt     *int64            `json:"adminReplyAt"`
	AdminReplyBy     *string           `json:"adminReplyBy"`
	TelegramLinked   bool              `json:"telegramLinked"`
	ConsentVersion   string            `json:"consentVersion"`
	CreatedAt        int64             `json:"createdAt"`
	ResolvedAt       *int64            `json:"resolvedAt"`
	ResolvedBy       *string           `json:"resolvedBy"`
	FileCount        int               `json:"fileCount"`
	TotalBytes       int64             `json:"totalBytes"`
	Files            []AdminReportFile `json:"files"`
}

// UpdateAdminReportRequest updates a report status and/or admin note.
type UpdateAdminReportRequest struct {
	ActorTelegramID int64   `json:"actorTelegramId"`
	Status          *string `json:"status,omitempty"`
	AdminNote       *string `json:"adminNote,omitempty"`
	AdminReply      *string `json:"adminReply,omitempty"`
}

// AdminUserSearchItem is one user search match.
type AdminUserSearchItem struct {
	UserID   int64  `json:"userId"`
	Username string `json:"username"`
	RealName string `json:"realName"`
	Role     string `json:"role"`
	IsBanned bool   `json:"isBanned"`
}

// AdminUserCard is the moderation card for one player.
type AdminUserCard struct {
	UserID         int64   `json:"userId"`
	Username       string  `json:"username"`
	RealName       string  `json:"realName"`
	UUID           string  `json:"uuid"`
	Role           string  `json:"role"`
	RegisteredAt   int64   `json:"registeredAt"`
	LastLoginAt    *int64  `json:"lastLoginAt"`
	PlayTime       int64   `json:"playTime"`
	Murders        int     `json:"murders"`
	Deaths         int     `json:"deaths"`
	IsBanned       bool    `json:"isBanned"`
	BanReason      *string `json:"banReason"`
	BanExpiresAt   *int64  `json:"banExpiresAt"`
	BannedBy       *string `json:"bannedBy"`
	TotalBansCount int     `json:"totalBansCount"`
	CanBan         bool    `json:"canBan"`
	CanUnban       bool    `json:"canUnban"`
}

// AdminBanResponse confirms a successful ban.
type AdminBanResponse struct {
	Success   bool   `json:"success"`
	BanID     int64  `json:"banId"`
	Username  string `json:"username"`
	ExpiresAt *int64 `json:"expiresAt"`
}

// AdminUnbanResponse confirms a successful unban.
type AdminUnbanResponse struct {
	Success          bool   `json:"success"`
	Username         string `json:"username"`
	RemovedBansCount int    `json:"removedBansCount"`
}

// AdminChatServer is one selectable chat server.
type AdminChatServer struct {
	ServerID   int64  `json:"serverId"`
	ServerName string `json:"serverName"`
}

// AdminChatMessage is one chat message row.
type AdminChatMessage struct {
	ID         int64   `json:"id"`
	ServerID   int64   `json:"serverId"`
	ServerName string  `json:"serverName"`
	PlayerUUID *string `json:"playerUuid"`
	PlayerName string  `json:"playerName"`
	Message    string  `json:"message"`
	Source     string  `json:"source"`
	SentAt     int64   `json:"sentAt"`
	ReceivedAt int64   `json:"receivedAt"`
}

// AdminChatResponse is the paginated admin chat view with server choices.
type AdminChatResponse struct {
	Enabled    bool               `json:"enabled"`
	Items      []AdminChatMessage `json:"items"`
	TotalCount int                `json:"totalCount"`
	Page       int                `json:"page"`
	PageSize   int                `json:"pageSize"`
	TotalPages int                `json:"totalPages"`
	Servers    []AdminChatServer  `json:"servers"`
}

// AdminMaintenanceResponse reports maintenance mode.
type AdminMaintenanceResponse struct {
	Enabled bool `json:"enabled"`
}

// EvidenceUpload is one streamed ban-evidence attachment for multipart upload.
type EvidenceUpload struct {
	FileName    string
	ContentType string
	Size        int64
	Open        func(context.Context) (io.ReadCloser, error)
}
