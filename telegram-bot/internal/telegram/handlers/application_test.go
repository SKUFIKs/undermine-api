package handlers

import (
	"context"
	"strings"
	"testing"
	"time"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func testApplicationCampaign() *api.TelegramApplicationCampaignResponse {
	return &api.TelegramApplicationCampaignResponse{
		ID:                   7,
		Slug:                 "beta",
		Title:                "Beta <wave>",
		Description:          stringPtr("Описание набора"),
		WelcomeMessage:       stringPtr("Добро пожаловать"),
		Status:               "open",
		RequireLinkedAccount: false,
		Questions: []api.TelegramApplicationQuestion{
			{
				ID: 11, CampaignID: 7, SortOrder: 0, Title: "Расскажите о себе",
				QuestionType: "text", IsRequired: true, IsActive: true,
				Config: api.TelegramApplicationQuestionConfig{MinLength: appIntPtr(2), MaxLength: appIntPtr(20)},
			},
			{
				ID: 12, CampaignID: 7, SortOrder: 1, Title: "Опыт",
				QuestionType: "number", IsRequired: false, IsActive: true,
				Config: api.TelegramApplicationQuestionConfig{Min: appFloatPtr(1), Max: appFloatPtr(10)},
			},
			{
				ID: 13, CampaignID: 7, SortOrder: 2, Title: "Платформа",
				QuestionType: "single_choice", IsRequired: true, IsActive: true,
				Config: api.TelegramApplicationQuestionConfig{
					Options: []api.TelegramApplicationQuestionOption{
						{Value: "pc", Label: "PC"},
						{Value: "mac", Label: "Mac"},
					},
				},
			},
			{
				ID: 14, CampaignID: 7, SortOrder: 3, Title: "Интересы",
				QuestionType: "multi_choice", IsRequired: true, IsActive: true,
				Config: api.TelegramApplicationQuestionConfig{
					MinSelected: appIntPtr(1),
					MaxSelected: appIntPtr(2),
					Options: []api.TelegramApplicationQuestionOption{
						{Value: "mods", Label: "Моды"},
						{Value: "builds", Label: "Сборки"},
						{Value: "events", Label: "Ивенты"},
					},
				},
			},
			{
				ID: 15, CampaignID: 7, SortOrder: 4, Title: "Правила",
				QuestionType: "confirm", IsRequired: true, IsActive: true,
			},
		},
		Availability: api.TelegramOpenCampaign{
			ID:           7,
			Title:        "Beta <wave>",
			CanApply:     true,
			GrantsAccess: true,
		},
	}
}

func appIntPtr(value int) *int              { return &value }
func appFloatPtr(value float64) *float64    { return &value }
func appTimePtr(value time.Time) *time.Time { return &value }

func TestApply_ZeroSingleAndMultipleCampaigns(t *testing.T) {
	t.Parallel()

	t.Run("zero", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{}

		handler.Apply(context.Background(), nil, updateWithText("/apply"))

		message := lastSent(t, messenger)
		if !strings.Contains(message.text, applicationEmptyListText) {
			t.Fatalf("unexpected empty text: %s", message.text)
		}
		if len(keyboardDataButtons(message.keyboard)) != 0 {
			t.Fatalf("empty state must have no buttons: %+v", message.keyboard)
		}
		if apiClient.lastOpenCampaignTelegram != 123 {
			t.Fatalf("telegram id = %d", apiClient.lastOpenCampaignTelegram)
		}
	})

	t.Run("single opens card without application counts", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		campaign := testApplicationCampaign()
		apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
			Campaigns: []api.TelegramOpenCampaign{campaign.Availability},
		}
		apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{
			campaign.ID: campaign,
		}

		handler.Apply(context.Background(), nil, updateWithText("/apply"))

		message := lastSent(t, messenger)
		for _, want := range []string{
			"Beta &lt;wave&gt;", "Описание набора", "Добро пожаловать",
			"Вопросов: 5",
		} {
			if !strings.Contains(message.text, want) {
				t.Fatalf("card missing %q: %s", want, message.text)
			}
		}
		for _, forbidden := range []string{
			"Осталось мест", "мест:", "Заявка #", "Тип:", "Статус заявки",
		} {
			if strings.Contains(message.text, forbidden) {
				t.Fatalf("card must not expose %q: %s", forbidden, message.text)
			}
		}
		if !hasCallbackButton(message.keyboard, "Подать заявку", "app:start:7") {
			t.Fatalf("start button missing: %+v", message.keyboard)
		}
	})

	t.Run("multiple shows chooser", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
			Campaigns: []api.TelegramOpenCampaign{
				{
					ID: 7, Title: "First", CanApply: true,
					CurrentApplication: &api.TelegramCurrentApplication{ID: 1, Status: "in_review"},
				},
				{ID: 8, Title: "Second", CanApply: true, CurrentApplication: &api.TelegramCurrentApplication{ID: 2, Status: "approved"}},
			},
		}

		handler.Apply(context.Background(), nil, updateWithText("/apply"))

		message := lastSent(t, messenger)
		for _, forbidden := range []string{"На рассмотрении", "Одобрена", "[Набор]", "·"} {
			if strings.Contains(message.text, forbidden) {
				t.Fatalf("campaign chooser must hide %q: %s", forbidden, message.text)
			}
		}
		if !hasCallbackButton(message.keyboard, "First", "app:open:7") ||
			!hasCallbackButton(message.keyboard, "Second", "app:open:8") {
			t.Fatalf("campaign chooser buttons missing: %+v", message.keyboard)
		}
		if apiClient.campaignDetailCalls != 0 {
			t.Fatalf("details must not be fetched for multi-choice list")
		}
	})
}

