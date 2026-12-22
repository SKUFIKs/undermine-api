package handlers

import (
	"context"
	"fmt"
	"strconv"
	"strings"

	"github.com/go-telegram/bot"
	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

const (
	applicationEmptyListText   = "Сейчас нет открытых наборов."
	applicationEmptyAllText    = "Сейчас нет открытых наборов и опросов."
	applicationEmptySurveyText = "Сейчас нет открытых опросов."
	applicationStaleToast      = "Этот шаг уже неактуален"
	applicationSubmitting      = "Заявка уже отправляется."
	applicationCancelText      = "Заявка отменена."
)

func (h *Handler) clearApplicationFSMForUser(userID int64) {
	if h.applicationFSM != nil {
		h.applicationFSM.Clear(userID, h.now())
	}
}

func (h *Handler) clearSupportAdminAndApplicationFSMs(userID int64) {
	h.clearAdminFSMForUser(userID)
	if h.supportState != nil {
		h.supportState.clearState(userID)
	}
	h.clearApplicationFSMForUser(userID)
}

func (h *Handler) clearApplicationForOtherFlow(userID int64) {
	h.clearApplicationFSMForUser(userID)
}

func (h *Handler) applicationSubmitting(userID int64) bool {
	if h.applicationFSM == nil {
		return false
	}
	state, ok := h.applicationFSM.Get(userID, h.now())
	return ok && state.Submitting
}

func (h *Handler) shouldShowApplyEntry(ctx context.Context, userID int64) bool {
	showRecruitment, _ := h.applicationEntryVisibility(ctx, userID)
	return showRecruitment
}

func (h *Handler) applicationEntryVisibility(
	ctx context.Context,
	userID int64,
) (showRecruitment, showSurvey bool) {
	availability := h.ApplicationAvailability(ctx)
	showRecruitment = availability.HasRecruitment &&
		h.commandAllowed(ctx, userID, commandApply)
	showSurvey = availability.HasSurvey &&
		h.commandAllowed(ctx, userID, commandSurvey)
	return showRecruitment, showSurvey
}

func (h *Handler) applicationEntryButtons(
	ctx context.Context,
	userID int64,
) []models.InlineKeyboardButton {
	showRecruitment, showSurvey := h.applicationEntryVisibility(ctx, userID)
	var buttons []models.InlineKeyboardButton
	if showRecruitment {
		buttons = append(buttons, callbackButton("Подать заявку", "app:list:recruitment"))
	}
	if showSurvey {
		buttons = append(buttons, callbackButton("Пройти опрос", "app:list:survey"))
	}
	return buttons
}

// startApplyDeepLinkResult opens the campaign card for /start apply_<slug>. Closed or unknown
// slugs get a concise message and a button back to the campaign list.
func (h *Handler) startApplyDeepLinkResult(ctx context.Context, userID int64, payload string) CallbackResult {
	slug := strings.TrimSpace(strings.TrimPrefix(payload, "apply_"))
	if slug == "" || len(slug) > 80 {
		return CallbackResult{
			Text:     "Ссылка на набор недействительна.",
			Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
			Result:   "user_error",
		}
	}
	campaigns, err := h.api.GetOpenCampaigns(ctx, userID)
	if err != nil {
		return h.applicationFetchError(ctx, err)
	}
	var target *api.TelegramOpenCampaign
	if campaigns != nil {
		for index := range campaigns.Campaigns {
			if strings.EqualFold(strings.TrimSpace(campaigns.Campaigns[index].Slug), slug) {
				target = &campaigns.Campaigns[index]
				break
			}
		}
	}
	if target == nil {
		return CallbackResult{
			Text:     "Набор не найден или приём заявок сейчас закрыт.",
			Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
			Result:   "user_error",
		}
	}
	requiredCommand := commandApply
	if strings.EqualFold(strings.TrimSpace(target.Kind), "survey") {
		requiredCommand = commandSurvey
	}
	if !h.commandAllowed(ctx, userID, requiredCommand) {
		return CallbackResult{
			Text:     "Эта форма недоступна для твоей роли.",
			Keyboard: singleCallbackKeyboard("К списку", "app:list"),
			Result:   "user_error",
		}
	}
	if h.applicationSubmitting(userID) {
		return CallbackResult{Text: applicationSubmitting, Result: "user_error"}
	}
	h.clearSupportAdminAndApplicationFSMs(userID)
	details, err := h.api.GetCampaignDetails(ctx, target.ID, userID)
	if err != nil {
		return h.applicationFetchError(ctx, err)
	}
	if details == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	return h.applicationCampaignCard(details)
}

// Apply handles the private /apply command.
func (h *Handler) Apply(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/apply" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	if h.applicationSubmitting(message.From.ID) {
		h.send(ctx, message.Chat.ID, applicationSubmitting, commandApply, "user_error")
		return
	}
	h.clearSupportAdminAndApplicationFSMs(message.From.ID)
	result := h.applicationListScreen(ctx, message.From.ID, "recruitment")
	h.observeApplication("list", result.Result)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandApply, result.Result)
}

