package handlers

import (
	"context"
	"fmt"
	"html"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"
)

// Profile handles /profile.
func (h *Handler) Profile(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, _ := parseCommand(message.Text)
	if command != "/profile" {
		h.Default(ctx, nil, update)
		return
	}

	profile, err := h.api.GetUserByTelegramID(ctx, message.From.ID)
	if err != nil {
		h.logAPIError(ctx, commandProfile, err)

		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			h.send(ctx, message.Chat.ID,
				startUnlinkedMessage,
				commandProfile, "user_error")
		case isMaintenance(err):
			h.send(ctx, message.Chat.ID, maintenanceMessage, commandProfile, "api_error")
		default:
			h.send(ctx, message.Chat.ID, temporaryMessage, commandProfile, "api_error")
		}
		return
	}

	if profile == nil {
		h.logger.ErrorContext(ctx, "under mine api returned an empty profile", "command", commandProfile)
		h.send(ctx, message.Chat.ID, temporaryMessage, commandProfile, "api_error")
		return
	}

	status := "Активен"
	if profile.IsBanned {
		reason := "не указана"
		if profile.BanReason != nil && strings.TrimSpace(*profile.BanReason) != "" {
			reason = html.EscapeString(*profile.BanReason)
		}

		expires := "навсегда"
		if profile.BanExpiresAt != nil {
			expires = "до " + formatDate(profile.BanExpiresAt)
		}

		status = fmt.Sprintf(
			"Заблокирован\nПричина: %s\nБлокировка: %s",
			reason,
			expires,
		)
	}

	text := fmt.Sprintf(
		"Профиль\n\n"+
			"Ник: %s\n"+
			"Роль: %s\n"+
			"Время в игре: %s\n"+
			"Убийства: %d\n"+
			"Смерти: %d\n"+
			"Telegram привязан: %s\n\n"+
			"Статус: %s",
		escapedName(profile.RealName, profile.Username),
		roleLabel(profile.Role),
		formatPlayTime(profile.Statistics.PlayTime),
		profile.Statistics.Murders,
		profile.Statistics.Deaths,
		formatDate(profile.TelegramLinkedAt),
		status,
	)

	h.sendWithKeyboard(ctx, message.Chat.ID, text, h.supportOnlyKeyboard(), commandProfile, "success")
}