func TestCampaignCardStatuses(t *testing.T) {
	t.Parallel()

	t.Run("pending allows withdraw", func(t *testing.T) {
		t.Parallel()
		handler, _, _, _ := newTestHandler()
		campaign := testApplicationCampaign()
		campaign.Questions = nil
		campaign.Availability.CanApply = false
		campaign.Availability.BlockedReason = stringPtr("APPLICATION_ALREADY_ACTIVE")
		campaign.Availability.ActiveApplicationID = int64Ptr(44)
		campaign.Availability.ActiveApplicationStatus = stringPtr("in_review")
		campaign.Availability.CurrentApplication = &api.TelegramCurrentApplication{
			ID: 44, Status: "in_review",
		}

		card := handler.applicationCampaignCard(context.Background(), 123, campaign)
		for _, forbidden := range []string{
			"На рассмотрении", "Статус заявки", "Тип:", "Заявка #",
		} {
			if strings.Contains(card.Text, forbidden) {
				t.Fatalf("pending card must hide %q: %s", forbidden, card.Text)
			}
		}
		if !hasCallbackButton(card.Keyboard, "Отозвать заявку", "app:wd_ask:44") {
			t.Fatalf("unexpected pending card: %+v", card)
		}
		if hasCallbackButton(card.Keyboard, "Подать заявку", "app:start:7") {
			t.Fatalf("active application must not offer submit")
		}
	})

	t.Run("approved download only with grant access", func(t *testing.T) {
		t.Parallel()
		handler, _, _, _ := newTestHandler()
		for _, grants := range []bool{true, false} {
			campaign := testApplicationCampaign()
			campaign.Availability.CanApply = false
			campaign.Availability.GrantsAccess = grants
			campaign.Availability.BlockedReason = stringPtr("APPLICATION_ALREADY_APPROVED")
			campaign.Availability.CurrentApplication = &api.TelegramCurrentApplication{
				ID: 45, Status: "approved",
			}
			card := handler.applicationCampaignCard(context.Background(), 123, campaign)
			hasDownload := hasCallbackButton(card.Keyboard, downloadButtonLabel, "dl:open")
			if hasDownload != grants {
				t.Fatalf("grants=%v download button=%v", grants, hasDownload)
			}
		}
	})

	t.Run("rejected shows comment cooldown or reapply", func(t *testing.T) {
		t.Parallel()
		handler, _, _, _ := newTestHandler()
		campaign := testApplicationCampaign()
		campaign.Availability.CanApply = false
		campaign.Availability.BlockedReason = stringPtr("RESUBMIT_COOLDOWN")
		campaign.Availability.CurrentApplication = &api.TelegramCurrentApplication{
			ID:              46,
			Status:          "rejected",
			DecisionComment: stringPtr("Не хватает <деталей>"),
		}
		campaign.Availability.CooldownEndsAt = appTimePtr(time.Date(2027, 1, 2, 3, 4, 0, 0, time.UTC))
		card := handler.applicationCampaignCard(context.Background(), 123, campaign)
		for _, want := range []string{
			"Повторная подача", "02.01.2027 03:04 UTC",
		} {
			if !strings.Contains(card.Text, want) {
				t.Fatalf("rejected card missing %q: %s", want, card.Text)
			}
		}
		for _, forbidden := range []string{
			"Отклонена", "Не хватает", "Статус заявки", "Тип:",
		} {
			if strings.Contains(card.Text, forbidden) {
				t.Fatalf("rejected card must hide %q: %s", forbidden, card.Text)
			}
		}
		if hasCallbackButton(card.Keyboard, "Подать заявку заново", "app:start:7") {
			t.Fatalf("cooldown must hide reapply button")
		}

		campaign.Availability.CanApply = true
		campaign.Availability.BlockedReason = nil
		campaign.Availability.CooldownEndsAt = nil
		reapply := handler.applicationCampaignCard(context.Background(), 123, campaign)
		if !hasCallbackButton(reapply.Keyboard, "Подать заявку заново", "app:start:7") {
			t.Fatalf("reapply button missing: %+v", reapply.Keyboard)
		}
	})
}

