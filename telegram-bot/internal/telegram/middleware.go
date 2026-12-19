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
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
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

// ChatScopeGuard allows private chats and, once configured, the future support group.
// It handles both message and callback_query updates and safely inspects
// CallbackQuery.Message (including MaybeInaccessibleMessage).
func ChatScopeGuard(logger *slog.Logger, supportGroupID int64, selfBotID int64) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			if update == nil {
				return
			}
			if update.MyChatMember != nil {
				next(ctx, b, update)
				return
			}
			if update.ChatJoinRequest != nil {
				next(ctx, b, update)
				return
			}
			if update.Message == nil && update.CallbackQuery == nil {
				return
			}

			chatType, chatID, ok := updateChat(update)
			if !ok {
				logger.DebugContext(ctx, "ignored telegram update without a chat",
					"update_id", update.ID,
				)
				return
			}

			if chatType == models.ChatTypePrivate {
				if update.CallbackQuery != nil && strings.HasPrefix(update.CallbackQuery.Data, "sup:adm:") {
					logger.DebugContext(ctx, "ignored admin support callback in private chat",
						"update_id", update.ID,
					)
					return
				}
				next(ctx, b, update)
				return
			}

			if supportGroupID != 0 && chatID == supportGroupID &&
				(chatType == models.ChatTypeGroup || chatType == models.ChatTypeSupergroup) {
				if update.CallbackQuery != nil {
					if !isSupportAdminCallbackData(update.CallbackQuery.Data) {
						logger.DebugContext(ctx, "ignored non-admin callback in support group",
							"update_id", update.ID,
							"chat_type", chatType,
						)
						return
					}
					next(ctx, b, update)
					return
				}

				if update.Message != nil && isAllowedSupportGroupMessage(update.Message, selfBotID) {
					next(ctx, b, update)
					return
				}

				logger.DebugContext(ctx, "ignored ordinary message in support group",
					"update_id", update.ID,
					"chat_type", chatType,
					"has_text", strings.TrimSpace(update.Message.Text) != "",
				)
				return
			}

			// Ordinary groups get the public /servers status command and its refresh/open
			// callbacks. Everything else stays private-only to avoid leaking account data.
			if chatType == models.ChatTypeGroup || chatType == models.ChatTypeSupergroup {
				if update.CallbackQuery != nil {
					if isGroupServersCallbackData(update.CallbackQuery.Data) {
						next(ctx, b, update)
						return
					}
					logger.DebugContext(ctx, "ignored non-servers callback in group",
						"update_id", update.ID,
						"chat_type", chatType,
					)
					return
				}

				if update.Message != nil && isGroupServersMessage(update.Message) {
					next(ctx, b, update)
					return
				}

				logger.DebugContext(ctx, "ignored ordinary group message",
					"update_id", update.ID,
					"chat_type", chatType,
				)
				return
			}

			logger.DebugContext(ctx, "ignored telegram update outside allowed chats",
				"update_id", update.ID,
				"chat_type", chatType,
			)
		}
	}
}

func isSupportAdminCallbackData(data string) bool {
	route, ok := ParseCallbackRoute(data)
	if !ok {
		return false
	}
	module, action := route.MetricLabels()
	return module == "sup" && (action == "reply" || action == "close")
}

func isAllowedSupportGroupMessage(message *models.Message, selfBotID int64) bool {
	if message == nil || message.ReplyToMessage == nil {
		return false
	}
	replyTo := message.ReplyToMessage
	if replyTo.From == nil {
		return false
	}
	if selfBotID != 0 {
		if replyTo.From.ID != selfBotID {
			return false
		}
	} else if !replyTo.From.IsBot {
		return false
	}
	// Only replies to our support ForceReply prompt are allowed in the group. Regular
	// commands stay private-only; /cancel is the single exception used to dismiss the prompt.
	if command := supportGroupCommand(message.Text); command != "" && command != "/cancel" {
		return false
	}
	_, ok := handlers.ParseSupportPromptTicketID(replyTo.Text)
	return ok
}

func isGroupServersCallbackData(data string) bool {
	route, ok := ParseCallbackRoute(data)
	if !ok || route.Arg != "" {
		return false
	}
	return route.Module == "servers" && (route.Action == "open" || route.Action == "refresh")
}

