package handlers

import (
	"context"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

const helpMessage = "Команды:\n" +
	"/download — скачать клиент\n" +
	"/servers — статус игровых серверов\n" +
	"/profile — профиль\n" +
	"/settings — настройка уведомлений\n" +
	"/support — обратиться в техподдержку\n" +
	"/apply — подать заявку на участие\n" +
	"/survey — пройти опрос\n" +
	"/unlink — отвязать Telegram\n" +
	"/start — подтверждение аккаунта\n" +
	"/help — справка\n\n" +
	"Для подтверждения аккаунта отправьте команду /start link_…, полученную при авторизации.\n\n" +
	"Команды работают только в личных сообщениях."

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

	h.send(ctx, message.Chat.ID, helpMessage, commandHelp, "success")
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

	const text = "Неизвестная команда.\n\n" +
		"Доступные команды: /download, /servers, /profile, /settings, /support, /apply, /survey, /unlink, /start, /help."

	h.send(ctx, message.Chat.ID, text, commandUnknown, "user_error")
}
