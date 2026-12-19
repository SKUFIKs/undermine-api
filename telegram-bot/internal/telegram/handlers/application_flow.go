package handlers

import (
	"context"
	"encoding/json"
	"fmt"
	"math"
	"strconv"
	"strings"
	"unicode/utf8"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const maxApplicationPreviewRunes = 3900

func (h *Handler) renderApplicationState(state applicationFSMState) CallbackResult {
	if state.CurrentIndex >= len(state.Questions) {
		return applicationPreviewScreen(state)
	}
	return applicationQuestionScreen(state)
}

func applicationQuestionScreen(state applicationFSMState) CallbackResult {
	if state.CurrentIndex < 0 || state.CurrentIndex >= len(state.Questions) {
		return CallbackResult{Text: "Сессия заявки устарела.", Result: "user_error"}
	}
	index := state.CurrentIndex
	question := state.Questions[index]
	answer := state.Answers[index]

	var b strings.Builder
	fmt.Fprintf(
		&b,
		"<b>Вопрос %d из %d</b>\n\n<b>%s</b>",
		index+1,
		len(state.Questions),
		safeHTMLTruncate(escapeAdminText(question.Title, 300), 300),
	)
	if help := strings.TrimSpace(derefString(question.HelpText)); help != "" {
		b.WriteString("\n\n")
		b.WriteString(safeHTMLTruncate(escapeAdminText(help, 600), 600))
	}
	b.WriteString("\n\n")
	b.WriteString(applicationQuestionHint(question))
	if answer.Answered && answer.Display != "" {
		fmt.Fprintf(
			&b,
			"\n\nТекущий ответ: %s",
			safeHTMLTruncate(escapeAdminText(answer.Display, 500), 400),
		)
	}

	var rows [][]models.InlineKeyboardButton
	switch question.QuestionType {
	case "single_choice":
		for optionIndex, option := range question.Config.Options {
			label := strings.TrimSpace(option.Label)
			if label == "" {
				label = option.Value
			}
			if answer.Answered && answer.Value == option.Value {
				label = "● " + label
			}
			rows = append(rows, []models.InlineKeyboardButton{
				callbackButton(
					truncateRunes(label, 60),
					fmt.Sprintf("app:ans:%d:%d", index, optionIndex),
				),
			})
		}

	case "multi_choice":
		for optionIndex, option := range question.Config.Options {
			label := strings.TrimSpace(option.Label)
			if label == "" {
				label = option.Value
			}
			prefix := "[ ] "
			if answer.Selected[optionIndex] {
				prefix = "[✓] "
			}
			rows = append(rows, []models.InlineKeyboardButton{
				callbackButton(
					truncateRunes(prefix+label, 60),
					fmt.Sprintf("app:tog:%d:%d", index, optionIndex),
				),
			})
		}
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Готово", fmt.Sprintf("app:done:%d", index)),
		})

	case "confirm":
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Да", fmt.Sprintf("app:ans:%d:1", index)),
			callbackButton("Нет", fmt.Sprintf("app:ans:%d:0", index)),
		})

	case "rating":
		max := applicationRatingMax(question)
		var row []models.InlineKeyboardButton
		for value := 1; value <= max; value++ {
			row = append(row, callbackButton(
				strconv.Itoa(value),
				fmt.Sprintf("app:rat:%d:%d", index, value),
			))
			if len(row) == 5 {
				rows = append(rows, row)
				row = nil
			}
		}
		if len(row) > 0 {
			rows = append(rows, row)
		}
	}

	var navigation []models.InlineKeyboardButton
	if index > 0 {
		navigation = append(navigation, callbackButton("← Назад", "app:back"))
	}
	if !question.IsRequired {
		navigation = append(navigation, callbackButton("Пропустить", "app:skip"))
	}
	navigation = append(navigation, callbackButton(supportCancelLabel, "app:cancel"))
	if len(navigation) > 0 {
		rows = append(rows, navigation)
	}

	return CallbackResult{
		Text:     safeTelegramText(b.String()),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func applicationQuestionHint(question api.TelegramApplicationQuestion) string {
	config := question.Config
	switch question.QuestionType {
	case "text":
		minLength := 0
		if config.MinLength != nil {
			minLength = *config.MinLength
		}
		switch {
		case minLength > 0 && config.MaxLength != nil:
			return fmt.Sprintf(
				"Напиши ответ (от %d до %d символов).",
				minLength,
				*config.MaxLength,
			)
		case minLength > 0:
			return fmt.Sprintf("Напиши ответ (от %d символов).", minLength)
		case config.MaxLength != nil:
			return fmt.Sprintf("Напиши ответ (до %d символов).", *config.MaxLength)
		default:
			return "Напиши ответ."
		}
	case "number":
		kind := "число"
		if config.IntegerOnly != nil && *config.IntegerOnly {
			kind = "целое число"
		}
		if config.Min != nil && config.Max != nil {
			return fmt.Sprintf(
				"Напиши %s от %s до %s.",
				kind,
				formatApplicationNumber(*config.Min),
				formatApplicationNumber(*config.Max),
			)
		}
		if config.Min != nil {
			return fmt.Sprintf("Напиши %s не меньше %s.", kind, formatApplicationNumber(*config.Min))
		}
		if config.Max != nil {
			return fmt.Sprintf("Напиши %s не больше %s.", kind, formatApplicationNumber(*config.Max))
		}
		return fmt.Sprintf("Напиши %s.", kind)
	case "single_choice":
		return "Выбери один вариант."
	case "multi_choice":
		minSelected := 0
		if config.MinSelected != nil {
			minSelected = *config.MinSelected
		}
		if question.IsRequired && minSelected < 1 {
			minSelected = 1
		}
		maxSelected := len(config.Options)
		if config.MaxSelected != nil {
			maxSelected = *config.MaxSelected
		}
		hint := "Отметьте нужные варианты и нажмите «Готово»."
		if maxSelected > 0 {
			hint = fmt.Sprintf(
				"Отметьте от %d до %d вариантов и нажмите «Готово».",
				minSelected,
				maxSelected,
			)
		}
		return hint
	case "confirm":
		if question.IsRequired {
			return "Выбери «Да», чтобы подтвердить."
		}
		return "Выбери «Да» или «Нет»."
	case "rating":
		minLabel := strings.TrimSpace(derefString(config.MinLabel))
		if minLabel == "" {
			minLabel = "Плохо"
		}
		maxLabel := strings.TrimSpace(derefString(config.MaxLabel))
		if maxLabel == "" {
			maxLabel = "Отлично"
		}
		return fmt.Sprintf(
			"%s (1) — %s (%d). Выбери оценку кнопками ниже.",
			escapeAdminText(minLabel, 80),
			escapeAdminText(maxLabel, 80),
			applicationRatingMax(question),
		)
	default:
		return "Напиши ответ."
	}
}

func applicationRatingMax(question api.TelegramApplicationQuestion) int {
	if question.Config.Max != nil {
		max := int(*question.Config.Max)
		if max == 5 || max == 10 {
			return max
		}
	}
	return 5
}

func applicationPreviewScreen(state applicationFSMState) CallbackResult {
	var b strings.Builder
	title := "Предпросмотр заявки"
	objectLabel := "Набор"
	submitLabel := "Отправить заявку"
	if applicationCampaignKind(state.CampaignKind) == "survey" {
		title = "Предпросмотр ответов"
		objectLabel = "Опрос"
		submitLabel = "Отправить ответы"
	}
	fmt.Fprintf(
		&b,
		"<b>%s</b>\n\n%s: <b>%s</b>",
		title,
		objectLabel,
		escapeAdminText(state.CampaignTitle, 200),
	)
	for index, question := range state.Questions {
		answer := state.Answers[index]
		answerText := "— (пропущено)"
		if answer.Answered {
			answerText = answer.Display
		}
		title := escapeAdminText(question.Title, 200)
		prefix := fmt.Sprintf("\n\n%d. <b>%s</b>\n→ ", index+1, title)
		remaining := maxApplicationPreviewRunes - utf8.RuneCountInString(b.String()) - utf8.RuneCountInString(prefix) - 2
		if remaining < 20 {
			b.WriteString("\n…")
			break
		}
		escaped := escapeAdminText(answerText, 1000)
		b.WriteString(prefix)
		b.WriteString(safeHTMLTruncate(escaped, minInt(remaining, 1000)))
	}

	rows := [][]models.InlineKeyboardButton{
		{callbackButton(submitLabel, "app:submit")},
		{
			callbackButton("Заполнить заново", "app:restart"),
			callbackButton(supportCancelLabel, "app:cancel"),
		},
	}
	return CallbackResult{
		Text:     safeTelegramText(b.String()),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func minInt(a, b int) int {
	if a < b {
		return a
	}
	return b
}

// handleApplicationMessage consumes private text input while an application FSM is active.
func (h *Handler) handleApplicationMessage(
	ctx context.Context,
	_ *bot.Bot,
	message *models.Message,
) bool {
	if message == nil || message.From == nil || message.Chat.Type != models.ChatTypePrivate {
		return false
	}
	userID := message.From.ID
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return false
	}

	if command, _ := parseCommand(message.Text); command == "/cancel" {
		h.clearSupportAdminAndApplicationFSMs(userID)
		h.send(ctx, message.Chat.ID, applicationCancelText, commandApply, "success")
		return true
	}
	if state.Submitting {
		h.send(ctx, message.Chat.ID, applicationSubmitting, commandApply, "user_error")
		return true
	}
	if state.CurrentIndex >= len(state.Questions) {
		screen := applicationPreviewScreen(state)
		h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandApply, screen.Result)
		return true
	}

	index := state.CurrentIndex
	question := state.Questions[index]
	if question.QuestionType != "text" && question.QuestionType != "number" {
		screen := applicationQuestionScreen(state)
		h.observeApplication("answer", "validation_error")
		hint := "На этом шаге выбери ответ кнопкой ниже."
		if question.QuestionType == "rating" {
			hint = "Выбери оценку кнопкой ниже."
		}
		h.sendWithKeyboard(
			ctx,
			message.Chat.ID,
			hint,
			screen.Keyboard,
			commandApply,
			"user_error",
		)
		return true
	}
	if applicationMessageHasMedia(message) {
		screen := applicationQuestionScreen(state)
		h.observeApplication("answer", "validation_error")
		h.sendWithKeyboard(
			ctx,
			message.Chat.ID,
			"Отправь текстовый ответ без вложений.",
			screen.Keyboard,
			commandApply,
			"user_error",
		)
		return true
	}

	raw := strings.TrimSpace(message.Text)
	var value any
	var display string
	var validationError string
	if question.QuestionType == "text" {
		value, display, validationError = validateApplicationText(question, raw)
	} else {
		value, display, validationError = validateApplicationNumber(question, raw)
	}
	if validationError != "" {
		screen := applicationQuestionScreen(state)
		h.observeApplication("answer", "validation_error")
		h.sendWithKeyboard(
			ctx,
			message.Chat.ID,
			htmlEscape(validationError),
			screen.Keyboard,
			commandApply,
			"user_error",
		)
		return true
	}

	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != index ||
			index < 0 || index >= len(current.Questions) {
			return false
		}
		current.Answers[index] = applicationAnswerState{
			Answered: true,
			Value:    value,
			Display:  display,
		}
		current.CurrentIndex++
		updateApplicationStage(current)
		return true
	})
	if !mutated {
		h.observeApplication("answer", "user_error")
		h.send(ctx, message.Chat.ID, applicationStaleToast, commandApply, "user_error")
		return true
	}

	h.observeApplication("answer", "success")
	screen := h.renderApplicationState(updated)
	h.sendWithKeyboard(ctx, message.Chat.ID, screen.Text, screen.Keyboard, commandApply, screen.Result)
	return true
}

