package handlers

import (
	"context"
	"fmt"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const adminReportsPageSize = 5

// Reports handles /reports (hidden from the visible command menu).
func (h *Handler) Reports(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/reports" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	screen := h.adminReportsListScreen(ctx, message.From.ID, "new", 1)
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandReports, screen.Result)
}

func (h *Handler) HandleAdminReportsCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "list":
		parts := strings.SplitN(arg, ":", 2)
		if len(parts) != 2 {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		status, okStatus := normalizeAdminReportFilter(parts[0])
		page, err := strconv.Atoi(parts[1])
		if !okStatus || err != nil || page < 1 {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		return h.adminReportsListScreen(ctx, userID, status, page)

	case "view":
		reportID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		report, err := h.api.GetAdminReport(ctx, userID, reportID)
		if err != nil {
			return h.adminErrorResult(ctx, err)
		}
		if report == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		canManage := h.adminHasPermission(ctx, userID, "reports.manage")
		return renderAdminReportCard(report, canManage, h.location())

	case "st":
		parts := strings.SplitN(arg, ":", 2)
		if len(parts) != 2 {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		reportID, ok := parseAdminID(parts[0])
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		var status string
		switch parts[1] {
		case "inv":
			status = "investigating"
		case "res":
			status = "resolved"
		default:
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		updated, err := h.api.UpdateAdminReport(ctx, userID, reportID,
			api.UpdateAdminReportRequest{Status: &status})
		if err != nil {
			h.observeAdmin("report_status", adminFailureMetricResult(err))
			return h.adminErrorResult(ctx, err)
		}
		if updated == nil {
			h.observeAdmin("report_status", "api_error")
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		h.observeAdmin("report_status", "success")
		screen := renderAdminReportCard(updated, true, h.location())
		screen.AnswerText = "Статус отчёта обновлён."
		return screen

	case "note":
		reportID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		if !h.adminHasPermission(ctx, userID, "reports.manage") {
			return CallbackResult{Text: adminDeniedText, Result: "user_error"}
		}
		h.supportState.clearState(userID)
		h.clearApplicationFSMForUser(userID)
		h.adminFSM.Start(userID, adminFSMState{
			Step:     adminFSMReportNote,
			ReportID: reportID,
		}, h.now())
		return CallbackResult{
			Text: fmt.Sprintf(
				"Добавление заметки к репорту #%d\n\nОтправьте текст заметки одним сообщением (до 1000 символов).",
				reportID,
			),
			Keyboard: singleCallbackKeyboard(supportCancelLabel, "adm:fsm:cancel"),
			Result:   "success",
		}

	case "reply":
		reportID, ok := parseAdminID(arg)
		if !ok {
			return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
		}
		if !h.adminHasPermission(ctx, userID, "reports.manage") {
			h.observeAdmin("report_reply", "denied")
			return CallbackResult{Text: adminDeniedText, Result: "user_error"}
		}
		h.supportState.clearState(userID)
		h.clearApplicationFSMForUser(userID)
		h.adminFSM.Start(userID, adminFSMState{
			Step:     adminFSMReportReply,
			ReportID: reportID,
		}, h.now())
		return CallbackResult{
			Text: fmt.Sprintf(
				"Ответ игроку по краш-репорту #%d\n\nОтправьте текст ответа одним сообщением (от 1 до 2000 символов).",
				reportID,
			),
			Keyboard: singleCallbackKeyboard(supportCancelLabel, "adm:fsm:cancel"),
			Result:   "success",
		}
	}

	return CallbackResult{Text: "Кнопка устарела.", Result: "user_error"}
}

func (h *Handler) adminReportsListScreen(
	ctx context.Context,
	userID int64,
	status string,
	page int,
) CallbackResult {
	status, ok := normalizeAdminReportFilter(status)
	if !ok {
		status, page = "new", 1
	}
	response, err := h.api.GetAdminReports(ctx, userID, status, page, adminReportsPageSize)
	if err != nil {
		return h.adminErrorResult(ctx, err)
	}
	if response == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	page = response.Page
	if page < 1 {
		page = 1
	}
	totalPages := response.TotalPages
	if totalPages < 1 {
		totalPages = 1
	}
	filterTitle := adminReportFilterTitle(status)
	var b strings.Builder
	fmt.Fprintf(&b, "Краш-репорты (%s · стр. %d/%d)", filterTitle, page, totalPages)
	if len(response.Items) == 0 {
		b.WriteString("\n\nОтчётов в этом разделе нет.")
	}

	for _, item := range response.Items {
		player := escapeAdminText(item.DeviceID, 64)
		if item.Username != nil && strings.TrimSpace(*item.Username) != "" {
			player = escapeAdminText(*item.Username, 64)
		}
		fmt.Fprintf(&b, "\n\n#%d · %s · %s\n%s",
			item.ID,
			adminKindLabel(item.Kind),
			player,
			escapeAdminText(item.Title, 200),
		)
	}

	rows := make([][]models.InlineKeyboardButton, 0, len(response.Items)+4)
	if len(response.Items) > 0 {
		var idRow []models.InlineKeyboardButton
		for _, item := range response.Items {
			idRow = append(idRow, callbackButton(fmt.Sprintf("#%d", item.ID),
				fmt.Sprintf("adm:rep:view:%d", item.ID)))
		}
		rows = append(rows, idRow)
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton(adminReportFilterButton("Новые", status == "new"), "adm:rep:list:new:1"),
		callbackButton(adminReportFilterButton("В работе", status == "investigating"), "adm:rep:list:investigating:1"),
		callbackButton(adminReportFilterButton("Все", status == "all"), "adm:rep:list:all:1"),
	})
	var pager []models.InlineKeyboardButton
	if page > 1 {
		pager = append(pager, callbackButton("←", fmt.Sprintf("adm:rep:list:%s:%d", status, page-1)))
	}
	if page < totalPages {
		pager = append(pager, callbackButton("→", fmt.Sprintf("adm:rep:list:%s:%d", status, page+1)))
	}
	if len(pager) > 0 {
		rows = append(rows, pager)
	}
	rows = append(rows, adminMenuButton())

	return CallbackResult{
		Text:     b.String(),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) handleAdminReportNoteMessage(
	ctx context.Context,
	message *models.Message,
	state adminFSMState,
) {
	text := strings.TrimSpace(message.Text)
	if message.Photo != nil || message.Document != nil ||
		text == "" || utf8.RuneCountInString(text) > 1000 {
		h.send(ctx, message.Chat.ID,
			"Отправьте заметку текстом от 1 до 1000 символов.",
			commandReports, "user_error")
		return
	}

	h.adminFSM.Clear(message.From.ID, h.now())
	updated, err := h.api.UpdateAdminReport(ctx, message.From.ID, state.ReportID,
		api.UpdateAdminReportRequest{AdminNote: &text})
	if err != nil {
		h.observeAdmin("report_note", adminFailureMetricResult(err))
		result := h.adminErrorResult(ctx, err)
		h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandReports, result.Result)
		return
	}
	if updated == nil {
		h.observeAdmin("report_note", "api_error")
		h.send(ctx, message.Chat.ID, temporaryMessage, commandReports, "api_error")
		return
	}
	h.observeAdmin("report_note", "success")
	screen := renderAdminReportCard(updated, true, h.location())
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandReports, "success")
}

func (h *Handler) handleAdminReportReplyMessage(
	ctx context.Context,
	message *models.Message,
	state adminFSMState,
) {
	if state.Step != adminFSMReportReply || state.ReportID <= 0 {
		h.send(ctx, message.Chat.ID, adminExpiredAdminSessionResult().Text, commandReports, "user_error")
		return
	}
	if !h.adminHasPermission(ctx, message.From.ID, "reports.manage") {
		h.adminFSM.Clear(message.From.ID, h.now())
		h.observeAdmin("report_reply", "denied")
		h.send(ctx, message.Chat.ID, adminDeniedText, commandReports, "user_error")
		return
	}

	text := strings.TrimSpace(message.Text)
	if message.Photo != nil || message.Document != nil ||
		message.Sticker != nil || message.Voice != nil ||
		message.Video != nil || message.VideoNote != nil ||
		message.Audio != nil || message.Animation != nil ||
		text == "" || utf8.RuneCountInString(text) > 2000 {
		h.send(ctx, message.Chat.ID,
			"Отправьте ответ игроку текстом от 1 до 2000 символов.",
			commandReports, "user_error")
		return
	}

	now := h.now()
	_, mutated := h.adminFSM.Mutate(message.From.ID, now, func(current *adminFSMState) bool {
		if current.Step != adminFSMReportReply || current.ReportID != state.ReportID ||
			current.ReportID <= 0 || current.Submitting {
			return false
		}
		current.Submitting = true
		return true
	})
	if !mutated {
		h.send(ctx, message.Chat.ID, adminExpiredAdminSessionResult().Text, commandReports, "user_error")
		return
	}
	h.adminFSM.Clear(message.From.ID, now)

	updated, err := h.api.UpdateAdminReport(ctx, message.From.ID, state.ReportID,
		api.UpdateAdminReportRequest{AdminReply: &text})
	if err != nil {
		h.observeAdmin("report_reply", adminFailureMetricResult(err))
		result := h.adminErrorResult(ctx, err)
		h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandReports, result.Result)
		return
	}
	if updated == nil {
		h.observeAdmin("report_reply", "api_error")
		h.send(ctx, message.Chat.ID, temporaryMessage, commandReports, "api_error")
		return
	}
	h.observeAdmin("report_reply", "success")
	screen := renderAdminReportCard(updated, true, h.location())
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandReports, "success")
}

