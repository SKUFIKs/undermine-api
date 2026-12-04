package telegram

import (
	"context"
	"fmt"
	"log/slog"
	"math"
	"runtime/debug"
	"strings"
	"sync"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/metrics"
)

// RateLimiter is a small fixed-window limiter keyed by Telegram user ID.
// Old entries are cleaned lazily so an unbounded map cannot grow forever.
type RateLimiter struct {
	mu          sync.Mutex
	limit       int
	window      time.Duration
	buckets     map[int64]*rateBucket
	lastCleanup time.Time
}

type rateBucket struct {
	start time.Time
	count int
}

// NewRateLimiter creates a per-user limiter. Invalid values fall back to one request/minute.
func NewRateLimiter(limit int, window time.Duration) *RateLimiter {
	if limit <= 0 {
		limit = 1
	}
	if window <= 0 {
		window = time.Minute
	}

	return &RateLimiter{
		limit:   limit,
		window:  window,
		buckets: make(map[int64]*rateBucket),
	}
}

// Allow checks the current window for a user.
func (l *RateLimiter) Allow(telegramID int64) (bool, time.Duration) {
	return l.AllowAt(telegramID, time.Now())
}

// AllowAt is the testable variant of Allow.
func (l *RateLimiter) AllowAt(telegramID int64, now time.Time) (bool, time.Duration) {
	l.mu.Lock()
	defer l.mu.Unlock()

	l.cleanupLocked(now)

	bucket, ok := l.buckets[telegramID]
	if !ok || now.Sub(bucket.start) >= l.window {
		l.buckets[telegramID] = &rateBucket{start: now, count: 1}
		return true, 0
	}

	if bucket.count < l.limit {
		bucket.count++
		return true, 0
	}

	retry := l.window - now.Sub(bucket.start)
	if retry < 0 {
		retry = 0
	}

	return false, retry
}

func (l *RateLimiter) cleanupLocked(now time.Time) {
	if !l.lastCleanup.IsZero() && now.Sub(l.lastCleanup) < l.window {
		return
	}

	cutoff := now.Add(-2 * l.window)
	for id, bucket := range l.buckets {
		if bucket.start.Before(cutoff) {
			delete(l.buckets, id)
		}
	}
	l.lastCleanup = now
}

// Recovery catches handler panics, logs the stack and increments the panic metric.
func Recovery(logger *slog.Logger, metric *metrics.Metrics) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			defer func() {
				if recovered := recover(); recovered != nil {
					metric.Panic()
					logger.ErrorContext(ctx, "telegram handler panic",
						"update_id", updateID(update),
						"telegram_id", telegramID(update),
						"panic", recovered,
						"stack", string(debug.Stack()),
					)
				}
			}()

			next(ctx, b, update)
		}
	}
}

// Logging records update duration and command name. Payloads and message text are never logged.
func Logging(logger *slog.Logger) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			started := time.Now()

			defer func() {
				logger.InfoContext(ctx, "telegram update handled",
					"update_id", updateID(update),
					"telegram_id", telegramID(update),
					"command", commandForLog(update),
					"duration_ms", time.Since(started).Milliseconds(),
				)
			}()

			next(ctx, b, update)
		}
	}
}

// PrivateChatOnly ignores groups, supergroups and channels so codes never leak there.
func PrivateChatOnly(logger *slog.Logger) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			if update == nil || update.Message == nil {
				return
			}

			if update.Message.Chat.Type != models.ChatTypePrivate {
				logger.DebugContext(ctx, "ignored non-private telegram update",
					"update_id", update.ID,
					"chat_type", update.Message.Chat.Type,
				)
				return
			}

			next(ctx, b, update)
		}
	}
}

// UserRateLimit applies a per-user fixed-window limit and tells the user when it is exceeded.
func UserRateLimit(
	limiter *RateLimiter,
	logger *slog.Logger,
	metric *metrics.Metrics,
) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			if update == nil || update.Message == nil {
				next(ctx, b, update)
				return
			}

			user := update.EffectiveUser()
			if user == nil {
				next(ctx, b, update)
				return
			}

			allowed, retryAfter := limiter.Allow(user.ID)
			if allowed {
				next(ctx, b, update)
				return
			}

			command := commandForMetric(update)
			metric.Command(command, "rate_limited")

			retrySeconds := int(math.Ceil(retryAfter.Seconds()))
			if retrySeconds < 1 {
				retrySeconds = 1
			}

			logger.WarnContext(ctx, "telegram user rate limited",
				"telegram_id", user.ID,
				"command", command,
				"retry_after_seconds", retrySeconds,
			)

			if b == nil {
				return
			}

			_, err := b.SendMessage(ctx, &bot.SendMessageParams{
				ChatID: update.Message.Chat.ID,
				Text:   fmt.Sprintf("⏳ Слишком много запросов. Попробуйте через %d сек.", retrySeconds),
			})
			if err != nil {
				logger.WarnContext(ctx, "failed to send rate-limit message",
					"telegram_id", user.ID,
					"error", err,
				)
			}
		}
	}
}

func updateID(update *models.Update) int64 {
	if update == nil {
		return 0
	}
	return update.ID
}

func telegramID(update *models.Update) int64 {
	if update == nil {
		return 0
	}
	user := update.EffectiveUser()
	if user == nil {
		return 0
	}
	return user.ID
}

func commandForMetric(update *models.Update) string {
	command, _ := commandAndPayload(update)
	switch command {
	case "/start":
		return "start"
	case "/profile":
		return "profile"
	case "/help":
		return "help"
	default:
		return "unknown"
	}
}

func commandForLog(update *models.Update) string {
	command, payload := commandAndPayload(update)
	switch command {
	case "/start":
		if payload != "" {
			return "/start [redacted]"
		}
		return "/start"
	case "/profile", "/help":
		return command
	case "":
		return "text"
	default:
		// Do not echo arbitrary user text into logs.
		return "unknown"
	}
}

func commandAndPayload(update *models.Update) (string, string) {
	if update == nil || update.Message == nil {
		return "", ""
	}

	text := strings.TrimSpace(update.Message.Text)
	if text == "" {
		return "", ""
	}

	command := text
	payload := ""
	if index := strings.IndexAny(text, " \t\r\n"); index >= 0 {
		command = text[:index]
		payload = strings.TrimSpace(text[index+1:])
	}

	command = strings.SplitN(command, "@", 2)[0]

	if !strings.HasPrefix(command, "/") {
		return "", ""
	}

	return command, payload
}
