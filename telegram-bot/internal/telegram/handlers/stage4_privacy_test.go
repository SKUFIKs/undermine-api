package handlers

import (
	"bytes"
	"context"
	"log/slog"
	"strings"
	"testing"
	"time"

	"github.com/go-telegram/bot/models"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestGroupChatsIgnorePrivateOnlyCommands(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, apiClient, messenger, _ := newTestHandler()
	update := func(text string) *models.Update {
		return updateInGroup(text)
	}

	cases := []struct {
		name string
		run  func()
	}{
		{"start", func() { handler.Start(ctx, nil, update("/start")) }},
		{"download", func() { handler.Download(ctx, nil, update("/download")) }},
		{"apply", func() { handler.Apply(ctx, nil, update("/apply")) }},
		{"support", func() { handler.Support(ctx, nil, update("/support")) }},
		{"profile", func() { handler.Profile(ctx, nil, update("/profile")) }},
		{"settings", func() { handler.Settings(ctx, nil, update("/settings")) }},
		{"unlink", func() { handler.Unlink(ctx, nil, update("/unlink")) }},
		{"help", func() { handler.Help(ctx, nil, update("/help")) }},
		{"cancel", func() { handler.Cancel(ctx, nil, update("/cancel")) }},
		{"admin", func() { handler.Admin(ctx, nil, update("/admin")) }},
		{"user", func() { handler.User(ctx, nil, update("/user steve")) }},
		{"reports", func() { handler.Reports(ctx, nil, update("/reports")) }},
		{"chat", func() { handler.Chat(ctx, nil, update("/chat")) }},
		{"maintenance", func() { handler.Maintenance(ctx, nil, update("/maintenance")) }},
	}
	for _, test := range cases {
		test := test
		t.Run(test.name, func(t *testing.T) {
			test.run()
		})
	}
	if len(messenger.messages) != 0 {
		t.Fatalf("group commands produced messages: %+v", messenger.messages)
	}
	if apiClient.profileCalls != 0 || apiClient.downloadCalls != 0 || apiClient.serversCalls != 0 ||
		apiClient.openCampaignCalls != 0 ||
		apiClient.adminCalls != 0 || apiClient.adminSearchCalls != 0 || apiClient.adminMeCalls != 0 ||
		apiClient.lastAdminActor != 0 {
		t.Fatalf("group commands called API: %+v", apiClient)
	}
}

func TestCancelSupportGroupPromptReplyClearsPromptAndStaysInGroup(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	handler, _, messenger, _ := newSupportTestHandler()
	const promptID = 501
	handler.supportState.setPrompt(promptID, 42, 900, time.Minute, time.Now())

	update := groupReplyUpdate(promptID, BuildSupportPromptText(42), "/cancel")
	handler.Cancel(ctx, nil, update)

	if _, ok := handler.supportState.getPrompt(promptID, time.Now()); ok {
		t.Fatal("prompt must be cleared by /cancel reply")
	}
	if len(messenger.messages) != 1 {
		t.Fatalf("messages = %+v, want one group notice", messenger.messages)
	}
	msg := messenger.messages[0]
	if msg.chatID != testSupportGroupID || msg.text != supportCancelDone {
		t.Fatalf("group cancel notice = %+v", msg)
	}
}

func TestStage4HandlersDoNotLogSensitiveText(t *testing.T) {
	t.Parallel()

	ctx := context.Background()
	apiClient := &fakeAPI{}
	messenger := &fakeMessenger{}
	observer := &fakeObserver{}
	var logs bytes.Buffer
	logger := slog.New(slog.NewTextHandler(&logs, &slog.HandlerOptions{Level: slog.LevelDebug}))
	handler := New(apiClient, messenger, logger, observer)
	handler.now = func() time.Time {
		return time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	}

	const (
		secretChat    = "CHAT_TEXT_SECRET_123"
		secretTitle   = "REPORT_TITLE_SECRET_456"
		secretSummary = "REPORT_SUMMARY_SECRET_789"
		secretNote    = "ADMIN_NOTE_SECRET_321"
		secretReason  = "BAN_REASON_SECRET_654"
	)

	apiClient.adminChatResponse = &api.AdminChatResponse{
		Enabled: true,
		Items: []api.AdminChatMessage{{
			ID: 1, PlayerName: "Steve", Message: secretChat, SentAt: 100,
		}},
		Page: 1, PageSize: 15, TotalPages: 1,
		Servers: []api.AdminChatServer{{ServerID: 7, ServerName: "Main"}},
	}
	handler.Chat(ctx, nil, updateWithText("/chat"))

	apiClient.adminReports = &api.AdminReportPage{
		Items: []api.AdminReportListItem{{
			ID: 10, Username: stringPtr("Steve"), DeviceID: "dev-0123456789abcdef",
			Kind: "launcher", Title: secretTitle, Status: "new", CreatedAt: 100,
		}},
		Page: 1, PageSize: 5, TotalPages: 1,
	}
	handler.Reports(ctx, nil, updateWithText("/reports"))

	apiClient.adminMe = &api.AdminMe{
		Role: "moderator", Permissions: []string{"reports.view", "reports.manage"},
	}
	apiClient.adminReport = &api.AdminReportDetails{
		ID: 10, Username: stringPtr("Steve"), DeviceID: "dev-0123456789abcdef",
		Kind: "launcher", Title: secretTitle, Summary: secretSummary, Status: "new",
		AdminNote: stringPtr(secretNote), CreatedAt: 100,
	}
	handler.HandleAdminReportsCallback(ctx, 123, "view", "10")
	apiClient.updateAdminReportErr = apiError(403, "FORBIDDEN", "forbidden")
	handler.HandleAdminReportsCallback(ctx, 123, "note", "10")
	handler.Default(ctx, nil, updateWithText(secretNote))

	// Ban flow errors log only API metadata and never the reason.
	handler.supportState.setState(123, supportFSMCreate, 0, time.Minute, handler.now())
	apiClient.adminUserCard = standardAdminCard()
	handler.HandleAdminUserCallback(ctx, 123, "ban", "42")
	handler.HandleAdminBanCallback(ctx, 123, "dur", "perm")
	handler.Default(ctx, nil, updateWithText(secretReason))
	handler.Default(ctx, nil, updateWithPhoto("photo-1", 10))
	handler.HandleAdminBanCallback(ctx, 123, "done_files", "")
	apiClient.banAdminErr = apiError(403, "FORBIDDEN", "forbidden")
	handler.HandleAdminBanCallback(ctx, 123, "confirm", "")

	output := logs.String()
	for _, secret := range []string{secretChat, secretTitle, secretSummary, secretNote, secretReason} {
		if strings.Contains(output, secret) {
			t.Fatalf("handler logs leaked %q:\n%s", secret, output)
		}
	}
}