func validateApplicationText(question api.TelegramApplicationQuestion, raw string) (any, string, string) {
	text := strings.TrimSpace(raw)
	if text == "" {
		return nil, "", "Напиши текстовый ответ или нажми «Пропустить»."
	}
	minLength := 0
	if question.Config.MinLength != nil {
		minLength = *question.Config.MinLength
	}
	maxLength := 4000
	if question.Config.MaxLength != nil {
		maxLength = *question.Config.MaxLength
	}
	length := utf8.RuneCountInString(text)
	if length < minLength || length > maxLength {
		return nil, "", fmt.Sprintf(
			"Длина ответа должна быть от %d до %d символов.",
			minLength,
			maxLength,
		)
	}
	return text, text, ""
}

func validateApplicationNumber(question api.TelegramApplicationQuestion, raw string) (any, string, string) {
	text := strings.TrimSpace(raw)
	if text == "" {
		return nil, "", "Напиши число или нажми «Пропустить»."
	}
	config := question.Config
	integerOnly := config.IntegerOnly != nil && *config.IntegerOnly
	if integerOnly {
		integer, err := strconv.ParseInt(text, 10, 64)
		if err != nil {
			return nil, "", "Напиши целое число без пробелов и лишних символов."
		}
		value := float64(integer)
		if config.Min != nil && value < *config.Min {
			return nil, "", fmt.Sprintf("Число должно быть не меньше %s.", formatApplicationNumber(*config.Min))
		}
		if config.Max != nil && value > *config.Max {
			return nil, "", fmt.Sprintf("Число должно быть не больше %s.", formatApplicationNumber(*config.Max))
		}
		canonical := strconv.FormatInt(integer, 10)
		return json.Number(canonical), canonical, ""
	}

	normalized := strings.ReplaceAll(text, ",", ".")
	if strings.Contains(normalized, " ") {
		return nil, "", "Напиши число без пробелов."
	}
	number, err := strconv.ParseFloat(normalized, 64)
	if err != nil || math.IsNaN(number) || math.IsInf(number, 0) {
		return nil, "", "Напиши корректное число, например 12.5."
	}
	if config.Min != nil && number < *config.Min {
		return nil, "", fmt.Sprintf("Число должно быть не меньше %s.", formatApplicationNumber(*config.Min))
	}
	if config.Max != nil && number > *config.Max {
		return nil, "", fmt.Sprintf("Число должно быть не больше %s.", formatApplicationNumber(*config.Max))
	}
	canonical := strconv.FormatFloat(number, 'g', -1, 64)
	return json.Number(canonical), canonical, ""
}

