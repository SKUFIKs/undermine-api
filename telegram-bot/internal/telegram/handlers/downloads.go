package handlers

import (
	"context"
	"fmt"
	"html"
	"net/url"
	"strconv"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	downloadMenuText = "Скачать клиент\n\n" +
		"Выберите вашу операционную систему или чистую сборку для самостоятельной установки.\n" +
		"Регистрация аккаунта выполняется внутри лаунчера."
	downloadDisabledHeader   = "Выдача клиента временно закрыта"
	downloadDefaultMessage   = "Выдача клиента временно закрыта. Следите за новостями."
	downloadEmptyText        = "Файлы для скачивания сейчас готовятся. Попробуйте позже."
	downloadRetryLabel       = "Проверить снова"
	downloadBackLabel        = "← Выбрать другую ОС"
	downloadButtonLabel      = "Скачать клиент"
	downloadMirrorLabel      = "Зеркало"
	downloadAccessGateHeader = "Доступ к проекту ограничен"
	downloadMacOSChooserText = "Лаунчер — macOS\n\n" +
		"Выберите процессор вашего Mac:\n" +
		"• Apple Silicon — Mac на чипах M1 / M2 / M3 / M4 (2020 и новее)\n" +
		"• Intel — более старые Mac на процессорах Intel"
	downloadCleanBuildsChooseText   = "Чистые сборки серверов\n\nВыберите сервер:"
	downloadCleanBuildsBackLabel    = "← Назад"
	downloadCleanBuildsServerLabel  = "← Выбрать сервер"
	downloadCleanBuildDownloadLabel = "Скачать сборку"
)

// Download handles /download.
func (h *Handler) Download(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}

	command, _ := parseCommand(message.Text)
	if command != "/download" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	result := h.downloadScreen(ctx, message.From.ID, "open", "")
	result.Keyboard = h.withSupportButton(ctx, message.From.ID, result.Keyboard)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandDownload, result.Result)
}

// HandleDownloadCallback serves dl:* callback routes.
func (h *Handler) HandleDownloadCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	result := h.downloadScreen(ctx, userID, action, arg)
	result.Keyboard = h.withSupportButton(ctx, userID, result.Keyboard)
	return result
}

func (h *Handler) downloadScreen(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	catalog, err := h.api.GetDownloads(ctx, userID)
	if err != nil {
		h.logAPIError(ctx, commandDownload, err)
		if isMaintenance(err) {
			return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
		}
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	if catalog == nil {
		h.logger.ErrorContext(ctx, "under mine api returned an empty download catalog")
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}

	if catalog.AccessGateBlocked {
		h.observeDownloadsView("closed")
		rows := make([][]models.InlineKeyboardButton, 0, 2)
		if userID > 0 {
			for _, entry := range h.applicationEntryButtons(ctx, userID) {
				rows = append(rows, []models.InlineKeyboardButton{entry})
			}
		}
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(downloadRetryLabel, "dl:open"),
		})
		return CallbackResult{
			Text:     accessGateBlockedText(catalog.DisabledMessage),
			Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
			Result:   "success",
		}
	}

	if !catalog.Enabled {
		h.observeDownloadsView("closed")
		return CallbackResult{
			Text:     disabledDownloadText(catalog.DisabledMessage),
			Keyboard: singleCallbackKeyboard(downloadRetryLabel, "dl:open"),
			Result:   "success",
		}
	}

	if len(catalog.Platforms) == 0 {
		h.observeDownloadsView("closed")
		return CallbackResult{
			Text:     downloadEmptyText,
			Keyboard: singleCallbackKeyboard(downloadRetryLabel, "dl:open"),
			Result:   "success",
		}
	}

	if action == "open" || action == "" {
		return h.downloadMenuScreen(catalog)
	}

	if action == "os" {
		switch arg {
		case "macos":
			arm := findDownloadPlatform(catalog, "macos_arm64")
			intel := findDownloadPlatform(catalog, "macos_x64")
			if arm != nil && intel != nil {
				return downloadMacOSChooser()
			}
			if arm != nil {
				return h.downloadPlatformScreen(catalog, "macos_arm64")
			}
			if intel != nil {
				return h.downloadPlatformScreen(catalog, "macos_x64")
			}
		case "windows", "macos_arm64", "macos_x64", "linux", "manual":
			if platform := findDownloadPlatform(catalog, arg); platform != nil {
				return h.downloadPlatformScreen(catalog, arg)
			}
		case "clean_build":
			return h.cleanBuildsScreen(catalog)
		}

		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}

	if action == "cb" {
		return h.cleanBuildDetailByIndex(catalog, arg)
	}

	return h.downloadMenuScreen(catalog)
}

