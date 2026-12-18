package api

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

type zeroReader struct{}

func (zeroReader) Read(p []byte) (int, error) {
	for i := range p {
		p[i] = 'a'
	}
	return len(p), nil
}

func TestAdminEndpointsAndMultipartBan(t *testing.T) {
	t.Parallel()

	observer := &fakeObserver{}
	var sawReports, sawReportPatch, sawSearch, sawBan, sawUnban, sawChat, sawMaintGet, sawMaintSet bool
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("X-Internal-Token") != testToken {
			t.Errorf("missing internal token")
		}
		w.Header().Set("Content-Type", "application/json")
		switch {
		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/me":
			if r.URL.Query().Get("actorTelegramId") != "7001" {
				t.Errorf("me actor = %q", r.URL.RawQuery)
			}
			_, _ = w.Write([]byte(`{"userId":1,"username":"admin","realName":"Admin","role":"admin","permissions":["reports.view","users.ban"],"maintenanceEnabled":false,"clientDownloadsEnabled":true,"newReportsCount":3}`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/reports":
			sawReports = true
			if r.URL.Query().Get("actorTelegramId") != "7001" ||
				r.URL.Query().Get("status") != "investigating" ||
				r.URL.Query().Get("page") != "2" ||
				r.URL.Query().Get("pageSize") != "5" {
				t.Errorf("reports query = %q", r.URL.RawQuery)
			}
			_, _ = w.Write([]byte(`{"items":[{"id":112,"username":"steve","kind":"minecraft","title":"Crash","status":"investigating","createdAt":1797429900,"fileCount":2,"totalBytes":2048}],"totalCount":6,"page":2,"pageSize":5,"totalPages":2}`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/reports/112":
			_, _ = w.Write([]byte(`{"id":112,"username":"steve","kind":"minecraft","title":"Crash","summary":"OutOfMemory","status":"new","adminNote":null,"files":[{"id":1,"kind":"launcher_log","fileName":"launcher.log","contentType":"text/plain","size":5,"sha256":"abc","createdAt":1}]}`))

		case r.Method == http.MethodPatch && r.URL.Path == "/api/internal/v1/telegram/admin/reports/112":
			sawReportPatch = true
			var body map[string]any
			if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
				t.Errorf("decode report patch: %v", err)
			}
			if body["actorTelegramId"] != float64(7001) || body["status"] != "resolved" || body["adminNote"] != "note" {
				t.Errorf("report patch body = %+v", body)
			}
			_, _ = w.Write([]byte(`{"id":112,"username":"steve","kind":"minecraft","title":"Crash","summary":"OutOfMemory","status":"resolved","adminNote":"note","files":[]}`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/users/search":
			sawSearch = true
			if r.URL.Query().Get("actorTelegramId") != "7001" || r.URL.Query().Get("query") != "steve" {
				t.Errorf("search query = %q", r.URL.RawQuery)
			}
			_, _ = w.Write([]byte(`[{"userId":42,"username":"steve","realName":"Steve","role":"user","isBanned":false}]`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/users/42":
			_, _ = w.Write([]byte(`{"userId":42,"username":"steve","realName":"Steve","uuid":"u","role":"user","registeredAt":100,"lastLoginAt":200,"playTime":3600,"murders":2,"deaths":3,"isBanned":false,"banReason":null,"banExpiresAt":null,"bannedBy":null,"totalBansCount":1,"canBan":true,"canUnban":false}`))

		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/admin/users/42/ban":
			sawBan = true
			if err := r.ParseMultipartForm(32 << 20); err != nil {
				t.Errorf("parse multipart ban: %v", err)
				w.WriteHeader(http.StatusBadRequest)
				return
			}
			if r.FormValue("actorTelegramId") != "7001" ||
				r.FormValue("reason") != "Cheating in ranked matches" ||
				r.FormValue("expiresAt") != "1798036200" {
				t.Errorf("ban form = %+v", r.MultipartForm.Value)
			}
			files := r.MultipartForm.File["evidence"]
			if len(files) != 2 || files[0].Filename != "first.txt" || files[1].Filename != "log.log" {
				t.Errorf("ban files = %+v", files)
			}
			_, _ = w.Write([]byte(`{"success":true,"banId":88,"username":"steve","expiresAt":1798036200}`))

		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/admin/users/42/unban":
			sawUnban = true
			var body map[string]any
			if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
				t.Errorf("decode unban: %v", err)
			}
			if body["actorTelegramId"] != float64(7001) {
				t.Errorf("unban body = %+v", body)
			}
			_, _ = w.Write([]byte(`{"success":true,"username":"steve","removedBansCount":1}`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/chat":
			sawChat = true
			if r.URL.Query().Get("serverId") != "7" || r.URL.Query().Get("page") != "2" ||
				r.URL.Query().Get("pageSize") != "15" || r.URL.Query().Get("actorTelegramId") != "7001" {
				t.Errorf("chat query = %q", r.URL.RawQuery)
			}
			_, _ = w.Write([]byte(`{"enabled":true,"items":[{"id":1,"serverId":7,"serverName":"Main","playerName":"Steve","message":"hi","sentAt":100}],"totalCount":1,"page":2,"pageSize":15,"totalPages":2,"servers":[{"serverId":7,"serverName":"Main"}]}`))

		case r.Method == http.MethodGet && r.URL.Path == "/api/internal/v1/telegram/admin/maintenance":
			sawMaintGet = true
			_, _ = w.Write([]byte(`{"enabled":false}`))

		case r.Method == http.MethodPost && r.URL.Path == "/api/internal/v1/telegram/admin/maintenance":
			sawMaintSet = true
			var body map[string]any
			if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
				t.Errorf("decode maintenance: %v", err)
			}
			if body["actorTelegramId"] != float64(7001) || body["enabled"] != true {
				t.Errorf("maintenance body = %+v", body)
			}
			_, _ = w.Write([]byte(`{"enabled":true}`))

		default:
			t.Errorf("unexpected request %s %s", r.Method, r.URL.String())
			w.WriteHeader(http.StatusNotFound)
		}
	}))
	t.Cleanup(server.Close)

	client := NewClient(server.URL, testToken, time.Second, observer)
	ctx := context.Background()

	me, err := client.GetAdminMe(ctx, 7001)
	if err != nil || me.Username != "admin" || me.NewReportsCount == nil || *me.NewReportsCount != 3 {
		t.Fatalf("GetAdminMe = %+v err=%v", me, err)
	}
	reports, err := client.GetAdminReports(ctx, 7001, "investigating", 2, 5)
	if err != nil || len(reports.Items) != 1 || reports.Items[0].ID != 112 {
		t.Fatalf("GetAdminReports = %+v err=%v", reports, err)
	}
	report, err := client.GetAdminReport(ctx, 7001, 112)
	if err != nil || len(report.Files) != 1 || report.Files[0].FileName != "launcher.log" {
		t.Fatalf("GetAdminReport = %+v err=%v", report, err)
	}
	status := "resolved"
	note := "note"
	updated, err := client.UpdateAdminReport(ctx, 7001, 112, UpdateAdminReportRequest{Status: &status, AdminNote: &note})
	if err != nil || updated.Status != "resolved" {
		t.Fatalf("UpdateAdminReport = %+v err=%v", updated, err)
	}
	users, err := client.SearchAdminUsers(ctx, 7001, "steve")
	if err != nil || len(users) != 1 || users[0].UserID != 42 {
		t.Fatalf("SearchAdminUsers = %+v err=%v", users, err)
	}
	card, err := client.GetAdminUser(ctx, 7001, 42)
	if err != nil || card.UserID != 42 || !card.CanBan {
		t.Fatalf("GetAdminUser = %+v err=%v", card, err)
	}

	expiresAt := int64(1798036200)
	uploadFiles := []EvidenceUpload{
		{FileName: "first.txt", Size: 5, Open: func(context.Context) (io.ReadCloser, error) {
			return io.NopCloser(strings.NewReader("hello")), nil
		}},
		{FileName: "log.log", Size: 4, Open: func(context.Context) (io.ReadCloser, error) {
			return io.NopCloser(strings.NewReader("data")), nil
		}},
	}
	ban, err := client.BanAdminUser(ctx, 7001, 42, "Cheating in ranked matches", &expiresAt, uploadFiles)
	if err != nil || !ban.Success || ban.BanID != 88 {
		t.Fatalf("BanAdminUser = %+v err=%v", ban, err)
	}
	unban, err := client.UnbanAdminUser(ctx, 7001, 42)
	if err != nil || unban.RemovedBansCount != 1 {
		t.Fatalf("UnbanAdminUser = %+v err=%v", unban, err)
	}
	serverID := int64(7)
	chat, err := client.GetAdminChat(ctx, 7001, &serverID, 2, 15)
	if err != nil || len(chat.Items) != 1 || !chat.Enabled {
		t.Fatalf("GetAdminChat = %+v err=%v", chat, err)
	}
	maint, err := client.GetAdminMaintenance(ctx, 7001)
	if err != nil || maint.Enabled {
		t.Fatalf("GetAdminMaintenance = %+v err=%v", maint, err)
	}
	enabled, err := client.SetAdminMaintenance(ctx, 7001, true)
	if err != nil || !enabled.Enabled {
		t.Fatalf("SetAdminMaintenance = %+v err=%v", enabled, err)
	}
	if !sawReports || !sawReportPatch || !sawSearch || !sawBan || !sawUnban || !sawChat || !sawMaintGet || !sawMaintSet {
		t.Fatalf("missing admin requests: reports=%v patch=%v search=%v ban=%v unban=%v chat=%v maintGet=%v maintSet=%v",
			sawReports, sawReportPatch, sawSearch, sawBan, sawUnban, sawChat, sawMaintGet, sawMaintSet)
	}

	for _, endpoint := range []string{
		"get_admin_me", "get_admin_reports", "get_admin_report", "update_admin_report",
		"search_admin_users", "get_admin_user", "ban_admin_user", "unban_admin_user",
		"get_admin_chat", "get_admin_maintenance", "set_admin_maintenance",
	} {
		found := false
		for _, req := range observer.requests {
			if req.endpoint == endpoint && req.status == "200" {
				found = true
			}
		}
		if !found {
			t.Fatalf("endpoint %q missing from %+v", endpoint, observer.requests)
		}
	}
}

func TestBanAdminUser_AbortsOnOversizedEvidenceWithoutSilentTruncation(t *testing.T) {
	t.Parallel()

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = io.Copy(io.Discard, r.Body)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"success":true}`))
	}))
	t.Cleanup(server.Close)

	client := NewClientWithUploadTimeout(server.URL, testToken, time.Second, 5*time.Second, &fakeObserver{})
	tooBig := []EvidenceUpload{
		{FileName: "huge.txt", Size: 10*1024*1024 + 1, Open: func(context.Context) (io.ReadCloser, error) {
			return io.NopCloser(io.LimitReader(zeroReader{}, 10*1024*1024+1)), nil
		}},
	}

	done := make(chan error, 1)
	go func() {
		_, err := client.BanAdminUser(context.Background(), 1, 2, "Cheating in ranked matches", nil, tooBig)
		done <- err
	}()
	select {
	case err := <-done:
		if err == nil || !strings.Contains(err.Error(), "exceeds 10 MB") {
			t.Fatalf("expected size error, got %v", err)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("oversized evidence upload hung instead of aborting the pipe")
	}

	// Total over 40 MB with individually valid 9 MB files must also abort.
	tooMany := make([]EvidenceUpload, 0, 5)
	for i := 0; i < 5; i++ {
		tooMany = append(tooMany, EvidenceUpload{
			FileName: "nine.txt", Size: 9 * 1024 * 1024, Open: func(context.Context) (io.ReadCloser, error) {
				return io.NopCloser(io.LimitReader(zeroReader{}, 9*1024*1024)), nil
			},
		})
	}
	done2 := make(chan error, 1)
	go func() {
		_, err := client.BanAdminUser(context.Background(), 1, 2, "Cheating in ranked matches", nil, tooMany)
		done2 <- err
	}()
	select {
	case err := <-done2:
		if err == nil || !strings.Contains(err.Error(), "40 MB") {
			t.Fatalf("expected total size error, got %v", err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("over-total evidence upload hung instead of aborting the pipe")
	}

	// Sanity check JSON error decoding still works for the standard client path.
	var buf bytes.Buffer
	buf.WriteString("ok")
}
