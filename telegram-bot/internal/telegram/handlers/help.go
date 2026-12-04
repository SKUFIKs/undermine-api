package handlers

import (
	"context"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

const helpMessage = "🤖 <b>UnderMine Telegram Bot</b>\n\n" +
	"/start — приветствие и подтверждение аккаунта\n" +
	"/profile — профиль игрока\n" +
	"/help — эта справка\n\n" +
	"Для подтверждения аккаунта отправьте команду из UnderMine Launcher: " +
	"<code>/start link_…</code>. Можно отправить и один токен <code>link_…</code>.\n\n" +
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

	h.send(ctx, message.Chat.ID, helpMessage, commandHelp, "success")
}

// Default answers unknown commands and plain text without echoing user input.
// A bare link_ token is accepted as well: users often copy the payload from the
// launcher and send it without the /start prefix.
func (h *Handler) Default(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	if strings.HasPrefix(strings.TrimSpace(message.Text), "link_") {
		h.startLink(ctx, message, strings.TrimSpace(message.Text))
		return
	}

	const text = "🤔 Неизвестная команда.\n\n" +
		"Доступные команды: /start, /profile, /help."

	h.send(ctx, message.Chat.ID, text, commandUnknown, "user_error")
}
