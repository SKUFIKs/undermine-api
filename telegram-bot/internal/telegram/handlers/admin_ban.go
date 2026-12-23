package handlers

import (
	"context"
	"fmt"
	"io"
	"path/filepath"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	adminMaxEvidenceFiles = 5
	adminMaxEvidenceFile  = 10 * 1024 * 1024
	adminMaxEvidenceTotal = 40 * 1024 * 1024
)

var adminAllowedEvidenceExtensions = map[string]struct{}{
	".png": {}, ".jpg": {}, ".jpeg": {}, ".webp": {}, ".gif": {}, ".bmp": {},
	".pdf": {}, ".txt": {}, ".log": {}, ".json": {}, ".csv": {}, ".zip": {},
	".doc": {}, ".docx": {}, ".mp4": {}, ".webm": {},
}

func adminBanDurationScreen(card *api.AdminUserCard) CallbackResult {
	name := escapedName(card.RealName, card.Username)
	text := fmt.Sprintf(
		"Блокировка игрока <b>%s</b> (ID: %d)\n\nШаг 2 из 5. Выберите срок блокировки:",
		name,
		card.UserID,
	)
	rows := [][]models.InlineKeyboardButton{
		{callbackButton("+1 час", "adm:ban:dur:1h")},
		{callbackButton("+24 часа", "adm:ban:dur:24h")},
		{callbackButton("+7 дней", "adm:ban:dur:7d")},
		{callbackButton("+30 дней", "adm:ban:dur:30d")},
		{callbackButton("Навсегда", "adm:ban:dur:perm")},
		{callbackButton(supportCancelLabel, "adm:fsm:cancel")},
	}
	return CallbackResult{
		Text:     text,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func adminBanDuration(code string, nowUnix int64) (*int64, string, bool) {
	var label string
	var seconds int64
	switch code {
	case "1h":
		label = "+1 час"
		seconds = 3600
	case "24h":
		label = "+24 часа"
		seconds = 24 * 3600
	case "7d":
		label = "+7 дней"
		seconds = 7 * 24 * 3600
	case "30d":
		label = "+30 дней"
		seconds = 30 * 24 * 3600
	case "perm":
		return nil, "Навсегда", true
	default:
		return nil, "", false
	}
	expires := nowUnix + seconds
	return &expires, label, true
}

func adminBanReasonPrompt(state adminFSMState) CallbackResult {
	name := escapeAdminText(state.TargetUsername, 64)
	return CallbackResult{
		Text: fmt.Sprintf(
			"Блокировка игрока <b>%s</b> (ID: %d)\n\nШаг 3 из 5. Отправьте причину блокировки одним сообщением (от 10 до 2000 символов).",
			name,
			state.TargetUserID,
		),
		Keyboard: singleCallbackKeyboard(supportCancelLabel, "adm:fsm:cancel"),
		Result:   "success",
	}
}

func adminEvidenceScreen(state adminFSMState) CallbackResult {
	var total int64
	for _, file := range state.Files {
		total += file.Size
	}
	rows := make([][]models.InlineKeyboardButton, 0, 2)
	if len(state.Files) > 0 {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Готово", "adm:ban:done_files"),
		})
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton(supportCancelLabel, "adm:fsm:cancel"),
	})
	text := fmt.Sprintf(
		"Шаг 4 из 5. Загрузка доказательств\n\n"+
			"Принято файлов: %d из %d (%.1f МБ / %d МБ).\n"+
			"Отправьте ещё файлы или нажмите «Готово».",
		len(state.Files),
		adminMaxEvidenceFiles,
		float64(total)/(1024*1024),
		adminMaxEvidenceTotal/(1024*1024),
	)
	return CallbackResult{
		Text:     text,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func adminBanConfirmScreen(state adminFSMState, location *time.Location) CallbackResult {
	name := escapeAdminText(state.TargetUsername, 64)
	expiry := "навсегда"
	if state.ExpiresAt != nil {
		expiry = formatAdminUnix(*state.ExpiresAt, location)
	}
	var names []string
	var total int64
	for _, file := range state.Files {
		total += file.Size
		names = append(names, escapeAdminText(file.FileName, 128))
	}
	reason := escapeAdminText(state.Reason, 500)
	text := fmt.Sprintf(
		"Подтверждение блокировки\n\n"+
			"• Игрок: %s (ID: %d)\n"+
			"• Срок: %s\n"+
			"• Причина: %s\n"+
			"• Доказательства: %d файла (%s · %.1f МБ)",
		name,
		state.TargetUserID,
		expiry,
		reason,
		len(state.Files),
		strings.Join(names, ", "),
		float64(total)/(1024*1024),
	)
	return CallbackResult{
		Text: text,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton("Подтвердить бан", "adm:ban:confirm")},
			{callbackButton(supportCancelLabel, "adm:fsm:cancel")},
		}},
		Result: "success",
	}
}

