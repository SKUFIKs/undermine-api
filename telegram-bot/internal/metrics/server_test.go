package metrics

import (
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
)

func TestHealthAndMetricsHandlers(t *testing.T) {
	t.Parallel()

	collector := New()
	collector.Command("start", "success")
	collector.DownloadsView("menu")
	collector.DownloadsView("not-a-real-platform")
	collector.Callback("dl", "open", "success")
	collector.Callback("dl", "raw-secret", "success")
	collector.Callback("servers", "refresh", "cooldown")
	collector.Callback("unlink", "confirm", "success")
	collector.Callback("notify", "open", "success")
	collector.Callback("notify", "toggle", "success")
	collector.SupportEvent("create", "success")
	collector.SupportEvent("raw-secret", "something")
	collector.Notification("server.down", "sent")
	collector.Notification("raw-secret", "raw-result")
	collector.NotificationLag(2.5)
	collector.NotificationLag(-1)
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
		"undermine_tg_bot_notifications_total",
		"undermine_tg_bot_notification_lag_seconds",
		`event_type="server.down"`,
		`result="sent"`,
		`event_type="unknown"`,
	} {
		if !strings.Contains(body, want) {
			t.Fatalf("metrics body does not contain %q", want)
		}
	}
	for _, unwanted := range []string{"not-a-real-platform", "raw-secret", "raw-result"} {
		if strings.Contains(body, unwanted) {
			t.Fatalf("metrics body leaked unexpected label %q", unwanted)
		}
	}
}