func TestStartApplyEntry_RespectsPolicyAndCampaignErrors(t *testing.T) {
	t.Parallel()

	t.Run("shown only for open campaigns and enabled command", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player"}
		apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
			Campaigns: []api.TelegramOpenCampaign{{ID: 7, Title: "Beta", CanApply: true}},
		}
		apiClient.commandAccess = &api.TelegramCommandAccess{Role: "user"}

		handler.Start(context.Background(), nil, updateWithText("/start"))
		if !hasCallbackButton(lastSent(t, messenger).keyboard, "Подать заявку", "app:list:recruitment") {
			t.Fatalf("apply button missing: %+v", lastSent(t, messenger).keyboard)
		}

		messenger.messages = nil
		apiClient.commandAccess = &api.TelegramCommandAccess{
			Role:             "user",
			DisabledCommands: []string{"apply"},
		}
		handler.Start(context.Background(), nil, updateWithText("/start"))
		if hasCallbackButton(lastSent(t, messenger).keyboard, "Подать заявку", "app:list:recruitment") {
			t.Fatalf("disabled apply command must hide button")
		}
	})

	t.Run("campaign API failure does not break start", func(t *testing.T) {
		t.Parallel()
		handler, apiClient, messenger, _ := newTestHandler()
		apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player"}
		apiClient.openCampaignsErr = apiError(500, "INTERNAL_ERROR", "boom")
		apiClient.appAvailabilityErr = apiError(500, "INTERNAL_ERROR", "boom")

		handler.Start(context.Background(), nil, updateWithText("/start"))
		message := lastSent(t, messenger)
		if !strings.Contains(message.text, "Telegram привязан") {
			t.Fatalf("start must still succeed: %s", message.text)
		}
		if hasCallbackButton(message.keyboard, "Подать заявку", "app:list:recruitment") {
			t.Fatalf("campaign API error must hide apply button")
		}
	})
}

func TestStartLinkAccessGateRequiredShowsApplyButton(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.issueErr = apiError(403, "ACCESS_GATE_REQUIRED", "Нужен допуск <beta>")
	apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
		Campaigns: []api.TelegramOpenCampaign{{ID: 7, Title: "Beta", CanApply: true}},
	}

	handler.Start(context.Background(), nil, updateWithText("/start link_secret"))
	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "Нужен допуск &lt;beta&gt;") {
		t.Fatalf("gate message missing: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Подать заявку", "app:list:recruitment") {
		t.Fatalf("apply button missing: %+v", message.keyboard)
	}

	messenger.messages = nil
	apiClient.commandAccess = &api.TelegramCommandAccess{
		Role: "user", DisabledCommands: []string{"apply"},
	}
	handler.Start(context.Background(), nil, updateWithText("/start link_secret"))
	if hasCallbackButton(lastSent(t, messenger).keyboard, "Подать заявку", "app:list:recruitment") {
		t.Fatalf("disabled apply command must hide gate button")
	}
}

