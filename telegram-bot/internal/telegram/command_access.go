package telegram

import (
	"context"
	"log/slog"
	"strings"
	"sync"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/telegram/handlers"
)

const commandAccessDeniedText = "Команда недоступна для вашей роли."

type commandAccessProvider interface {
	GetTelegramCommandAccess(ctx context.Context, telegramID int64) (*api.TelegramCommandAccess, error)
}

type commandMenuSyncer interface {
	SyncCommandMenuForPolicy(ctx context.Context, chatID, userID int64, disabled map[string]struct{})
}

type commandAccessEntry struct {
	role     string
	disabled map[string]struct{}
	expires  time.Time
}

type commandAccessCache struct {
	api         commandAccessProvider
	ttl         time.Duration
	now         func() time.Time
	mu          sync.Mutex
	entries     map[int64]commandAccessEntry
	lastCleanup time.Time
}

func newCommandAccessCache(apiClient commandAccessProvider, ttl time.Duration) *commandAccessCache {
	if ttl <= 0 {
		ttl = 30 * time.Second
	}
	return &commandAccessCache{
		api:     apiClient,
		ttl:     ttl,
		now:     time.Now,
		entries: make(map[int64]commandAccessEntry),
	}
}

func (c *commandAccessCache) get(ctx context.Context, telegramID int64) (commandAccessEntry, error) {
	now := c.now()

	c.mu.Lock()
	entry, ok := c.entries[telegramID]
	if ok && now.Before(entry.expires) {
		c.mu.Unlock()
		return entry, nil
	}
	c.mu.Unlock()

	if c.api == nil {
		return commandAccessEntry{}, nil
	}

	access, err := c.api.GetTelegramCommandAccess(ctx, telegramID)
	if err != nil {
		// Keep the bot usable if the internal API is temporarily unavailable. Commands
		// that perform sensitive actions still enforce permissions on the API side.
		if ok {
			return entry, nil
		}
		return commandAccessEntry{}, err
	}

	next := commandAccessEntry{
		role:     "user",
		disabled: make(map[string]struct{}),
		expires:  now.Add(c.ttl),
	}
	if access != nil {
		if role := strings.ToLower(strings.TrimSpace(access.Role)); role != "" {
			next.role = role
		}
		for _, command := range access.DisabledCommands {
			key := strings.ToLower(strings.TrimSpace(command))
			if key != "" {
				next.disabled[key] = struct{}{}
			}
		}
	}

	c.mu.Lock()
	c.entries[telegramID] = next
	c.cleanupLocked(now)
	c.mu.Unlock()
	return next, nil
}

func (c *commandAccessCache) cleanupLocked(now time.Time) {
	if !c.lastCleanup.IsZero() && now.Sub(c.lastCleanup) < c.ttl {
		return
	}
	for id, entry := range c.entries {
		if now.After(entry.expires) {
			delete(c.entries, id)
		}
	}
	c.lastCleanup = now
}

