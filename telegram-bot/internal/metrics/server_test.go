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
	if !strings.Contains(metrics.Body.String(), "undermine_tg_bot_commands_total") {
		t.Fatalf("metrics body does not contain the command counter")
	}
}
