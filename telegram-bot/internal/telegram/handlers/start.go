package handlers

import (
	"context"
	"fmt"
	"html"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	startUnlinkedMessage = "🔗 Telegram пока не привязан к игровому аккаунту UnderMine.\n\n" +
		"Откройте UnderMine Launcher, перейдите к подтверждению через Telegram и нажмите «Скопировать». Отправьте скопированную команду сюда.\n\n" +
		"Команда начинается с /start link_… — без неё бот не знает, какой аккаунт подтверждать."
	maintenanceMessage = "🛠 Сервер временно на техническом обслуживании. Попробуйте позже."
	temporaryMessage   = "⚠️ Временная ошибка сервера. Попробуйте позже."
)

// Start handles /start and the deep-link payload /start link_<token>.
func (h *Handler) Start(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, payload := parseCommand(message.Text)
	if command != "/start" {
		h.Default(ctx, nil, update)
		return
	}

	if payload == "" {
		h.startGreeting(ctx, message)
		return
	}

	h.startLink(ctx, message, payload)
}

func (h *Handler) startGreeting(ctx context.Context, message *models.Message) {
	profile, err := h.api.GetUserByTelegramID(ctx, message.From.ID)
	if err != nil {
		h.logAPIError(ctx, commandStart, err)

		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			h.send(ctx, message.Chat.ID, startUnlinkedMessage, commandStart, "user_error")
		case isMaintenance(err):
			h.send(ctx, message.Chat.ID, maintenanceMessage, commandStart, "api_error")
		default:
			h.send(ctx, message.Chat.ID, temporaryMessage, commandStart, "api_error")
		}
		return
	}

	if profile == nil {
		h.logger.ErrorContext(ctx, "under mine api returned an empty profile", "command", commandStart)
		h.send(ctx, message.Chat.ID, temporaryMessage, commandStart, "api_error")
		return
	}

	text := fmt.Sprintf(
		"👋 Привет, <b>%s</b>!\n\n"+
			"Telegram уже привязан к аккаунту UnderMine.\n\n"+
			"Доступные команды:\n"+
			"/profile — профиль игрока\n"+
			"/help — справка",
		escapedName(profile.RealName, profile.Username),
	)

	h.send(ctx, message.Chat.ID, text, commandStart, "success")
}

func (h *Handler) startLink(ctx context.Context, message *models.Message, payload string) {
	if !strings.HasPrefix(payload, "link_") {
		h.send(ctx, message.Chat.ID,
			"❌ Ссылка повреждена или устарела. Запросите новую в лаунчере.",
			commandStart, "user_error")
		return
	}

	token := strings.TrimSpace(strings.TrimPrefix(payload, "link_"))
	if token == "" {
		h.send(ctx, message.Chat.ID,
			"❌ Ссылка повреждена или устарела. Запросите новую в лаунчере.",
			commandStart, "user_error")
		return
	}

	response, err := h.api.IssueCode(ctx, api.IssueCodeRequest{
		LinkToken:        token,
		TelegramID:       message.From.ID,
		TelegramUsername: message.From.Username,
	})
	if err != nil {
		h.logAPIError(ctx, commandStart, err)

		switch {
		case isAPIErrorCode(err, "CHALLENGE_NOT_FOUND"), isAPIErrorCode(err, "CHALLENGE_EXPIRED"):
			h.send(ctx, message.Chat.ID,
				"❌ Ссылка недействительна или устарела. Запросите новую в лаунчере.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "CHALLENGE_ALREADY_USED"):
			h.send(ctx, message.Chat.ID,
				"ℹ️ Эта ссылка уже была использована. Запросите новую в лаунчере.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "TELEGRAM_ALREADY_LINKED"):
			h.send(ctx, message.Chat.ID,
				"⚠️ Этот аккаунт Telegram уже привязан к другой учётной записи UnderMine.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "ACCOUNT_ALREADY_LINKED"):
			h.send(ctx, message.Chat.ID,
				"⚠️ К этому игровому аккаунту уже привязан другой Telegram.",
				commandStart, "user_error")
		case isMaintenance(err):
			h.send(ctx, message.Chat.ID, maintenanceMessage, commandStart, "api_error")
		default:
			h.send(ctx, message.Chat.ID, temporaryMessage, commandStart, "api_error")
		}
		return
	}

	if response == nil || strings.TrimSpace(response.Code) == "" {
		h.logger.ErrorContext(ctx, "under mine api returned an empty verification code", "command", commandStart)
		h.send(ctx, message.Chat.ID, temporaryMessage, commandStart, "api_error")
		return
	}

	purpose := "подтверждение аккаунта"
	switch response.Purpose {
	case "register":
		purpose = "регистрация аккаунта"
	case "link":
		purpose = "привязка Telegram к аккаунту"
	}

	text := fmt.Sprintf(
		"🔐 <b>Код подтверждения UnderMine</b>\n\n"+
			"Назначение: %s <b>%s</b>\n"+
			"Код: <code>%s</code>\n"+
			"Действует: %d мин.\n\n"+
			"Введите код в UnderMine Launcher. Никому не передавайте его.",
		purpose,
		escapedName(response.RealName, response.Username),
		html.EscapeString(response.Code),
		minutesUntilExpiry(response.ExpiresInSeconds),
	)

	h.send(ctx, message.Chat.ID, text, commandStart, "success")
}