// CommandAccessGuard enforces the per-role bot command switches configured in the API admin
// panel. The API call is cached per Telegram account; failures fall back to existing behavior.
func CommandAccessGuard(
	apiClient commandAccessProvider,
	menuSync commandMenuSyncer,
	logger *slog.Logger,
	ttl time.Duration,
) bot.Middleware {
	if logger == nil {
		logger = slog.Default()
	}
	cache := newCommandAccessCache(apiClient, ttl)

	return func(next bot.HandlerFunc) bot.HandlerFunc {
		return func(ctx context.Context, b *bot.Bot, update *models.Update) {
			if update == nil || update.EffectiveUser() == nil {
				next(ctx, b, update)
				return
			}

			commands := commandKeysForUpdate(update)
			if len(commands) == 0 {
				next(ctx, b, update)
				return
			}

			entry, err := cache.get(ctx, update.EffectiveUser().ID)
			if err != nil {
				logger.WarnContext(ctx, "telegram command access lookup failed",
					"telegram_id", update.EffectiveUser().ID,
					"command", strings.Join(commands, "|"),
					"error", err,
				)
				next(ctx, b, update)
				return
			}
			if menuSync != nil {
				if chatType, chatID, ok := updateChat(update); ok &&
					chatType == models.ChatTypePrivate && chatID > 0 {
					menuSync.SyncCommandMenuForPolicy(
						ctx,
						chatID,
						update.EffectiveUser().ID,
						entry.disabled,
					)
				}
			}

			// Application callbacks belong to both /apply and /survey: disabling only one
			// command must not break an already opened questionnaire from the other entry.
			blocked := true
			for _, command := range commands {
				if _, disabled := entry.disabled[command]; !disabled {
					blocked = false
					break
				}
			}
			if !blocked {
				next(ctx, b, update)
				return
			}

			logger.InfoContext(ctx, "telegram command blocked by role policy",
				"telegram_id", update.EffectiveUser().ID,
				"command", strings.Join(commands, "|"),
				"role", entry.role,
			)
			if b == nil {
				return
			}

			if update.CallbackQuery != nil {
				if _, err := b.AnswerCallbackQuery(ctx, &bot.AnswerCallbackQueryParams{
					CallbackQueryID: update.CallbackQuery.ID,
					Text:            commandAccessDeniedText,
					ShowAlert:       true,
				}); err != nil {
					logger.WarnContext(ctx, "failed to answer blocked callback query",
						"error", err,
					)
				}
				return
			}

			if update.Message != nil {
				if _, err := b.SendMessage(ctx, &bot.SendMessageParams{
					ChatID: update.Message.Chat.ID,
					Text:   commandAccessDeniedText,
				}); err != nil {
					logger.WarnContext(ctx, "failed to send command access denial",
						"error", err,
					)
				}
			}
		}
	}
}

func commandKeyForUpdate(update *models.Update) string {
	keys := commandKeysForUpdate(update)
	if len(keys) == 0 {
		return ""
	}
	return keys[0]
}

func commandKeysForUpdate(update *models.Update) []string {
	if update == nil {
		return nil
	}
	if update.Message != nil {
		if key := commandKeyForMessage(update.Message.Text); key != "" {
			return []string{key}
		}
		return nil
	}
	if update.CallbackQuery != nil {
		if route, ok := ParseCallbackRoute(update.CallbackQuery.Data); ok && route.Module == "app" {
			return []string{"apply", "survey"}
		}
		if key := commandKeyForCallback(update.CallbackQuery.Data); key != "" {
			return []string{key}
		}
	}
	return nil
}

func commandKeyForMessage(text string) string {
	text = strings.TrimSpace(text)
	if !strings.HasPrefix(text, "/") {
		return ""
	}
	if index := strings.IndexAny(text, " \t\r\n"); index >= 0 {
		text = text[:index]
	}
	command := strings.TrimPrefix(strings.SplitN(text, "@", 2)[0], "/")
	command = strings.ToLower(command)
	if !handlers.IsManageableCommand(command) {
		return ""
	}
	return command
}

func commandKeyForCallback(data string) string {
	route, ok := ParseCallbackRoute(data)
	if !ok {
		return ""
	}

	switch route.Module {
	case "dl":
		return "download"
	case "servers":
		if route.Arg == "" && (route.Action == "open" || route.Action == "refresh") {
			return "servers"
		}
	case "profile":
		if route.Arg == "" && route.Action == "open" {
			return "profile"
		}
	case "notify":
		return "settings"
	case "unlink":
		return "unlink"
	case "sup":
		return "support"
	case "app":
		return "apply"
	case "adm":
		switch route.Action {
		case "rep":
			return "reports"
		case "usr", "ban", "fsm":
			return "user"
		case "chat":
			return "chat"
		case "mnt":
			return "maintenance"
		default:
			return "admin"
		}
	}
	return ""
}
