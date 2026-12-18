package handlers

import (
	"context"
	"errors"
	"fmt"
	"html"
	"strings"
	"time"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/tz"
)

const (
	supportStatusOpen     = "open"
	supportStatusAnswered = "answered"
	supportStatusClosed   = "closed"

	supportPromptMarker = "напишите ответ на это сообщение"
)

// BuildSupportPromptText creates the unique ForceReply prompt text parsed statelessly.
func BuildSupportPromptText(ticketID int) string {
	return fmt.Sprintf(
		"Напишите ответ на это сообщение — он будет отправлен игроку по обращению #%d.\n(Отмена: /cancel)",
		ticketID)
}

// ParseSupportPromptTicketID extracts the ticket id from our unique prompt text. Card
// messages contain "#id" too, but never the marker phrase, so replies to cards are ignored.
func ParseSupportPromptTicketID(text string) (int, bool) {
	if !strings.Contains(strings.ToLower(text), supportPromptMarker) {
		return 0, false
	}
	match := supportPromptTicketPattern.FindStringSubmatch(text)
	if len(match) != 2 {
		return 0, false
	}
	value := 0
	for _, ch := range match[1] {
		value = value*10 + int(ch-'0')
		if value > 2_000_000_000 {
			return 0, false
		}
	}
	return value, value > 0
}

// HandleSupportAdminCallback serves sup:adm:reply:<id> and sup:adm:close:<id> in the group.
func (h *Handler) HandleSupportAdminCallback(
	ctx context.Context,
	chatID int64,
	cardMessageID int,
	actorTelegramID int64,
	action string,
	arg string,
) CallbackResult {
	if !h.supportEnabled() {
		return CallbackResult{AnswerText: supportUnavailableMessage, Alert: true, Result: "user_error", SkipEdit: true}
	}
	if chatID != h.supportGroupID {
		return CallbackResult{AnswerText: "Действие недоступно.", Alert: true, Result: "user_error", SkipEdit: true}
	}

	ticketID, ok := parseTicketIDArg(arg)
	if !ok {
		return CallbackResult{AnswerText: "Некорректный номер обращения.", Alert: true, Result: "user_error", SkipEdit: true}
	}
	_ = cardMessageID

	switch action {
	case "reply":
		return h.supportAdminReplyPrompt(ctx, ticketID, actorTelegramID)
	case "close":
		return h.supportAdminClose(ctx, ticketID, actorTelegramID)
	default:
		return CallbackResult{AnswerText: "Неизвестное действие.", Alert: true, Result: "user_error", SkipEdit: true}
	}
}

func (h *Handler) supportAdminReplyPrompt(ctx context.Context, ticketID int, actorTelegramID int64) CallbackResult {
	// Server-side permission check before sending anything into the group.
	ticket, err := h.api.GetSupportTicket(ctx, ticketID, actorTelegramID)
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		return CallbackResult{
			AnswerText: supportAdminErrorMessage(err),
			Alert:      true,
			Result:     supportAdminErrorResult(err),
			SkipEdit:   true,
		}
	}
	if ticket == nil {
		return CallbackResult{AnswerText: supportTemporaryMessage, Alert: true, Result: "api_error", SkipEdit: true}
	}
	if ticket.Status == supportStatusClosed {
		return CallbackResult{AnswerText: fmt.Sprintf("Обращение #%d уже закрыто.", ticketID), Alert: true, Result: "user_error", SkipEdit: true}
	}

	options := SupportMessageOptions{
		ThreadID:   int(h.supportThreadID),
		ForceReply: true,
	}
	if ticket.GroupMessageID != nil && *ticket.GroupMessageID > 0 {
		options.ReplyToMessageID = *ticket.GroupMessageID
	}

	promptID, err := h.messenger.SendMessageWithOptions(ctx, h.supportGroupID,
		BuildSupportPromptText(ticketID), options)
	if err != nil {
		h.logger.ErrorContext(ctx, "failed to send support ForceReply prompt",
			"ticket_id", ticketID,
			"error", supportTelegramError(err),
		)
		return CallbackResult{AnswerText: "Не удалось отправить запрос в группу.", Alert: true, Result: "api_error", SkipEdit: true}
	}

	if promptID > 0 {
		h.supportState.setPrompt(promptID, ticketID, actorTelegramID, h.supportFSMTTL, time.Now())
	}
	return CallbackResult{
		AnswerText: "Напишите ответ на сообщение с запросом.",
		Result:     "success",
		SkipEdit:   true,
	}
}