func formatApplicationNumber(value float64) string {
	return strconv.FormatFloat(value, 'g', -1, 64)
}

func applicationMessageHasMedia(message *models.Message) bool {
	if message == nil {
		return false
	}
	return len(message.Photo) > 0 ||
		message.Document != nil ||
		message.Sticker != nil ||
		message.Voice != nil ||
		message.Video != nil ||
		message.VideoNote != nil ||
		message.Audio != nil ||
		message.Animation != nil ||
		message.Contact != nil ||
		message.Location != nil ||
		message.Venue != nil ||
		message.Poll != nil ||
		message.Dice != nil ||
		message.Game != nil ||
		message.Story != nil ||
		message.PaidMedia != nil ||
		message.Checklist != nil ||
		message.Invoice != nil ||
		message.SuccessfulPayment != nil ||
		message.WebAppData != nil ||
		message.LivePhoto != nil
}

func (h *Handler) applicationAnswerCallback(
	ctx context.Context,
	userID int64,
	qIdx, optIdx int,
) CallbackResult {
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("answer", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("answer")
	}
	if qIdx != state.CurrentIndex || qIdx < 0 || qIdx >= len(state.Questions) {
		return h.staleApplicationCallback("answer", "user_error")
	}
	question := state.Questions[qIdx]
	switch question.QuestionType {
	case "single_choice":
		if optIdx < 0 || optIdx >= len(question.Config.Options) {
			return h.staleApplicationCallback("answer", "user_error")
		}
	case "confirm":
		if optIdx != 0 && optIdx != 1 {
			return h.staleApplicationCallback("answer", "user_error")
		}
		if question.IsRequired && optIdx == 0 {
			screen := applicationQuestionScreen(state)
			screen.AnswerText = "Нужно подтвердить пункт, выбрав «Да»."
			screen.Result = "user_error"
			h.observeApplication("answer", "validation_error")
			return screen
		}
	default:
		return h.staleApplicationCallback("answer", "user_error")
	}

	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != qIdx ||
			qIdx < 0 || qIdx >= len(current.Questions) {
			return false
		}
		q := current.Questions[qIdx]
		answer := applicationAnswerState{Answered: true}
		switch q.QuestionType {
		case "single_choice":
			if optIdx < 0 || optIdx >= len(q.Config.Options) {
				return false
			}
			option := q.Config.Options[optIdx]
			answer.Value = option.Value
			answer.Display = option.Label
			answer.Selected = map[int]bool{optIdx: true}
		case "confirm":
			if optIdx != 0 && optIdx != 1 {
				return false
			}
			confirmed := optIdx == 1
			if q.IsRequired && !confirmed {
				return false
			}
			answer.Value = confirmed
			if confirmed {
				answer.Display = "Да"
			} else {
				answer.Display = "Нет"
			}
		default:
			return false
		}
		current.Answers[qIdx] = answer
		current.CurrentIndex++
		updateApplicationStage(current)
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("answer", "user_error")
	}
	h.observeApplication("answer", "success")
	return h.renderApplicationState(updated)
}