// Survey handles the private /survey command and shows only open surveys.
func (h *Handler) Survey(ctx context.Context, _ *bot.Bot, update *models.Update) {
	message, ok := userMessage(update)
	if !ok {
		return
	}
	command, _ := parseCommand(message.Text)
	if command != "/survey" {
		h.Default(ctx, nil, update)
		return
	}
	if message.Chat.Type != models.ChatTypePrivate {
		return
	}

	if h.applicationSubmitting(message.From.ID) {
		h.send(ctx, message.Chat.ID, applicationSubmitting, commandSurvey, "user_error")
		return
	}
	h.clearSupportAdminAndApplicationFSMs(message.From.ID)
	result := h.applicationListScreen(ctx, message.From.ID, "survey")
	h.observeApplication("list", result.Result)
	h.sendWithKeyboard(ctx, message.Chat.ID, result.Text, result.Keyboard, commandSurvey, result.Result)
}

// HandleApplicationCallback serves all app:* callback routes.
func (h *Handler) HandleApplicationCallback(
	ctx context.Context,
	userID int64,
	action string,
	arg string,
) CallbackResult {
	switch action {
	case "list":
		if h.applicationSubmitting(userID) {
			return CallbackResult{SkipEdit: true, AnswerText: applicationSubmitting, Result: "user_error"}
		}
		h.clearSupportAdminAndApplicationFSMs(userID)
		kindFilter := ""
		if arg == "recruitment" || arg == "survey" {
			kindFilter = arg
		}
		result := h.applicationListScreen(ctx, userID, kindFilter)
		h.observeApplication("list", result.Result)
		return result

	case "open":
		campaignID, ok := parseAdminID(arg)
		if !ok {
			return h.staleApplicationCallback("open", "user_error")
		}
		if h.applicationSubmitting(userID) {
			return CallbackResult{SkipEdit: true, AnswerText: applicationSubmitting, Result: "user_error"}
		}
		h.clearSupportAdminAndApplicationFSMs(userID)
		campaign, err := h.api.GetCampaignDetails(ctx, campaignID, userID)
		if err != nil {
			result := h.applicationFetchError(ctx, err)
			h.observeApplication("open", result.Result)
			return result
		}
		if campaign == nil {
			h.observeApplication("open", "api_error")
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		h.observeApplication("open", "success")
		return h.applicationCampaignCard(campaign)

	case "start":
		campaignID, ok := parseAdminID(arg)
		if !ok {
			return h.staleApplicationCallback("start", "user_error")
		}
		if h.applicationSubmitting(userID) {
			return CallbackResult{SkipEdit: true, AnswerText: applicationSubmitting, Result: "user_error"}
		}
		return h.startApplicationFlow(ctx, userID, campaignID)

	case "ans":
		qIdx, optIdx, ok := parseIndexPair(arg)
		if !ok {
			return h.staleApplicationCallback("answer", "user_error")
		}
		return h.applicationAnswerCallback(ctx, userID, qIdx, optIdx)

	case "tog":
		qIdx, optIdx, ok := parseIndexPair(arg)
		if !ok {
			return h.staleApplicationCallback("toggle", "user_error")
		}
		return h.applicationToggleCallback(ctx, userID, qIdx, optIdx)

	case "rat":
		qIdx, rating, ok := parseIndexPair(arg)
		if !ok {
			return h.staleApplicationCallback("answer", "user_error")
		}
		return h.applicationRatingCallback(ctx, userID, qIdx, rating)

	case "done":
		qIdx, ok := parseApplicationIndex(arg)
		if !ok {
			return h.staleApplicationCallback("answer", "user_error")
		}
		return h.applicationDoneCallback(ctx, userID, qIdx)

	case "back":
		return h.applicationBackCallback(ctx, userID)

	case "skip":
		return h.applicationSkipCallback(ctx, userID)

	case "restart":
		return h.applicationRestartCallback(ctx, userID)

	case "cancel":
		return h.applicationCancelCallback(ctx, userID)

	case "submit":
		return h.applicationSubmitCallback(ctx, userID)

	case "wd_ask":
		applicationID, ok := parseAdminID(arg)
		if !ok {
			return h.staleApplicationCallback("withdraw_ask", "user_error")
		}
		return h.applicationWithdrawAsk(ctx, userID, applicationID)

	case "wd_ok":
		applicationID, ok := parseAdminID(arg)
		if !ok {
			return h.staleApplicationCallback("withdraw_confirm", "user_error")
		}
		return h.applicationWithdrawConfirm(ctx, userID, applicationID)

	default:
		return h.staleApplicationCallback("unknown", "user_error")
	}
}

func (h *Handler) startApplicationFlow(
	ctx context.Context,
	userID, campaignID int64,
) CallbackResult {
	h.clearSupportAdminAndApplicationFSMs(userID)
	campaign, err := h.api.GetCampaignDetails(ctx, campaignID, userID)
	if err != nil {
		result := h.applicationFetchError(ctx, err)
		h.observeApplication("start", result.Result)
		return result
	}
	if campaign == nil {
		h.observeApplication("start", "api_error")
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	if !campaign.Availability.CanApply {
		card := h.applicationCampaignCard(campaign)
		card.AnswerText = applicationBlockedMessage(campaign.Availability)
		card.Result = applicationBlockedResult(campaign.Availability)
		h.observeApplication("start", card.Result)
		return card
	}

	questions := make([]api.TelegramApplicationQuestion, 0, len(campaign.Questions))
	for _, question := range campaign.Questions {
		if question.IsActive {
			questions = append(questions, question)
		}
	}
	if len(questions) == 0 {
		h.observeApplication("start", "user_error")
		return CallbackResult{
			Text:     "В этом наборе пока нет вопросов для заполнения.",
			Keyboard: singleCallbackKeyboard("К списку", "app:list"),
			Result:   "user_error",
		}
	}

	state := applicationFSMState{
		CampaignID:    campaign.ID,
		CampaignTitle: campaign.Title,
		CampaignKind:  campaign.Kind,
		Questions:     questions,
		CurrentIndex:  0,
		Stage:         applicationStageQuestions,
		Answers:       make([]applicationAnswerState, len(questions)),
	}
	if h.applicationFSM == nil {
		h.applicationFSM = newApplicationFSMStore(
			h.applicationFSMTTL,
			h.observeApplicationFSMActive,
		)
	}
	h.applicationFSM.Start(userID, state, h.now())
	h.observeApplication("start", "success")
	return h.renderApplicationState(state)
}

func (h *Handler) applicationListScreen(
	ctx context.Context,
	userID int64,
	kindFilter string,
) CallbackResult {
	campaigns, err := h.api.GetOpenCampaigns(ctx, userID)
	if err != nil {
		return h.applicationFetchError(ctx, err)
	}
	if kindFilter == "" && !h.commandAllowed(ctx, userID, commandApply) &&
		h.commandAllowed(ctx, userID, commandSurvey) {
		kindFilter = "survey"
	}
	var items []api.TelegramOpenCampaign
	if campaigns != nil {
		for _, campaign := range campaigns.Campaigns {
			if kindFilter == "" || strings.EqualFold(applicationCampaignKind(campaign.Kind), kindFilter) {
				items = append(items, campaign)
			}
		}
	}
	if len(items) == 0 {
		emptyText := applicationEmptyAllText
		if kindFilter == "survey" {
			emptyText = applicationEmptySurveyText
		} else if kindFilter == "recruitment" {
			emptyText = applicationEmptyListText
		}
		return CallbackResult{
			Text:     emptyText,
			Keyboard: emptyInlineKeyboard(),
			Result:   "success",
		}
	}
	if len(items) == 1 {
		campaign := items[0]
		details, detailErr := h.api.GetCampaignDetails(ctx, campaign.ID, userID)
		if detailErr != nil {
			return h.applicationFetchError(ctx, detailErr)
		}
		if details == nil {
			return CallbackResult{Text: temporaryMessage, Result: "api_error"}
		}
		return h.applicationCampaignCard(details)
	}

	var rows [][]models.InlineKeyboardButton
	var b strings.Builder
	if kindFilter == "survey" {
		b.WriteString("Открытые опросы UnderMine\n\nВыбери опрос:")
	} else if kindFilter == "recruitment" {
		b.WriteString("Открытые наборы UnderMine\n\nВыбери набор:")
	} else {
		b.WriteString("Открытые наборы и опросы UnderMine\n\nВыбери:")
	}
	for _, campaign := range items {
		fmt.Fprintf(
			&b,
			"\n\n• [%s] %s",
			escapeAdminText(applicationKindLabel(campaign.Kind), 20),
			escapeAdminText(campaign.Title, 100),
		)
		if campaign.MaxApproved != nil {
			remaining := *campaign.MaxApproved - campaign.ApprovedCount
			if remaining < 0 {
				remaining = 0
			}
			fmt.Fprintf(&b, " · осталось мест: %d", remaining)
		}
		if status := applicationCurrentStatusLabel(campaign); status != "" {
			fmt.Fprintf(&b, " · %s", status)
		}
		label := truncateRunes(strings.TrimSpace(campaign.Title), 60)
		if label == "" {
			label = fmt.Sprintf("Набор #%d", campaign.ID)
		}
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(label, fmt.Sprintf("app:open:%d", campaign.ID)),
		})
	}
	return CallbackResult{
		Text:     safeHTMLTruncate(b.String(), 4096),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func (h *Handler) applicationCampaignCard(
	campaign *api.TelegramApplicationCampaignResponse,
) CallbackResult {
	if campaign == nil {
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	availability := campaign.Availability
	var b strings.Builder
	fmt.Fprintf(
		&b,
		"<b>%s</b>",
		safeHTMLTruncate(escapeAdminText(campaign.Title, 300), 240),
	)
	fmt.Fprintf(&b, "\nТип: <b>%s</b>", escapeAdminText(applicationKindLabel(campaign.Kind), 20))
	if description := strings.TrimSpace(derefString(campaign.Description)); description != "" {
		b.WriteString("\n\n")
		b.WriteString(safeHTMLTruncate(escapeAdminText(description, 500), 900))
	}
	if welcome := strings.TrimSpace(derefString(campaign.WelcomeMessage)); welcome != "" {
		b.WriteString("\n\n")
		b.WriteString(safeHTMLTruncate(escapeAdminText(welcome, 500), 900))
	}
	fmt.Fprintf(&b, "\n\nВопросов: %d", len(campaign.Questions))
	if availability.MaxApproved != nil {
		remaining := *availability.MaxApproved - availability.ApprovedCount
		if remaining < 0 {
			remaining = 0
		}
		fmt.Fprintf(&b, "\nОсталось мест: %d из %d", remaining, *availability.MaxApproved)
	}

	if current := availability.CurrentApplication; current != nil {
		fmt.Fprintf(
			&b,
			"\n\nЗаявка #%d: <b>%s</b>",
			current.ID,
			applicationStatusLabel(current.Status),
		)
		if comment := strings.TrimSpace(derefString(current.DecisionComment)); comment != "" {
			fmt.Fprintf(
				&b,
				"\nКомментарий: %s",
				safeHTMLTruncate(escapeAdminText(comment, 500), 600),
			)
		}
	}
	if message := applicationBlockedMessage(availability); message != "" &&
		(availability.CurrentApplication == nil ||
			(availability.CurrentApplication.Status != "approved" &&
				availability.CurrentApplication.Status != "pending" &&
				availability.CurrentApplication.Status != "in_review")) {
		b.WriteString("\n\n")
		b.WriteString(safeHTMLTruncate(escapeAdminText(message, 500), 500))
	}
	if availability.CooldownEndsAt != nil && availability.BlockedReason != nil &&
		*availability.BlockedReason == "RESUBMIT_COOLDOWN" {
		fmt.Fprintf(&b, "\nПовторная подача будет доступна: %s", formatDate(availability.CooldownEndsAt, h.location()))
	}

	rows := make([][]models.InlineKeyboardButton, 0, 4)
	activeID := applicationActiveID(availability)
	if activeID > 0 {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton("Отозвать заявку", fmt.Sprintf("app:wd_ask:%d", activeID)),
		})
	}
	if availability.CanApply {
		label := "Подать заявку"
		if strings.EqualFold(applicationCampaignKind(campaign.Kind), "survey") {
			label = "Пройти опрос"
		}
		if availability.CurrentApplication != nil &&
			availability.CurrentApplication.Status == "rejected" &&
			!strings.EqualFold(applicationCampaignKind(campaign.Kind), "survey") {
			label = "Подать заявку заново"
		}
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(label, fmt.Sprintf("app:start:%d", campaign.ID)),
		})
	}
	if availability.CurrentApplication != nil &&
		availability.CurrentApplication.Status == "approved" &&
		availability.GrantsAccess {
		rows = append(rows, []models.InlineKeyboardButton{
			callbackButton(downloadButtonLabel, "dl:open"),
		})
	}
	rows = append(rows, []models.InlineKeyboardButton{
		callbackButton("К списку", "app:list"),
	})

	return CallbackResult{
		Text:     safeTelegramText(b.String()),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: rows},
		Result:   "success",
	}
}

