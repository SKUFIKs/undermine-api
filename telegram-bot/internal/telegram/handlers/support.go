package handlers

import (
	"context"
	"fmt"
	"html"
	"regexp"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	commandSupport = "support"
	commandCancel  = "cancel"

	supportButtonLabel = "Техподдержка"
	supportRetryLabel  = "Проверить снова"
	supportCancelLabel = "Отмена"

	supportUnavailableMessage = "Техподдержка временно недоступна."
	supportDisabledMessage    = "Приём обращений в техподдержку временно закрыт."
	supportTemporaryMessage   = "Не удалось обработать обращение. Попробуйте позже."
	supportFormatHint         = "Опишите проблему текстом от 5 до 2000 символов. Можно прикрепить одно фото или документ до 10 МБ с подписью."
	supportCancelDone         = "Действие отменено."

	supportMinText       = 5
	supportMaxText       = 2000
	supportMaxMediaBytes = 10 * 1024 * 1024
)

var supportPromptTicketPattern = regexp.MustCompile(`#([0-9]{1,9})`)

type supportAttachment struct {
	kind   string
	fileID string
	size   int64
}

type supportInput struct {
	text          string
	hasAttachment bool
	attachment    *supportAttachment
}

func (h *Handler) withSupportButton(
	ctx context.Context,
	userID int64,
	kb *models.InlineKeyboardMarkup,
) *models.InlineKeyboardMarkup {
	if kb == nil || !h.supportEnabled() || !h.commandAllowed(ctx, userID, commandSupport) {
		return kb
	}
	rows := make([][]models.InlineKeyboardButton, 0, len(kb.InlineKeyboard)+1)
	rows = append(rows, kb.InlineKeyboard...)
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton(supportButtonLabel, "sup:start"),
	})
	return &models.InlineKeyboardMarkup{InlineKeyboard: rows}
}

func (h *Handler) supportOnlyKeyboard() *models.InlineKeyboardMarkup {
	if !h.supportEnabled() {
		return nil
	}
	return singleCallbackKeyboard(supportButtonLabel, "sup:start")
}

func (h *Handler) supportMainKeyboard() *models.InlineKeyboardMarkup {
	rows := [][]models.InlineKeyboardButton{{
		callbackButton(downloadButtonLabel, "dl:open"),
	}}
	if h.supportEnabled() {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(supportButtonLabel, "sup:start"),
		})
	}
	return &models.InlineKeyboardMarkup{InlineKeyboard: rows}
}

// Support handles /support.
func (h *Handler) Support(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/support" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}
	h.startSupportFlow(ctx, message)
}

func (h *Handler) startSupportFlow(ctx context.Context, message *models.Message) {
	if !h.supportEnabled() {
		h.send(ctx, message.Chat.ID, supportUnavailableMessage, commandSupport, "user_error")
		return
	}

	result := h.supportStartScreen(ctx, message.From.ID)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandSupport, result.Result)
}

func (h *Handler) supportStartScreen(ctx context.Context, userID int64) CallbackResult {
	if !h.supportEnabled() {
		return CallbackResult{Text: supportUnavailableMessage, Result: "user_error"}
	}
	h.clearAdminFSMForUser(userID)
	h.clearApplicationForOtherFlow(userID)

	status, err := h.api.GetSupportStatus(ctx, userID)
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		if isMaintenance(err) {
			return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
		}
		return CallbackResult{Text: supportTemporaryMessage, Result: "api_error"}
	}
	if status == nil {
		return CallbackResult{Text: supportTemporaryMessage, Result: "api_error"}
	}
	if !status.SupportEnabled {
		return CallbackResult{Text: supportDisabledMessage, Result: "success"}
	}

	if status.OpenTicketID != nil {
		text := fmt.Sprintf(
			"У вас уже есть открытое обращение #%d.\n\nВы можете дополнить его новым сообщением или дождаться ответа поддержки.",
			*status.OpenTicketID)
		keyboard := &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton(fmt.Sprintf("Дополнить обращение #%d", *status.OpenTicketID),
				fmt.Sprintf("sup:append:%d", *status.OpenTicketID))},
			{callbackButton(supportCancelLabel, "sup:cancel")},
		}}
		return CallbackResult{Text: text, Keyboard: keyboard, Result: "success"}
	}

	if status.CooldownSecondsLeft > 0 {
		h.observeSupport("create", "cooldown")
		text := fmt.Sprintf("Новое обращение можно будет создать через %d сек.", status.CooldownSecondsLeft)
		return CallbackResult{
			Text:     text,
			Keyboard: singleCallbackKeyboard(supportCancelLabel, "sup:cancel"),
			Result:   "success",
		}
	}

	h.supportState.setState(userID, supportFSMCreate, 0, h.supportFSMTTL, time.Now())
	return CallbackResult{
		Text: "Обращение в техподдержку UnderMine\n\n" +
			"Опишите вашу проблему одним сообщением (от 5 до 2000 символов).\n" +
			"При необходимости прикрепите скриншот или файл с описанием в подписи.",
		Keyboard: singleCallbackKeyboard(supportCancelLabel, "sup:cancel"),
		Result:   "success",
	}
}