func (h *Handler) applicationToggleCallback(
	ctx context.Context,
	userID int64,
	qIdx, optIdx int,
) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("toggle", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("toggle")
	}
	if qIdx != state.CurrentIndex || qIdx < 0 || qIdx >= len(state.Questions) {
		return h.staleApplicationCallback("toggle", "user_error")
	}
	question := state.Questions[qIdx]
	if question.QuestionType != "multi_choice" ||
		optIdx < 0 || optIdx >= len(question.Config.Options) {
		return h.staleApplicationCallback("toggle", "user_error")
	}

	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != qIdx ||
			qIdx < 0 || qIdx >= len(current.Questions) {
			return false
		}
		q := current.Questions[qIdx]
		if q.QuestionType != "multi_choice" ||
			optIdx < 0 || optIdx >= len(q.Config.Options) {
			return false
		}
		answer := current.Answers[qIdx]
		if answer.Selected == nil {
			answer.Selected = make(map[int]bool)
		}
		answer.Answered = false
		answer.Skipped = false
		answer.Selected[optIdx] = !answer.Selected[optIdx]
		if !answer.Selected[optIdx] {
			delete(answer.Selected, optIdx)
		}
		current.Answers[qIdx] = answer
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("toggle", "user_error")
	}
	h.observeApplication("toggle", "success")
	screen := applicationQuestionScreen(updated)
	screen.AnswerText = fmt.Sprintf("Выбрано: %d", len(updated.Answers[qIdx].Selected))
	return screen
}

