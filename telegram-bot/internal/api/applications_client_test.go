package api

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func TestApplicationEndpointsAndMetrics(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodGet &&
			r.URL.Path == "/api/internal/v1/telegram/applications/open":
			if r.URL.Query().Get("telegramId") != "123" {
				t.Errorf("open telegramId = %q", r.URL.Query().Get("telegramId"))
			}
			_, _ = w.Write([]byte(`{"campaigns":[{
				"id":7,"slug":"beta","title":"Beta","description":"desc","welcomeMessage":"welcome",
				"requireLinkedAccount":false,"canApply":true,"blockedReason":null,
				"activeApplicationId":null,"activeApplicationStatus":null,"cooldownEndsAt":null,
				"grantsAccess":true,"maxApproved":5,"approvedCount":2,
				"currentApplication":{"id":55,"status":"rejected","decisionComment":"fix","reviewedAt":"2026-12-18T10:00:00Z"}
			}]}`))

		case r.Method == http.MethodGet &&
			r.URL.Path == "/api/internal/v1/telegram/applications/campaigns/7":
			if r.URL.Query().Get("telegramId") != "123" {
				t.Errorf("details telegramId = %q", r.URL.Query().Get("telegramId"))
			}
			_, _ = w.Write([]byte(`{
				"id":7,"slug":"beta","title":"Beta","description":null,"welcomeMessage":null,
				"status":"open","requireLinkedAccount":true,"startsAt":null,"endsAt":null,
				"questions":[{
					"id":11,"campaignId":7,"sortOrder":0,"title":"Q","helpText":"help",
					"questionType":"multi_choice","isRequired":true,"isActive":true,
					"config":{"minSelected":1,"maxSelected":2,"options":[
						{"value":"a","label":"A"},{"value":"b","label":"B"},{"value":"c","label":"C"}
					]}
				}],
				"availability":{"id":7,"title":"Beta","canApply":true,"grantsAccess":true,"maxApproved":5,"approvedCount":2}
			}`))

		case r.Method == http.MethodGet &&
			r.URL.Path == "/api/internal/v1/telegram/applications/availability":
			_, _ = w.Write([]byte(`{
				"hasRecruitment":true,"hasSurvey":false,"hasAny":true,
				"recruitmentCount":2,"surveyCount":0,"checkedAt":"2026-12-22T10:00:00Z"
			}`))

		case r.Method == http.MethodPost &&
			r.URL.Path == "/api/internal/v1/telegram/applications":
			var request TelegramApplicationSubmitRequest
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode submit: %v", err)
			}
			if request.TelegramID != 123 || request.CampaignID != 7 ||
				len(request.Answers) != 2 || request.Answers[0].QuestionID != 11 {
				t.Errorf("submit request = %+v", request)
			}
			_, _ = w.Write([]byte(`{"applicationId":77,"status":"pending"}`))

		case r.Method == http.MethodPost &&
			r.URL.Path == "/api/internal/v1/telegram/applications/55/withdraw":
			var request TelegramApplicationWithdrawRequest
			if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
				t.Errorf("decode withdraw: %v", err)
			}
			if request.TelegramID != 123 {
				t.Errorf("withdraw request = %+v", request)
			}
			_, _ = w.Write([]byte(`{"applicationId":55,"status":"withdrawn"}`))

		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.String())
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	ctx := context.Background()

	open, err := client.GetOpenCampaigns(ctx, 123)
	if err != nil || len(open.Campaigns) != 1 {
		t.Fatalf("GetOpenCampaigns = %+v err=%v", open, err)
	}
	campaign := open.Campaigns[0]
	if !campaign.GrantsAccess || campaign.MaxApproved == nil || *campaign.MaxApproved != 5 ||
		campaign.ApprovedCount != 2 || campaign.CurrentApplication == nil ||
		campaign.CurrentApplication.ID != 55 ||
		campaign.CurrentApplication.DecisionComment == nil ||
		*campaign.CurrentApplication.DecisionComment != "fix" {
		t.Fatalf("open campaign = %+v", campaign)
	}

	details, err := client.GetCampaignDetails(ctx, 7, 123)
	if err != nil || details == nil || len(details.Questions) != 1 {
		t.Fatalf("GetCampaignDetails = %+v err=%v", details, err)
	}

	availability, err := client.GetApplicationAvailability(ctx)
	if err != nil || availability == nil || !availability.HasRecruitment ||
		availability.HasSurvey || availability.RecruitmentCount != 2 {
		t.Fatalf("GetApplicationAvailability = %+v err=%v", availability, err)
	}
	question := details.Questions[0]
	if question.Config.MinSelected == nil || *question.Config.MinSelected != 1 ||
		len(question.Config.Options) != 3 || question.Config.Options[1].Value != "b" ||
		!details.Availability.GrantsAccess {
		t.Fatalf("campaign details = %+v", details)
	}

	submitted, err := client.SubmitApplication(ctx, TelegramApplicationSubmitRequest{
		TelegramID: 123,
		CampaignID: 7,
		Answers: []TelegramApplicationAnswer{
			{QuestionID: 11, Value: []string{"a", "b"}},
			{QuestionID: 12, Value: "text"},
		},
	})
	if err != nil || submitted.ApplicationID != 77 || submitted.Status != "pending" {
		t.Fatalf("SubmitApplication = %+v err=%v", submitted, err)
	}

	withdrawn, err := client.WithdrawApplication(ctx, 55, 123)
	if err != nil || withdrawn.ApplicationID != 55 || withdrawn.Status != "withdrawn" {
		t.Fatalf("WithdrawApplication = %+v err=%v", withdrawn, err)
	}

	wantEndpoints := map[string]bool{
		"get_open_campaigns": false, "get_application_availability": false,
		"get_campaign_details": false,
		"submit_application":   false, "withdraw_application": false,
	}
	for _, observed := range observer.requests {
		if _, ok := wantEndpoints[observed.endpoint]; ok && observed.status == "200" {
			wantEndpoints[observed.endpoint] = true
		}
	}
	for endpoint, seen := range wantEndpoints {
		if !seen {
			t.Fatalf("endpoint %q not observed: %+v", endpoint, observer.requests)
		}
	}
}

func TestSyncChatPostsMembershipAndRecordsMetric(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost || r.URL.Path != "/api/internal/v1/telegram/chats/sync" {
			t.Errorf("unexpected request %s %s", r.Method, r.URL.String())
		}
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		var request TelegramKnownChatSyncRequest
		if err := json.NewDecoder(r.Body).Decode(&request); err != nil {
			t.Errorf("decode request: %v", err)
		}
		if request.ChatID != -100500 || request.ChatType != "supergroup" ||
			request.BotStatus != "administrator" || request.Title != "News" {
			t.Errorf("sync request = %+v", request)
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{
			"chatId":-100500,"chatType":"supergroup","title":"News",
			"botStatus":"administrator","isAnnouncementEnabled":true,"updatedAt":1700000000
		}`))
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	chat, err := client.SyncChat(context.Background(), TelegramKnownChatSyncRequest{
		ChatID:    -100500,
		ChatType:  "supergroup",
		Title:     "News",
		BotStatus: "administrator",
	})
	if err != nil || chat == nil || chat.ChatID != -100500 || !chat.IsAnnouncementEnabled {
		t.Fatalf("SyncChat = %+v err=%v", chat, err)
	}
	seen := false
	for _, observed := range observer.requests {
		if observed.endpoint == "sync_chat" && observed.status == "200" {
			seen = true
		}
	}
	if !seen {
		t.Fatalf("sync_chat metric not recorded: %+v", observer.requests)
	}
}
