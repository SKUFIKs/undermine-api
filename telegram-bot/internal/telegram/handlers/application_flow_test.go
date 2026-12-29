package handlers

import (
	"bytes"
	"context"
	"encoding/json"
	"log/slog"
	"strings"
	"testing"
	"unicode/utf8"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func startFlowForTest(
	t *testing.T,
	handler *Handler,
	apiClient *fakeAPI,
	campaign *api.TelegramApplicationCampaignResponse,
) applicationFSMState {
	t.Helper()
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{
		campaign.ID: campaign,
	}
	result := handler.HandleApplicationCallback(
		context.Background(), 123, "start", "7",
	)
	if result.Result != "success" || result.Keyboard == nil {
		t.Fatalf("start flow result = %+v", result)
	}
	state, ok := handler.applicationFSM.Get(123, handler.now())
	if !ok {
		t.Fatal("application FSM was not started")
	}
	return state
}

func textAnswer(
	t *testing.T,
	handler *Handler,
	text string,
) {
	t.Helper()
	if !handler.handleApplicationMessage(context.Background(), nil, updateWithText(text).Message) {
		t.Fatalf("text %q was not consumed by application FSM", text)
	}
}

func TestApplicationFlow_AllQuestionTypesValidationNavigationAndSubmit(t *testing.T) {
	t.Parallel()

	handler, apiClient, messenger, observer := newTestHandler()
	campaign := testApplicationCampaign()
	state := startFlowForTest(t, handler, apiClient, campaign)
	if state.CurrentIndex != 0 || state.Stage != applicationStageQuestions {
		t.Fatalf("initial state = %+v", state)
	}
	if screen := handler.renderApplicationState(state); !strings.Contains(screen.Text, "Вопрос 1 из 5") {
		t.Fatalf("first question header missing: %s", screen.Text)
	}

	// Text validation and media rejection keep the current step.
	textAnswer(t, handler, "a")
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 0 {
		t.Fatalf("short text advanced to %d", state.CurrentIndex)
	}
	photoUpdate := updateWithText("")
	photoUpdate.Message.Photo = []models.PhotoSize{{FileID: "photo"}}
	if !handler.handleApplicationMessage(context.Background(), nil, photoUpdate.Message) {
		t.Fatal("media update was not consumed")
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 0 || !strings.Contains(latestSent(t, messenger).text, "без вложений") {
		t.Fatalf("media was not rejected safely: state=%+v text=%s", state, latestSent(t, messenger).text)
	}
	textAnswer(t, handler, "<script>ok")
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 1 || state.Answers[0].Value != "<script>ok" {
		t.Fatalf("text answer not stored: %+v", state)
	}

	// Optional number accepts comma decimal and rejects NaN/out-of-range values.
	textAnswer(t, handler, "NaN")
	textAnswer(t, handler, "11")
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 1 {
		t.Fatalf("invalid number advanced to %d", state.CurrentIndex)
	}
	textAnswer(t, handler, " 2,5 ")
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 2 {
		t.Fatalf("decimal answer did not advance: %+v", state)
	}
	if value, ok := state.Answers[1].Value.(json.Number); !ok || string(value) != "2.5" {
		t.Fatalf("normalized number = %#v", state.Answers[1].Value)
	}

	// Stale callback for wrong question index changes nothing.
	stale := handler.HandleApplicationCallback(context.Background(), 123, "ans", "0:0")
	if !stale.SkipEdit || stale.AnswerText != applicationStaleToast {
		t.Fatalf("stale answer result = %+v", stale)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 2 {
		t.Fatalf("stale callback mutated state: %+v", state)
	}

	// Single choice advances immediately.
	single := handler.HandleApplicationCallback(context.Background(), 123, "ans", "2:1")
	if single.Result != "success" {
		t.Fatalf("single choice result = %+v", single)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 3 || state.Answers[2].Value != "mac" {
		t.Fatalf("single choice state = %+v", state)
	}

	// Multi choice cannot finish empty, toggles in place, and enforces limits.
	emptyDone := handler.HandleApplicationCallback(context.Background(), 123, "done", "3")
	if emptyDone.Result != "user_error" {
		t.Fatalf("empty multi done = %+v", emptyDone)
	}
	handler.HandleApplicationCallback(context.Background(), 123, "tog", "3:0")
	handler.HandleApplicationCallback(context.Background(), 123, "tog", "3:1")
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if !state.Answers[3].Selected[0] || !state.Answers[3].Selected[1] || state.CurrentIndex != 3 {
		t.Fatalf("multi toggle state = %+v", state)
	}
	done := handler.HandleApplicationCallback(context.Background(), 123, "done", "3")
	if done.Result != "success" {
		t.Fatalf("multi done result = %+v", done)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 4 {
		t.Fatalf("multi did not advance: %+v", state)
	}
	if values, ok := state.Answers[3].Value.([]string); !ok ||
		len(values) != 2 || values[0] != "mods" || values[1] != "builds" {
		t.Fatalf("multi values = %#v", state.Answers[3].Value)
	}

	// Required confirm rejects "Нет" and accepts "Да".
	no := handler.HandleApplicationCallback(context.Background(), 123, "ans", "4:0")
	if no.Result != "user_error" {
		t.Fatalf("required confirm 'no' result = %+v", no)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 4 {
		t.Fatalf("rejected confirm advanced: %+v", state)
	}
	yes := handler.HandleApplicationCallback(context.Background(), 123, "ans", "4:1")
	if yes.Result != "success" {
		t.Fatalf("confirm yes result = %+v", yes)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != len(state.Questions) || state.Stage != applicationStagePreview {
		t.Fatalf("preview state = %+v", state)
	}
	preview := handler.renderApplicationState(state)
	if !strings.Contains(preview.Text, "Предпросмотр заявки") ||
		!strings.Contains(preview.Text, "&lt;script&gt;ok") ||
		!strings.Contains(preview.Text, "Моды, Сборки") {
		t.Fatalf("unexpected preview: %s", preview.Text)
	}

	// Back from preview returns to the last question and retains answers.
	back := handler.HandleApplicationCallback(context.Background(), 123, "back", "")
	if back.Result != "success" {
		t.Fatalf("back result = %+v", back)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 4 {
		t.Fatalf("back did not return to last question: %+v", state)
	}
	handler.HandleApplicationCallback(context.Background(), 123, "ans", "4:1")

	// Submit builds correctly typed JSON values.
	apiClient.submitApplication = &api.TelegramApplicationSubmitResponse{
		ApplicationID: 77, Status: "pending",
	}
	submit := handler.HandleApplicationCallback(context.Background(), 123, "submit", "")
	if submit.Result != "success" ||
		!strings.Contains(submit.Text, "Заявка отправлена") ||
		!strings.Contains(submit.Text, "Спасибо за участие") ||
		!strings.Contains(submit.Text, "О результатах мы сообщим позже") ||
		strings.Contains(submit.Text, "На рассмотрении") ||
		strings.Contains(submit.Text, "Статус") ||
		strings.Contains(submit.Text, "#77") {
		t.Fatalf("submit result = %+v", submit)
	}
	if apiClient.submitApplicationCalls != 1 {
		t.Fatalf("submit calls = %d", apiClient.submitApplicationCalls)
	}
	request := apiClient.lastSubmitRequest
	if request.TelegramID != 123 || request.CampaignID != 7 || len(request.Answers) != 5 {
		t.Fatalf("submit request = %+v", request)
	}
	if v, ok := request.Answers[1].Value.(json.Number); !ok || string(v) != "2.5" {
		t.Fatalf("number JSON value = %#v", request.Answers[1].Value)
	}
	if v, ok := request.Answers[2].Value.(string); !ok || v != "mac" {
		t.Fatalf("single JSON value = %#v", request.Answers[2].Value)
	}
	if v, ok := request.Answers[4].Value.(bool); !ok || !v {
		t.Fatalf("confirm JSON value = %#v", request.Answers[4].Value)
	}
	if _, ok := handler.applicationFSM.Get(123, handler.now()); ok {
		t.Fatal("FSM must be cleared after successful submit")
	}
	if len(observer.applicationEvents) == 0 {
		t.Fatal("application events were not observed")
	}
}

func TestApplicationFlow_SkipRestartCancelAndStaleBoundaries(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newTestHandler()
	campaign := testApplicationCampaign()
	startFlowForTest(t, handler, apiClient, campaign)
	textAnswer(t, handler, "hello")

	// Optional number may be skipped.
	skip := handler.HandleApplicationCallback(context.Background(), 123, "skip", "")
	if skip.Result != "success" {
		t.Fatalf("skip result = %+v", skip)
	}
	state, _ := handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 2 || !state.Answers[1].Skipped {
		t.Fatalf("skip state = %+v", state)
	}

	// Required single question cannot be skipped.
	requiredSkip := handler.HandleApplicationCallback(context.Background(), 123, "skip", "")
	if requiredSkip.Result != "user_error" ||
		!strings.Contains(requiredSkip.AnswerText, "Обязательный") {
		t.Fatalf("required skip = %+v", requiredSkip)
	}

	// Restart clears all answers and returns to the first question.
	restart := handler.HandleApplicationCallback(context.Background(), 123, "restart", "")
	if restart.Result != "success" {
		t.Fatalf("restart = %+v", restart)
	}
	state, _ = handler.applicationFSM.Get(123, handler.now())
	if state.CurrentIndex != 0 || state.Answers[0].Answered || state.Answers[1].Skipped {
		t.Fatalf("restart state = %+v", state)
	}

	// Back at first step is stale; submit outside preview is stale.
	back := handler.HandleApplicationCallback(context.Background(), 123, "back", "")
	if !back.SkipEdit || back.AnswerText != applicationStaleToast {
		t.Fatalf("back at first step = %+v", back)
	}
	submit := handler.HandleApplicationCallback(context.Background(), 123, "submit", "")
	if !submit.SkipEdit || submit.AnswerText != applicationStaleToast {
		t.Fatalf("submit outside preview = %+v", submit)
	}

	cancel := handler.HandleApplicationCallback(context.Background(), 123, "cancel", "")
	if cancel.Result != "success" {
		t.Fatalf("cancel result = %+v", cancel)
	}
	if _, ok := handler.applicationFSM.Get(123, handler.now()); ok {
		t.Fatal("cancel did not clear FSM")
	}
}

func TestApplicationSubmit_DoubleClickPreventionAndErrorMapping(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, _ := newTestHandler()
	campaign := testApplicationCampaign()
	startFlowForTest(t, handler, apiClient, campaign)
	_, _ = handler.applicationFSM.Mutate(123, handler.now(), func(state *applicationFSMState) bool {
		state.CurrentIndex = len(state.Questions)
		state.Stage = applicationStagePreview
		for i := range state.Answers {
			state.Answers[i] = applicationAnswerState{Answered: true, Value: "x", Display: "x"}
		}
		state.Submitting = true
		return true
	})

	duplicate := handler.HandleApplicationCallback(context.Background(), 123, "submit", "")
	if !duplicate.SkipEdit || duplicate.AnswerText != applicationSubmitting ||
		apiClient.submitApplicationCalls != 0 {
		t.Fatalf("duplicate submit = %+v calls=%d", duplicate, apiClient.submitApplicationCalls)
	}

	// API failure resets the submitting flag and keeps preview retryable.
	_, _ = handler.applicationFSM.Mutate(123, handler.now(), func(state *applicationFSMState) bool {
		state.Submitting = false
		return true
	})
	apiClient.submitApplicationErr = apiError(503, "INTERNAL_ERROR", "down")
	failed := handler.HandleApplicationCallback(context.Background(), 123, "submit", "")
	if failed.Result != "api_error" || !hasCallbackButton(failed.Keyboard, "Повторить отправку", "app:submit") {
		t.Fatalf("failed submit = %+v", failed)
	}
	state, ok := handler.applicationFSM.Get(123, handler.now())
	if !ok || state.Submitting {
		t.Fatalf("submitting flag was not reset: ok=%v state=%+v", ok, state)
	}

	tests := []struct {
		code     string
		result   string
		terminal bool
	}{
		{"APPLICATION_ALREADY_ACTIVE", "already_active", true},
		{"APPLICATION_ALREADY_APPROVED", "already_approved", true},
		{"APPLICATION_LIMIT_REACHED", "campaign_full", true},
		{"CAMPAIGN_FULL", "campaign_full", true},
		{"CAMPAIGN_NOT_OPEN", "campaign_closed", true},
		{"CAMPAIGN_CLOSED", "campaign_closed", true},
		{"RESUBMIT_COOLDOWN", "cooldown", true},
		{"COOLDOWN", "cooldown", true},
		{"RESUBMIT_NOT_ALLOWED", "user_error", true},
		{"ACCOUNT_NOT_LINKED", "user_error", true},
		{"APPLICATION_VALIDATION_FAILED", "validation_error", false},
	}
	for _, test := range tests {
		_, result, terminal := classifyApplicationAPIError(apiError(409, test.code, "x"))
		if result != test.result || terminal != test.terminal {
			t.Fatalf(
				"classify(%s) = (%s,%v), want (%s,%v)",
				test.code, result, terminal, test.result, test.terminal,
			)
		}
	}
}

func TestApplicationNumberValidationAndPreviewTruncation(t *testing.T) {
	t.Parallel()

	integerQuestion := api.TelegramApplicationQuestion{
		QuestionType: "number",
		Config: api.TelegramApplicationQuestionConfig{
			IntegerOnly: boolPtr(true),
			Min:         appFloatPtr(-5),
			Max:         appFloatPtr(5),
		},
	}
	if _, _, errText := validateApplicationNumber(integerQuestion, " 2 "); errText != "" {
		t.Fatalf("valid integer rejected: %s", errText)
	}
	if _, _, errText := validateApplicationNumber(integerQuestion, "2.5"); errText == "" {
		t.Fatal("fractional integer value must be rejected")
	}
	if _, _, errText := validateApplicationNumber(integerQuestion, "6"); errText == "" {
		t.Fatal("out-of-range integer value must be rejected")
	}

	decimalQuestion := api.TelegramApplicationQuestion{
		QuestionType: "number",
		Config: api.TelegramApplicationQuestionConfig{
			IntegerOnly: boolPtr(false),
			Min:         appFloatPtr(0.5),
			Max:         appFloatPtr(3),
		},
	}
	value, _, errText := validateApplicationNumber(decimalQuestion, " 2,25 ")
	if errText != "" {
		t.Fatalf("decimal comma rejected: %s", errText)
	}
	if number, ok := value.(json.Number); !ok || string(number) != "2.25" {
		t.Fatalf("decimal value = %#v", value)
	}
	for _, invalid := range []string{"NaN", "Inf", "-Inf", "1e999", "2..5"} {
		if _, _, errText := validateApplicationNumber(decimalQuestion, invalid); errText == "" {
			t.Fatalf("invalid number %q must be rejected", invalid)
		}
	}

	longAnswer := strings.Repeat("<", 10000)
	state := applicationFSMState{
		CampaignTitle: "Campaign",
		Questions: []api.TelegramApplicationQuestion{{
			ID: 1, Title: "Long", QuestionType: "text", IsRequired: true,
		}},
		CurrentIndex: 1,
		Answers: []applicationAnswerState{{
			Answered: true,
			Value:    longAnswer,
			Display:  longAnswer,
		}},
	}
	preview := applicationPreviewScreen(state)
	if utf8.RuneCountInString(preview.Text) > 4096 {
		t.Fatalf("preview exceeds 4096 runes: %d", utf8.RuneCountInString(preview.Text))
	}
	if strings.Contains(preview.Text, "<script>") {
		t.Fatal("preview leaked raw HTML")
	}
	if !strings.Contains(preview.Text, "&lt;") {
		t.Fatal("preview did not escape answer")
	}
}

func TestApplicationFlow_DoesNotLogAnswerOrDecisionTexts(t *testing.T) {
	t.Parallel()

	apiClient := &fakeAPI{}
	messenger := &fakeMessenger{}
	observer := &fakeObserver{}
	var logs bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&logs, &slog.HandlerOptions{Level: slog.LevelDebug}))
	handler := New(apiClient, messenger, logger, observer)
	campaign := testApplicationCampaign()
	startFlowForTest(t, handler, apiClient, campaign)
	textAnswer(t, handler, "secret-answer-unique")

	_, _ = handler.applicationFSM.Mutate(123, handler.now(), func(state *applicationFSMState) bool {
		for i := range state.Answers {
			if !state.Answers[i].Answered {
				state.Answers[i] = applicationAnswerState{Answered: true, Value: "x", Display: "x"}
			}
		}
		state.CurrentIndex = len(state.Questions)
		state.Stage = applicationStagePreview
		return true
	})
	apiClient.submitApplicationErr = apiError(500, "INTERNAL_ERROR", "decision-secret-unique")
	handler.HandleApplicationCallback(context.Background(), 123, "submit", "")

	logOutput := logs.String()
	if strings.Contains(logOutput, "secret-answer-unique") ||
		strings.Contains(logOutput, "decision-secret-unique") {
		t.Fatalf("privacy leak in logs: %s", logOutput)
	}
}

func boolPtr(value bool) *bool { return &value }

func TestApplicationQuestionHintsAndConciseTexts(t *testing.T) {
	t.Parallel()

	if got := applicationQuestionHint(api.TelegramApplicationQuestion{QuestionType: "text"}); got != "Напиши ответ." {
		t.Fatalf("default text hint = %q", got)
	}
	textQuestion := api.TelegramApplicationQuestion{
		QuestionType: "text",
		Config:       api.TelegramApplicationQuestionConfig{MaxLength: appIntPtr(500)},
	}
	if got := applicationQuestionHint(textQuestion); got != "Напиши ответ (до 500 символов)." {
		t.Fatalf("max-only text hint = %q", got)
	}
	textQuestion.Config.MinLength = appIntPtr(2)
	if got := applicationQuestionHint(textQuestion); got != "Напиши ответ (от 2 до 500 символов)." {
		t.Fatalf("range text hint = %q", got)
	}

	numberQuestion := api.TelegramApplicationQuestion{
		QuestionType: "number",
		Config:       api.TelegramApplicationQuestionConfig{IntegerOnly: boolPtr(true)},
	}
	if got := applicationQuestionHint(numberQuestion); got != "Напиши целое число." {
		t.Fatalf("integer hint = %q", got)
	}
	numberQuestion.Config.Max = appFloatPtr(99)
	if got := applicationQuestionHint(numberQuestion); got != "Напиши целое число не больше 99." {
		t.Fatalf("integer max hint = %q", got)
	}

	if got := applicationBlockedMessage(api.TelegramOpenCampaign{BlockedReason: stringPtr("CAMPAIGN_NOT_OPEN")}); got != "Приём заявок сейчас закрыт." {
		t.Fatalf("closed message = %q", got)
	}
	if got := applicationBlockedMessage(api.TelegramOpenCampaign{BlockedReason: stringPtr("APPLICATION_ALREADY_APPROVED")}); got != "Вы уже участвуете в этом наборе." {
		t.Fatalf("approved blocked message = %q", got)
	}
	if got := applicationBlockedMessage(api.TelegramOpenCampaign{BlockedReason: stringPtr("APPLICATION_ALREADY_ACTIVE")}); got != "Ты уже подал заявку на этот набор." {
		t.Fatalf("active blocked message = %q", got)
	}
}