func (h *Handler) downloadMenuScreen(catalog *api.DownloadsResponse) CallbackResult {
	windows := findDownloadPlatform(catalog, "windows")
	arm := findDownloadPlatform(catalog, "macos_arm64")
	intel := findDownloadPlatform(catalog, "macos_x64")
	linux := findDownloadPlatform(catalog, "linux")
	manual := findDownloadPlatform(catalog, "manual")
	cleanBuilds := findDownloadPlatform(catalog, "clean_build")

	var rows [][]models.InlineKeyboardButton

	if windows != nil || arm != nil || intel != nil {
		var row []models.InlineKeyboardButton
		if windows != nil {
			row = append(row, callbackButton("Windows", "dl:os:windows"))
		}
		if arm != nil || intel != nil {
			row = append(row, callbackButton("macOS", "dl:os:macos"))
		}
		if len(row) > 0 {
			rows = append(rows, row)
		}
	}
	if linux != nil {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Linux", "dl:os:linux"),
		})
	}
	if manual != nil {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Чистая сборка (без лаунчера)", "dl:os:manual"),
		})
	}
	if cleanBuilds != nil {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Чистые сборки серверов", "dl:os:clean_build"),
		})
	}

	h.observeDownloadsView("menu")
	return CallbackResult{
		Text:     downloadMenuText,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) downloadPlatformScreen(
	catalog *api.DownloadsResponse,
	platform string,
) CallbackResult {
	entry := findDownloadPlatform(catalog, platform)
	if entry == nil {
		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}

	header := downloadPlatformHeader(platform)
	var text strings.Builder
	text.WriteString(header)

	commonVersion := ""
	if len(entry.Artifacts) > 0 {
		commonVersion = strings.TrimSpace(entry.Artifacts[0].Version)
		for _, artifact := range entry.Artifacts[1:] {
			if strings.TrimSpace(artifact.Version) != commonVersion {
				commonVersion = ""
				break
			}
		}
	}

	if platform == "manual" {
		if commonVersion != "" {
			text.WriteString("\nСборка: ")
			text.WriteString(html.EscapeString(commonVersion))
		}
		for _, artifact := range entry.Artifacts {
			if commonVersion == "" && strings.TrimSpace(artifact.Version) != "" {
				text.WriteString("\nВерсия: ")
				text.WriteString(html.EscapeString(strings.TrimSpace(artifact.Version)))
			}
			if artifact.FileName != nil && strings.TrimSpace(*artifact.FileName) != "" {
				text.WriteString("\nФайл: ")
				text.WriteString(html.EscapeString(strings.TrimSpace(*artifact.FileName)))
			}
			if artifact.SizeBytes != nil && *artifact.SizeBytes > 0 {
				text.WriteString("\nРазмер: ")
				text.WriteString(formatFileSize(*artifact.SizeBytes))
			}
		}
	} else {
		if commonVersion != "" {
			text.WriteString("\nВерсия: ")
			text.WriteString(html.EscapeString(commonVersion))
		}

		text.WriteString("\n\nДоступные варианты:")
		for _, artifact := range entry.Artifacts {
			text.WriteString("\n• ")
			text.WriteString(html.EscapeString(downloadArtifactTitle(artifact)))
			if (commonVersion == "" || strings.TrimSpace(artifact.Version) != commonVersion) &&
				strings.TrimSpace(artifact.Version) != "" {
				text.WriteString(" — ")
				text.WriteString(html.EscapeString(strings.TrimSpace(artifact.Version)))
			}
			if artifact.SizeBytes != nil && *artifact.SizeBytes > 0 {
				text.WriteString(" (")
				text.WriteString(formatFileSize(*artifact.SizeBytes))
				text.WriteString(")")
			}
		}
	}

	if notes := strings.TrimSpace(entry.Notes); notes != "" {
		if platform == "manual" {
			text.WriteString("\n\nИнструкция:\n")
		} else {
			text.WriteString("\n\n")
		}
		text.WriteString(html.EscapeString(notes))
	}

	var downloadButtons []models.InlineKeyboardButton
	var mirrorButtons []models.InlineKeyboardButton

	for _, artifact := range entry.Artifacts {
		downloadURL := strings.TrimSpace(artifact.DownloadURL)
		if !isSafeButtonURL(downloadURL) {
			continue
		}

		label := downloadArtifactTitle(artifact)
		if strings.TrimSpace(label) == "" {
			label = "Скачать"
		}
		downloadButtons = append(downloadButtons,
			models.InlineKeyboardButton{Text: truncateRunes(label, 60), URL: downloadURL})

		if artifact.MirrorURL != nil {
			mirrorURL := strings.TrimSpace(*artifact.MirrorURL)
			if mirrorURL != "" && isSafeButtonURL(mirrorURL) {
				mirrorButtons = append(mirrorButtons,
					models.InlineKeyboardButton{Text: downloadMirrorLabel, URL: mirrorURL})
			}
		}
	}

	var rows [][]models.InlineKeyboardButton
	if len(downloadButtons) > 0 {
		rows = append(rows, []models.InlineKeyboardButton{downloadButtons[0]})
		if len(downloadButtons) > 1 {
			rows = append(rows, chunkKeyboardButtons(downloadButtons[1:], 2)...)
		}
	}
	if len(mirrorButtons) > 0 {
		rows = append(rows, chunkKeyboardButtons(mirrorButtons, 2)...)
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton(downloadBackLabel, "dl:open"),
	})

	h.observeDownloadsView(platform)
	return CallbackResult{
		Text:     text.String(),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func downloadMacOSChooser() CallbackResult {
	return CallbackResult{
		Text: downloadMacOSChooserText,
		Keyboard: &models.InlineKeyboardMarkup{
			InlineKeyboard: [][]models.InlineKeyboardButton{
				{callbackButton("Apple Silicon (M1–M4)", "dl:os:macos_arm64")},
				{callbackButton("Intel (x64)", "dl:os:macos_x64")},
				{callbackButton(downloadBackLabel, "dl:open")},
			},
		},
		Result: "success",
	}
}

func (h *Handler) cleanBuildsScreen(catalog *api.DownloadsResponse) CallbackResult {
	entry := findDownloadPlatform(catalog, "clean_build")
	if entry == nil {
		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}

	type cleanBuildChoice struct {
		index    int
		artifact api.DownloadArtifact
	}
	choices := make([]cleanBuildChoice, 0, len(entry.Artifacts))
	for index, artifact := range entry.Artifacts {
		if isSafeButtonURL(strings.TrimSpace(artifact.DownloadURL)) {
			choices = append(choices, cleanBuildChoice{index: index, artifact: artifact})
		}
	}
	if len(choices) == 0 {
		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}
	if len(choices) == 1 {
		return h.cleanBuildDetailScreen(choices[0].artifact, false)
	}

	rows := make([][]models.InlineKeyboardButton, 0, len(choices)+1)
	for _, choice := range choices {
		label := cleanBuildServerLabel(choice.artifact, choice.index)
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(truncateRunes(label, 60), fmt.Sprintf("dl:cb:%d", choice.index)),
		})
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton(downloadCleanBuildsBackLabel, "dl:open"),
	})
	h.observeDownloadsView("clean_build")
	return CallbackResult{
		Text:     downloadCleanBuildsChooseText,
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) cleanBuildDetailByIndex(catalog *api.DownloadsResponse, arg string) CallbackResult {
	entry := findDownloadPlatform(catalog, "clean_build")
	index, err := strconv.Atoi(strings.TrimSpace(arg))
	if entry == nil || err != nil || index < 0 || index >= len(entry.Artifacts) {
		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}
	artifact := entry.Artifacts[index]
	if !isSafeButtonURL(strings.TrimSpace(artifact.DownloadURL)) {
		screen := h.downloadMenuScreen(catalog)
		screen.AnswerText = "Этот вариант сейчас недоступен."
		screen.Result = "user_error"
		return screen
	}
	multiple := countCleanBuildChoices(entry.Artifacts) > 1
	return h.cleanBuildDetailScreen(artifact, multiple)
}

