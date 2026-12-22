package handlers

import (
	"context"
	"strings"

	"github.com/go-telegram/bot/models"
)

func commandMenuDescription(command string) string {
	switch command {
	case commandDownload:
		return "Скачать клиент"
	case commandApply:
		return "Подать заявку на участие"
	case commandSurvey:
		return "Пройти опрос"
	case commandServers:
		return "Статус серверов"
	case commandProfile:
		return "Профиль игрока"
	case commandSettings:
		return "Настройка уведомлений"
	case commandSupport:
		return "Техподдержка"
	case commandUnlink:
		return "Отвязать Telegram"
	case commandHelp:
		return "Справка по командам"
	default:
		return ""
	}
}

func commandMenuSignature(commands []models.BotCommand) string {
	var builder strings.Builder
	for _, command := range commands {
		builder.WriteString(command.Command)
		builder.WriteByte(':')
		builder.WriteString(command.Description)
		builder.WriteByte('\n')
	}
	return builder.String()
}

// SyncCommandMenu fetches the effective access policy and refreshes the private-chat
// Telegram command menu for one user.
func (h *Handler) SyncCommandMenu(ctx context.Context, chatID, userID int64) {
	disabled, ok := h.commandDisabledSet(ctx, userID)
	if !ok {
		return
	}
	h.syncCommandMenu(ctx, chatID, userID, disabled)
}

// SyncCommandMenuForPolicy refreshes the menu using an already resolved disabled-command
// policy, avoiding a duplicate API request inside the command access middleware.
func (h *Handler) SyncCommandMenuForPolicy(
	ctx context.Context,
	chatID, userID int64,
	disabled map[string]struct{},
) {
	h.syncCommandMenu(ctx, chatID, userID, disabled)
}

func (h *Handler) syncCommandMenu(
	ctx context.Context,
	chatID, userID int64,
	disabled map[string]struct{},
) {
	if h == nil || h.messenger == nil || chatID <= 0 || userID <= 0 {
		return
	}

	availability := h.ApplicationAvailability(ctx)
	keys := h.visibleCommandKeysFor(availability, disabled, false)
	commands := make([]models.BotCommand, 0, len(keys))
	for _, key := range keys {
		if description := commandMenuDescription(key); description != "" {
			commands = append(commands, models.BotCommand{
				Command:     key,
				Description: description,
			})
		}
	}
	signature := commandMenuSignature(commands)

	h.menuMu.Lock()
	if h.knownChats == nil {
		h.knownChats = make(map[int64]int64)
	}
	h.knownChats[chatID] = userID
	if h.menuSignatures == nil {
		h.menuSignatures = make(map[int64]string)
	}
	lastSignature, exists := h.menuSignatures[chatID]
	h.menuMu.Unlock()
	if exists && lastSignature == signature {
		return
	}

	if err := h.messenger.SetMyCommands(ctx, chatID, commands); err != nil {
		if h.logger != nil {
			h.logger.WarnContext(ctx, "failed to update telegram command menu",
				"chat_id", chatID,
				"error", err,
			)
		}
		return
	}

	h.menuMu.Lock()
	h.menuSignatures[chatID] = signature
	h.menuMu.Unlock()
}

// RefreshKnownCommandMenus re-syncs personal command menus after campaign/survey
// availability changes.
func (h *Handler) RefreshKnownCommandMenus(ctx context.Context) {
	if h == nil {
		return
	}
	h.menuMu.Lock()
	chats := make(map[int64]int64, len(h.knownChats))
	for chatID, userID := range h.knownChats {
		chats[chatID] = userID
	}
	h.menuMu.Unlock()
	for chatID, userID := range chats {
		h.SyncCommandMenu(ctx, chatID, userID)
	}
}