// HandleSupportCallback serves sup:start, sup:append:<id> and sup:cancel in private chats.
func (h *Handler) HandleSupportCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "start":
		return h.supportStartScreen(ctx, userID)
	case "cancel":
		h.supportState.clearState(userID)
		return CallbackResult{Text: supportCancelDone, Result: "success"}
	case "append":
		ticketID, err := strconv.Atoi(strings.TrimSpace(arg))
		if err != nil || ticketID <= 0 {
			return CallbackResult{Text: supportTemporaryMessage, Result: "user_error"}
		}
		if !h.supportEnabled() {
			return CallbackResult{Text: supportUnavailableMessage, Result: "user_error"}
		}
		h.clearAdminFSMForUser(userID)
		h.clearApplicationForOtherFlow(userID)
		h.supportState.setState(userID, supportFSMAppend, ticketID, h.supportFSMTTL, time.Now())
		text := fmt.Sprintf(
			"Дополнение к обращению #%d\n\nОтправьте уточнение одним сообщением (от 5 до 2000 символов).\nПри необходимости прикрепите скриншот или файл с описанием в подписи.",
			ticketID)
		return CallbackResult{
			Text:     text,
			Keyboard: singleCallbackKeyboard(supportCancelLabel, "sup:cancel"),
			Result:   "success",
		}
	}
	return CallbackResult{Text: supportTemporaryMessage, Result: "user_error"}
}

// Cancel handles /cancel in private chats (and in the support group reply flow).
func (h *Handler) Cancel(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/cancel" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type == models.ChatTypePrivate {
		h.clearSupportAdminAndApplicationFSMs(message.From.ID)
		h.send(ctx, message.Chat.ID, supportCancelDone, commandCancel, "success")
		return
	}
	if h.supportEnabled() && message.Chat.ID == h.supportGroupID &&
		message.ReplyToMessage != nil {
		if _, ok := ParseSupportPromptTicketID(message.ReplyToMessage.Text); ok {
			h.supportState.clearPrompt(message.ReplyToMessage.ID)
			h.sendGroupPlain(ctx, supportCancelDone)
		}
	}
}

func (h *Handler) clearAdminFSMForUser(userID int64) {
	if h.adminFSM != nil {
		h.adminFSM.Clear(userID, h.now())
	}
}

// handleSupportMessage returns true when the update belonged to a support flow.
func (h *Handler) handleSupportMessage(ctx context.Context, b *bot.Bot, message *models.Message) bool {
	if h.supportEnabled() && message.Chat.ID == h.supportGroupID {
		h.handleSupportGroupMessage(ctx, message)
		return true
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return false
	}

	state, ok := h.supportState.getState(message.From.ID, time.Now())
	if !ok {
		return false
	}

	if command, _ := parseCommand(message.Text); command == "/cancel" {
		h.clearSupportAdminAndApplicationFSMs(message.From.ID)
		h.send(ctx, message.Chat.ID, supportCancelDone, commandCancel, "success")
		return true
	}

	input, ok := parseSupportInput(message, supportMinText, supportMaxText, false)
	if !ok {
		h.send(ctx, message.Chat.ID, supportFormatHint, commandSupport, "user_error")
		return true
	}

	// Close the FSM before any API call so album parts and repeated sends cannot create duplicates.
	h.supportState.clearState(message.From.ID)

	if state.kind == supportFSMAppend {
		h.appendSupportMessage(ctx, message, state.ticketID, input)
	} else {
		h.createSupportTicket(ctx, b, message, input)
	}
	return true
}

