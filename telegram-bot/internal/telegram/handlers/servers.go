package handlers

import (
	"context"
	"fmt"
	"html"
	"strings"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

const (
	serversTitle         = "Игровые серверы UnderMine"
	serversEmptyText     = "Сейчас нет доступных игровых серверов."
	serversCooldownText  = "Подождите пару секунд перед следующим обновлением"
	serversPendingStatus = "Ожидает проверки"
	serversOnlineStatus  = "Онлайн"
	serversOfflineStatus = "Оффлайн"
)

// Servers handles /servers (available to linked and unlinked players).
func (h *Handler) Servers(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/servers" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate &&
		message.Chat.Type != models.ChatTypeGroup &&
		message.Chat.Type != models.ChatTypeSupergroup {
		return
	}
	result := h.serversScreen(ctx, message.From.ID, message.Chat.Type == models.ChatTypePrivate)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandServers, result.Result)
	if result.Result == "success" {
		h.syncGroupChatAfterServers(ctx, message)
	}
}

// syncGroupChatAfterServers rediscovers groups the bot was added to before the
// my_chat_member sync existed. Calls are debounced per chat and intentionally best-effort.
func (h *Handler) syncGroupChatAfterServers(ctx context.Context, message *models.Message) {
	if h == nil || message == nil || message.Chat.ID == 0 {
		return
	}
	if message.Chat.Type != models.ChatTypeGroup &&
		message.Chat.Type != models.ChatTypeSupergroup {
		return
	}
	if h.supportGroupID != 0 && message.Chat.ID == h.supportGroupID {
		return
	}
	client, ok := h.api.(groupChatSyncAPI)
	if !ok {
		return
	}

	now := h.now()
	debounce := h.chatSyncDebounce
	if debounce <= 0 {
		debounce = 10 * time.Minute
	}
	h.chatSyncMu.Lock()
	if h.chatSyncSeen == nil {
		h.chatSyncSeen = make(map[int64]time.Time)
	}
	for chatID, seenAt := range h.chatSyncSeen {
		if now.Sub(seenAt) >= debounce {
			delete(h.chatSyncSeen, chatID)
		}
	}
	if seenAt, exists := h.chatSyncSeen[message.Chat.ID]; exists &&
		now.Sub(seenAt) < debounce {
		h.chatSyncMu.Unlock()
		return
	}
	h.chatSyncSeen[message.Chat.ID] = now
	h.chatSyncMu.Unlock()

	var username *string
	if cleaned := strings.TrimPrefix(strings.TrimSpace(message.Chat.Username), "@"); cleaned != "" {
		username = &cleaned
	}
	var threadID *int
	if message.Chat.Type == models.ChatTypeSupergroup && message.MessageThreadID > 0 {
		value := message.MessageThreadID
		threadID = &value
	}
	request := api.TelegramKnownChatSyncRequest{
		ChatID:          message.Chat.ID,
		ChatType:        string(message.Chat.Type),
		Title:           strings.TrimSpace(message.Chat.Title),
		Username:        username,
		BotStatus:       "member",
		DefaultThreadID: threadID,
		IsSupportGroup:  false,
	}
	syncCtx, cancel := context.WithTimeout(context.WithoutCancel(ctx), 5*time.Second)
	defer cancel()
	if _, err := client.SyncChat(syncCtx, request); err != nil {
		h.logger.WarnContext(ctx, "failed to passively sync telegram group from /servers",
			"chat_id", message.Chat.ID,
			"error", err,
		)
	}
}

// HandleServersCallback serves servers:open and servers:refresh.
func (h *Handler) HandleServersCallback(ctx context.Context, userID int64, action string) CallbackResult {
	return h.handleServersCallback(ctx, userID, action, true)
}

// HandleServersGroupCallback serves the group variant of servers:open/refresh. Account
// profile navigation is private-only, so the group keyboard contains just Refresh.
func (h *Handler) HandleServersGroupCallback(ctx context.Context, userID int64, action string) CallbackResult {
	return h.handleServersCallback(ctx, userID, action, false)
}

