package handlers

import (
	"context"
	"encoding/json"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func testSurveyCampaign(completed bool) *api.TelegramApplicationCampaignResponse {
	availability := api.TelegramOpenCampaign{
		ID:            9,
		Slug:          "survey-season-1",
		Title:         "Опрос после сезона",
		Kind:          "survey",
		CanApply:      !completed,
		GrantsAccess:  false,
		ApprovedCount: 0,
	}
	if completed {
		availability.BlockedReason = stringPtr("APPLICATION_ALREADY_COMPLETED")
		availability.CurrentApplication = &api.TelegramCurrentApplication{
			ID:     91,
			Status: "completed",
		}
	}
	return &api.TelegramApplicationCampaignResponse{
		ID:                9,
		Slug:              "survey-season-1",
		Title:             "Опрос после сезона",
		Kind:              "survey",
		CompletionMessage: stringPtr("Спасибо! Ответы сохранены."),
		Status:            "open",
		Availability:      availability,
		Questions: []api.TelegramApplicationQuestion{
			{
				ID:           90,
				CampaignID:   9,
				Title:        "Оцени сезон",
				QuestionType: "rating",
				IsRequired:   true,
				IsActive:     true,
				Config: api.TelegramApplicationQuestionConfig{
					Min:      appFloatPtr(1),
					Max:      appFloatPtr(10),
					MinLabel: stringPtr("Очень плохо"),
					MaxLabel: stringPtr("Отлично"),
				},
			},
		},
	}
}

func TestSurveyCommandListsOnlyOpenSurveys(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.openCampaigns = &api.TelegramOpenCampaignsResponse{Campaigns: []api.TelegramOpenCampaign{
		{ID: 7, Title: "Набор", Kind: "recruitment"},
		{ID: 8, Title: "Опрос 1", Kind: "survey"},
		{ID: 9, Title: "Опрос 2", Kind: "survey"},
	}}

	handler.Survey(context.Background(), nil, updateWithText("/survey"))
	sent := latestSent(t, messenger)
	if !strings.Contains(sent.text, "Открытые опросы") ||
		strings.Contains(sent.text, "Набор") ||
		!hasCallbackButton(sent.keyboard, "Опрос 1", "app:open:8") ||
		!hasCallbackButton(sent.keyboard, "Опрос 2", "app:open:9") {
		t.Fatalf("survey list = %q %+v", sent.text, sent.keyboard)
	}
}

func TestSurveyRatingFlowCompletionRepeatMessageAndSubmission(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	campaign := testSurveyCampaign(false)
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{9: campaign}

	start := handler.HandleApplicationCallback(context.Background(), 123, "start", "9")
	if start.Result != "success" || start.Keyboard == nil {
		t.Fatalf("survey start = %+v", start)
	}
	if !strings.Contains(start.Text, "Очень плохо (1) — Отлично (10)") {
		t.Fatalf("rating labels missing: %s", start.Text)
	}
	if len(start.Keyboard.InlineKeyboard) < 2 ||
		len(start.Keyboard.InlineKeyboard[0]) != 5 ||
		len(start.Keyboard.InlineKeyboard[1]) != 5 ||
		!hasCallbackButton(start.Keyboard, "1", "app:rat:0:1") ||
		!hasCallbackButton(start.Keyboard, "10", "app:rat:0:10") {
		t.Fatalf("rating keyboard = %+v", start.Keyboard)
	}

	// Plain text and media do not advance or panic at a rating step.
	textUpdate := updateWithText("9")
	if !handler.handleApplicationMessage(context.Background(), nil, textUpdate.Message) {
		t.Fatal("rating text was not handled")
	}
	if state, _ := handler.applicationFSM.Get(123, handler.now()); state.CurrentIndex != 0 {
		t.Fatalf("rating text advanced state: %+v", state)
	}
	if !strings.Contains(latestSent(t, messenger).text, "Выбери оценку") {
		t.Fatalf("rating hint missing: %s", latestSent(t, messenger).text)
	}

	photoUpdate := updateWithText("")
	photoUpdate.Message.Photo = []models.PhotoSize{{FileID: "photo"}}
	if !handler.handleApplicationMessage(context.Background(), nil, photoUpdate.Message) {
		t.Fatal("rating photo was not handled")
	}
	if state, _ := handler.applicationFSM.Get(123, handler.now()); state.CurrentIndex != 0 {
		t.Fatalf("rating media advanced state: %+v", state)
	}

	stale := handler.HandleApplicationCallback(context.Background(), 123, "rat", "0:11")
	if stale.Result != "user_error" || !stale.SkipEdit {
		t.Fatalf("out-of-range rating callback = %+v", stale)
	}
	chosen := handler.HandleApplicationCallback(context.Background(), 123, "rat", "0:9")
	if chosen.Result != "success" || !strings.Contains(chosen.Text, "Предпросмотр ответов") {
		t.Fatalf("rating selection = %+v", chosen)
	}
	if !hasCallbackButton(chosen.Keyboard, "Отправить ответы", "app:submit") {
		t.Fatalf("survey preview keyboard = %+v", chosen.Keyboard)
	}
	state, _ := handler.applicationFSM.Get(123, handler.now())
	if value, ok := state.Answers[0].Value.(int); !ok || value != 9 {
		t.Fatalf("rating value = %#v", state.Answers[0].Value)
	}

	apiClient.submitApplication = &api.TelegramApplicationSubmitResponse{
		ApplicationID:     91,
		Status:            "completed",
		Kind:              "survey",
		CompletionMessage: stringPtr("Спасибо! Ответы сохранены."),
	}
	submitted := handler.HandleApplicationCallback(context.Background(), 123, "submit", "")
	if submitted.Result != "success" ||
		!strings.Contains(submitted.Text, "Спасибо! Ответы сохранены.") ||
		strings.Contains(submitted.Text, "на рассмотрении") {
		t.Fatalf("survey submit = %+v", submitted)
	}
	if request := apiClient.lastSubmitRequest; len(request.Answers) != 1 ||
		request.Answers[0].QuestionID != 90 {
		t.Fatalf("survey submit request = %+v", request)
	}
	if value, ok := apiClient.lastSubmitRequest.Answers[0].Value.(int); !ok || value != 9 {
		t.Fatalf("submitted rating value = %#v", apiClient.lastSubmitRequest.Answers[0].Value)
	}

	completed := testSurveyCampaign(true)
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{9: completed}
	repeat := handler.HandleApplicationCallback(context.Background(), 123, "open", "9")
	if repeat.Result != "success" ||
		!strings.Contains(repeat.Text, "Ты уже прошёл этот опрос, спасибо!") ||
		hasCallbackButton(repeat.Keyboard, "Отозвать заявку", "app:wd_ask:91") ||
		hasCallbackButton(repeat.Keyboard, "Пройти опрос", "app:start:9") {
		t.Fatalf("repeat survey card = %+v", repeat)
	}

	text, result, terminal := classifyApplicationAPIError(apiError(409, "APPLICATION_ALREADY_COMPLETED", "x"))
	if text == "" || result != "already_completed" || !terminal {
		t.Fatalf("completed classifier = %q %q %v", text, result, terminal)
	}
}

func TestSurveyRatingValueIsEncodedAsJSONNumber(t *testing.T) {
	handler, apiClient, _, _ := newTestHandler()
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{9: testSurveyCampaign(false)}
	started := handler.HandleApplicationCallback(context.Background(), 123, "start", "9")
	if started.Result != "success" {
		t.Fatalf("survey start = %+v", started)
	}
	handler.HandleApplicationCallback(context.Background(), 123, "rat", "0:5")
	state, ok := handler.applicationFSM.Get(123, handler.now())
	if !ok {
		t.Fatal("FSM disappeared")
	}
	encoded, err := json.Marshal(state.Answers[0].Value)
	if err != nil || string(encoded) != "5" {
		t.Fatalf("rating JSON = %s err=%v", encoded, err)
	}
}

func TestServersPassivelySyncsOrdinaryGroupsWithDebounceAndTTL(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	handler.ConfigureSupport(-100999, 0, time.Minute, 555)
	fixed := time.Date(2026, 12, 19, 12, 0, 0, 0, time.UTC)
	handler.now = func() time.Time { return fixed }
	apiClient.serversResponse = &api.ServersResponse{Servers: []api.ServerInfo{{ServerName: "UnderMine"}}}

	groupUpdate := func(chatID int64, chatType models.ChatType) *models.Update {
		update := updateWithText("/servers")
		update.Message.Chat = models.Chat{
			ID:       chatID,
			Type:     chatType,
			Title:    "Игроки",
			Username: "@players",
		}
		update.Message.MessageThreadID = 17
		return update
	}

	handler.Servers(context.Background(), nil, groupUpdate(-100777, models.ChatTypeSupergroup))
	if len(apiClient.chatSyncRequests) != 1 {
		t.Fatalf("sync requests = %+v", apiClient.chatSyncRequests)
	}
	first := apiClient.chatSyncRequests[0]
	if first.ChatID != -100777 || first.BotStatus != "member" ||
		first.IsSupportGroup || first.DefaultThreadID == nil || *first.DefaultThreadID != 17 {
		t.Fatalf("passive sync request = %+v", first)
	}

	handler.Servers(context.Background(), nil, groupUpdate(-100777, models.ChatTypeSupergroup))
	if len(apiClient.chatSyncRequests) != 1 {
		t.Fatal("debounced group was synced twice")
	}

	// After the TTL the old entry is removed lazily and a new group can be synced.
	fixed = fixed.Add(11 * time.Minute)
	handler.Servers(context.Background(), nil, groupUpdate(-100778, models.ChatTypeGroup))
	if len(apiClient.chatSyncRequests) != 2 {
		t.Fatalf("sync after TTL = %+v", apiClient.chatSyncRequests)
	}
	if len(handler.chatSyncSeen) != 1 {
		t.Fatalf("expired debounce entries were not cleaned: %+v", handler.chatSyncSeen)
	}

	// Support group and private chats never trigger passive chat sync.
	handler.Servers(context.Background(), nil, groupUpdate(-100999, models.ChatTypeSupergroup))
	handler.Servers(context.Background(), nil, groupUpdate(42, models.ChatTypePrivate))
	if len(apiClient.chatSyncRequests) != 2 {
		t.Fatalf("support/private chat was synced: %+v", apiClient.chatSyncRequests)
	}

	apiClient.chatSyncErr = context.DeadlineExceeded
	fixed = fixed.Add(11 * time.Minute)
	handler.Servers(context.Background(), nil, groupUpdate(-100779, models.ChatTypeGroup))
	if !strings.Contains(latestSent(t, messenger).text, "Игровые серверы UnderMine") {
		t.Fatal("/servers response must still succeed when passive sync fails")
	}
}

func TestInactiveApplicationCommandsHiddenFromStartHelpDefaultAndDownloads(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, _ := newTestHandler()
	apiClient.profile = &api.UserProfile{RealName: "Player", Username: "player", Role: "user"}
	apiClient.downloads = &api.DownloadsResponse{
		Enabled:           true,
		AccessGateBlocked: true,
		DisabledMessage:   "Access required",
	}
	apiClient.appAvailability = &api.ApplicationAvailability{}

	handler.Start(context.Background(), nil, updateWithText("/start"))
	start := latestSent(t, messenger)
	if strings.Contains(start.text, "/apply") || strings.Contains(start.text, "/survey") ||
		hasCallbackButton(start.keyboard, "Подать заявку", "app:list:recruitment") ||
		hasCallbackButton(start.keyboard, "Пройти опрос", "app:list:survey") {
		t.Fatalf("inactive commands leaked into start: %+v", start)
	}

	messenger.messages = nil
	handler.Help(context.Background(), nil, updateWithText("/help"))
	help := latestSent(t, messenger)
	if strings.Contains(help.text, "/apply") || strings.Contains(help.text, "/survey") {
		t.Fatalf("inactive commands leaked into help: %s", help.text)
	}

	messenger.messages = nil
	handler.Default(context.Background(), nil, updateWithText("hello"))
	fallback := latestSent(t, messenger)
	if strings.Contains(fallback.text, "/apply") || strings.Contains(fallback.text, "/survey") {
		t.Fatalf("inactive commands leaked into default: %s", fallback.text)
	}

	messenger.messages = nil
	handler.Download(context.Background(), nil, updateWithText("/download"))
	gate := latestSent(t, messenger)
	if hasCallbackButton(gate.keyboard, "Подать заявку", "app:list:recruitment") ||
		hasCallbackButton(gate.keyboard, "Пройти опрос", "app:list:survey") {
		t.Fatalf("inactive commands leaked into download gate: %+v", gate.keyboard)
	}
	if !hasCallbackButton(gate.keyboard, downloadRetryLabel, "dl:open") {
		t.Fatalf("retry button missing: %+v", gate.keyboard)
	}

	recruitmentHandler, recruitmentAPI, recruitmentMessenger, _ := newTestHandler()
	recruitmentAPI.profile = &api.UserProfile{RealName: "Player", Username: "player", Role: "user"}
	recruitmentAPI.appAvailability = &api.ApplicationAvailability{HasRecruitment: true, HasAny: true}
	recruitmentHandler.Start(context.Background(), nil, updateWithText("/start"))
	recruitment := latestSent(t, recruitmentMessenger)
	if !hasCallbackButton(recruitment.keyboard, "Подать заявку", "app:list:recruitment") ||
		hasCallbackButton(recruitment.keyboard, "Пройти опрос", "app:list:survey") {
		t.Fatalf("recruitment-only start = %+v", recruitment.keyboard)
	}

	surveyHandler, surveyAPI, surveyMessenger, _ := newTestHandler()
	surveyAPI.profile = &api.UserProfile{RealName: "Player", Username: "player", Role: "user"}
	surveyAPI.appAvailability = &api.ApplicationAvailability{HasSurvey: true, HasAny: true}
	surveyHandler.Start(context.Background(), nil, updateWithText("/start"))
	survey := latestSent(t, surveyMessenger)
	if hasCallbackButton(survey.keyboard, "Подать заявку", "app:list:recruitment") ||
		!hasCallbackButton(survey.keyboard, "Пройти опрос", "app:list:survey") {
		t.Fatalf("survey-only start = %+v", survey.keyboard)
	}
}