func (h *Handler) cleanBuildDetailScreen(
	artifact api.DownloadArtifact,
	multiple bool,
) CallbackResult {
	rows := [][]models.InlineKeyboardButton{
		{
			{
				Text: downloadCleanBuildDownloadLabel,
				URL:  strings.TrimSpace(artifact.DownloadURL),
			},
		},
	}
	if multiple {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(downloadCleanBuildsServerLabel, "dl:os:clean_build"),
		})
	} else {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(downloadCleanBuildsBackLabel, "dl:open"),
		})
	}
	h.observeDownloadsView("clean_build")
	return CallbackResult{
		Text:     cleanBuildDescription(artifact),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func countCleanBuildChoices(artifacts []api.DownloadArtifact) int {
	count := 0
	for _, artifact := range artifacts {
		if isSafeButtonURL(strings.TrimSpace(artifact.DownloadURL)) {
			count++
		}
	}
	return count
}

func cleanBuildServerLabel(artifact api.DownloadArtifact, index int) string {
	for _, value := range []string{artifact.ServerName, artifact.Title, artifact.BuildName} {
		if label := strings.TrimSpace(value); label != "" {
			return label
		}
	}
	return fmt.Sprintf("Сервер %d", index+1)
}

func cleanBuildDescription(artifact api.DownloadArtifact) string {
	if description := strings.TrimSpace(artifact.DescriptionHTML); description != "" {
		return description
	}
	name := firstNonEmptyText(artifact.BuildName, artifact.ServerName, artifact.Title, "—")
	gameVersion := firstNonEmptyText(artifact.GameVersion, artifact.Version, "—")
	loader := strings.TrimSpace(strings.Join(
		nonEmptyTexts(artifact.LoaderType, artifact.LoaderVersion), " "))
	if loader == "" {
		loader = "—"
	}
	return "<b>Чистая сборка для сторонних лаунчеров:</b>\n" +
		"Название сборки: " + html.EscapeString(name) + "\n" +
		"Версия игры: " + html.EscapeString(gameVersion) + "\n" +
		"Версия загрузчика: " + html.EscapeString(loader)
}

func firstNonEmptyText(values ...string) string {
	for _, value := range values {
		if trimmed := strings.TrimSpace(value); trimmed != "" {
			return trimmed
		}
	}
	return ""
}

func nonEmptyTexts(values ...string) []string {
	result := make([]string, 0, len(values))
	for _, value := range values {
		if trimmed := strings.TrimSpace(value); trimmed != "" {
			result = append(result, trimmed)
		}
	}
	return result
}

func disabledDownloadText(message string) string {
	body := strings.TrimSpace(message)
	if body == "" {
		body = downloadDefaultMessage
	}
	return downloadDisabledHeader + "\n\n" + html.EscapeString(body)
}

func accessGateBlockedText(message string) string {
	body := strings.TrimSpace(message)
	if body == "" {
		body = "Доступ к проекту ограничен."
	}
	return downloadAccessGateHeader + "\n\n" + html.EscapeString(body)
}

func downloadPlatformHeader(platform string) string {
	switch platform {
	case "windows":
		return "Лаунчер — Windows (x64)"
	case "macos_arm64":
		return "Лаунчер — macOS Apple Silicon (arm64)"
	case "macos_x64":
		return "Лаунчер — macOS Intel (x64)"
	case "linux":
		return "Лаунчер — Linux (x64)"
	case "manual":
		return "Чистая сборка (самостоятельная установка)"
	case "clean_build":
		return "Чистые сборки серверов"
	default:
		return "Лаунчер"
	}
}

func downloadArtifactTitle(artifact api.DownloadArtifact) string {
	if title := strings.TrimSpace(artifact.Title); title != "" {
		return title
	}
	switch strings.TrimSpace(artifact.Variant) {
	case "setup_exe":
		return "Скачать Setup.exe"
	case "setup_msi":
		return "Скачать Setup.msi"
	case "portable_zip":
		return "Скачать Portable.zip"
	case "pkg":
		return "Скачать .pkg"
	case "appimage":
		return "Скачать .AppImage"
	case "archive":
		return "Скачать сборку"
	case "clean_archive":
		return "Скачать сборку"
	default:
		return "Скачать"
	}
}

func findDownloadPlatform(catalog *api.DownloadsResponse, platform string) *api.DownloadPlatform {
	if catalog == nil {
		return nil
	}
	for i := range catalog.Platforms {
		if catalog.Platforms[i].Platform == platform && len(catalog.Platforms[i].Artifacts) > 0 {
			return &catalog.Platforms[i]
		}
	}
	return nil
}

func downloadClientKeyboard() *models.InlineKeyboardMarkup {
	return singleCallbackKeyboard(downloadButtonLabel, "dl:open")
}

func singleCallbackKeyboard(label, data string) *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{
		InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton(label, data)},
		},
	}
}

