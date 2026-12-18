package telegram

import (
	"bytes"
	"context"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

func discardLogger() *slog.Logger {
	return slog.New(slog.NewTextHandler(io.Discard, &slog.HandlerOptions{Level: slog.LevelError}))
}

func privateUpdate(text string) *models.Update {
	return &models.Update{
		ID: 1,
		Message: &models.Message{
			Text: text,
			Chat: models.Chat{ID: 42, Type: models.ChatTypePrivate},
			From: &models.User{ID: 123, Username: "skuf"},
		},
	}
}

func callbackUpdate(data string) *models.Update {
	return &models.Update{
		ID: 2,
		CallbackQuery: &models.CallbackQuery{
			ID:   "callback-1",
			From: models.User{ID: 123, Username: "skuf"},
			Message: models.MaybeInaccessibleMessage{
				Type: models.MaybeInaccessibleMessageTypeMessage,
				Message: &models.Message{
					ID:   25,
					Chat: models.Chat{ID: 42, Type: models.ChatTypePrivate},
				},
			},
			Data: data,
		},
	}
}

func TestRateLimiterAllowsAndBlocksPerUser(t *testing.T) {
	t.Parallel()

	limiter := NewRateLimiter(2, time.Minute)
	now := time.Date(2026, 12, 3, 13, 0, 0, 0, time.UTC)

	if allowed, _ := limiter.AllowAt(1, now); !allowed {
		t.Fatal("first request must be allowed")
	}
	if allowed, _ := limiter.AllowAt(1, now); !allowed {
		t.Fatal("second request must be allowed")
	}

	allowed, retry := limiter.AllowAt(1, now)
	if allowed {
		t.Fatal("third request must be blocked")
	}
	if retry <= 0 {
		t.Fatalf("retry = %v, want positive", retry)
	}

	if allowed, _ := limiter.AllowAt(2, now); !allowed {
		t.Fatal("another user must have a separate bucket")
	}
	if allowed, _ := limiter.AllowAt(1, now.Add(time.Minute)); !allowed {
		t.Fatal("a new window must reset the bucket")
	}
}

func TestChatScopeGuardPrivateCallbacksAndSupportGroup(t *testing.T) {
	t.Parallel()

	called := 0
	const groupID int64 = -100555
	const selfBotID int64 = 777
	middleware := ChatScopeGuard(discardLogger(), groupID, selfBotID)
	next := func(context.Context, *bot.Bot, *models.Update) {
		called++
	}
	wrapped := middleware(next)

	groupMessage := privateUpdate("/start link_token")
	groupMessage.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, groupMessage)
	if called != 0 {
		t.Fatal("user commands in support group must be ignored")
	}

	// Private callback with an accessible message is allowed.
	privateCallback := callbackUpdate("dl:open")
	privateCallback.CallbackQuery.Message.Message.Chat = models.Chat{ID: 42, Type: models.ChatTypePrivate}
	wrapped(context.Background(), nil, privateCallback)
	if called != 1 {
		t.Fatal("private callback must reach the handler")
	}

	privateAdminCallback := callbackUpdate("sup:adm:reply:42")
	privateAdminCallback.CallbackQuery.Message.Message.Chat = models.Chat{ID: 42, Type: models.ChatTypePrivate}
	wrapped(context.Background(), nil, privateAdminCallback)
	if called != 1 {
		t.Fatal("sup:adm callback must be blocked in private chat")
	}

	// Inaccessible messages expose only Chat; private chats remain allowed.
	inaccessible := callbackUpdate("dl:open")
	inaccessible.CallbackQuery.Message = models.MaybeInaccessibleMessage{
		Type: models.MaybeInaccessibleMessageTypeInaccessibleMessage,
		InaccessibleMessage: &models.InaccessibleMessage{
			Chat:      models.Chat{ID: 42, Type: models.ChatTypePrivate},
			MessageID: 5,
		},
	}
	wrapped(context.Background(), nil, inaccessible)
	if called != 2 {
		t.Fatal("private callback with an inaccessible message must be allowed")
	}

	missing := callbackUpdate("dl:open")
	missing.CallbackQuery.Message = models.MaybeInaccessibleMessage{}
	wrapped(context.Background(), nil, missing)
	if called != 2 {
		t.Fatal("callback without a chat must be ignored")
	}

	// Support group accepts only sup:adm:* callbacks.
	userGroupCallback := callbackUpdate("dl:open")
	userGroupCallback.CallbackQuery.Message.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, userGroupCallback)
	if called != 2 {
		t.Fatal("user callback in support group must be ignored")
	}

	adminGroupCallback := callbackUpdate("sup:adm:reply:42")
	adminGroupCallback.CallbackQuery.Message.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, adminGroupCallback)
	if called != 3 {
		t.Fatal("sup:adm callback in support group must be allowed")
	}

	otherGroup := callbackUpdate("sup:adm:reply:42")
	otherGroup.CallbackQuery.Message.Message.Chat = models.Chat{ID: -100777, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, otherGroup)
	if called != 3 {
		t.Fatal("foreign group callback must be ignored")
	}

	ordinaryGroupID := int64(-100888)
	serversCommand := privateUpdate("/servers@staging_undermine_bot")
	serversCommand.Message.Chat = models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, serversCommand)
	if called != 4 {
		t.Fatal("/servers must be allowed in ordinary groups")
	}

	profileInGroup := privateUpdate("/profile")
	profileInGroup.Message.Chat = models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, profileInGroup)
	if called != 4 {
		t.Fatal("private-only command in ordinary group must be ignored")
	}

	applyInGroup := privateUpdate("/apply")
	applyInGroup.Message.Chat = models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, applyInGroup)
	if called != 4 {
		t.Fatal("/apply must be ignored in ordinary groups")
	}

	appGroupCallback := callbackUpdate("app:list")
	appGroupCallback.CallbackQuery.Message.Message.Chat =
		models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, appGroupCallback)
	if called != 4 {
		t.Fatal("app callback must be ignored in ordinary groups")
	}

	serversGroupCallback := callbackUpdate("servers:refresh")
	serversGroupCallback.CallbackQuery.Message.Message.Chat =
		models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, serversGroupCallback)
	if called != 5 {
		t.Fatal("servers callback must be allowed in ordinary groups")
	}

	downloadGroupCallback := callbackUpdate("dl:open")
	downloadGroupCallback.CallbackQuery.Message.Message.Chat =
		models.Chat{ID: ordinaryGroupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, downloadGroupCallback)
	if called != 5 {
		t.Fatal("private-only callback in ordinary group must be ignored")
	}

	newStageCallbacks := []string{
		"profile:open", "servers:open", "servers:refresh",
		"notify:open", "notify:toggle:login_new_ip", "notify:toggle:password_changed",
		"notify:toggle:ban_events", "unlink:ask", "unlink:confirm", "unlink:cancel",
		"adm:menu", "adm:close", "adm:rep:list:new:1", "adm:ban:confirm", "adm:fsm:cancel",
		"app:list", "app:open:7", "app:ans:0:1", "app:submit",
	}
	expected := 5
	for _, data := range newStageCallbacks {
		groupCb := callbackUpdate(data)
		groupCb.CallbackQuery.Message.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
		wrapped(context.Background(), nil, groupCb)
		if called != expected {
			t.Fatalf("callback %s must be ignored in support group", data)
		}
		privateCb := callbackUpdate(data)
		privateCb.CallbackQuery.Message.Message.Chat = models.Chat{ID: 42, Type: models.ChatTypePrivate}
		wrapped(context.Background(), nil, privateCb)
		expected++
		if called != expected {
			t.Fatalf("callback %s must be allowed in private chat", data)
		}
	}

	for _, command := range []string{"/servers", "/unlink", "/settings", "/user", "/reports", "/chat", "/maintenance"} {
		groupCmd := privateUpdate(command)
		groupCmd.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
		wrapped(context.Background(), nil, groupCmd)
		if called != expected {
			t.Fatalf("command %s must be ignored in support group", command)
		}
	}

	// Replies to the ticket card (contains #42 but not the prompt marker) are ignored.
	cardReply := privateUpdate("reply to card")
	cardReply.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	cardReply.Message.ReplyToMessage = &models.Message{
		ID:   50,
		Text: "Обращение #42 [Открыто]\n\nСообщение:\n...",
		From: &models.User{ID: selfBotID, IsBot: true},
	}
	wrapped(context.Background(), nil, cardReply)
	if called != expected {
		t.Fatal("reply to ticket card must be ignored")
	}

	promptReply := privateUpdate("Ответ игроку")
	promptReply.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	promptReply.Message.ReplyToMessage = &models.Message{
		ID:   51,
		Text: handlers.BuildSupportPromptText(42),
		From: &models.User{ID: selfBotID, IsBot: true},
	}
	wrapped(context.Background(), nil, promptReply)
	expected++
	if called != expected {
		t.Fatal("reply to support prompt must be allowed")
	}

	cancelReply := privateUpdate("/cancel")
	cancelReply.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	cancelReply.Message.ReplyToMessage = promptReply.Message.ReplyToMessage
	wrapped(context.Background(), nil, cancelReply)
	expected++
	if called != expected {
		t.Fatal("/cancel reply to support prompt must be allowed")
	}

	plainCancel := privateUpdate("/cancel")
	plainCancel.Message.Chat = models.Chat{ID: groupID, Type: models.ChatTypeSupergroup}
	wrapped(context.Background(), nil, plainCancel)
	if called != expected {
		t.Fatal("plain /cancel in support group must be ignored")
	}

	privateOnly := ChatScopeGuard(discardLogger(), 0, selfBotID)(next)
	privateOnly(context.Background(), nil, promptReply)
	if called != expected {
		t.Fatal("support group must be ignored while SUPPORT_GROUP_ID is 0")
	}

	wrapped(context.Background(), nil, privateUpdate("/start"))
	expected++
	if called != expected {
		t.Fatal("private message must reach the handler")
	}
}

