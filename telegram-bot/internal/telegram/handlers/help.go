package handlers

import (
	"context"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

const helpMessage = "🤖 <b>UnderMine Telegram Bot</b>\n\n" +
	"/start — приветствие и привязка аккаунта\n" +
	"/profile — профиль игрока\n" +
	"/help — эта справка\n\n" +
	"Бот используется для подтверждения аккаунта в UnderMine Launcher. " +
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
func (h *Handler) Default(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	const text = "🤔 Неизвестная команда.\n\n" +
		"Доступные команды: /start, /profile, /help."

	h.send(ctx, message.Chat.ID, text, commandUnknown, "user_error")
}
