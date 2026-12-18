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
	startUnlinkedMessage = "Telegram не привязан к аккаунту.\n\n" +
		"Для подтверждения отправьте команду /start link_…, полученную при авторизации."
	maintenanceMessage = "Сервер временно на техническом обслуживании. Попробуйте позже."
	temporaryMessage   = "Временная ошибка сервера. Попробуйте позже."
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
	if message.Chat.Type != models.ChatTypePrivate {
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
			h.sendWithKeyboard(ctx, message.Chat.ID, startUnlinkedMessage,
				h.startKeyboard(false), commandStart, "user_error")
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
		"Telegram привязан к аккаунту %s.\n\n"+
			"Команды:\n"+
			"/download — скачать клиент\n"+
			"/servers — статус серверов\n"+
			"/profile — профиль\n"+
			"/settings — настройка уведомлений\n"+
			"/unlink — отвязать Telegram\n"+
			"/help — справка",
		escapedName(profile.RealName, profile.Username),
	)

	h.sendWithKeyboard(ctx, message.Chat.ID, text, h.startKeyboard(true), commandStart, "success")
}

func (h *Handler) startLink(ctx context.Context, message *models.Message, payload string) {
	if !strings.HasPrefix(payload, "link_") {
		h.send(ctx, message.Chat.ID,
			"Команда недействительна или устарела. Запросите новую.",
			commandStart, "user_error")
		return
	}

	token := strings.TrimSpace(strings.TrimPrefix(payload, "link_"))
	if token == "" {
		h.send(ctx, message.Chat.ID,
			"Команда недействительна или устарела. Запросите новую.",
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
				"Команда недействительна или устарела. Запросите новую.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "CHALLENGE_ALREADY_USED"):
			h.send(ctx, message.Chat.ID,
				"Команда уже использована. Запросите новую.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "TELEGRAM_ALREADY_LINKED"):
			h.send(ctx, message.Chat.ID,
				"Этот Telegram уже привязан к другому аккаунту.",
				commandStart, "user_error")
		case isAPIErrorCode(err, "ACCOUNT_ALREADY_LINKED"):
			h.send(ctx, message.Chat.ID,
				"К аккаунту уже привязан другой Telegram.",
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

	text := fmt.Sprintf(
		"Для подтверждения аккаунта введите код: <code>%s</code>",
		html.EscapeString(response.Code),
	)

	h.send(ctx, message.Chat.ID, text, commandStart, "success")
}