func (h *Handler) handleServersCallback(
	ctx context.Context,
	userID int64,
	action string,
	includeProfile bool,
) CallbackResult {
	if action == "refresh" && !h.uxState.allowServersRefresh(userID, h.now(), h.serversRefreshCooldown) {
		return CallbackResult{
			SkipEdit:   true,
			AnswerText: serversCooldownText,
			Result:     "cooldown",
		}
	}
	return h.serversScreen(ctx, userID, includeProfile)
}

func (h *Handler) serversScreen(ctx context.Context, userID int64, includeProfile bool) CallbackResult {
	response, err := h.api.GetServers(ctx)
	if err != nil {
		h.logAPIError(ctx, commandServers, err)
		if isMaintenance(err) {
			return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
		}
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	buttons := []models.InlineKeyboardButton{
		callbackButton("Обновить", "servers:refresh"),
	}
	if includeProfile && h.commandAllowed(ctx, userID, commandProfile) {
		buttons = append(buttons, callbackButton("Профиль", "profile:open"))
	}
	keyboard := &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{buttons}}

	if response == nil || len(response.Servers) == 0 {
		return CallbackResult{Text: serversEmptyText, Keyboard: keyboard, Result: "success"}
	}

	var b strings.Builder
	b.WriteString(serversTitle)
	for _, server := range response.Servers {
		name := strings.TrimSpace(server.ServerName)
		status := serversPendingStatus
		if server.LastCheckedAt != nil {
			if server.IsOnline {
				status = serversOnlineStatus
			} else {
				status = serversOfflineStatus
			}
		}

		fmt.Fprintf(&b, "\n\n• <b>%s</b> [%s]\n", html.EscapeString(name), status)

		gameVersion := strings.TrimSpace(server.GameVersion)
		loaderType := strings.TrimSpace(server.LoaderType)
		if gameVersion != "" || loaderType != "" {
			b.WriteString("  Версия: ")
			b.WriteString(html.EscapeString(gameVersion))
			if loaderType != "" {
				b.WriteString(" (")
				b.WriteString(html.EscapeString(loaderType))
				b.WriteString(")")
			}
			b.WriteString("\n")
		}

		if server.LastCheckedAt == nil {
			continue
		}
		if server.IsOnline {
			if server.PlayersOnline != nil && server.PlayersMax != nil {
				fmt.Fprintf(&b, "  Игроки: %d / %d\n", *server.PlayersOnline, *server.PlayersMax)
			}
			var parts []string
			if server.LatencyMs != nil {
				parts = append(parts, fmt.Sprintf("Пинг: %d мс", *server.LatencyMs))
			}
			if server.UptimeSeconds != nil {
				parts = append(parts, "Аптайм: "+formatUptime(*server.UptimeSeconds))
			}
			if len(parts) > 0 {
				b.WriteString("  ")
				b.WriteString(strings.Join(parts, " · "))
				b.WriteString("\n")
			}
		} else {
			fmt.Fprintf(&b, "  Последняя проверка: %s\n", formatUnixTimestamp(*server.LastCheckedAt, h.location()))
		}
	}
	fmt.Fprintf(&b, "\nОбновлено: %s", tz.FormatClock(h.now(), h.location()))

	return CallbackResult{Text: b.String(), Keyboard: keyboard, Result: "success"}
}

func formatUnixTimestamp(seconds int64, location *time.Location) string {
	return tz.FormatDateTime(time.Unix(seconds, 0), location)
}

func formatUptime(seconds int64) string {
	if seconds < 0 {
		seconds = 0
	}
	days := seconds / 86400
	hours := (seconds % 86400) / 3600
	minutes := (seconds % 3600) / 60
	switch {
	case days > 0:
		return fmt.Sprintf("%d д %d ч", days, hours)
	case hours > 0:
		return fmt.Sprintf("%d ч %d мин", hours, minutes)
	case minutes > 0:
		return fmt.Sprintf("%d мин", minutes)
	default:
		return fmt.Sprintf("%d сек", seconds)
	}
}