func (h *Handler) applicationRatingCallback(
	ctx context.Context,
	userID int64,
	qIdx, rating int,
) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("answer", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("answer")
	}
	if qIdx != state.CurrentIndex || qIdx < 0 || qIdx >= len(state.Questions) {
		return h.staleApplicationCallback("answer", "user_error")
	}
	question := state.Questions[qIdx]
	max := applicationRatingMax(question)
	if question.QuestionType != "rating" || rating < 1 || rating > max {
		return h.staleApplicationCallback("answer", "user_error")
	}

	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != qIdx ||
			qIdx < 0 || qIdx >= len(current.Questions) {
			return false
		}
		q := current.Questions[qIdx]
		if q.QuestionType != "rating" {
			return false
		}
		currentMax := applicationRatingMax(q)
		if rating < 1 || rating > currentMax {
			return false
		}
		current.Answers[qIdx] = applicationAnswerState{
			Answered: true,
			Value:    rating,
			Display:  strconv.Itoa(rating),
		}
		current.CurrentIndex++
		updateApplicationStage(current)
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("answer", "user_error")
	}
	h.observeApplication("answer", "success")
	return h.renderApplicationState(updated)
}

func (h *Handler) applicationDoneCallback(
	ctx context.Context,
	userID int64,
	qIdx int,
) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("answer", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("answer")
	}
	if qIdx != state.CurrentIndex || qIdx < 0 || qIdx >= len(state.Questions) {
		return h.staleApplicationCallback("answer", "user_error")
	}
	question := state.Questions[qIdx]
	if question.QuestionType != "multi_choice" {
		return h.staleApplicationCallback("answer", "user_error")
	}

	var validationMessage string
	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != qIdx ||
			qIdx < 0 || qIdx >= len(current.Questions) {
			return false
		}
		currentQuestion := current.Questions[qIdx]
		answer := current.Answers[qIdx]
		selected := applicationSelectedOptions(currentQuestion, answer.Selected)
		minSelected := 0
		if currentQuestion.Config.MinSelected != nil {
			minSelected = *currentQuestion.Config.MinSelected
		}
		if currentQuestion.IsRequired && minSelected < 1 {
			minSelected = 1
		}
		maxSelected := len(currentQuestion.Config.Options)
		if currentQuestion.Config.MaxSelected != nil {
			maxSelected = *currentQuestion.Config.MaxSelected
		}
		if len(selected) < minSelected || len(selected) > maxSelected {
			if minSelected == maxSelected {
				validationMessage = fmt.Sprintf("Выбери ровно %d вариант(а).", minSelected)
			} else {
				validationMessage = fmt.Sprintf(
					"Нужно выбрать от %d до %d вариантов.",
					minSelected,
					maxSelected,
				)
			}
			return false
		}
		values := make([]string, 0, len(selected))
		labels := make([]string, 0, len(selected))
		for _, option := range selected {
			values = append(values, option.Value)
			labels = append(labels, option.Label)
		}
		current.Answers[qIdx] = applicationAnswerState{
			Answered: true,
			Value:    values,
			Display:  strings.Join(labels, ", "),
			Selected: answer.Selected,
		}
		current.CurrentIndex++
		updateApplicationStage(current)
		return true
	})
	if !mutated {
		if validationMessage != "" {
			current, exists := h.applicationFSM.Get(userID, h.now())
			if exists {
				screen := applicationQuestionScreen(current)
				screen.AnswerText = validationMessage
				screen.Result = "user_error"
				h.observeApplication("answer", "validation_error")
				return screen
			}
		}
		return h.staleApplicationCallback("answer", "user_error")
	}
	h.observeApplication("answer", "success")
	return h.renderApplicationState(updated)
}