func applicationActiveID(availability api.TelegramOpenCampaign) int64 {
	if availability.ActiveApplicationID != nil && *availability.ActiveApplicationID > 0 {
		return *availability.ActiveApplicationID
	}
	if availability.CurrentApplication != nil &&
		(availability.CurrentApplication.Status == "pending" ||
			availability.CurrentApplication.Status == "in_review") {
		return availability.CurrentApplication.ID
	}
	return 0
}

func applicationCurrentStatusLabel(campaign api.TelegramOpenCampaign) string {
	if campaign.CurrentApplication == nil {
		return ""
	}
	return applicationStatusLabel(campaign.CurrentApplication.Status)
}

func applicationStatusLabel(status string) string {
	switch strings.ToLower(strings.TrimSpace(status)) {
	case "pending":
		return "На рассмотрении"
	case "in_review":
		return "На рассмотрении"
	case "approved":
		return "Заявка одобрена"
	case "rejected":
		return "Заявка отклонена"
	case "withdrawn":
		return "Заявка отозвана"
	case "completed":
		return "Опрос пройден"
	default:
		return escapeAdminText(status, 40)
	}
}

func applicationBlockedMessage(availability api.TelegramOpenCampaign) string {
	reason := strings.TrimSpace(derefString(availability.BlockedReason))
	switch reason {
	case "ACCOUNT_BANNED":
		return "Аккаунт заблокирован."
	case "CAMPAIGN_NOT_OPEN", "CAMPAIGN_CLOSED":
		return "Приём заявок сейчас закрыт."
	case "APPLICATION_ALREADY_APPROVED":
		return "Заявка по этому набору уже одобрена."
	case "APPLICATION_ALREADY_ACTIVE":
		return "У тебя уже есть активная заявка на этот набор."
	case "APPLICATION_ALREADY_COMPLETED":
		return "Ты уже прошёл этот опрос, спасибо!"
	case "APPLICATION_LIMIT_REACHED", "CAMPAIGN_FULL":
		return "Свободные места в наборе закончились."
	case "ACCOUNT_NOT_LINKED":
		return "Привяжи игровой аккаунт, чтобы подать заявку."
	case "RESUBMIT_NOT_ALLOWED":
		return "Повторная подача после отказа недоступна."
	case "RESUBMIT_COOLDOWN", "COOLDOWN":
		return "Повторная подача пока недоступна."
	default:
		return ""
	}
}

