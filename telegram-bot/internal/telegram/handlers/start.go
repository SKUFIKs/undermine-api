package handlers

import (
	"context"
	"errors"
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
	defer h.SyncCommandMenu(ctx, message.Chat.ID, message.From.ID)

	if payload == "" {
		h.startGreeting(ctx, message)
		return
	}
	if strings.HasPrefix(payload, "apply_") {
		result := h.startApplyDeepLinkResult(ctx, message.From.ID, payload)
		h.observeApplication("open", result.Result)
		h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandStart, result.Result)
		return
	}

	h.startLink(ctx, message, payload)
}

func (h *Handler) startGreeting(ctx context.Context, message *models.Message) {
	showRecruitment, showSurvey := h.applicationEntryVisibility(ctx, message.From.ID)
	profile, err := h.api.GetUserByTelegramID(ctx, message.From.ID)
	if err != nil {
		h.logAPIError(ctx, commandStart, err)

		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			h.sendWithKeyboard(ctx, message.Chat.ID, startUnlinkedMessage,
				h.startKeyboard(ctx, message.From.ID, false, showRecruitment, showSurvey),
				commandStart, "user_error")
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

	var commandLines []string
	for _, command := range h.visibleCommandKeys(ctx, message.From.ID, false) {
		if line := commandDescription(command); line != "" {
			commandLines = append(commandLines, line)
		}
	}
	text := fmt.Sprintf(
		"Telegram привязан к аккаунту %s.\n\nКоманды:\n%s",
		escapedName(profile.RealName, profile.Username),
		strings.Join(commandLines, "\n"),
	)

	h.sendWithKeyboard(
		ctx,
		message.Chat.ID,
		text,
		h.startKeyboard(ctx, message.From.ID, true, showRecruitment, showSurvey),
		commandStart,
		"success",
	)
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
		case isAPIErrorCode(err, "ACCESS_GATE_REQUIRED"):
			gateMessage := "Доступ к проекту ограничен."
			var apiErr *api.APIError
			if errors.As(err, &apiErr) && strings.TrimSpace(apiErr.Message) != "" {
				gateMessage = apiErr.Message
			}
			var buttons [][]models.InlineKeyboardButton
			for _, entry := range h.applicationEntryButtons(ctx, message.From.ID) {
				buttons = append(buttons, []models.InlineKeyboardButton{entry})
			}
			var keyboard *models.InlineKeyboardMarkup
			if len(buttons) > 0 {
				keyboard = &models.InlineKeyboardMarkup{InlineKeyboard: buttons}
			}
			h.sendWithKeyboard(ctx, message.Chat.ID,
				html.EscapeString(gateMessage),
				keyboard, commandStart, "user_error")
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