func applicationSelectedOptions(
	question api.TelegramApplicationQuestion,
	selected map[int]bool,
) []api.TelegramApplicationQuestionOption {
	var result []api.TelegramApplicationQuestionOption
	for index, option := range question.Config.Options {
		if selected[index] {
			result = append(result, option)
		}
	}
	return result
}

func (h *Handler) applicationBackCallback(ctx context.Context, userID int64) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("back", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("back")
	}
	if state.CurrentIndex <= 0 {
		return h.staleApplicationCallback("back", "user_error")
	}
	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex <= 0 {
			return false
		}
		current.CurrentIndex--
		current.Stage = applicationStageQuestions
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("back", "user_error")
	}
	h.observeApplication("back", "success")
	return h.renderApplicationState(updated)
}

func (h *Handler) applicationSkipCallback(ctx context.Context, userID int64) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("skip", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("skip")
	}
	if state.CurrentIndex < 0 || state.CurrentIndex >= len(state.Questions) {
		return h.staleApplicationCallback("skip", "user_error")
	}
	question := state.Questions[state.CurrentIndex]
	if question.IsRequired {
		screen := applicationQuestionScreen(state)
		screen.AnswerText = "Обязательный вопрос нельзя пропустить."
		screen.Result = "user_error"
		h.observeApplication("skip", "validation_error")
		return screen
	}
	index := state.CurrentIndex
	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != index ||
			index < 0 || index >= len(current.Questions) ||
			current.Questions[index].IsRequired {
			return false
		}
		current.Answers[index] = applicationAnswerState{Skipped: true}
		current.CurrentIndex++
		updateApplicationStage(current)
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("skip", "user_error")
	}
	h.observeApplication("skip", "success")
	return h.renderApplicationState(updated)
}

func (h *Handler) applicationRestartCallback(ctx context.Context, userID int64) CallbackResult {
	_ = ctx
	state, ok := h.applicationFSM.Get(userID, h.now())
	if !ok {
		return h.staleApplicationCallback("restart", "user_error")
	}
	if state.Submitting {
		return applicationSubmittingResult("restart")
	}
	updated, mutated := h.applicationFSM.Mutate(userID, h.now(), func(current *applicationFSMState) bool {
		if current.Submitting {
			return false
		}
		current.Answers = make([]applicationAnswerState, len(current.Questions))
		current.CurrentIndex = 0
		current.Stage = applicationStageQuestions
		current.Submitting = false
		return true
	})
	if !mutated {
		return h.staleApplicationCallback("restart", "user_error")
	}
	h.observeApplication("restart", "success")
	return h.renderApplicationState(updated)
}