func TestDownloadAccessGateBlockedScreenAndMetrics(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	apiClient.downloads = &api.DownloadsResponse{
		Enabled:           true,
		AccessGateBlocked: true,
		DisabledMessage:   "Доступ <закрыт>",
		Platforms: []api.DownloadPlatform{{
			Platform: "windows",
			Artifacts: []api.DownloadArtifact{{
				Variant: "setup_exe", Title: "Secret", DownloadURL: "https://cdn.test/secret.exe",
			}},
		}},
	}

	handler.Download(context.Background(), nil, updateWithText("/download"))
	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "Доступ &lt;закрыт&gt;") ||
		strings.Contains(message.text, "secret.exe") {
		t.Fatalf("unexpected gate screen: %s", message.text)
	}
	if !hasCallbackButton(message.keyboard, "Подать заявку", "app:list:recruitment") ||
		!hasCallbackButton(message.keyboard, downloadRetryLabel, "dl:open") {
		t.Fatalf("missing gate buttons: %+v", message.keyboard)
	}
	if apiClient.lastDownloadsID != 123 {
		t.Fatalf("downloads telegram id = %d", apiClient.lastDownloadsID)
	}
	if len(observer.views) != 1 || observer.views[0] != "closed" {
		t.Fatalf("downloads views = %+v", observer.views)
	}

	messenger.messages = nil
	apiClient.commandAccess = &api.TelegramCommandAccess{
		Role: "user", DisabledCommands: []string{"apply"},
	}
	handler.Download(context.Background(), nil, updateWithText("/download"))
	if hasCallbackButton(lastSent(t, messenger).keyboard, "Подать заявку", "app:list:recruitment") {
		t.Fatalf("disabled apply command must hide gate apply button")
	}
}

func TestWithdrawAskAndConfirm(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, observer := newTestHandler()
	apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
		Campaigns: []api.TelegramOpenCampaign{{
			ID: 7,
			CurrentApplication: &api.TelegramCurrentApplication{
				ID: 55, Status: "pending",
			},
			ActiveApplicationID: int64Ptr(55),
		}},
	}

	ask := handler.HandleApplicationCallback(context.Background(), 123, "wd_ask", "55")
	if strings.Contains(ask.Text, "#55") || strings.Contains(ask.Text, "Заявка #") {
		t.Fatalf("withdraw prompt must not expose application number: %s", ask.Text)
	}
	if !hasCallbackButton(ask.Keyboard, "Да, отозвать", "app:wd_ok:55") ||
		!hasCallbackButton(ask.Keyboard, "Отмена", "app:open:7") {
		t.Fatalf("withdraw confirm keyboard = %+v", ask.Keyboard)
	}

	apiClient.withdrawApplication = &api.TelegramApplicationSubmitResponse{
		ApplicationID: 55, Status: "withdrawn",
	}
	confirmed := handler.HandleApplicationCallback(context.Background(), 123, "wd_ok", "55")
	if !strings.Contains(confirmed.Text, "Заявка отозвана") ||
		strings.Contains(confirmed.Text, "#55") || confirmed.Result != "success" {
		t.Fatalf("unexpected withdraw result: %+v", confirmed)
	}
	if apiClient.withdrawApplicationCalls != 1 ||
		apiClient.lastWithdrawID != 55 || apiClient.lastWithdrawTelegram != 123 {
		t.Fatalf("withdraw API call = calls:%d id:%d telegram:%d",
			apiClient.withdrawApplicationCalls, apiClient.lastWithdrawID, apiClient.lastWithdrawTelegram)
	}
	if len(observer.applicationEvents) == 0 {
		t.Fatal("application event metric was not recorded")
	}
}

func TestStartApplyDeepLinkStartsFlow(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	campaign := testApplicationCampaign()
	apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{
		Campaigns: []api.TelegramOpenCampaign{{
			ID: 7, Slug: "beta", Title: "Beta", CanApply: true,
		}},
	}
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{
		7: campaign,
	}

	handler.Start(context.Background(), nil, updateWithText("/start apply_beta"))
	message := lastSent(t, messenger)
	if !strings.Contains(message.text, "Вопрос 1 из 5") ||
		!strings.Contains(message.text, "Расскажите о себе") {
		t.Fatalf("unexpected deep-link flow screen: %+v", message)
	}
	if apiClient.lastCampaignDetailID != 7 || apiClient.lastCampaignDetailUser != 123 {
		t.Fatalf("campaign details call = id:%d user:%d",
			apiClient.lastCampaignDetailID, apiClient.lastCampaignDetailUser)
	}

	messenger.messages = nil
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{
		7: campaign,
	}
	handler.Start(context.Background(), nil, updateWithText("/start apply_7"))
	numeric := lastSent(t, messenger)
	if !strings.Contains(numeric.text, "Вопрос 1 из 5") ||
		!strings.Contains(numeric.text, "Расскажите о себе") {
		t.Fatalf("unexpected numeric deep-link flow screen: %+v", numeric)
	}

	messenger.messages = nil
	apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{}
	handler.Start(context.Background(), nil, updateWithText("/start apply_closed"))
	closed := lastSent(t, messenger)
	if !strings.Contains(closed.text, "приём заявок сейчас закрыт") ||
		!hasCallbackButton(closed.keyboard, "К наборам", "app:list") {
		t.Fatalf("unexpected closed deep-link message: %+v", closed)
	}
}