func applicationBlockedResult(availability api.TelegramOpenCampaign) string {
	reason := strings.TrimSpace(derefString(availability.BlockedReason))
	switch reason {
	case "APPLICATION_LIMIT_REACHED", "CAMPAIGN_FULL":
		return "campaign_full"
	case "CAMPAIGN_NOT_OPEN", "CAMPAIGN_CLOSED":
		return "campaign_closed"
	case "APPLICATION_ALREADY_APPROVED":
		return "already_approved"
	case "APPLICATION_ALREADY_ACTIVE":
		return "already_active"
	case "APPLICATION_ALREADY_COMPLETED":
		return "already_completed"
	case "RESUBMIT_COOLDOWN", "COOLDOWN":
		return "cooldown"
	case "":
		return "success"
	default:
		return "user_error"
	}
}

func applicationCampaignKind(kind string) string {
	value := strings.ToLower(strings.TrimSpace(kind))
	if value == "" {
		return "recruitment"
	}
	return value
}

func applicationKindLabel(kind string) string {
	if applicationCampaignKind(kind) == "survey" {
		return "Опрос"
	}
	return "Набор"
}

func (h *Handler) applicationWithdrawAsk(
	ctx context.Context,
	userID, applicationID int64,
) CallbackResult {
	if h.applicationSubmitting(userID) {
		return CallbackResult{SkipEdit: true, AnswerText: applicationSubmitting, Result: "user_error"}
	}
	h.clearAdminFSMForUser(userID)
	if h.supportState != nil {
		h.supportState.clearState(userID)
	}
	h.clearApplicationFSMForUser(userID)
	cancelData := "app:list"
	if campaigns, err := h.api.GetOpenCampaigns(ctx, userID); err == nil && campaigns != nil {
		for _, campaign := range campaigns.Campaigns {
			if (campaign.CurrentApplication != nil && campaign.CurrentApplication.ID == applicationID) ||
				(campaign.ActiveApplicationID != nil && *campaign.ActiveApplicationID == applicationID) {
				cancelData = fmt.Sprintf("app:open:%d", campaign.ID)
				break
			}
		}
	}
	h.observeApplication("withdraw_ask", "success")
	return CallbackResult{
		Text: fmt.Sprintf(
			"Отозвать заявку #%d?\n\nПотом сможешь подать её снова, если приём ещё открыт.",
			applicationID,
		),
		Keyboard: &models.InlineKeyboardMarkup{InlineKeyboard: [][]models.InlineKeyboardButton{
			{callbackButton("Да, отозвать", fmt.Sprintf("app:wd_ok:%d", applicationID))},
			{callbackButton("Отмена", cancelData)},
		}},
		Result: "success",
	}
}