func (h *Handler) applicationCancelCallback(ctx context.Context, userID int64) CallbackResult {
	_ = ctx
	if state, ok := h.applicationFSM.Get(userID, h.now()); ok && state.Submitting {
		return applicationSubmittingResult("cancel")
	}
	h.clearApplicationFSMForUser(userID)
	h.observeApplication("cancel", "success")
	return CallbackResult{
		Text:     applicationCancelText,
		Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
		Result:   "success",
	}
}

func (h *Handler) applicationSubmitCallback(ctx context.Context, userID int64) CallbackResult {
	now := h.now()
	state, mutated := h.applicationFSM.Mutate(userID, now, func(current *applicationFSMState) bool {
		if current.Submitting || current.CurrentIndex != len(current.Questions) {
			return false
		}
		current.Submitting = true
		return true
	})
	if !mutated {
		if current, ok := h.applicationFSM.Get(userID, h.now()); ok && current.Submitting {
			return applicationSubmittingResult("submit")
		}
		return h.staleApplicationCallback("submit", "user_error")
	}

	if errText := applicationValidateCompletedState(state); errText != "" {
		h.resetApplicationSubmitting(userID, state.SessionID)
		h.observeApplication("submit", "validation_error")
		return CallbackResult{
			Text:     htmlEscape(errText),
			Keyboard: applicationRetryKeyboard(),
			Result:   "user_error",
		}
	}

	answers := make([]api.TelegramApplicationAnswer, 0, len(state.Questions))
	for index, question := range state.Questions {
		answer := state.Answers[index]
		if !answer.Answered || answer.Skipped {
			continue
		}
		answers = append(answers, api.TelegramApplicationAnswer{
			QuestionID: question.ID,
			Value:      answer.Value,
		})
	}

	response, err := h.api.SubmitApplication(ctx, api.TelegramApplicationSubmitRequest{
		TelegramID: userID,
		CampaignID: state.CampaignID,
		Answers:    answers,
	})
	if err != nil {
		h.resetApplicationSubmitting(userID, state.SessionID)
		text, result, terminal := classifyApplicationAPIError(err)
		h.logAPIError(ctx, commandApply, err)
		if terminal {
			h.applicationFSM.ClearIfMatch(userID, state.SessionID, h.now())
		}
		h.observeApplication("submit", result)
		keyboard := applicationRetryKeyboard()
		if terminal {
			keyboard = singleCallbackKeyboard("К наборам", "app:list")
		}
		return CallbackResult{
			Text:     htmlEscape(text),
			Keyboard: keyboard,
			Result:   result,
		}
	}
	if response == nil || response.ApplicationID <= 0 {
		h.resetApplicationSubmitting(userID, state.SessionID)
		h.observeApplication("submit", "api_error")
		return CallbackResult{
			Text:     temporaryMessage,
			Keyboard: applicationRetryKeyboard(),
			Result:   "api_error",
		}
	}

	h.applicationFSM.ClearIfMatch(userID, state.SessionID, h.now())
	h.observeApplication("submit", "success")
	if applicationCampaignKind(response.Kind) == "survey" || response.Status == "completed" {
		completion := strings.TrimSpace(derefString(response.CompletionMessage))
		if completion == "" {
			completion = "Спасибо! Твои ответы записаны."
		}
		return CallbackResult{
			Text:     safeTelegramText(escapeAdminText(completion, 3800)),
			Keyboard: singleCallbackKeyboard("К списку", "app:list"),
			Result:   "success",
		}
	}
	return CallbackResult{
		Text: fmt.Sprintf(
			"Заявка #%d отправлена.\n\nНабор: <b>%s</b>\nСтатус: <b>На рассмотрении</b>\n\nОтвет придёт в этот чат.",
			response.ApplicationID,
			escapeAdminText(state.CampaignTitle, 200),
		),
		Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
		Result:   "success",
	}
}

