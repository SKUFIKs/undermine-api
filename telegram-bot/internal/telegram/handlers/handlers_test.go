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

	downloads      *api.DownloadsResponse
	downloadsErr   error
	adminStatus    *api.AdminDownloadsStatus
	adminStatusErr error
	toggleResponse *api.ToggleDownloadsResponse
	toggleErr      error
	refreshStatus  *api.AdminDownloadsStatus

	issueCalls     int
	profileCalls   int
	downloadCalls  int
	adminCalls     int
	toggleCalls    int
	lastIssue      api.IssueCodeRequest
	lastTelegramID int64
	lastToggle     api.ToggleDownloadsRequest
	lastAdminActor int64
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

func (f *fakeAPI) GetDownloads(_ context.Context) (*api.DownloadsResponse, error) {
	f.downloadCalls++
	return f.downloads, f.downloadsErr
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

type sentMessage struct {
	chatID   int64
	text     string
	keyboard *models.InlineKeyboardMarkup
}

type fakeMessenger struct {
	messages []sentMessage
	err      error
}

func (f *fakeMessenger) SendMessage(ctx context.Context, chatID int64, text string) error {
	return f.SendMessageWithKeyboard(ctx, chatID, text, nil)
}

func (f *fakeMessenger) SendMessageWithKeyboard(
	_ context.Context,
	chatID int64,
	text string,
	keyboard *models.InlineKeyboardMarkup,
) error {
	if f.err != nil {
		return f.err
	}
	f.messages = append(f.messages, sentMessage{chatID: chatID, text: text, keyboard: keyboard})
	return nil
}

type observedCommand struct {
	command string
	result  string
}

type fakeObserver struct {
	events []observedCommand
	views  []string
}

func (f *fakeObserver) Command(command, result string) {
	f.events = append(f.events, observedCommand{command: command, result: result})
}

func (f *fakeObserver) DownloadsView(platform string) {
	f.views = append(f.views, platform)
}

func newTestHandler() (*Handler, *fakeAPI, *fakeMessenger, *fakeObserver) {
	apiClient := &fakeAPI{}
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