func renderAdminReportCard(report *api.AdminReportDetails, canManage bool, location *time.Location) CallbackResult {
	if report == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	var b strings.Builder
	fmt.Fprintf(&b, "Краш-репорт #%d [%s]\n", report.ID, escapeAdminText(report.Status, 20))
	fmt.Fprintf(&b, "Тип: %s · Создан: %s\n",
		adminKindLabel(report.Kind), formatAdminUnix(report.CreatedAt, location))

	if report.Username != nil && strings.TrimSpace(*report.Username) != "" {
		fmt.Fprintf(&b, "Игрок: %s", escapeAdminText(*report.Username, 100))
		if report.UserID != nil {
			fmt.Fprintf(&b, " (ID: %d)", *report.UserID)
		}
		b.WriteByte('\n')
	} else {
		fmt.Fprintf(&b, "Игрок: анонимно · Устройство: %s\n", escapeAdminText(report.DeviceID, 128))
	}

	version := "неизвестно"
	if report.MinecraftVersion != nil && strings.TrimSpace(*report.MinecraftVersion) != "" {
		version = escapeAdminText(*report.MinecraftVersion, 64)
	}
	if report.Loader != nil && strings.TrimSpace(*report.Loader) != "" {
		version += " (" + escapeAdminText(*report.Loader, 64) + ")"
	}
	osName := "неизвестно"
	if report.Os != nil && strings.TrimSpace(*report.Os) != "" {
		osName = escapeAdminText(*report.Os, 200)
	}
	fmt.Fprintf(&b, "Сервер: %s · Версия: %s · ОС: %s\n",
		optionalAdminText(ptrAdminString(report.ServerName), "не указан"),
		version,
		osName,
	)

	fmt.Fprintf(&b, "\nЗаголовок: %s\n", escapeAdminText(report.Title, 200))
	if strings.TrimSpace(report.Summary) != "" {
		fmt.Fprintf(&b, "Описание: %s\n", escapeAdminText(report.Summary, 1000))
	}

	if len(report.Files) == 0 {
		b.WriteString("\nФайлы: нет\n")
	} else {
		fmt.Fprintf(&b, "\nФайлы (%d):", len(report.Files))
		for _, file := range report.Files {
			fmt.Fprintf(&b, "\n• %s (%s)", escapeAdminText(file.FileName, 255), formatAdminBytes(file.Size))
		}
		b.WriteByte('\n')
	}

	note := "нет"
	if report.AdminNote != nil && strings.TrimSpace(*report.AdminNote) != "" {
		note = escapeAdminText(*report.AdminNote, 1000)
	}
	fmt.Fprintf(&b, "\nЗаметка админа: %s", note)
	if report.AdminReply != nil && strings.TrimSpace(*report.AdminReply) != "" {
		fmt.Fprintf(&b, "\nОтвет игроку: %s", escapeAdminText(*report.AdminReply, 1000))
	}

	rows := make([][]models.InlineKeyboardButton, 0, 5)
	if canManage {
		rows = append(rows,
			[]models.InlineKeyboardButton{
				callbackButton("Взять в работу", fmt.Sprintf("adm:rep:st:%d:inv", report.ID)),
				callbackButton("Решён", fmt.Sprintf("adm:rep:st:%d:res", report.ID)),
			},
			[]models.InlineKeyboardButton{
				callbackButton("Добавить заметку", fmt.Sprintf("adm:rep:note:%d", report.ID)),
				callbackButton("Ответить игроку", fmt.Sprintf("adm:rep:reply:%d", report.ID)),
			},
		)
	}
	rows = append(rows,
		[]models.InlineKeyboardButton{
			callbackButton("К списку", "adm:rep:list:new:1"),
		},
		adminMenuButton(),
	)

	return CallbackResult{
		Text:     b.String(),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func normalizeAdminReportFilter(value string) (string, bool) {
	switch strings.ToLower(strings.TrimSpace(value)) {
	case "new":
		return "new", true
	case "investigating":
		return "investigating", true
	case "all":
		return "all", true
	default:
		return "", false
	}
}

func adminReportFilterTitle(status string) string {
	switch status {
	case "investigating":
		return "В работе"
	case "all":
		return "Все"
	default:
		return "Новые"
	}
}

func adminReportFilterButton(label string, active bool) string {
	if active {
		return label + "*"
	}
	return label
}

func adminKindLabel(kind string) string {
	switch strings.ToLower(strings.TrimSpace(kind)) {
	case "minecraft":
		return "Minecraft"
	case "launcher":
		return "Launcher"
	default:
		return escapeAdminText(kind, 20)
	}
}

func formatAdminBytes(size int64) string {
	if size < 1024 {
		return fmt.Sprintf("%d Б", size)
	}
	if size < 1024*1024 {
		return fmt.Sprintf("%.1f КБ", float64(size)/1024)
	}
	return fmt.Sprintf("%.1f МБ", float64(size)/(1024*1024))
}

func optionalAdminText(value, fallback string) string {
	if strings.TrimSpace(value) == "" {
		return fallback
	}
	return escapeAdminText(value, 100)
}

func ptrAdminString(value *string) string {
	if value == nil {
		return ""
	}
	return *value
}