func (h *Handler) supportAdminClose(ctx context.Context, ticketID int, actorTelegramID int64) CallbackResult {
	response, err := h.api.CloseSupportTicket(ctx, ticketID, actorTelegramID)
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		h.observeSupport("close", "api_error")
		return CallbackResult{
			AnswerText: supportAdminErrorMessage(err),
			Alert:      true,
			Result:     supportAdminErrorResult(err),
			SkipEdit:   true,
		}
	}
	if response == nil {
		return CallbackResult{AnswerText: supportTemporaryMessage, Alert: true, Result: "api_error", SkipEdit: true}
	}

	notice := fmt.Sprintf(
		"Обращение #%d закрыто. Если возникнет новая проблема, создайте новое обращение через /support.",
		ticketID)
	if _, err := h.messenger.SendMessageWithOptions(ctx, response.UserTelegramID, notice, SupportMessageOptions{}); err != nil {
		h.logger.WarnContext(ctx, "failed to notify player about support ticket close",
			"ticket_id", ticketID,
			"error", supportTelegramError(err),
		)
	}

	h.refreshSupportCard(ctx, ticketID, actorTelegramID)
	h.observeSupport("close", "success")
	return CallbackResult{
		AnswerText: fmt.Sprintf("Обращение #%d закрыто.", ticketID),
		Result:     "success",
		SkipEdit:   true,
	}
}

func (h *Handler) handleSupportGroupMessage(ctx context.Context, message *models.Message) {
	if message == nil || message.From == nil {
		return
	}
	replyTo := message.ReplyToMessage
	if replyTo == nil || replyTo.From == nil {
		return
	}
	if h.selfBotID != 0 {
		if replyTo.From.ID != h.selfBotID {
			return
		}
	} else if !replyTo.From.IsBot {
		return
	}

	ticketID, ok := ParseSupportPromptTicketID(replyTo.Text)
	if !ok {
		return
	}

	if command, _ := parseCommand(message.Text); command == "/cancel" {
		h.supportState.clearPrompt(replyTo.ID)
		h.sendGroupPlain(ctx, "Ответ отменён.")
		return
	}

	if prompt, found := h.supportState.getPrompt(replyTo.ID, time.Now()); found {
		if prompt.ticketID != ticketID || prompt.adminID != message.From.ID {
			return
		}
	}

	input, ok := parseSupportInput(message, 1, supportMaxText, true)
	if !ok {
		h.sendGroupPlain(ctx, "Ответ должен содержать текст до 2000 символов или медиафайл с подписью.")
		return
	}

	h.supportState.clearPrompt(replyTo.ID)

	response, err := h.api.AddSupportAdminReply(ctx, ticketID, api.AdminReplySupportTicketRequest{
		ActorTelegramID: message.From.ID,
		MessageText:     input.text,
		HasAttachment:   input.hasAttachment,
	})
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		h.observeSupport("admin_reply", "api_error")
		h.sendGroupPlain(ctx, supportAdminErrorMessage(err))
		return
	}
	if response == nil {
		h.observeSupport("admin_reply", "api_error")
		h.sendGroupPlain(ctx, supportTemporaryMessage)
		return
	}

	_ = h.messenger.DeleteMessage(ctx, h.supportGroupID, replyTo.ID)

	delivery := fmt.Sprintf("Ответ поддержки по обращению #%d", ticketID)
	if strings.TrimSpace(input.text) != "" {
		delivery += "\n\n" + html.EscapeString(strings.TrimSpace(input.text))
	}
	keyboard := singleCallbackKeyboard(
		fmt.Sprintf("Дополнить обращение #%d", ticketID),
		fmt.Sprintf("sup:append:%d", ticketID),
	)

	var deliveryErr error
	if _, deliveryErr = h.messenger.SendMessageWithOptions(
		ctx, response.UserTelegramID, delivery, SupportMessageOptions{Keyboard: keyboard}); deliveryErr == nil && input.attachment != nil {
		caption := strings.TrimSpace(input.text)
		if len([]rune(caption)) > 1024 {
			caption = ""
		} else if caption != "" {
			caption = html.EscapeString(caption)
		}
		if input.attachment.kind == "photo" {
			_, deliveryErr = h.messenger.SendPhoto(ctx, response.UserTelegramID, input.attachment.fileID, caption, SupportMessageOptions{})
		} else {
			_, deliveryErr = h.messenger.SendDocument(ctx, response.UserTelegramID, input.attachment.fileID, caption, SupportMessageOptions{})
		}
	}

	if deliveryErr != nil {
		if isTelegramForbidden(deliveryErr) {
			if _, markErr := h.api.MarkSupportReplyDelivered(ctx, ticketID, response.MessageID, message.From.ID, false); markErr != nil {
				h.logAPIError(ctx, commandSupport, markErr)
			}
			h.observeSupport("admin_reply", "user_blocked")
			h.sendGroupPlain(ctx, fmt.Sprintf(
				"Не удалось доставить ответ по обращению #%d: пользователь заблокировал бота.", ticketID))
		} else {
			h.logger.WarnContext(ctx, "failed to deliver support reply to player",
				"ticket_id", ticketID,
				"error", supportTelegramError(deliveryErr),
			)
			h.observeSupport("admin_reply", "api_error")
			h.sendGroupPlain(ctx, fmt.Sprintf(
				"Не удалось доставить ответ по обращению #%d. Попробуйте позже.", ticketID))
		}
	} else {
		h.observeSupport("admin_reply", "success")
	}

	h.refreshSupportCard(ctx, ticketID, message.From.ID)
}

