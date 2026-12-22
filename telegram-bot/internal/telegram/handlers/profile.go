package handlers

import (
	"context"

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
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	profile, err := h.api.GetUserByTelegramID(ctx, message.From.ID)
	if err != nil {
		h.logAPIError(ctx, commandProfile, err)

		switch {
		case isAPIErrorCode(err, "USER_NOT_FOUND"):
			h.sendWithKeyboard(ctx, message.Chat.ID,
				startUnlinkedMessage,
				h.unlinkedKeyboard(ctx, message.From.ID), commandProfile, "user_error")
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

	h.sendWithKeyboard(ctx, message.Chat.ID, renderProfileText(profile, h.location()),
		h.profileKeyboard(ctx, message.From.ID, profile), commandProfile, "success")
}
