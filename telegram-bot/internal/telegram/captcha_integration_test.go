package telegram

import (
	"bytes"
	"context"
	"errors"
	"log/slog"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/captcha"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

func chatJoinRequestUpdate(chatID, userID int64) *models.Update {
	return &models.Update{
		ID: 9,
		ChatJoinRequest: &models.ChatJoinRequest{
			Chat: models.Chat{
				ID:    chatID,
				Type:  models.ChatTypeSupergroup,
				Title: "Discussion",
			},
			From:       models.User{ID: userID, Username: "player"},
			UserChatID: userID,
		},
	}
}

func TestChatJoinRequestPassesScopeGuardAndUsesSafeLogLabel(t *testing.T) {
	t.Parallel()

	update := chatJoinRequestUpdate(-100500, 123)
	if got := commandForLog(update); got != "chat_join_request" {
		t.Fatalf("commandForLog(chat_join_request) = %q", got)
	}

	called := 0
	scoped := ChatScopeGuard(discardLogger(), 0, 999)(
		func(context.Context, *bot.Bot, *models.Update) {
			called++
		},
	)
	scoped(context.Background(), nil, update)
	if called != 1 {
		t.Fatalf("ChatScopeGuard calls = %d, want 1", called)
	}

	var logs bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&logs, &slog.HandlerOptions{Level: slog.LevelDebug}))
	logged := Logging(logger)(func(context.Context, *bot.Bot, *models.Update) {})
	logged(context.Background(), nil, update)
	if !strings.Contains(logs.String(), "command=chat_join_request") {
		t.Fatalf("log does not contain safe join-request label: %s", logs.String())
	}
}

type captchaRouterRepository struct{}

func (captchaRouterRepository) CreatePending(
	context.Context,
	captcha.Session,
	time.Time,
) (captcha.Session, bool, error) {
	return captcha.Session{}, false, errors.New("not used")
}

func (captchaRouterRepository) Get(context.Context, string) (*captcha.Session, error) {
	return nil, captcha.ErrSessionNotFound
}

func (captchaRouterRepository) UpdateChallenge(context.Context, string, string, int, int) error {
	return nil
}

func (captchaRouterRepository) UpdateMessageID(context.Context, string, int) error {
	return nil
}

func (captchaRouterRepository) MarkStatus(context.Context, string, string) (bool, error) {
	return false, nil
}

func (captchaRouterRepository) DuePending(context.Context, time.Time, int) ([]captcha.Session, error) {
	return nil, nil
}

func (captchaRouterRepository) Close() error { return nil }

type captchaRouterTelegram struct {
	answers []string
}

func (*captchaRouterTelegram) ApproveChatJoinRequest(context.Context, int64, int64) error {
	return nil
}

func (*captchaRouterTelegram) DeclineChatJoinRequest(context.Context, int64, int64) error {
	return nil
}

func (t *captchaRouterTelegram) AnswerCallbackQuery(
	_ context.Context,
	_, text string,
	_ bool,
) error {
	t.answers = append(t.answers, text)
	return nil
}

func (*captchaRouterTelegram) SendPhoto(
	context.Context,
	int64,
	string,
	string,
	*models.InlineKeyboardMarkup,
) (int, error) {
	return 0, nil
}

func (*captchaRouterTelegram) EditPhoto(
	context.Context,
	int64,
	int,
	string,
	string,
	*models.InlineKeyboardMarkup,
) error {
	return nil
}

func (*captchaRouterTelegram) EditCaption(
	context.Context,
	int64,
	int,
	string,
	*models.InlineKeyboardMarkup,
) error {
	return nil
}

func (*captchaRouterTelegram) DeleteMessage(context.Context, int64, int) error {
	return nil
}

func TestCallbackRouterDispatchesCaptchaPrefixToCaptchaService(t *testing.T) {
	t.Parallel()

	service, err := captcha.NewService(
		captcha.ServiceOptions{OptionsCount: 4},
		&captchaAdapterTestProvider{fileIDs: make(map[string]string)},
		captchaRouterRepository{},
		discardLogger(),
	)
	if err != nil {
		t.Fatalf("captcha.NewService: %v", err)
	}
	telegram := &captchaRouterTelegram{}
	service.AttachTelegram(telegram)

	handler := handlers.New(nil, nil, discardLogger(), nil)
	messenger := &fakeCallbackMessenger{}
	router := newCallbackRouter(handler, messenger, metrics.New(), discardLogger(), service)
	router.Handle(context.Background(), nil, routerCallbackUpdate("cap:abcdefgh:0"))

	if len(telegram.answers) != 1 || telegram.answers[0] != "Кнопка устарела." {
		t.Fatalf("captcha answers = %+v, want stale-button response", telegram.answers)
	}
	if len(messenger.answers) != 0 || len(messenger.edits) != 0 || len(messenger.sends) != 0 {
		t.Fatalf("regular callback router handled captcha callback: %+v", messenger)
	}
}