func (h *Handler) refreshSupportCard(ctx context.Context, ticketID int, actorTelegramID int64) {
	ticket, err := h.api.GetSupportTicket(ctx, ticketID, actorTelegramID)
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		return
	}
	if ticket == nil || ticket.GroupChatID == nil || ticket.GroupMessageID == nil {
		return
	}

	err = h.messenger.EditMessage(
		ctx,
		*ticket.GroupChatID,
		*ticket.GroupMessageID,
		formatSupportCard(ticket, h.location()),
		supportAdminCardKeyboard(ticket.ID, ticket.Status),
	)
	if err != nil && !strings.Contains(strings.ToLower(err.Error()), "message is not modified") {
		h.logger.WarnContext(ctx, "failed to update support ticket card",
			"ticket_id", ticketID,
			"error", supportTelegramError(err),
		)
	}
}

func (h *Handler) sendGroupPlain(ctx context.Context, text string) {
	if !h.supportEnabled() {
		return
	}
	if _, err := h.messenger.SendMessageWithOptions(ctx, h.supportGroupID, text, SupportMessageOptions{
		ThreadID: int(h.supportThreadID),
	}); err != nil {
		h.logger.WarnContext(ctx, "failed to send support group message",
			"error", supportTelegramError(err),
		)
	}
}

func parseTicketIDArg(arg string) (int, bool) {
	value := 0
	trimmed := strings.TrimSpace(arg)
	if trimmed == "" {
		return 0, false
	}
	for _, ch := range trimmed {
		if ch < '0' || ch > '9' {
			return 0, false
		}
		value = value*10 + int(ch-'0')
		if value > 2_000_000_000 {
			return 0, false
		}
	}
	return value, value > 0
}

func supportAdminCardKeyboard(ticketID int, status string) *models.InlineKeyboardMarkup {
	if status == supportStatusClosed {
		return &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{}}
	}
	return &models.InlineKeyboardMarkup{
		InlineKeyboard: [][]models.InlineKeyboardButton{{
			callbackButton("Ответить", fmt.Sprintf("sup:adm:reply:%d", ticketID)),
			callbackButton("Закрыть", fmt.Sprintf("sup:adm:close:%d", ticketID)),
		}},
	}
}

func supportStatusLabel(status string) string {
	switch status {
	case supportStatusAnswered:
		return "Отвечено"
	case supportStatusClosed:
		return "Закрыто"
	default:
		return "Открыто"
	}
}

func supportAdminHeader(status, adminName string) string {
	label := supportStatusLabel(status)
	if status != supportStatusOpen {
		if name := strings.TrimSpace(adminName); name != "" {
			if !strings.HasPrefix(name, "@") {
				name = "@" + name
			}
			label += " · " + html.EscapeString(name)
		}
	}
	return label
}