func TestUserRateLimitRateLimitsCallback(t *testing.T) {
	t.Parallel()

	var logs bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&logs, &slog.HandlerOptions{Level: slog.LevelDebug}))
	limiter := NewRateLimiter(1, time.Minute)
	middleware := UserRateLimit(limiter, logger, metrics.New())

	called := 0
	wrapped := middleware(func(context.Context, *bot.Bot, *models.Update) {
		called++
	})

	callback := callbackUpdate("dl:open")
	wrapped(context.Background(), nil, callback)
	if called != 1 {
		t.Fatal("first callback must reach the handler")
	}

	// Second callback is rate limited; with a nil bot it must still shut down cleanly.
	secret := callbackUpdate("secret:payload-that-must-not-leak")
	wrapped(context.Background(), nil, secret)
	if called != 1 {
		t.Fatal("rate-limited callback must not reach the handler")
	}
	if strings.Contains(logs.String(), "payload-that-must-not-leak") {
		t.Fatalf("logs leaked raw callback data: %s", logs.String())
	}
	if !strings.Contains(logs.String(), "callback:unknown") {
		t.Fatalf("rate limit log must use the bounded callback label: %s", logs.String())
	}
}

func TestUserRateLimitCallbackAnswersCallbackQuery(t *testing.T) {
	t.Parallel()

	var answered atomic.Bool
	var gotQueryID atomic.Value
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasSuffix(r.URL.Path, "/answerCallbackQuery") {
			_ = r.ParseMultipartForm(1 << 20)
			if id := r.FormValue("callback_query_id"); id != "" {
				gotQueryID.Store(id)
			}
			if text := r.FormValue("text"); text != "" {
				answered.Store(true)
			}
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"ok":true,"result":true}`))
			return
		}
		http.NotFound(w, r)
	}))
	t.Cleanup(server.Close)

	sdkBot, err := bot.New("123:test-token",
		bot.WithServerURL(server.URL),
		bot.WithSkipGetMe())
	if err != nil {
		t.Fatalf("bot.New: %v", err)
	}

	limiter := NewRateLimiter(1, time.Minute)
	called := 0
	wrapped := UserRateLimit(limiter, discardLogger(), metrics.New())(
		func(context.Context, *bot.Bot, *models.Update) {
			called++
		})

	wrapped(context.Background(), sdkBot, callbackUpdate("dl:open"))
	wrapped(context.Background(), sdkBot, callbackUpdate("dl:open"))

	if called != 1 {
		t.Fatalf("handler calls = %d, want 1", called)
	}
	if !answered.Load() || gotQueryID.Load() != "callback-1" {
		t.Fatalf("callback query was not answered on rate limit (answered=%v id=%v)", answered.Load(), gotQueryID.Load())
	}
}

func TestLoggingLogsSafeCallbackRoute(t *testing.T) {
	t.Parallel()

	var buffer bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&buffer, &slog.HandlerOptions{Level: slog.LevelDebug}))
	wrapped := Logging(logger)(func(context.Context, *bot.Bot, *models.Update) {})

	wrapped(context.Background(), nil, callbackUpdate("dl:os:windows"))
	logs := buffer.String()
	if !strings.Contains(logs, "callback:dl:windows") {
		t.Fatalf("safe callback route not logged: %s", logs)
	}

	buffer.Reset()
	malicious := callbackUpdate("dl:secret-payload-that-must-not-leak")
	wrapped(context.Background(), nil, malicious)
	if strings.Contains(buffer.String(), "secret-payload") {
		t.Fatalf("logs leaked raw callback data: %s", buffer.String())
	}
}

func TestLoggingRedactsStartPayload(t *testing.T) {
	t.Parallel()

	var buffer bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&buffer, &slog.HandlerOptions{Level: slog.LevelDebug}))
	middleware := Logging(logger)

	wrapped := middleware(func(context.Context, *bot.Bot, *models.Update) {})
	wrapped(context.Background(), nil, privateUpdate("/start link_super-secret-token"))

	logs := buffer.String()
	if strings.Contains(logs, "super-secret-token") || strings.Contains(logs, "link_") {
		t.Fatalf("logs leaked the deep-link token: %s", logs)
	}
	if !strings.Contains(logs, "/start [redacted]") {
		t.Fatalf("logs do not contain the redacted command: %s", logs)
	}
}

func TestRecoveryCatchesPanic(t *testing.T) {
	t.Parallel()

	middleware := Recovery(discardLogger(), metrics.New())
	wrapped := middleware(func(context.Context, *bot.Bot, *models.Update) {
		panic("boom")
	})

	defer func() {
		if recovered := recover(); recovered != nil {
			t.Fatalf("panic escaped the recovery middleware: %v", recovered)
		}
	}()

	wrapped(context.Background(), nil, privateUpdate("/start"))
}