func (h *Handler) HandleAdminBanCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	now := h.now()
	switch action {
	case "dur":
		expires, _, ok := adminBanDuration(arg, now.Unix())
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		state, mutated := h.adminFSM.Mutate(userID, now, func(state *adminFSMState) bool {
			if state.Step != adminFSMBanDuration || state.Submitting {
				return false
			}
			state.DurationCode = arg
			state.ExpiresAt = expires
			state.Step = adminFSMBanReason
			return true
		})
		if !mutated {
			return adminExpiredAdminSessionResult()
		}
		return adminBanReasonPrompt(state)

	case "done_files":
		state, mutated := h.adminFSM.Mutate(userID, now, func(state *adminFSMState) bool {
			if state.Step != adminFSMBanFiles || state.Submitting || len(state.Files) == 0 {
				return false
			}
			state.Step = adminFSMBanConfirm
			return true
		})
		if !mutated {
			return CallbackResult{Text: "Сначала загрузите хотя бы один файл доказательств.", Result: "user_error"}
		}
		return adminBanConfirmScreen(state, h.location())

	case "confirm":
		return h.confirmAdminBan(ctx, userID)

	case "cancel":
		h.adminFSM.Clear(userID, now)
		h.supportState.clearState(userID)
		h.clearApplicationFSMForUser(userID)
		return CallbackResult{Text: supportCancelDone, Result: "success"}
	}
	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func (h *Handler) confirmAdminBan(ctx context.Context, userID int64) CallbackResult {
	now := h.now()
	state, ok := h.adminFSM.Mutate(userID, now, func(state *adminFSMState) bool {
		if state.Step != adminFSMBanConfirm || state.Submitting {
			return false
		}
		state.Submitting = true
		return true
	})
	if !ok {
		if current, exists := h.adminFSM.Get(userID, now); exists && current.Submitting {
			return CallbackResult{
				SkipEdit:   true,
				AnswerText: "Бан уже отправляется.",
				Result:     "user_error",
			}
		}
		return adminExpiredAdminSessionResult()
	}

	resetSubmitting := func() {
		_, _ = h.adminFSM.Mutate(userID, h.now(), func(current *adminFSMState) bool {
			if current.Submitting {
				current.Submitting = false
				return true
			}
			return false
		})
	}

	// Any failure of the final submission drops the session and its lock so the gauge and
	// the user return to a clean state and the action can be restarted from the card.
	failBan := func() {
		resetSubmitting()
		h.adminFSM.Clear(userID, h.now())
	}

	if h.files == nil {
		failBan()
		h.observeAdmin("ban", "api_error")
		return CallbackResult{Text: "Не удалось скачать доказательства. Попробуйте позже.", Result: "api_error"}
	}

	uploads := make([]api.EvidenceUpload, 0, len(state.Files))
	for _, file := range state.Files {
		file := file
		uploads = append(uploads, api.EvidenceUpload{
			FileName: file.FileName,
			Size:     file.Size,
			Open: func(downloadCtx context.Context) (io.ReadCloser, error) {
				reader, err := h.files.DownloadFile(downloadCtx, file.FileID, adminMaxEvidenceFile)
				if err != nil {
					return nil, err
				}
				return reader, nil
			},
		})
	}

	response, err := h.api.BanAdminUser(
		ctx, userID, state.TargetUserID, state.Reason, state.ExpiresAt, uploads)
	if err != nil {
		failBan()
		h.observeAdmin("ban", adminFailureMetricResult(err))
		result := h.adminErrorResult(ctx, err)
		return result
	}
	if response == nil || !response.Success {
		failBan()
		h.observeAdmin("ban", "api_error")
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	h.adminFSM.Clear(userID, h.now())
	h.observeAdmin("ban", "success")

	card, getErr := h.api.GetAdminUser(ctx, userID, state.TargetUserID)
	if getErr != nil {
		return CallbackResult{
			Text:       fmt.Sprintf("Игрок <b>%s</b> забанен.", escapedName("", response.Username)),
			Keyboard:   adminBackKeyboard(),
			AnswerText: fmt.Sprintf("Игрок %s забанен.", response.Username),
			Result:     "success",
		}
	}
	if card == nil {
		return CallbackResult{
			Text:       fmt.Sprintf("Игрок <b>%s</b> забанен.", escapedName("", response.Username)),
			Keyboard:   adminBackKeyboard(),
			AnswerText: fmt.Sprintf("Игрок %s забанен.", response.Username),
			Result:     "success",
		}
	}
	screen := renderAdminUserCard(card, h.location())
	screen.AnswerText = fmt.Sprintf("Игрок %s забанен.", response.Username)
	return screen
}

func adminExpiredAdminSessionResult() CallbackResult {
	return CallbackResult{
		Text:   "Сессия истекла или была сброшена, начните действие заново.",
		Result: "user_error",
	}
}

// handleAdminFSMMessage routes private messages into the active admin FSM and returns true
// when the update belonged to an admin flow.
func (h *Handler) handleAdminFSMMessage(
	ctx context.Context,
	_ *bot.Bot,
	message *models.Message,
) bool {
	if message == nil || message.Chat.Type != models.ChatTypePrivate {
		return false
	}
	now := h.now()
	state, ok := h.adminFSM.Get(message.From.ID, now)
	if !ok {
		return false
	}

	if command, _ := parseCommand(message.Text); command == "/cancel" {
		h.adminFSM.Clear(message.From.ID, now)
		h.supportState.clearState(message.From.ID)
		h.clearApplicationFSMForUser(message.From.ID)
		h.send(ctx, message.Chat.ID, supportCancelDone, commandCancel, "success")
		return true
	}

	switch state.Step {
	case adminFSMReportNote:
		h.handleAdminReportNoteMessage(ctx, message, state)
		return true

	case adminFSMReportReply:
		h.handleAdminReportReplyMessage(ctx, message, state)
		return true

	case adminFSMBanDuration:
		h.sendWithKeyboard(ctx, message.Chat.ID,
			"Выберите срок блокировки кнопками ниже.",
			singleCallbackKeyboard(supportCancelLabel, "adm:fsm:cancel"),
			commandAdmin, "user_error")
		return true

	case adminFSMBanReason:
		h.handleAdminBanReasonMessage(ctx, message)
		return true

	case adminFSMBanFiles:
		h.handleAdminBanEvidenceMessage(ctx, message)
		return true

	case adminFSMBanConfirm:
		h.sendWithKeyboard(ctx, message.Chat.ID,
			"Подтвердите бан кнопкой ниже или отмените действие.",
			&models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton("Подтвердить бан", "adm:ban:confirm")},
				{callbackButton(supportCancelLabel, "adm:fsm:cancel")},
			}},
			commandAdmin, "user_error")
		return true
	}
	return true
}