func callbackButton(label, data string) models.InlineKeyboardButton {
	return models.InlineKeyboardButton{Text: label, CallbackData: data}
}

func chunkKeyboardButtons(
	buttons []models.InlineKeyboardButton,
	size int,
) [][]models.InlineKeyboardButton {
	if size <= 0 {
		size = 1
	}
	var rows [][]models.InlineKeyboardButton
	for len(buttons) > 0 {
		count := size
		if count > len(buttons) {
			count = len(buttons)
		}
		rows = append(rows, buttons[:count])
		buttons = buttons[count:]
	}
	return rows
}

func isSafeButtonURL(raw string) bool {
	if raw == "" {
		return false
	}
	parsed, err := url.Parse(raw)
	if err != nil || parsed.Host == "" || parsed.User != nil {
		return false
	}
	return parsed.Scheme == "https" || parsed.Scheme == "http"
}

func formatFileSize(bytes int64) string {
	const (
		kb = 1024
		mb = 1024 * kb
		gb = 1024 * mb
	)
	if bytes <= 0 {
		return ""
	}
	if bytes >= gb {
		value := fmt.Sprintf("%.1f", float64(bytes)/float64(gb))
		value = strings.TrimSuffix(value, ".0")
		return value + " ГБ"
	}
	if bytes >= mb {
		return fmt.Sprintf("%d МБ", (bytes+mb/2)/mb)
	}
	if bytes >= kb {
		return fmt.Sprintf("%d КБ", (bytes+kb/2)/kb)
	}
	return fmt.Sprintf("%d Б", bytes)
}

func truncateRunes(value string, max int) string {
	if max <= 0 {
		return ""
	}
	runes := []rune(value)
	if len(runes) <= max {
		return value
	}
	if max == 1 {
		return string(runes[:1])
	}
	return string(runes[:max-1]) + "…"
}
