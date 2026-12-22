package telegram

import (
	"context"
	"errors"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

type fakeCommandAccessProvider struct {
	access *api.TelegramCommandAccess
	err    error
	calls  int
}

type fakeCommandMenuSyncer struct {
	calls    int
	chatID   int64
	userID   int64
	disabled map[string]struct{}
}

func (f *fakeCommandMenuSyncer) SyncCommandMenuForPolicy(
	_ context.Context,
	chatID, userID int64,
	disabled map[string]struct{},
) {
	f.calls++
	f.chatID = chatID
	f.userID = userID
	f.disabled = disabled
}

func (f *fakeCommandAccessProvider) GetTelegramCommandAccess(
	_ context.Context,
	_ int64,
) (*api.TelegramCommandAccess, error) {
	f.calls++
	return f.access, f.err
}

func TestCommandAccessGuardBlocksDisabledCommandsAndCachesPolicy(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{
			Role:             "user",
			DisabledCommands: []string{"download", "servers"},
		},
	}
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		t.Fatal("disabled command reached the handler")
	})

	wrapped(context.Background(), nil, privateUpdate("/download"))
	wrapped(context.Background(), nil, callbackUpdate("servers:refresh"))
	if provider.calls != 1 {
		t.Fatalf("access lookup calls = %d, want cached single call", provider.calls)
	}
}

func TestCommandAccessGuardAllowsEnabledAndSystemCommands(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{Role: "user", DisabledCommands: []string{"download"}},
	}
	called := 0
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		called++
	})

	wrapped(context.Background(), nil, privateUpdate("/servers"))
	wrapped(context.Background(), nil, privateUpdate("/cancel"))
	wrapped(context.Background(), nil, privateUpdate("plain text"))
	if called != 3 {
		t.Fatalf("allowed updates reached handler %d times, want 3", called)
	}
	if provider.calls != 1 {
		t.Fatalf("access lookup calls = %d, want 1", provider.calls)
	}
}

func TestCommandAccessGuardMapsAdminCallbacksToTheirCommands(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{
			Role:             "moderator",
			DisabledCommands: []string{"reports"},
		},
	}
	called := 0
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		called++
	})

	wrapped(context.Background(), nil, callbackUpdate("adm:rep:list:new:1"))
	if called != 0 {
		t.Fatal("disabled reports command must block report callbacks")
	}

	wrapped(context.Background(), nil, callbackUpdate("adm:menu"))
	if called != 1 {
		t.Fatal("enabled admin menu callback must still reach the handler")
	}
}

func TestCommandAccessGuardMapsApplicationCommandAndCallbacksToApply(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{
			Role:             "user",
			DisabledCommands: []string{"apply", "survey"},
		},
	}
	called := 0
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		called++
	})

	wrapped(context.Background(), nil, privateUpdate("/apply"))
	wrapped(context.Background(), nil, callbackUpdate("app:list"))
	wrapped(context.Background(), nil, callbackUpdate("app:start:7"))
	wrapped(context.Background(), nil, callbackUpdate("app:submit"))
	if called != 0 {
		t.Fatalf("disabled apply and survey commands must block commands and app callbacks, called=%d", called)
	}
}

func TestCommandAccessGuardAllowsAppCallbacksWhenSurveyRemainsEnabled(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{
			Role:             "user",
			DisabledCommands: []string{"apply"},
		},
	}
	called := 0
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		called++
	})

	wrapped(context.Background(), nil, privateUpdate("/apply"))
	if called != 0 {
		t.Fatal("disabled /apply command must still be blocked")
	}
	wrapped(context.Background(), nil, privateUpdate("/survey"))
	wrapped(context.Background(), nil, callbackUpdate("app:list"))
	wrapped(context.Background(), nil, callbackUpdate("app:rat:0:5"))
	if called != 3 {
		t.Fatalf("survey and app callbacks must pass while survey is enabled, called=%d", called)
	}
}

func TestCommandAccessGuardFallsBackWhenPolicyLookupFails(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{err: errors.New("api unavailable")}
	called := 0
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		called++
	})

	wrapped(context.Background(), nil, privateUpdate("/download"))
	if called != 1 {
		t.Fatalf("handler calls = %d, want fail-open 1", called)
	}
}

func TestCommandAccessGuardSendsDenialFeedback(t *testing.T) {
	t.Parallel()

	var sent atomic.Value
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasSuffix(r.URL.Path, "/sendMessage") {
			_ = r.ParseMultipartForm(1 << 20)
			if text := r.FormValue("text"); text != "" {
				sent.Store(text)
			}
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"ok":true,"result":{"message_id":1,"chat":{"id":42,"type":"private"},"date":1,"text":"ok"}}`))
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

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{Role: "user", DisabledCommands: []string{"download"}},
	}
	wrapped := CommandAccessGuard(provider, nil, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		t.Fatal("disabled command reached the handler")
	})
	wrapped(context.Background(), sdkBot, privateUpdate("/download"))

	if got, _ := sent.Load().(string); got != commandAccessDeniedText {
		t.Fatalf("denial text = %q, want %q", got, commandAccessDeniedText)
	}
}

func TestCommandAccessGuardSyncsPrivateMenuBeforeHandling(t *testing.T) {
	t.Parallel()

	provider := &fakeCommandAccessProvider{
		access: &api.TelegramCommandAccess{
			Role:             "user",
			DisabledCommands: []string{"download"},
		},
	}
	syncer := &fakeCommandMenuSyncer{}
	wrapped := CommandAccessGuard(provider, syncer, discardLogger(), 30*time.Second)(func(
		context.Context, *bot.Bot, *models.Update,
	) {
		t.Fatal("disabled command reached the handler")
	})

	wrapped(context.Background(), nil, privateUpdate("/download"))
	if syncer.calls != 1 || syncer.chatID != 42 || syncer.userID != 123 {
		t.Fatalf("menu sync call = %+v", syncer)
	}
	if _, blocked := syncer.disabled["download"]; !blocked {
		t.Fatalf("menu sync disabled set = %+v", syncer.disabled)
	}
}