func (h *Handler) handleAdminBanReasonMessage(ctx context.Context, message *models.Message) {
	now := h.now()
	text := strings.TrimSpace(message.Text)
	length := utf8.RuneCountInString(text)
	if message.Photo != nil || message.Document != nil || length < 10 || length > 2000 {
		h.send(ctx, message.Chat.ID,
			"Отправьте причину блокировки текстом (от 10 до 2000 символов).",
			commandAdmin, "user_error")
		return
	}

	state, mutated := h.adminFSM.Mutate(message.From.ID, now, func(state *adminFSMState) bool {
		if state.Step != adminFSMBanReason || state.Submitting {
			return false
		}
		state.Reason = text
		state.Step = adminFSMBanFiles
		return true
	})
	if !mutated {
		h.send(ctx, message.Chat.ID, adminExpiredAdminSessionResult().Text, commandAdmin, "user_error")
		return
	}
	screen := adminEvidenceScreen(state)
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandAdmin, "success")
}

func (h *Handler) handleAdminBanEvidenceMessage(ctx context.Context, message *models.Message) {
	file, valid, reason := parseAdminEvidenceMessage(message)
	if !valid {
		h.send(ctx, message.Chat.ID, reason, commandAdmin, "user_error")
		return
	}

	now := h.now()
	state, mutated := h.adminFSM.Mutate(message.From.ID, now, func(state *adminFSMState) bool {
		if state.Step != adminFSMBanFiles || state.Submitting {
			return false
		}
		for _, existing := range state.Files {
			if existing.FileID == file.FileID {
				return false
			}
		}
		if len(state.Files) >= adminMaxEvidenceFiles {
			return false
		}
		var total int64
		for _, existing := range state.Files {
			total += existing.Size
		}
		if file.Size > adminMaxEvidenceFile || total+file.Size > adminMaxEvidenceTotal {
			return false
		}
		state.Files = append(state.Files, file)
		return true
	})
	if !mutated {
		// Duplicate album updates should keep the current screen; over-limit uploads get a clear error.
		if current, ok := h.adminFSM.Get(message.From.ID, now); ok {
			if len(current.Files) >= adminMaxEvidenceFiles {
				h.send(ctx, message.Chat.ID, "Достигнут лимит 5 файлов доказательств.", commandAdmin, "user_error")
				return
			}
			var total int64
			for _, existing := range current.Files {
				total += existing.Size
			}
			if file.Size > adminMaxEvidenceFile || total+file.Size > adminMaxEvidenceTotal {
				h.send(ctx, message.Chat.ID, "Файл слишком большой: лимит 10 МБ на файл и 40 МБ суммарно.", commandAdmin, "user_error")
				return
			}
			if state.Step != adminFSMBanFiles {
				h.send(ctx, message.Chat.ID, adminExpiredAdminSessionResult().Text, commandAdmin, "user_error")
				return
			}
			screen := adminEvidenceScreen(current)
			h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandAdmin, "success")
			return
		}
		h.send(ctx, message.Chat.ID, adminExpiredAdminSessionResult().Text, commandAdmin, "user_error")
		return
	}

	screen := adminEvidenceScreen(state)
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandAdmin, "success")
}

