package telegram

import (
	"bytes"
	"context"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

func TestCommandForMetricAndLogCoverAllCommands(t *testing.T) {
	t.Parallel()

	tests := []struct {
		text           string
		wantMetric     string
		wantLog        string
		forbiddenInLog string
	}{
		{"/start", "start", "/start", ""},
		{"/start link_super-secret", "start", "/start [redacted]", "super-secret"},
		{"/download", "download", "/download", ""},
		{"/apply", "apply", "/apply", ""},
		{"/servers", "servers", "/servers", ""},
		{"/profile", "profile", "/profile", ""},
		{"/settings", "settings", "/settings", ""},
		{"/support", "support", "/support", ""},
		{"/unlink", "unlink", "/unlink", ""},
		{"/admin", "admin", "/admin", ""},
		{"/user steve_secret", "user", "/user", "steve_secret"},
		{"/reports", "reports", "/reports", ""},
		{"/chat", "chat", "/chat", ""},
		{"/maintenance", "maintenance", "/maintenance", ""},
		{"/cancel", "cancel", "/cancel", ""},
		{"/help", "help", "/help", ""},
		{"/unknown secret", "unknown", "unknown", "secret"},
		{"plain secret text", "unknown", "text", "secret"},
	}
	for _, test := range tests {
		update := privateUpdate(test.text)
		if got := commandForMetric(update); got != test.wantMetric {
			t.Fatalf("commandForMetric(%q) = %q, want %q", test.text, got, test.wantMetric)
		}
		gotLog := commandForLog(update)
		if gotLog != test.wantLog {
			t.Fatalf("commandForLog(%q) = %q, want %q", test.text, gotLog, test.wantLog)
		}
		if test.forbiddenInLog != "" && strings.Contains(gotLog, test.forbiddenInLog) {
			t.Fatalf("commandForLog(%q) leaked %q: %q", test.text, test.forbiddenInLog, gotLog)
		}
	}
}

func TestChatScopeGuardMatrixForCommandsAndCallbacks(t *testing.T) {
	t.Parallel()

	const supportGroupID int64 = -100555
	const foreignGroupID int64 = -100777
	const selfBotID int64 = 777

	middleware := ChatScopeGuard(discardLogger(), supportGroupID, selfBotID)
	called := 0
	wrapped := middleware(func(context.Context, *bot.Bot, *models.Update) {
		called++
	})
	allows := func(update *models.Update) bool {
		before := called
		wrapped(context.Background(), nil, update)
		return called == before+1
	}

	privateCommands := []string{
		"/start", "/start link_token", "/download", "/apply", "/servers", "/profile", "/settings",
		"/support", "/unlink", "/help", "/cancel", "/admin", "/user steve", "/reports",
		"/chat", "/maintenance",
	}
	for _, command := range privateCommands {
		if !allows(privateUpdate(command)) {
			t.Fatalf("private command %q must be allowed", command)
		}
	}

	privateAllowedCallbacks := []string{
		"dl:open", "dl:os:windows",
		"sup:start", "sup:cancel", "sup:append:42",
		"profile:open", "servers:open", "servers:refresh",
		"notify:open", "notify:toggle:login_new_ip",
		"unlink:ask", "unlink:confirm", "unlink:cancel",
		"adm:menu", "adm:rep:list:new:1", "adm:usr:search", "adm:ban:dur:1h",
		"adm:fsm:cancel", "adm:chat:srv:7:1", "adm:mnt:view", "adm:dl:view",
		"app:list", "app:open:2", "app:start:2", "app:ans:0:1", "app:tog:0:1", "app:rat:0:5",
		"app:done:0", "app:back", "app:skip", "app:cancel", "app:submit",
		"app:restart", "app:wd_ask:7", "app:wd_ok:7",
	}
	for _, data := range privateAllowedCallbacks {
		cb := callbackUpdate(data)
		cb.CallbackQuery.Message.Message.Chat = models.Chat{ID: 42, Type: models.ChatTypePrivate}
		if !allows(cb) {
			t.Fatalf("private callback %q must be allowed", data)
		}
	}
	for _, data := range []string{"sup:adm:reply:42", "sup:adm:close:42"} {
		cb := callbackUpdate(data)
		cb.CallbackQuery.Message.Message.Chat = models.Chat{ID: 42, Type: models.ChatTypePrivate}
		if allows(cb) {
			t.Fatalf("private callback %q must be blocked", data)
		}
	}

	// Support group plain messages and commands are ignored; only a reply to our prompt passes.
	groupCommand := func(command string) *models.Update {
		update := privateUpdate(command)
		update.Message.Chat = models.Chat{ID: supportGroupID, Type: models.ChatTypeSupergroup}
		return update
	}
	for _, command := range privateCommands {
		if allows(groupCommand(command)) {
			t.Fatalf("support group plain command %q must be ignored", command)
		}
	}
	groupPromptReply := func(text string) *models.Update {
		update := privateUpdate(text)
		update.Message.Chat = models.Chat{ID: supportGroupID, Type: models.ChatTypeSupergroup}
		update.Message.From = &models.User{ID: 900, Username: "admin", IsBot: false}
		update.Message.ReplyToMessage = &models.Message{
			ID:   51,
			Text: handlers.BuildSupportPromptText(42),
			From: &models.User{ID: selfBotID, IsBot: true},
		}
		return update
	}
	if !allows(groupPromptReply("Ответ игроку")) {
		t.Fatal("support group reply to prompt with text must be allowed")
	}
	if !allows(groupPromptReply("/cancel")) {
		t.Fatal("support group /cancel reply to prompt must be allowed")
	}
	for _, command := range privateCommands {
		if command == "/cancel" {
			continue
		}
		if allows(groupPromptReply(command)) {
			t.Fatalf("support group command %q reply to prompt must be ignored", command)
		}
	}
	if allows(groupPromptReply("/cancel@UnderMineBot extra")) {
		// Command with mention and payload is still /cancel and should be allowed.
	} else {
		t.Fatal("support group /cancel@bot reply to prompt must be allowed")
	}

	groupCallback := func(data string) *models.Update {
		cb := callbackUpdate(data)
		cb.CallbackQuery.Message.Message.Chat = models.Chat{ID: supportGroupID, Type: models.ChatTypeSupergroup}
		return cb
	}
	for _, data := range []string{"sup:adm:reply:42", "sup:adm:close:7"} {
		if !allows(groupCallback(data)) {
			t.Fatalf("support group admin callback %q must be allowed", data)
		}
	}
	for _, data := range []string{
		"sup:adm:reply:0", "sup:adm:reply:abc", "sup:adm:reply:42:extra",
		"sup:adm:unknown:42", "sup:start", "sup:cancel", "sup:append:42",
		"dl:open", "profile:open", "servers:open", "notify:open", "unlink:ask",
		"adm:menu", "adm:rep:list:new:1",
		"app:list", "app:open:2", "app:ans:0:1", "app:submit",
	} {
		if allows(groupCallback(data)) {
			t.Fatalf("support group callback %q must be ignored", data)
		}
	}

	foreignPromptReply := groupPromptReply("Ответ игроку")
	foreignPromptReply.Message.Chat = models.Chat{ID: foreignGroupID, Type: models.ChatTypeSupergroup}
	if allows(foreignPromptReply) {
		t.Fatal("foreign group reply to prompt must be ignored")
	}
	foreignPromptCancel := groupPromptReply("/cancel")
	foreignPromptCancel.Message.Chat = models.Chat{ID: foreignGroupID, Type: models.ChatTypeSupergroup}
	if allows(foreignPromptCancel) {
		t.Fatal("foreign group /cancel reply to prompt must be ignored")
	}
	foreignCallback := groupCallback("sup:adm:reply:42")
	foreignCallback.CallbackQuery.Message.Message.Chat = models.Chat{ID: foreignGroupID, Type: models.ChatTypeSupergroup}
	if allows(foreignCallback) {
		t.Fatal("foreign group admin callback must be ignored")
	}

	disabledGroups := ChatScopeGuard(discardLogger(), 0, selfBotID)(func(context.Context, *bot.Bot, *models.Update) {
		called++
	})
	before := called
	disabledGroups(context.Background(), nil, groupPromptReply("Ответ игроку"))
	if called != before {
		t.Fatal("support group must be ignored while SUPPORT_GROUP_ID is 0")
	}
}

func TestLoggingUsesBoundedLabelsForAllCommands(t *testing.T) {
	t.Parallel()

	tests := []struct {
		text      string
		wantLog   string
		forbidden string
	}{
		{"/start", "command=/start", ""},
		{"/start link_super-secret", "command=\"/start [redacted]\"", "super-secret"},
		{"/servers", "command=/servers", ""},
		{"/settings", "command=/settings", ""},
		{"/unlink", "command=/unlink", ""},
		{"/user secret_player", "command=/user", "secret_player"},
		{"/reports", "command=/reports", ""},
		{"/chat", "command=/chat", ""},
		{"/maintenance", "command=/maintenance", ""},
		{"/cancel", "command=/cancel", ""},
		{"/download", "command=/download", ""},
		{"/apply", "command=/apply", ""},
		{"/support", "command=/support", ""},
		{"/profile", "command=/profile", ""},
		{"/admin", "command=/admin", ""},
		{"/help", "command=/help", ""},
		{"/unknown secret", "command=unknown", "secret"},
		{"plain secret text", "command=text", "secret"},
	}
	for _, test := range tests {
		var buffer bytes.Buffer
		logger := slog.New(slog.NewTextHandler(&buffer, &slog.HandlerOptions{Level: slog.LevelDebug}))
		wrapped := Logging(logger)(func(context.Context, *bot.Bot, *models.Update) {})
		wrapped(context.Background(), nil, privateUpdate(test.text))
		logs := buffer.String()
		if !strings.Contains(logs, test.wantLog) {
			t.Fatalf("logs for %q missing %q: %s", test.text, test.wantLog, logs)
		}
		if test.forbidden != "" && strings.Contains(logs, test.forbidden) {
			t.Fatalf("logs for %q leaked %q: %s", test.text, test.forbidden, logs)
		}
	}
}

func TestRateLimitCommandMetricUsesBoundedLabels(t *testing.T) {
	t.Parallel()

	collector := metrics.New()
	limiter := NewRateLimiter(1, time.Minute)
	wrapped := UserRateLimit(limiter, slog.New(slog.NewTextHandler(io.Discard, nil)), collector)(
		func(context.Context, *bot.Bot, *models.Update) {},
	)
	wrapped(context.Background(), nil, privateUpdate("/reports"))
	wrapped(context.Background(), nil, privateUpdate("/reports"))

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	body := recorder.Body.String()
	if !strings.Contains(body, `command="reports",result="rate_limited"`) {
		t.Fatalf("rate-limited command metric missing bounded reports label:\n%s", body)
	}
	if strings.Contains(body, `command="unknown",result="rate_limited"`) {
		t.Fatalf("reports command was mislabeled as unknown:\n%s", body)
	}
}