func (h *Handler) createSupportTicket(
	ctx context.Context,
	b *bot.Bot,
	message *models.Message,
	input supportInput,
) {
	response, err := h.api.CreateSupportTicket(ctx, api.CreateSupportTicketRequest{
		TelegramID:       message.From.ID,
		TelegramUsername: message.From.Username,
		MessageText:      input.text,
		HasAttachment:    input.hasAttachment,
	})
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		result := "api_error"
		text := supportTemporaryMessage
		if isMaintenance(err) {
			text = maintenanceMessage
		} else if isAPIErrorCode(err, "SUPPORT_COOLDOWN") {
			result = "cooldown"
			text = "Новое обращение пока создать нельзя. Попробуйте позже."
		} else if isAPIErrorCode(err, "SUPPORT_DISABLED") {
			text = supportDisabledMessage
		} else if isAPIErrorCode(err, "TICKET_ALREADY_OPEN") {
			text = "У вас уже есть открытое обращение. Дополните его из /support."
		}
		h.observeSupport("create", result)
		h.send(ctx, message.Chat.ID, text, commandSupport, result)
		return
	}
	if response == nil || response.TicketID <= 0 {
		h.observeSupport("create", "api_error")
		h.send(ctx, message.Chat.ID, supportTemporaryMessage, commandSupport, "api_error")
		return
	}

	cardText := renderSupportCard(
		response.TicketID,
		response.Status,
		message.From.ID,
		message.From.Username,
		response.CreatedAt,
		response.User,
		input.text,
		"",
		"",
		true,
		h.location(),
	)

	cardID, err := h.messenger.SendMessageWithOptions(ctx, h.supportGroupID, cardText, SupportMessageOptions{
		ThreadID: int(h.supportThreadID),
		Keyboard: supportAdminCardKeyboard(response.TicketID, response.Status),
	})
	if err != nil {
		h.logger.ErrorContext(ctx, "failed to publish support ticket card to support group",
			"ticket_id", response.TicketID,
			"error", supportTelegramError(err),
		)
		h.observeSupport("create", "api_error")
		h.send(ctx, message.Chat.ID, supportUnavailableMessage, commandSupport, "api_error")
		return
	}

	if _, err := h.api.SetSupportGroupMessage(ctx, response.TicketID, h.supportGroupID, cardID); err != nil {
		h.logAPIError(ctx, commandSupport, err)
	}

	if input.attachment != nil {
		h.sendSupportAttachmentToGroup(ctx, cardID, input.attachment, "")
	}

	h.observeSupport("create", "success")
	text := fmt.Sprintf(
		"Обращение #%d отправлено администраторам.\n\nОтвет придёт прямо в этот чат, как только команда рассмотрит сообщение.",
		response.TicketID)
	h.send(ctx, message.Chat.ID, text, commandSupport, "success")
}

func (h *Handler) appendSupportMessage(
	ctx context.Context,
	message *models.Message,
	ticketID int,
	input supportInput,
) {
	response, err := h.api.AppendSupportUserMessage(ctx, ticketID, api.AppendSupportUserMessageRequest{
		TelegramID:    message.From.ID,
		MessageText:   input.text,
		HasAttachment: input.hasAttachment,
	})
	if err != nil {
		h.logAPIError(ctx, commandSupport, err)
		result := "api_error"
		text := supportTemporaryMessage
		switch {
		case isAPIErrorCode(err, "TOO_MANY_CONSECUTIVE_MESSAGES"):
			result = "cooldown"
			text = "Вы отправили слишком много сообщений подряд. Дождитесь ответа администратора."
		case isAPIErrorCode(err, "TICKET_ALREADY_CLOSED"):
			text = fmt.Sprintf("Обращение #%d уже закрыто. Создайте новое через /support.", ticketID)
		case isMaintenance(err):
			text = maintenanceMessage
		}
		h.observeSupport("append", result)
		h.send(ctx, message.Chat.ID, text, commandSupport, result)
		return
	}
	if response == nil {
		h.observeSupport("append", "api_error")
		h.send(ctx, message.Chat.ID, supportTemporaryMessage, commandSupport, "api_error")
		return
	}

	if response.GroupChatID != nil && *response.GroupChatID == h.supportGroupID && response.GroupMessageID != nil {
		replyText := fmt.Sprintf("Дополнение к обращению #%d\n\n%s", ticketID, input.text)
		if _, err := h.messenger.SendMessageWithOptions(ctx, h.supportGroupID, html.EscapeString(replyText),
			SupportMessageOptions{
				ThreadID:         int(h.supportThreadID),
				ReplyToMessageID: *response.GroupMessageID,
			}); err != nil {
			h.logger.WarnContext(ctx, "failed to publish support append to support group",
				"ticket_id", ticketID,
				"error", supportTelegramError(err),
			)
		}
		if input.attachment != nil {
			h.sendSupportAttachmentToGroupWithPrefix(ctx, *response.GroupMessageID, input.attachment, "")
		}
		if response.Ticket != nil {
			cardText := formatSupportCard(response.Ticket, h.location())
			keyboard := supportAdminCardKeyboard(response.Ticket.ID, response.Ticket.Status)
			if err := h.messenger.EditMessage(ctx, h.supportGroupID, *response.GroupMessageID, cardText, keyboard); err != nil &&
				!strings.Contains(strings.ToLower(err.Error()), "message is not modified") {
				h.logger.WarnContext(ctx, "failed to refresh reopened support card",
					"ticket_id", ticketID,
					"error", supportTelegramError(err),
				)
			}
		}
	}

	h.observeSupport("append", "success")
	h.send(ctx, message.Chat.ID, fmt.Sprintf("Дополнение к обращению #%d отправлено.", ticketID), commandSupport, "success")
}

