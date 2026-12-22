package handlers

import (
	"context"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

func (h *Handler) visibleCommandKeys(
	ctx context.Context,
	userID int64,
	includeStart bool,
) []string {
	showRecruitment, showSurvey := h.applicationEntryVisibility(ctx, userID)
	var commands []string
	for _, command := range []string{commandDownload, commandServers, commandProfile, commandSettings, commandSupport} {
		if h.commandAllowed(ctx, userID, command) {
			commands = append(commands, command)
		}
	}
	if showRecruitment {
		commands = append(commands, commandApply)
	}
	if showSurvey {
		commands = append(commands, commandSurvey)
	}
	if h.commandAllowed(ctx, userID, commandUnlink) {
		commands = append(commands, commandUnlink)
	}
	if includeStart {
		commands = append(commands, commandStart)
	}
	if h.commandAllowed(ctx, userID, commandHelp) {
		commands = append(commands, commandHelp)
	}
	return commands
}

func commandDescription(command string) string {
	switch command {
	case commandDownload:
		return "/download — скачать клиент"
	case commandServers:
		return "/servers — статус игровых серверов"
	case commandProfile:
		return "/profile — профиль"
	case commandSettings:
		return "/settings — настройка уведомлений"
	case commandSupport:
		return "/support — обратиться в техподдержку"
	case commandApply:
		return "/apply — подать заявку на участие"
	case commandSurvey:
		return "/survey — пройти опрос"
	case commandUnlink:
		return "/unlink — отвязать Telegram"
	case commandStart:
		return "/start — подтверждение аккаунта"
	case commandHelp:
		return "/help — справка"
	default:
		return ""
	}
}

func (h *Handler) helpText(ctx context.Context, userID int64) string {
	lines := []string{"Команды:"}
	for _, command := range h.visibleCommandKeys(ctx, userID, true) {
		if line := commandDescription(command); line != "" {
			lines = append(lines, line)
		}
	}
	lines = append(lines,
		"",
		"Для подтверждения аккаунта отправьте команду /start link_…, полученную при авторизации.",
		"",
		"Команды работают только в личных сообщениях.",
	)
	return strings.Join(lines, "\n")
}

func (h *Handler) availableCommandList(ctx context.Context, userID int64) string {
	keys := h.visibleCommandKeys(ctx, userID, true)
	commands := make([]string, 0, len(keys))
	for _, key := range keys {
		commands = append(commands, "/"+key)
	}
	return strings.Join(commands, ", ")
}

// Help handles /help.
func (h *Handler) Help(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, _ := parseCommand(message.Text)
	if command != "/help" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	h.send(ctx, message.Chat.ID, h.helpText(ctx, message.From.ID), commandHelp, "success")
}

// Default answers unknown commands and plain text without echoing user input.
// A bare link_ token is accepted as well: users often copy the payload from the
// app and send it without the /start prefix.
func (h *Handler) Default(ctx context.Context, b *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	if h.handleApplicationMessage(ctx, b, message) {
		return
	}

	if h.handleAdminFSMMessage(ctx, b, message) {
		return
	}

	if h.handleSupportMessage(ctx, b, message) {
		return
	}

	if strings.HasPrefix(strings.TrimSpace(message.Text), "link_") {
		h.startLink(ctx, message, strings.TrimSpace(message.Text))
		return
	}

	text := "Неизвестная команда.\n\n" +
		"Доступные команды: " + h.availableCommandList(ctx, message.From.ID) + "."

	h.send(ctx, message.Chat.ID, text, commandUnknown, "user_error")
}