func renderSupportCard(
	ticketID int,
	status string,
	telegramID int64,
	telegramUsername string,
	createdAt time.Time,
	user api.SupportUserProfile,
	messageText string,
	lastAdminName string,
	lastAdminText string,
	lastDelivered bool,
	locations ...*time.Location,
) string {
	location := time.UTC
	if len(locations) > 0 && locations[0] != nil {
		location = locations[0]
	}

	var b strings.Builder
	fmt.Fprintf(&b, "Обращение #%d [%s]\n\n", ticketID, supportAdminHeader(status, lastAdminName))
	b.WriteString("Пользователь:\n")

	if user.Linked {
		b.WriteString("• Игровой аккаунт: ")
		name := strings.TrimSpace(derefString(user.RealName))
		if name == "" {
			name = strings.TrimSpace(derefString(user.Username))
		}
		if name == "" {
			name = "неизвестно"
		}
		fmt.Fprintf(&b, "%s (ID: %d · %s)\n",
			html.EscapeString(name), derefInt64(user.UserID), supportRoleLabel(derefString(user.Role)))

		if user.IsBanned {
			reason := strings.TrimSpace(derefString(user.BanReason))
			if reason == "" {
				reason = "не указана"
			}
			until := "навсегда"
			if user.BanExpiresAt != nil {
				until = "до " + formatSupportTime(*user.BanExpiresAt, location)
			}
			fmt.Fprintf(&b, "• Статус: ЗАБЛОКИРОВАН (причина: %s, %s)\n",
				html.EscapeString(reason), html.EscapeString(until))
		} else {
			fmt.Fprintf(&b, "• Статус: Активен (время в игре: %s)\n", formatPlayTime(user.PlayTime))
		}
	} else {
		b.WriteString("• Игровой аккаунт: не привязан\n")
	}

	username := strings.TrimSpace(telegramUsername)
	if username != "" {
		if !strings.HasPrefix(username, "@") {
			username = "@" + username
		}
		fmt.Fprintf(&b, "• Telegram: %s (ID: %d)\n", html.EscapeString(username), telegramID)
	} else {
		fmt.Fprintf(&b, "• Telegram: ID: %d\n", telegramID)
	}
	fmt.Fprintf(&b, "• Создано: %s\n", formatSupportTime(createdAt, location))
	fmt.Fprintf(&b, "\nСообщение:\n%s", html.EscapeString(strings.TrimSpace(messageText)))

	if strings.TrimSpace(lastAdminText) != "" {
		b.WriteString("\n\nПоследний ответ")
		if name := strings.TrimSpace(lastAdminName); name != "" {
			if !strings.HasPrefix(name, "@") {
				name = "@" + name
			}
			fmt.Fprintf(&b, " (%s)", html.EscapeString(name))
		}
		fmt.Fprintf(&b, ":\n%s", html.EscapeString(strings.TrimSpace(lastAdminText)))
		if !lastDelivered {
			b.WriteString("\n(не доставлено)")
		}
	}
	return b.String()
}

func formatSupportCard(ticket *api.SupportTicketDetails, locations ...*time.Location) string {
	if ticket == nil {
		return ""
	}
	messageText := ""
	for _, message := range ticket.Messages {
		if message.SenderRole == "user" {
			messageText = message.MessageText
			break
		}
	}
	lastAdminText := ""
	lastDelivered := true
	for i := len(ticket.Messages) - 1; i >= 0; i-- {
		if ticket.Messages[i].SenderRole == "admin" {
			lastAdminText = ticket.Messages[i].MessageText
			lastDelivered = ticket.Messages[i].Delivered
			break
		}
	}
	return renderSupportCard(
		ticket.ID,
		ticket.Status,
		ticket.TelegramID,
		derefString(ticket.TelegramUsername),
		ticket.CreatedAt,
		ticket.User,
		messageText,
		derefString(ticket.LastAdminName),
		lastAdminText,
		lastDelivered,
		locations...,
	)
}

func supportRoleLabel(role string) string {
	switch strings.ToLower(strings.TrimSpace(role)) {
	case "admin":
		return "Администратор"
	case "moderator":
		return "Модератор"
	default:
		return "Игрок"
	}
}

func formatSupportTime(value time.Time, location *time.Location) string {
	if value.IsZero() {
		return "неизвестно"
	}
	return tz.FormatDateTime(value, location)
}

func supportAdminErrorMessage(err error) string {
	switch {
	case isAPIErrorCode(err, "FORBIDDEN"),
		isAPIErrorCode(err, "ACCOUNT_BANNED"),
		isAPIErrorCode(err, "USER_NOT_FOUND"):
		return "Недостаточно прав для работы с обращениями."
	case isAPIErrorCode(err, "TICKET_NOT_FOUND"):
		return "Обращение не найдено."
	case isAPIErrorCode(err, "TICKET_ALREADY_CLOSED"):
		return "Обращение уже закрыто."
	case isMaintenance(err):
		return maintenanceMessage
	default:
		return supportTemporaryMessage
	}
}

func supportAdminErrorResult(err error) string {
	if isMaintenance(err) || apiErrorCode(err) == "INTERNAL_ERROR" || apiErrorCode(err) == "" {
		return "api_error"
	}
	return "user_error"
}

func isTelegramForbidden(err error) bool {
	if err == nil {
		return false
	}
	if errors.Is(err, bot.ErrorForbidden) {
		return true
	}
	text := strings.ToLower(err.Error())
	return strings.Contains(text, "forbidden") || strings.Contains(text, "403")
}

func derefString(value *string) string {
	if value == nil {
		return ""
	}
	return *value
}

func derefInt64(value *int64) int64 {
	if value == nil {
		return 0
	}
	return *value
}
