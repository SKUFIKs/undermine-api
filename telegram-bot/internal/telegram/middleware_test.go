package telegram

import (
	"bytes"
	"context"
	"io"
	"log/slog"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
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

func TestPrivateChatOnly(t *testing.T) {
	t.Parallel()

	called := false
	middleware := PrivateChatOnly(discardLogger())
	next := func(context.Context, *bot.Bot, *models.Update) {
		called = true
	}
	wrapped := middleware(next)

	groupUpdate := privateUpdate("/start link_token")
	groupUpdate.Message.Chat.Type = models.ChatTypeGroup
	wrapped(context.Background(), nil, groupUpdate)
	if called {
		t.Fatal("group update must be ignored")
	}

	wrapped(context.Background(), nil, privateUpdate("/start"))
	if !called {
		t.Fatal("private update must reach the handler")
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