func (h *Handler) sendSupportAttachmentToGroup(ctx context.Context, cardID int, attachment *supportAttachment, caption string) {
	h.sendSupportAttachmentToGroupWithPrefix(ctx, cardID, attachment, caption)
}

func (h *Handler) sendSupportAttachmentToGroupWithPrefix(ctx context.Context, replyTo int, attachment *supportAttachment, caption string) {
	if attachment == nil {
		return
	}
	options := SupportMessageOptions{
		ThreadID:         int(h.supportThreadID),
		ReplyToMessageID: replyTo,
	}
	// Telegram rejects captions longer than 1024 characters on media; the full text was already sent in the card/reply text.
	if utf8.RuneCountInString(caption) > 1024 {
		caption = ""
	} else if caption != "" {
		caption = html.EscapeString(caption)
	}

	var err error
	if attachment.kind == "photo" {
		_, err = h.messenger.SendPhoto(ctx, h.supportGroupID, attachment.fileID, caption, options)
	} else {
		_, err = h.messenger.SendDocument(ctx, h.supportGroupID, attachment.fileID, caption, options)
	}
	if err != nil {
		h.logger.WarnContext(ctx, "failed to send support attachment to support group",
			"reply_to", replyTo,
			"error", supportTelegramError(err),
		)
	}
}

func parseSupportInput(message *models.Message, minText, maxText int, allowEmptyWithMedia bool) (supportInput, bool) {
	if message == nil {
		return supportInput{}, false
	}

	var attachment *supportAttachment
	switch {
	case len(message.Photo) > 0:
		var largest *models.PhotoSize
		for i := range message.Photo {
			candidate := &message.Photo[i]
			if largest == nil || candidate.FileSize > largest.FileSize ||
				(candidate.FileSize == largest.FileSize && candidate.Width*candidate.Height > largest.Width*largest.Height) {
				largest = candidate
			}
		}
		if largest != nil {
			if largest.FileSize > supportMaxMediaBytes {
				return supportInput{}, false
			}
			attachment = &supportAttachment{kind: "photo", fileID: largest.FileID, size: int64(largest.FileSize)}
		}
	case message.Document != nil:
		if message.Document.FileSize > supportMaxMediaBytes {
			return supportInput{}, false
		}
		attachment = &supportAttachment{
			kind:   "document",
			fileID: message.Document.FileID,
			size:   int64(message.Document.FileSize),
		}
	case message.Sticker != nil || message.Voice != nil || message.Video != nil ||
		message.VideoNote != nil || message.Audio != nil || message.Animation != nil:
		return supportInput{}, false
	}

	text := strings.TrimSpace(message.Text)
	if text == "" {
		text = strings.TrimSpace(message.Caption)
	}

	length := utf8.RuneCountInString(text)
	if length > maxText || length < minText {
		if !(allowEmptyWithMedia && attachment != nil && length == 0) {
			return supportInput{}, false
		}
	}

	return supportInput{
		text:          text,
		hasAttachment: attachment != nil,
		attachment:    attachment,
	}, true
}

// Log helpers keep raw message text out of logs; these only log API metadata.
func supportTelegramError(err error) string {
	if err == nil {
		return ""
	}
	return err.Error()
}
