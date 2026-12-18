package metrics

import (
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestHealthAndMetricsHandlers(t *testing.T) {
	t.Parallel()

	collector := New()
	collector.Command("start", "success")
	collector.Command("apply", "success")
	collector.Command("raw-command", "raw-result")
	collector.DownloadsView("menu")
	collector.DownloadsView("not-a-real-platform")
	collector.Callback("dl", "open", "success")
	collector.Callback("dl", "raw-secret", "success")
	collector.Callback("servers", "refresh", "cooldown")
	collector.Callback("unlink", "confirm", "success")
	collector.Callback("notify", "open", "success")
	collector.Callback("notify", "toggle", "success")
	collector.Callback("adm", "rep", "success")
	collector.Callback("app", "open", "success")
	collector.SupportEvent("create", "success")
	collector.SupportEvent("raw-secret", "something")
	collector.ApplicationEvent("submit", "success")
	collector.ApplicationEvent("raw-secret", "raw-result")
	collector.AdminAction("ban", "success")
	collector.AdminAction("raw-action", "raw-result")
	collector.SetFSMActive(2)
	collector.SetNotificationsWorkerEnabled(true)
	collector.SetNotificationsWorkerHeartbeat(1_700_000_000)
	collector.APIRequest("get_admin_me", "200")
	collector.APIRequest("submit_application", "200")
	collector.APIRequest("raw-endpoint", "500")
	collector.APIDuration("get_admin_me", time.Second)
	collector.Notification("server.down", "sent")
	collector.Notification("application.approved", "sent")
	collector.Notification("raw-secret", "raw-result")
	collector.NotificationLag(2.5)
	collector.NotificationLag(-1)
	collector.Panic()
	server := NewServer("127.0.0.1:0", collector, slog.New(slog.NewTextHandler(io.Discard, nil)))

	health := httptest.NewRecorder()
	server.handler().ServeHTTP(health, httptest.NewRequest(http.MethodGet, "/healthz", nil))
	if health.Code != http.StatusOK || health.Body.String() != "OK" {
		t.Fatalf("health response = %d %q", health.Code, health.Body.String())
	}

	metrics := httptest.NewRecorder()
	server.handler().ServeHTTP(metrics, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	if metrics.Code != http.StatusOK {
		t.Fatalf("metrics status = %d", metrics.Code)
	}
	body := metrics.Body.String()
	for _, want := range []string{
		"undermine_tg_bot_commands_total",
		"undermine_tg_bot_callbacks_total",
		"undermine_tg_bot_downloads_views_total",
		"undermine_tg_bot_support_events_total",
		"undermine_tg_bot_applications_events_total",
		`action="create"`,
		`result="success"`,
		`action="open"`,
		`module="dl"`,
		`module="servers"`,
		`action="refresh"`,
		`result="cooldown"`,
		`module="unlink"`,
		`action="confirm"`,
		`action="unknown"`,
		`platform="menu"`,
		`module="notify"`,
		`action="toggle"`,
		`module="adm"`,
		`module="app"`,
		`command="apply"`,
		`action="rep"`,
		"undermine_tg_bot_admin_actions_total",
		`action="ban"`,
		"undermine_tg_bot_fsm_active 2",
		"undermine_tg_bot_notifications_worker_enabled 1",
		"undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds",
		`endpoint="get_admin_me"`,
		`endpoint="submit_application"`,
		`endpoint="unknown"`,
		"undermine_tg_bot_api_requests_total",
		"undermine_tg_bot_api_duration_seconds",
		"undermine_tg_bot_notifications_total",
		"undermine_tg_bot_notification_lag_seconds",
		`event_type="server.down"`,
		`event_type="application.approved"`,
		`result="sent"`,
		`event_type="unknown"`,
		"undermine_tg_bot_panics_total",
	} {
		if !strings.Contains(body, want) {
			t.Fatalf("metrics body does not contain %q", want)
		}
	}
	for _, unwanted := range []string{
		"not-a-real-platform", "raw-secret", "raw-result", "raw-action", "raw-endpoint",
		"raw-command",
	} {
		if strings.Contains(body, unwanted) {
			t.Fatalf("metrics body leaked unexpected label %q", unwanted)
		}
	}
}

func TestMetricsWorkerEnabledToggleAndHeartbeatValues(t *testing.T) {
	t.Parallel()

	collector := New()
	collector.SetNotificationsWorkerEnabled(true)
	collector.SetNotificationsWorkerHeartbeat(1_700_000_000)
	collector.APIDuration("get_admin_me", 2*time.Second)
	collector.Command("user", "user_error")

	recorder := httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	body := recorder.Body.String()
	for _, want := range []string{
		"undermine_tg_bot_notifications_worker_enabled 1",
		"undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds",
		"undermine_tg_bot_api_duration_seconds_count",
		`command="user",result="user_error"`,
	} {
		if !strings.Contains(body, want) {
			t.Fatalf("metrics body does not contain %q:\n%s", want, body)
		}
	}
	foundHeartbeat := false
	for _, line := range strings.Split(body, "\n") {
		if strings.HasPrefix(line, "undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds ") {
			foundHeartbeat = true
			value := strings.TrimSpace(strings.TrimPrefix(line,
				"undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds "))
			if value == "0" {
				t.Fatalf("heartbeat gauge = %q, want non-zero timestamp", value)
			}
		}
	}
	if !foundHeartbeat {
		t.Fatal("heartbeat gauge line missing")
	}

	collector.SetNotificationsWorkerEnabled(false)
	recorder = httptest.NewRecorder()
	collector.Handler().ServeHTTP(recorder, httptest.NewRequest(http.MethodGet, "/metrics", nil))
	if !strings.Contains(recorder.Body.String(), "undermine_tg_bot_notifications_worker_enabled 0") {
		t.Fatalf("worker enabled gauge did not switch to 0:\n%s", recorder.Body.String())
	}
}