func isGroupServersMessage(message *models.Message) bool {
	if message == nil || message.From == nil || message.From.IsBot {
		return false
	}
	return supportGroupCommand(message.Text) == "/servers"
}

func supportGroupCommand(text string) string {
	text = strings.TrimSpace(text)
	if !strings.HasPrefix(text, "/") {
		return ""
	}
	if index := strings.IndexAny(text, " \t\r\n"); index >= 0 {
		text = text[:index]
	}
	command, _, _ := strings.Cut(text, "@")
	return strings.ToLower(command)
}

func updateChat(update *models.Update) (models.ChatType, int64, bool) {
	if update == nil {
		return "", 0, false
	}

	if update.Message != nil {
		return update.Message.Chat.Type, update.Message.Chat.ID, true
	}

	if update.CallbackQuery != nil {
		message := &update.CallbackQuery.Message
		if message.Message != nil {
			return message.Message.Chat.Type, message.Message.Chat.ID, true
		}
		if message.InaccessibleMessage != nil {
			return message.InaccessibleMessage.Chat.Type, message.InaccessibleMessage.Chat.ID, true
		}
	}

	return "", 0, false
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
			if update == nil {
				return
			}

			isCallback := update.CallbackQuery != nil
			if update.Message == nil && !isCallback {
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

			if isCallback {
				route, ok := ParseCallbackRoute(update.CallbackQuery.Data)
				if ok {
					module, action := route.MetricLabels()
					metric.Callback(module, action, "rate_limited")
				} else {
					metric.Callback("unknown", "unknown", "rate_limited")
				}
			} else {
				command := commandForMetric(update)
				metric.Command(command, "rate_limited")
			}

			retrySeconds := int(math.Ceil(retryAfter.Seconds()))
			if retrySeconds < 1 {
				retrySeconds = 1
			}

			logger.WarnContext(ctx, "telegram user rate limited",
				"telegram_id", user.ID,
				"command", commandForLog(update),
				"retry_after_seconds", retrySeconds,
			)

			if b == nil {
				return
			}

			if isCallback {
				_, err := b.AnswerCallbackQuery(ctx, &bot.AnswerCallbackQueryParams{
					CallbackQueryID: update.CallbackQuery.ID,
					Text:            fmt.Sprintf("Слишком много запросов. Попробуйте через %d сек.", retrySeconds),
				})
				if err != nil {
					logger.WarnContext(ctx, "failed to answer rate-limited callback query",
						"telegram_id", user.ID,
						"error", err,
					)
				}
				return
			}

			if update.Message == nil {
				return
			}

			_, err := b.SendMessage(ctx, &bot.SendMessageParams{
				ChatID: update.Message.Chat.ID,
				Text:   fmt.Sprintf("Слишком много запросов. Попробуйте через %d сек.", retrySeconds),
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
	case "/download":
		return "download"
	case "/apply":
		return "apply"
	case "/survey":
		return "survey"
	case "/servers":
		return "servers"
	case "/support":
		return "support"
	case "/profile":
		return "profile"
	case "/settings":
		return "settings"
	case "/unlink":
		return "unlink"
	case "/admin":
		return "admin"
	case "/user":
		return "user"
	case "/reports":
		return "reports"
	case "/chat":
		return "chat"
	case "/maintenance":
		return "maintenance"
	case "/cancel":
		return "cancel"
	case "/help":
		return "help"
	default:
		return "unknown"
	}
}

func commandForLog(update *models.Update) string {
	if update != nil && update.ChatJoinRequest != nil {
		return "chat_join_request"
	}
	if update != nil && update.CallbackQuery != nil {
		route, ok := ParseCallbackRoute(update.CallbackQuery.Data)
		if !ok {
			return "callback:unknown"
		}
		module, action := route.MetricLabels()
		if module == "unknown" || action == "unknown" {
			return "callback:unknown"
		}
		return "callback:" + module + ":" + action
	}

	command, payload := commandAndPayload(update)
	switch command {
	case "/start":
		if payload != "" {
			return "/start [redacted]"
		}
		return "/start"
	case "/download", "/apply", "/survey", "/servers", "/support", "/profile", "/settings", "/unlink",
		"/admin", "/user", "/reports", "/chat", "/maintenance", "/cancel", "/help":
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