func (h *Handler) applicationWithdrawConfirm(
	ctx context.Context,
	userID, applicationID int64,
) CallbackResult {
	response, err := h.api.WithdrawApplication(ctx, applicationID, userID)
	if err != nil {
		h.logAPIError(ctx, commandApply, err)
		result := "api_error"
		text := temporaryMessage
		switch {
		case isAPIErrorCode(err, "APPLICATION_NOT_FOUND"):
			result = "user_error"
			text = "Заявка не найдена или уже недоступна."
		case isAPIErrorCode(err, "APPLICATION_INVALID_STATUS"):
			result = "user_error"
			text = "Заявка уже обработана и не может быть отозвана."
		case isAPIErrorCode(err, "ACCOUNT_BANNED"):
			result = "user_error"
			text = "Аккаунт заблокирован."
		case isMaintenance(err):
			text = maintenanceMessage
		}
		h.observeApplication("withdraw_confirm", result)
		return CallbackResult{
			Text:     text,
			Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
			Result:   result,
		}
	}
	if response == nil {
		h.observeApplication("withdraw_confirm", "api_error")
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
	h.clearApplicationFSMForUser(userID)
	h.observeApplication("withdraw_confirm", "success")
	return CallbackResult{
		Text:     fmt.Sprintf("Заявка #%d отозвана.", response.ApplicationID),
		Keyboard: singleCallbackKeyboard("К наборам", "app:list"),
		Result:   "success",
	}
}

func (h *Handler) applicationFetchError(ctx context.Context, err error) CallbackResult {
	h.logAPIError(ctx, commandApply, err)
	if isMaintenance(err) {
		return CallbackResult{Text: maintenanceMessage, Result: "api_error"}
	}
	switch {
	case isAPIErrorCode(err, "CAMPAIGN_NOT_FOUND"):
		return CallbackResult{
			Text:     "Набор не найден или приём заявок уже закрыт.",
			Keyboard: singleCallbackKeyboard("К списку", "app:list"),
			Result:   "user_error",
		}
	case isAPIErrorCode(err, "ACCOUNT_BANNED"):
		return CallbackResult{
			Text:     "Аккаунт заблокирован.",
			Keyboard: singleCallbackKeyboard("К списку", "app:list"),
			Result:   "user_error",
		}
	default:
		return CallbackResult{Text: temporaryMessage, Result: "api_error"}
	}
}

func (h *Handler) staleApplicationCallback(action, result string) CallbackResult {
	h.observeApplication(action, result)
	return CallbackResult{
		SkipEdit:   true,
		AnswerText: applicationStaleToast,
		Result:     result,
	}
}

func parseApplicationIndex(value string) (int, bool) {
	trimmed := strings.TrimSpace(value)
	if trimmed == "" || len(trimmed) > 6 {
		return 0, false
	}
	for i := range trimmed {
		if trimmed[i] < '0' || trimmed[i] > '9' {
			return 0, false
		}
	}
	parsed, err := strconv.Atoi(trimmed)
	if err != nil || parsed < 0 {
		return 0, false
	}
	return parsed, true
}

func parseIndexPair(value string) (int, int, bool) {
	left, right, ok := strings.Cut(value, ":")
	if !ok {
		return 0, 0, false
	}
	first, okFirst := parseApplicationIndex(left)
	second, okSecond := parseApplicationIndex(right)
	if !okFirst || !okSecond {
		return 0, 0, false
	}
	return first, second, true
}

func safeTelegramText(text string) string {
	if len([]rune(text)) <= 4096 {
		return text
	}
	return string([]rune(text)[:4095]) + "…"
}

func safeHTMLTruncate(escaped string, maxRunes int) string {
	if maxRunes <= 0 {
		return ""
	}
	runes := []rune(escaped)
	if len(runes) <= maxRunes {
		return escaped
	}
	if maxRunes == 1 {
		return "…"
	}
	truncated := string(runes[:maxRunes-1])
	if index := strings.LastIndex(truncated, "&"); index >= 0 &&
		!strings.Contains(truncated[index:], ";") {
		truncated = truncated[:index]
	}
	return truncated + "…"
}