func (h *Handler) resetApplicationSubmitting(userID int64, sessionID uint64) {
	_, _ = h.applicationFSM.Mutate(userID, h.now(), func(state *applicationFSMState) bool {
		if state.SessionID != sessionID || !state.Submitting {
			return false
		}
		state.Submitting = false
		return true
	})
}

func applicationValidateCompletedState(state applicationFSMState) string {
	for index, question := range state.Questions {
		if index >= len(state.Answers) {
			if question.IsRequired {
				return "Не все обязательные вопросы заполнены. Заполните заявку заново."
			}
			continue
		}
		answer := state.Answers[index]
		if question.IsRequired && (!answer.Answered || answer.Skipped) {
			return "Не все обязательные вопросы заполнены. Заполните заявку заново."
		}
	}
	return ""
}

func applicationRetryKeyboard() *models.InlineKeyboardMarkup {
	return &models.InlineKeyboardMarkup{
		InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton("Повторить отправку", "app:submit")},
			{
				callbackButton("Заполнить заново", "app:restart"),
				callbackButton(supportCancelLabel, "app:cancel"),
			},
		},
	}
}

func applicationSubmittingResult(action string) CallbackResult {
	return CallbackResult{
		SkipEdit:   true,
		AnswerText: applicationSubmitting,
		Result:     "user_error",
	}
}

func classifyApplicationAPIError(err error) (text, result string, terminal bool) {
	switch {
	case isAPIErrorCode(err, "APPLICATION_ALREADY_ACTIVE"):
		return "У вас уже есть активная заявка по этому набору.", "already_active", true
	case isAPIErrorCode(err, "APPLICATION_ALREADY_APPROVED"):
		return "Заявка по этому набору уже одобрена.", "already_approved", true
	case isAPIErrorCode(err, "APPLICATION_ALREADY_COMPLETED"):
		return "Ты уже прошёл этот опрос, спасибо!", "already_completed", true
	case isAPIErrorCode(err, "APPLICATION_LIMIT_REACHED"), isAPIErrorCode(err, "CAMPAIGN_FULL"):
		return "Свободные места в наборе закончились.", "campaign_full", true
	case isAPIErrorCode(err, "CAMPAIGN_NOT_OPEN"), isAPIErrorCode(err, "CAMPAIGN_CLOSED"):
		return "Приём заявок сейчас закрыт.", "campaign_closed", true
	case isAPIErrorCode(err, "RESUBMIT_COOLDOWN"), isAPIErrorCode(err, "COOLDOWN"):
		return "Повторно подать заявку пока нельзя: попробуй позже.", "cooldown", true
	case isAPIErrorCode(err, "RESUBMIT_NOT_ALLOWED"):
		return "Повторная подача после отказа недоступна.", "user_error", true
	case isAPIErrorCode(err, "ACCOUNT_NOT_LINKED"):
		return "Для подачи заявки нужно привязать игровой аккаунт.", "user_error", true
	case isAPIErrorCode(err, "ACCOUNT_BANNED"):
		return "Аккаунт заблокирован.", "user_error", true
	case isAPIErrorCode(err, "CAMPAIGN_NOT_FOUND"), isAPIErrorCode(err, "APPLICATION_NOT_FOUND"):
		return "Набор или заявка больше недоступны.", "user_error", true
	case isAPIErrorCode(err, "APPLICATION_INVALID_STATUS"):
		return "Заявка уже обработана.", "user_error", true
	case isAPIErrorCode(err, "APPLICATION_VALIDATION_FAILED"), isAPIErrorCode(err, "INVALID_REQUEST"):
		return "Проверьте ответы: сервер отклонил заявку.", "validation_error", false
	case isMaintenance(err):
		return maintenanceMessage, "api_error", false
	default:
		return temporaryMessage, "api_error", false
	}
}

func updateApplicationStage(state *applicationFSMState) {
	if state.CurrentIndex >= len(state.Questions) {
		state.Stage = applicationStagePreview
	} else {
		state.Stage = applicationStageQuestions
	}
}

func htmlEscape(value string) string {
	return escapeAdminText(value, 1000)
}