func parseAdminEvidenceMessage(message *models.Message) (adminEvidenceFile, bool, string) {
	if len(message.Photo) > 0 {
		var largest *models.PhotoSize
		for i := range message.Photo {
			candidate := &message.Photo[i]
			if largest == nil || candidate.FileSize > largest.FileSize ||
				(candidate.FileSize == largest.FileSize && candidate.Width*candidate.Height > largest.Width*largest.Height) {
				largest = candidate
			}
		}
		if largest == nil {
			return adminEvidenceFile{}, false, "Не удалось определить файл. Отправьте другое фото."
		}
		if largest.FileSize > adminMaxEvidenceFile {
			return adminEvidenceFile{}, false, "Файл слишком большой: лимит 10 МБ на файл."
		}
		return adminEvidenceFile{
			Kind:     "photo",
			FileID:   largest.FileID,
			FileName: "photo.jpg",
			Size:     int64(largest.FileSize),
		}, true, ""
	}

	if message.Document != nil {
		fileName := strings.TrimSpace(message.Document.FileName)
		extension := strings.ToLower(filepath.Ext(fileName))
		if fileName == "" || extension == "" {
			return adminEvidenceFile{}, false, "У файла должно быть имя и расширение."
		}
		if _, allowed := adminAllowedEvidenceExtensions[extension]; !allowed {
			return adminEvidenceFile{}, false, "Недопустимый формат файла доказательства."
		}
		if message.Document.FileSize > adminMaxEvidenceFile {
			return adminEvidenceFile{}, false, "Файл слишком большой: лимит 10 МБ на файл."
		}
		return adminEvidenceFile{
			Kind:     "document",
			FileID:   message.Document.FileID,
			FileName: fileName,
			Size:     int64(message.Document.FileSize),
		}, true, ""
	}

	if message.Sticker != nil || message.Voice != nil || message.Video != nil ||
		message.VideoNote != nil || message.Audio != nil || message.Animation != nil {
		return adminEvidenceFile{}, false, "Можно загрузить только фото или документ."
	}
	return adminEvidenceFile{}, false, "Отправьте фото или документ с доказательствами (1–5 файлов)."
}
