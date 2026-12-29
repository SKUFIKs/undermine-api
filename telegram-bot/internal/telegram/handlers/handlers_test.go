package handlers

import (
	"context"
	"errors"
	"io"
	"log/slog"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

type fakeAPI struct {
	issueResponse *api.IssueCodeResponse
	issueErr      error
	profile       *api.UserProfile
	profileErr    error

	downloads       *api.DownloadsResponse
	downloadsErr    error
	lastDownloadsID int64
	adminStatus     *api.AdminDownloadsStatus
	adminStatusErr  error
	toggleResponse  *api.ToggleDownloadsResponse
	toggleErr       error
	refreshStatus   *api.AdminDownloadsStatus

	issueCalls     int
	profileCalls   int
	downloadCalls  int
	adminCalls     int
	toggleCalls    int
	lastIssue      api.IssueCodeRequest
	lastTelegramID int64
	lastToggle     api.ToggleDownloadsRequest
	lastAdminActor int64

	supportStatus        *api.SupportStatus
	supportStatusErr     error
	createSupport        *api.CreateSupportTicketResponse
	createSupportErr     error
	groupMessageResponse *api.SupportGroupMessageResponse
	groupMessageErr      error
	appendSupport        *api.AppendSupportUserMessageResponse
	appendSupportErr     error
	supportTicket        *api.SupportTicketDetails
	supportTicketErr     error
	adminReply           *api.AdminReplySupportTicketResponse
	adminReplyErr        error
	closeSupport         *api.CloseSupportTicketResponse
	closeSupportErr      error
	markDeliveryErr      error
	supportCalls         int
	lastSupportRequest   any
	replyCalls           int
	closeCalls           int
	getTicketCalls       int
	deliveryCalls        int
	lastReplyRequest     api.AdminReplySupportTicketRequest
	lastDelivery         bool
	serversResponse      *api.ServersResponse
	serversErr           error
	serversCalls         int
	commandAccess        *api.TelegramCommandAccess
	commandAccessErr     error
	commandAccessCalls   int
	lastCommandAccessID  int64
	unlinkResponse       *api.UnlinkUserResponse
	unlinkErr            error
	unlinkCalls          int
	unlinkTelegramID     int64
	prefs                *api.NotificationPrefs
	prefsErr             error
	updatedPrefs         *api.NotificationPrefs
	updatePrefsErr       error
	getPrefsCalls        int
	updatePrefsCalls     int
	lastPrefsRequest     api.UpdateNotificationPrefsRequest
	lastPrefsTelegramID  int64

	adminMe                 *api.AdminMe
	adminMeErr              error
	adminMeCalls            int
	adminReports            *api.AdminReportPage
	adminReportsErr         error
	lastReportStatus        string
	lastReportPage          int
	lastReportPageSize      int
	adminReport             *api.AdminReportDetails
	adminReportErr          error
	lastReportID            int64
	updatedAdminReport      *api.AdminReportDetails
	updateAdminReportErr    error
	updateAdminReportCalls  int
	lastUpdateReportRequest api.UpdateAdminReportRequest
	adminSearchResults      []api.AdminUserSearchItem
	adminSearchErr          error
	adminSearchCalls        int
	lastAdminSearchQuery    string
	adminUserCard           *api.AdminUserCard
	adminUserCardAfterBan   *api.AdminUserCard
	adminUserCardAfterUnban *api.AdminUserCard
	adminUserCardErr        error
	adminUserCalls          int
	lastAdminUserID         int64
	banAdminResponse        *api.AdminBanResponse
	banAdminErr             error
	banAdminCalls           int
	lastBanActor            int64
	lastBanUser             int64
	lastBanReason           string
	lastBanExpiresAt        *int64
	lastBanFiles            []api.EvidenceUpload
	banReadFiles            bool
	unbanResponse           *api.AdminUnbanResponse
	unbanErr                error
	unbanCalls              int
	lastUnbanActor          int64
	lastUnbanUser           int64
	adminChatResponse       *api.AdminChatResponse
	adminChatErr            error
	adminChatCalls          int
	lastChatServerID        *int64
	lastChatPage            int
	lastChatPageSize        int
	adminMaintenance        *api.AdminMaintenanceResponse
	adminMaintenanceErr     error
	getMaintenanceCalls     int
	setMaintenanceCalls     int
	lastMaintenanceActor    int64
	lastMaintenanceEnabled  bool

	openCampaigns            *api.TelegramOpenCampaignsResponse
	openCampaignsErr         error
	openCampaignCalls        int
	lastOpenCampaignTelegram int64
	appAvailability          *api.ApplicationAvailability
	appAvailabilityErr       error
	appAvailabilityCalls     int
	campaignDetails          map[int64]*api.TelegramApplicationCampaignResponse
	campaignDetailsErr       error
	campaignDetailCalls      int
	lastCampaignDetailID     int64
	lastCampaignDetailUser   int64
	submitApplication        *api.TelegramApplicationSubmitResponse
	submitApplicationErr     error
	submitApplicationCalls   int
	lastSubmitRequest        api.TelegramApplicationSubmitRequest
	withdrawApplication      *api.TelegramApplicationSubmitResponse
	withdrawApplicationErr   error
	withdrawApplicationCalls int
	lastWithdrawID           int64
	lastWithdrawTelegram     int64

	chatSyncRequests []api.TelegramKnownChatSyncRequest
	chatSyncErr      error
}

func (f *fakeAPI) IssueCode(_ context.Context, request api.IssueCodeRequest) (*api.IssueCodeResponse, error) {
	f.issueCalls++
	f.lastIssue = request
	return f.issueResponse, f.issueErr
}

func (f *fakeAPI) GetUserByTelegramID(_ context.Context, telegramID int64) (*api.UserProfile, error) {
	f.profileCalls++
	f.lastTelegramID = telegramID
	return f.profile, f.profileErr
}

func (f *fakeAPI) GetDownloads(_ context.Context, telegramID int64) (*api.DownloadsResponse, error) {
	f.downloadCalls++
	f.lastDownloadsID = telegramID
	return f.downloads, f.downloadsErr
}

func (f *fakeAPI) GetOpenCampaigns(
	_ context.Context,
	telegramID int64,
) (*api.TelegramOpenCampaignsResponse, error) {
	f.openCampaignCalls++
	f.lastOpenCampaignTelegram = telegramID
	return f.openCampaigns, f.openCampaignsErr
}

func (f *fakeAPI) GetApplicationAvailability(
	_ context.Context,
) (*api.ApplicationAvailability, error) {
	f.appAvailabilityCalls++
	return f.appAvailability, f.appAvailabilityErr
}

func (f *fakeAPI) GetCampaignDetails(
	_ context.Context,
	campaignID, telegramID int64,
) (*api.TelegramApplicationCampaignResponse, error) {
	f.campaignDetailCalls++
	f.lastCampaignDetailID = campaignID
	f.lastCampaignDetailUser = telegramID
	if f.campaignDetailsErr != nil {
		return nil, f.campaignDetailsErr
	}
	if f.campaignDetails != nil {
		return f.campaignDetails[campaignID], nil
	}
	return nil, nil
}

func (f *fakeAPI) SubmitApplication(
	_ context.Context,
	request api.TelegramApplicationSubmitRequest,
) (*api.TelegramApplicationSubmitResponse, error) {
	f.submitApplicationCalls++
	f.lastSubmitRequest = request
	return f.submitApplication, f.submitApplicationErr
}

func (f *fakeAPI) WithdrawApplication(
	_ context.Context,
	applicationID, telegramID int64,
) (*api.TelegramApplicationSubmitResponse, error) {
	f.withdrawApplicationCalls++
	f.lastWithdrawID = applicationID
	f.lastWithdrawTelegram = telegramID
	return f.withdrawApplication, f.withdrawApplicationErr
}

func (f *fakeAPI) GetAdminDownloads(_ context.Context, actorTelegramID int64) (*api.AdminDownloadsStatus, error) {
	f.adminCalls++
	f.lastAdminActor = actorTelegramID
	if f.refreshStatus != nil && f.toggleCalls > 0 {
		return f.refreshStatus, f.adminStatusErr
	}
	return f.adminStatus, f.adminStatusErr
}

func (f *fakeAPI) ToggleDownloads(
	_ context.Context,
	actorTelegramID int64,
	enabled bool,
	disabledMessage string,
) (*api.ToggleDownloadsResponse, error) {
	f.toggleCalls++
	f.lastToggle = api.ToggleDownloadsRequest{
		ActorTelegramID: actorTelegramID,
		Enabled:         enabled,
		DisabledMessage: disabledMessage,
	}
	return f.toggleResponse, f.toggleErr
}

func (f *fakeAPI) GetSupportStatus(_ context.Context, _ int64) (*api.SupportStatus, error) {
	f.supportCalls++
	return f.supportStatus, f.supportStatusErr
}

func (f *fakeAPI) CreateSupportTicket(_ context.Context, request api.CreateSupportTicketRequest) (*api.CreateSupportTicketResponse, error) {
	f.supportCalls++
	f.lastSupportRequest = request
	return f.createSupport, f.createSupportErr
}

func (f *fakeAPI) SetSupportGroupMessage(_ context.Context, ticketID int, groupChatID int64, groupMessageID int) (*api.SupportGroupMessageResponse, error) {
	f.supportCalls++
	if f.groupMessageResponse != nil {
		return f.groupMessageResponse, f.groupMessageErr
	}
	return &api.SupportGroupMessageResponse{TicketID: ticketID, GroupChatID: groupChatID, GroupMessageID: groupMessageID}, f.groupMessageErr
}

func (f *fakeAPI) AppendSupportUserMessage(_ context.Context, ticketID int, request api.AppendSupportUserMessageRequest) (*api.AppendSupportUserMessageResponse, error) {
	f.supportCalls++
	f.lastSupportRequest = request
	if f.appendSupport != nil {
		return f.appendSupport, f.appendSupportErr
	}
	return &api.AppendSupportUserMessageResponse{TicketID: ticketID, Status: "open", ConsecutiveUserMessages: 1, MessageID: 1}, f.appendSupportErr
}

func (f *fakeAPI) GetSupportTicket(_ context.Context, ticketID int, actorTelegramID int64) (*api.SupportTicketDetails, error) {
	f.supportCalls++
	f.getTicketCalls++
	f.lastAdminActor = actorTelegramID
	return f.supportTicket, f.supportTicketErr
}

func (f *fakeAPI) AddSupportAdminReply(_ context.Context, ticketID int, request api.AdminReplySupportTicketRequest) (*api.AdminReplySupportTicketResponse, error) {
	f.supportCalls++
	f.replyCalls++
	f.lastSupportRequest = request
	f.lastReplyRequest = request
	if f.adminReplyErr == nil && f.adminReply != nil && f.supportTicket != nil {
		f.supportTicket.Status = f.adminReply.Status
		f.supportTicket.LastAdminName = f.adminReply.LastAdminName
		f.supportTicket.Messages = append(f.supportTicket.Messages, api.SupportTicketMessage{
			ID: f.adminReply.MessageID, SenderRole: "admin", SenderName: f.adminReply.LastAdminName,
			MessageText: request.MessageText, HasAttachment: request.HasAttachment, Delivered: f.adminReply.Delivered,
			CreatedAt: f.adminReply.UpdatedAt,
		})
	}
	return f.adminReply, f.adminReplyErr
}

func (f *fakeAPI) CloseSupportTicket(_ context.Context, ticketID int, actorTelegramID int64) (*api.CloseSupportTicketResponse, error) {
	f.supportCalls++
	f.closeCalls++
	f.lastAdminActor = actorTelegramID
	return f.closeSupport, f.closeSupportErr
}

func (f *fakeAPI) MarkSupportReplyDelivered(_ context.Context, ticketID int, messageID int64, actorTelegramID int64, delivered bool) (*api.SupportDeliveryUpdateResponse, error) {
	f.supportCalls++
	f.deliveryCalls++
	f.lastDelivery = delivered
	return &api.SupportDeliveryUpdateResponse{TicketID: ticketID, MessageID: messageID, Delivered: delivered}, f.markDeliveryErr
}

func (f *fakeAPI) GetServers(_ context.Context) (*api.ServersResponse, error) {
	f.serversCalls++
	return f.serversResponse, f.serversErr
}

func (f *fakeAPI) SyncChat(
	_ context.Context,
	request api.TelegramKnownChatSyncRequest,
) (*api.TelegramKnownChat, error) {
	f.chatSyncRequests = append(f.chatSyncRequests, request)
	if f.chatSyncErr != nil {
		return nil, f.chatSyncErr
	}
	return &api.TelegramKnownChat{ChatID: request.ChatID}, nil
}

func (f *fakeAPI) GetTelegramCommandAccess(_ context.Context, telegramID int64) (*api.TelegramCommandAccess, error) {
	f.commandAccessCalls++
	f.lastCommandAccessID = telegramID
	return f.commandAccess, f.commandAccessErr
}

func (f *fakeAPI) UnlinkUser(_ context.Context, telegramID int64) (*api.UnlinkUserResponse, error) {
	f.unlinkCalls++
	f.unlinkTelegramID = telegramID
	return f.unlinkResponse, f.unlinkErr
}

func (f *fakeAPI) GetNotificationPrefs(_ context.Context, telegramID int64) (*api.NotificationPrefs, error) {
	f.getPrefsCalls++
	f.lastPrefsTelegramID = telegramID
	return f.prefs, f.prefsErr
}

func (f *fakeAPI) UpdateNotificationPrefs(
	_ context.Context,
	telegramID int64,
	request api.UpdateNotificationPrefsRequest,
) (*api.NotificationPrefs, error) {
	f.updatePrefsCalls++
	f.lastPrefsTelegramID = telegramID
	f.lastPrefsRequest = request
	return f.updatedPrefs, f.updatePrefsErr
}

func (f *fakeAPI) GetAdminMe(_ context.Context, actorTelegramID int64) (*api.AdminMe, error) {
	f.adminMeCalls++
	f.lastAdminActor = actorTelegramID
	return f.adminMe, f.adminMeErr
}

func (f *fakeAPI) GetAdminReports(
	_ context.Context,
	actorTelegramID int64,
	status string,
	page, pageSize int,
) (*api.AdminReportPage, error) {
	f.lastAdminActor = actorTelegramID
	f.lastReportStatus = status
	f.lastReportPage = page
	f.lastReportPageSize = pageSize
	return f.adminReports, f.adminReportsErr
}

func (f *fakeAPI) GetAdminReport(ctx context.Context, actorTelegramID, reportID int64) (*api.AdminReportDetails, error) {
	f.lastAdminActor = actorTelegramID
	f.lastReportID = reportID
	return f.adminReport, f.adminReportErr
}

func (f *fakeAPI) UpdateAdminReport(
	ctx context.Context,
	actorTelegramID, reportID int64,
	request api.UpdateAdminReportRequest,
) (*api.AdminReportDetails, error) {
	f.updateAdminReportCalls++
	f.lastAdminActor = actorTelegramID
	f.lastReportID = reportID
	f.lastUpdateReportRequest = request
	return f.updatedAdminReport, f.updateAdminReportErr
}

func (f *fakeAPI) SearchAdminUsers(ctx context.Context, actorTelegramID int64, query string) ([]api.AdminUserSearchItem, error) {
	f.adminSearchCalls++
	f.lastAdminActor = actorTelegramID
	f.lastAdminSearchQuery = query
	return f.adminSearchResults, f.adminSearchErr
}

func (f *fakeAPI) GetAdminUser(ctx context.Context, actorTelegramID, userID int64) (*api.AdminUserCard, error) {
	f.adminUserCalls++
	f.lastAdminActor = actorTelegramID
	f.lastAdminUserID = userID
	if f.banAdminCalls > 0 && f.adminUserCardAfterBan != nil {
		return f.adminUserCardAfterBan, f.adminUserCardErr
	}
	if f.unbanCalls > 0 && f.adminUserCardAfterUnban != nil {
		return f.adminUserCardAfterUnban, f.adminUserCardErr
	}
	return f.adminUserCard, f.adminUserCardErr
}

func (f *fakeAPI) BanAdminUser(
	ctx context.Context,
	actorTelegramID, userID int64,
	reason string,
	expiresAt *int64,
	files []api.EvidenceUpload,
) (*api.AdminBanResponse, error) {
	f.banAdminCalls++
	f.lastBanActor = actorTelegramID
	f.lastBanUser = userID
	f.lastBanReason = reason
	f.lastBanExpiresAt = expiresAt
	f.lastBanFiles = append([]api.EvidenceUpload(nil), files...)
	if f.banReadFiles {
		for _, file := range files {
			reader, err := file.Open(ctx)
			if err != nil {
				return nil, err
			}
			_, readErr := io.ReadAll(reader)
			closeErr := reader.Close()
			if readErr != nil {
				return nil, readErr
			}
			if closeErr != nil {
				return nil, closeErr
			}
		}
	}
	return f.banAdminResponse, f.banAdminErr
}

func (f *fakeAPI) UnbanAdminUser(ctx context.Context, actorTelegramID, userID int64) (*api.AdminUnbanResponse, error) {
	f.unbanCalls++
	f.lastUnbanActor = actorTelegramID
	f.lastUnbanUser = userID
	return f.unbanResponse, f.unbanErr
}

func (f *fakeAPI) GetAdminChat(
	ctx context.Context,
	actorTelegramID int64,
	serverID *int64,
	page, pageSize int,
) (*api.AdminChatResponse, error) {
	f.adminChatCalls++
	f.lastAdminActor = actorTelegramID
	f.lastChatServerID = serverID
	f.lastChatPage = page
	f.lastChatPageSize = pageSize
	return f.adminChatResponse, f.adminChatErr
}

func (f *fakeAPI) GetAdminMaintenance(ctx context.Context, actorTelegramID int64) (*api.AdminMaintenanceResponse, error) {
	f.getMaintenanceCalls++
	f.lastAdminActor = actorTelegramID
	return f.adminMaintenance, f.adminMaintenanceErr
}

func (f *fakeAPI) SetAdminMaintenance(ctx context.Context, actorTelegramID int64, enabled bool) (*api.AdminMaintenanceResponse, error) {
	f.setMaintenanceCalls++
	f.lastMaintenanceActor = actorTelegramID
	f.lastMaintenanceEnabled = enabled
	if f.adminMaintenanceErr != nil {
		return nil, f.adminMaintenanceErr
	}
	if f.adminMaintenance != nil {
		return &api.AdminMaintenanceResponse{Enabled: enabled}, nil
	}
	return &api.AdminMaintenanceResponse{Enabled: enabled}, nil
}

type sentMessage struct {
	chatID     int64
	text       string
	keyboard   *models.InlineKeyboardMarkup
	threadID   int
	replyTo    int
	forceReply bool
	mediaKind  string
	fileID     string
}

type editMessage struct {
	chatID    int64
	messageID int
	text      string
	keyboard  *models.InlineKeyboardMarkup
}

type deleteMessage struct {
	chatID    int64
	messageID int
}

type menuCommandSet struct {
	chatID   int64
	commands []models.BotCommand
}

type fakeMessenger struct {
	messages []sentMessage
	edits    []editMessage
	deletes  []deleteMessage
	menus    []menuCommandSet
	err      error
	sendErr  error
	mediaErr error
	editErr  error

	sendErrByChat map[int64]error
	nextMessageID int
}

func (f *fakeMessenger) SendMessage(ctx context.Context, chatID int64, text string) error {
	return f.SendMessageWithKeyboard(ctx, chatID, text, nil)
}

func (f *fakeMessenger) SendMessageWithKeyboard(
	ctx context.Context,
	chatID int64,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	_, err := f.SendMessageWithOptions(ctx, chatID, text, SupportMessageOptions{Keyboard: keyboard})
	return err
}

func (f *fakeMessenger) SendMessageWithOptions(
	_ context.Context,
	chatID int64,
	text string,
	options SupportMessageOptions,
) (int, error) {
	if f.sendErr != nil {
		return 0, f.sendErr
	}
	if err := f.sendErrByChat[chatID]; err != nil {
		return 0, err
	}
	if f.err != nil {
		return 0, f.err
	}
	f.messages = append(f.messages, sentMessage{
		chatID: chatID, text: text, keyboard: options.Keyboard,
		threadID: options.ThreadID, replyTo: options.ReplyToMessageID,
		forceReply: options.ForceReply,
	})
	if f.nextMessageID == 0 {
		f.nextMessageID = 9000 + len(f.messages)
	} else {
		f.nextMessageID++
	}
	return f.nextMessageID, nil
}

func (f *fakeMessenger) SendPhoto(_ context.Context, chatID int64, fileID string, caption string, options SupportMessageOptions) (int, error) {
	if f.mediaErr != nil {
		return 0, f.mediaErr
	}
	f.messages = append(f.messages, sentMessage{
		chatID: chatID, text: caption, threadID: options.ThreadID,
		replyTo: options.ReplyToMessageID, mediaKind: "photo", fileID: fileID,
	})
	return 9100 + len(f.messages), nil
}

func (f *fakeMessenger) SendDocument(_ context.Context, chatID int64, fileID string, caption string, options SupportMessageOptions) (int, error) {
	if f.mediaErr != nil {
		return 0, f.mediaErr
	}
	f.messages = append(f.messages, sentMessage{
		chatID: chatID, text: caption, threadID: options.ThreadID,
		replyTo: options.ReplyToMessageID, mediaKind: "document", fileID: fileID,
	})
	return 9200 + len(f.messages), nil
}

func (f *fakeMessenger) EditMessage(_ context.Context, chatID int64, messageID int, text string, keyboard *models.InlineKeyboardMarkup) error {
	if f.editErr != nil {
		return f.editErr
	}
	f.edits = append(f.edits, editMessage{chatID: chatID, messageID: messageID, text: text, keyboard: keyboard})
	return nil
}

func (f *fakeMessenger) DeleteMessage(_ context.Context, chatID int64, messageID int) error {
	f.deletes = append(f.deletes, deleteMessage{chatID: chatID, messageID: messageID})
	return nil
}

func (f *fakeMessenger) SetMyCommands(
	_ context.Context,
	chatID int64,
	commands []models.BotCommand,
) error {
	copied := append([]models.BotCommand(nil), commands...)
	f.menus = append(f.menus, menuCommandSet{chatID: chatID, commands: copied})
	return nil
}

type observedCommand struct {
	command string
	result  string
}

type observedSupportEvent struct {
	action string
	result string
}

type observedAdminEvent struct {
	action string
	result string
}

type observedApplicationEvent struct {
	action string
	result string
}

type fakeObserver struct {
	events            []observedCommand
	views             []string
	supportEvents     []observedSupportEvent
	applicationEvents []observedApplicationEvent
	adminEvents       []observedAdminEvent
	fsmActive         int
}

func (f *fakeObserver) Command(command, result string) {
	f.events = append(f.events, observedCommand{command: command, result: result})
}

func (f *fakeObserver) DownloadsView(platform string) {
	f.views = append(f.views, platform)
}

func (f *fakeObserver) SupportEvent(action, result string) {
	f.supportEvents = append(f.supportEvents, observedSupportEvent{action: action, result: result})
}

func (f *fakeObserver) ApplicationEvent(action, result string) {
	f.applicationEvents = append(
		f.applicationEvents,
		observedApplicationEvent{action: action, result: result},
	)
}

func (f *fakeObserver) AdminAction(action, result string) {
	f.adminEvents = append(f.adminEvents, observedAdminEvent{action: action, result: result})
}

func (f *fakeObserver) SetFSMActive(count int) {
	f.fsmActive = count
}

func newTestHandler() (*Handler, *fakeAPI, *fakeMessenger, *fakeObserver) {
	apiClient := &fakeAPI{
		appAvailability: &api.ApplicationAvailability{
			HasRecruitment: true,
			HasSurvey:      true,
			HasAny:         true,
		},
	}
	messenger := &fakeMessenger{}
	observer := &fakeObserver{}
	logger := slog.New(slog.NewTextHandler(io.Discard, &slog.HandlerOptions{Level: slog.LevelError}))

	return New(apiClient, messenger, logger, observer), apiClient, messenger, observer
}

func updateWithText(text string) *models.Update {
	return &models.Update{
		ID: 10,
		Message: &models.Message{
			ID:   20,
			Text: text,
			Chat: models.Chat{ID: 42, Type: models.ChatTypePrivate},
			From: &models.User{ID: 123, Username: "skuf"},
		},
	}
}

func callbackUpdate(data string) *models.Update {
	return &models.Update{
		ID: 11,
		CallbackQuery: &models.CallbackQuery{
			ID:   "cb-1",
			From: models.User{ID: 123, Username: "skuf"},
			Message: models.MaybeInaccessibleMessage{
				Type: models.MaybeInaccessibleMessageTypeMessage,
				Message: &models.Message{
					ID:   25,
					Chat: models.Chat{ID: 42, Type: models.ChatTypePrivate},
					From: &models.User{ID: 999},
				},
			},
			Data: data,
		},
	}
}

func lastSent(t *testing.T, messenger *fakeMessenger) sentMessage {
	t.Helper()

	if len(messenger.messages) != 1 {
		t.Fatalf("messages = %d, want 1", len(messenger.messages))
	}
	return messenger.messages[0]
}

func apiError(status int, code, message string) *api.APIError {
	return &api.APIError{StatusCode: status, Code: code, Message: message, RequestID: "req-1"}
}

func TestStartLinkedAccount(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player"}

	handler.Start(context.Background(), nil, updateWithText("/start"))

	message := lastSent(t, messenger)
	if message.chatID != 42 {
		t.Fatalf("chat id = %d", message.chatID)
	}
	if !strings.Contains(message.text, "Player") || !strings.Contains(message.text, "/profile") {
		t.Fatalf("unexpected greeting: %s", message.text)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"start", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestStartUnlinkedAccount(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "not linked")

	handler.Start(context.Background(), nil, updateWithText("/start"))

	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "не привязан") ||
		!strings.Contains(message.text, "/start link_") {
		t.Fatalf("unexpected unlinked message: %s", message.text)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"start", "user_error"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestDefaultAcceptsBareLinkToken(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.issueResponse = &api.IssueCodeResponse{
		Code:             "123456",
		ExpiresInSeconds: 600,
		RealName:         "Player",
		Username:         "player",
		Purpose:          "register",
	}

	handler.Default(context.Background(), nil, updateWithText("link_raw-token"))

	if apiClient.lastIssue.LinkToken != "raw-token" ||
		apiClient.lastIssue.TelegramID != 123 {
		t.Fatalf("unexpected issue request: %+v", apiClient.lastIssue)
	}

	if !strings.Contains(lastSent(t, messenger).text, "<code>123456</code>") {
		t.Fatalf("unexpected message: %s", lastSent(t, messenger).text)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"start", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestStartLinkIssuesSimpleCode(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.issueResponse = &api.IssueCodeResponse{
		Code:             "482915",
		ExpiresInSeconds: 600,
		RealName:         "<Player & Co>",
		Username:         "player",
		Purpose:          "register",
	}

	handler.Start(context.Background(), nil, updateWithText("/start link_raw-token"))

	if apiClient.lastIssue.LinkToken != "raw-token" ||
		apiClient.lastIssue.TelegramID != 123 ||
		apiClient.lastIssue.TelegramUsername != "skuf" {
		t.Fatalf("unexpected issue request: %+v", apiClient.lastIssue)
	}

	message := lastSent(t, messenger)
	for _, want := range []string{
		"<code>482915</code>",
		"Для подтверждения аккаунта",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("message does not contain %q: %s", want, message.text)
		}
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"start", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestStartAcceptsBotMention(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.issueResponse = &api.IssueCodeResponse{
		Code:             "123456",
		ExpiresInSeconds: 61,
		RealName:         "Player",
		Purpose:          "link",
	}

	handler.Start(context.Background(), nil, updateWithText("/start@UnderMineBot link_abc"))

	if apiClient.lastIssue.LinkToken != "abc" {
		t.Fatalf("link token = %q", apiClient.lastIssue.LinkToken)
	}
	if !strings.Contains(lastSent(t, messenger).text, "<code>123456</code>") {
		t.Fatalf("unexpected message: %s", lastSent(t, messenger).text)
	}
}

func TestStartLinkRejectsDamagedLinks(t *testing.T) {
	t.Parallel()

	for _, text := range []string{"/start link_", "/start not-a-link"} {
		text := text
		t.Run(text, func(t *testing.T) {
			t.Parallel()

			handler, apiClient, messenger, _ := newTestHandler()
			handler.Start(context.Background(), nil, updateWithText(text))

			if apiClient.issueCalls != 0 {
				t.Fatalf("IssueCode called %d times", apiClient.issueCalls)
			}
			if !strings.Contains(lastSent(t, messenger).text, "недействительна") {
				t.Fatalf("unexpected message: %s", lastSent(t, messenger).text)
			}
		})
	}
}

func TestStartLinkMapsAPIErrors(t *testing.T) {
	t.Parallel()

	tests := []struct {
		name       string
		err        error
		wantText   string
		wantResult string
	}{
		{"not found", apiError(404, "CHALLENGE_NOT_FOUND", "x"), "недействительна", "user_error"},
		{"expired", apiError(410, "CHALLENGE_EXPIRED", "x"), "недействительна", "user_error"},
		{"used", apiError(409, "CHALLENGE_ALREADY_USED", "x"), "уже использована", "user_error"},
		{"telegram linked", apiError(409, "TELEGRAM_ALREADY_LINKED", "x"), "другому аккаунту", "user_error"},
		{"account linked", apiError(409, "ACCOUNT_ALREADY_LINKED", "x"), "другой Telegram", "user_error"},
		{"maintenance", apiError(503, "MAINTENANCE", "x"), "техническом обслуживании", "api_error"},
		{"disabled", apiError(503, "TELEGRAM_BOT_DISABLED", "x"), "техническом обслуживании", "api_error"},
		{"network", errors.New("boom"), "Временная ошибка", "api_error"},
	}

	for _, test := range tests {
		test := test
		t.Run(test.name, func(t *testing.T) {
			t.Parallel()

			handler, apiClient, messenger, observer := newTestHandler()
			apiClient.issueErr = test.err

			handler.Start(context.Background(), nil, updateWithText("/start link_valid"))

			if !strings.Contains(lastSent(t, messenger).text, test.wantText) {
				t.Fatalf("message = %s, want substring %q", lastSent(t, messenger).text, test.wantText)
			}
			if len(observer.events) != 1 || observer.events[0] != (observedCommand{"start", test.wantResult}) {
				t.Fatalf("events = %+v", observer.events)
			}
		})
	}
}

func TestStartUnavailableServer(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.profileErr = apiError(503, "MAINTENANCE", "x")

	handler.Start(context.Background(), nil, updateWithText("/start"))

	if !strings.Contains(lastSent(t, messenger).text, "техническом обслуживании") {
		t.Fatalf("unexpected message: %s", lastSent(t, messenger).text)
	}
}

func TestProfileActive(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	linkedAt := time.Date(2026, 12, 3, 13, 20, 0, 0, time.UTC)
	apiClient.profile = &api.UserProfile{
		RealName:         "Player",
		Role:             "user",
		TelegramLinkedAt: &linkedAt,
		Statistics:       api.UserStatistics{PlayTime: 3660, Murders: 2, Deaths: 3},
	}

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	message := lastSent(t, messenger)
	for _, want := range []string{
		"Player",
		"игрок",
		"1 ч 1 мин",
		"Убийства: 2",
		"Смерти: 3",
		"03.12.2026 13:20 UTC",
		"Активен",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("message does not contain %q: %s", want, message.text)
		}
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"profile", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestProfileShowsExtendedServerStatistics(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.profile = &api.UserProfile{
		RealName: "Player",
		Role:     "user",
		Statistics: api.UserStatistics{
			PlayTime:        120,
			Murders:         18,
			Deaths:          4,
			PlayTimeSeconds: 3660,
			DistanceMeters:  12_345,
			MobKills:        1_234,
			PlayerKills:     5,
			DamageDealt:     750,
			DamageTaken:     401,
			HasServerStats:  true,
		},
	}

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	message := lastSent(t, messenger)
	for _, want := range []string{
		"• Время в игре: 1 ч 1 мин",
		"• Пройдено: 12,3 км",
		"• Убито мобов: 1 234",
		"• Убито игроков: 5",
		"• Нанесено урона: 75 HP",
		"• Получено урона: 40,1 HP",
		"• Смертей: 4",
	} {
		if !strings.Contains(message.text, want) {
			t.Fatalf("message does not contain %q: %s", want, message.text)
		}
	}
	if strings.Contains(message.text, "Убийства:") {
		t.Fatalf("legacy combined kill line should be replaced by detailed stats: %s", message.text)
	}
	if len(observer.events) != 1 || observer.events[0] != (observedCommand{"profile", "success"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestProfileBannedEscapesReason(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	reason := "<script>cheat</script>"
	apiClient.profile = &api.UserProfile{
		RealName:         "Player",
		Role:             "moderator",
		IsBanned:         true,
		BanReason:        &reason,
		Statistics:       api.UserStatistics{},
		TelegramLinkedAt: nil,
	}

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "Заблокирован") ||
		!strings.Contains(message.text, "&lt;script&gt;cheat&lt;/script&gt;") ||
		!strings.Contains(message.text, "навсегда") {
		t.Fatalf("unexpected ban card: %s", message.text)
	}
	if strings.Contains(message.text, "<script>") {
		t.Fatalf("ban reason was not escaped: %s", message.text)
	}
}

func TestProfileNotLinked(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.profileErr = apiError(404, "USER_NOT_FOUND", "x")

	handler.Profile(context.Background(), nil, updateWithText("/profile"))

	if !strings.Contains(lastSent(t, messenger).text, "не привязан") {
		t.Fatalf("unexpected message: %s", lastSent(t, messenger).text)
	}
}

func TestHelpAndDefault(t *testing.T) {
	t.Parallel()

	handler, _, messenger, observer := newTestHandler()

	handler.Help(context.Background(), nil, updateWithText("/help"))
	if !strings.Contains(lastSent(t, messenger).text, "/profile") {
		t.Fatalf("help message = %s", lastSent(t, messenger).text)
	}

	messenger.messages = nil
	handler.Default(context.Background(), nil, updateWithText("hello"))
	if !strings.Contains(lastSent(t, messenger).text, "Неизвестная команда") {
		t.Fatalf("default message = %s", lastSent(t, messenger).text)
	}

	if len(observer.events) != 2 ||
		observer.events[0] != (observedCommand{"help", "success"}) ||
		observer.events[1] != (observedCommand{"unknown", "user_error"}) {
		t.Fatalf("events = %+v", observer.events)
	}
}

func TestMissingMessageIsIgnored(t *testing.T) {
	t.Parallel()

	handler, _, messenger, _ := newTestHandler()
	handler.Start(context.Background(), nil, &models.Update{ID: 1})
	handler.Profile(context.Background(), nil, &models.Update{ID: 1})
	handler.Help(context.Background(), nil, &models.Update{ID: 1})
	handler.Default(context.Background(), nil, &models.Update{ID: 1})

	if len(messenger.messages) != 0 {
		t.Fatalf("messages = %d, want 0", len(messenger.messages))
	}
}
