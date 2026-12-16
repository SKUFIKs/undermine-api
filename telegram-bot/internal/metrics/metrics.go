// Package metrics defines the bot's Prometheus collectors and HTTP server.
package metrics

import (
	"net/http"
	"time"

	"github.com/prometheus/client_golang/prometheus"
	"github.com/prometheus/client_golang/prometheus/promhttp"
)

// Metrics owns an isolated Prometheus registry so tests can create independent instances.
type Metrics struct {
	registry       *prometheus.Registry
	commands       *prometheus.CounterVec
	callbacks      *prometheus.CounterVec
	downloadsViews *prometheus.CounterVec
	supportEvents  *prometheus.CounterVec
	apiRequests    *prometheus.CounterVec
	apiDuration    *prometheus.HistogramVec
	panics         prometheus.Counter
}

// New creates and registers the bot business metrics in a fresh registry.
func New() *Metrics {
	registry := prometheus.NewRegistry()

	m := &Metrics{
		registry: registry,
		commands: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_commands_total",
				Help: "Telegram commands grouped by command and result.",
			},
			[]string{"command", "result"},
		),
		callbacks: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_callbacks_total",
				Help: "Telegram callback button presses grouped by module, action and result.",
			},
			[]string{"module", "action", "result"},
		),
		downloadsViews: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_downloads_views_total",
				Help: "Download screens rendered by platform or menu state.",
			},
			[]string{"platform"},
		),
		supportEvents: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_support_events_total",
				Help: "Telegram support flow events grouped by action and result.",
			},
			[]string{"action", "result"},
		),
		apiRequests: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_api_requests_total",
				Help: "Calls to the UnderMineApi internal bot API grouped by endpoint and HTTP status.",
			},
			[]string{"endpoint", "status"},
		),
		apiDuration: prometheus.NewHistogramVec(
			prometheus.HistogramOpts{
				Name:    "undermine_tg_bot_api_duration_seconds",
				Help:    "Duration of calls to the UnderMineApi internal bot API.",
				Buckets: prometheus.DefBuckets,
			},
			[]string{"endpoint"},
		),
		panics: prometheus.NewCounter(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_panics_total",
				Help: "Recovered panics in Telegram update handlers.",
			},
		),
	}

	registry.MustRegister(
		m.commands,
		m.callbacks,
		m.downloadsViews,
		m.supportEvents,
		m.apiRequests,
		m.apiDuration,
		m.panics,
	)

	return m
}

// Handler returns the Prometheus exposition handler for this registry.
func (m *Metrics) Handler() http.Handler {
	return promhttp.HandlerFor(m.registry, promhttp.HandlerOpts{})
}

// Command records a handled command. It is nil-safe so tests can omit metrics.
func (m *Metrics) Command(command, result string) {
	if m == nil {
		return
	}
	m.commands.WithLabelValues(command, result).Inc()
}

var (
	allowedCallbackModules = map[string]struct{}{
		"dl": {}, "adm": {}, "sup": {}, "profile": {}, "servers": {},
		"notify": {}, "unlink": {}, "unknown": {},
	}
	allowedCallbackActions = map[string]struct{}{
		"open": {}, "windows": {}, "macos": {}, "macos_arm64": {}, "macos_x64": {},
		"linux": {}, "manual": {}, "view": {}, "ask_on": {}, "ask_off": {},
		"set_on": {}, "set_off": {}, "start": {}, "append": {}, "cancel": {},
		"reply": {}, "close": {}, "refresh": {}, "stub": {}, "ask": {},
		"confirm": {}, "unknown": {},
	}
	allowedCallbackResults = map[string]struct{}{
		"success": {}, "user_error": {}, "api_error": {}, "rate_limited": {},
		"cooldown": {}, "unknown": {},
	}
	allowedDownloadViews = map[string]struct{}{
		"menu": {}, "closed": {}, "windows": {}, "macos_arm64": {},
		"macos_x64": {}, "linux": {}, "manual": {},
	}
	allowedSupportActions = map[string]struct{}{
		"create": {}, "append": {}, "admin_reply": {}, "close": {}, "unknown": {},
	}
	allowedSupportResults = map[string]struct{}{
		"success": {}, "user_blocked": {}, "cooldown": {}, "api_error": {}, "unknown": {},
	}
)

// Callback records one handled callback query with bounded labels. Unknown or malformed
// callback routes are always mapped to "unknown" so raw callback_data never reaches labels.
func (m *Metrics) Callback(module, action, result string) {
	if m == nil {
		return
	}

	if _, ok := allowedCallbackModules[module]; !ok {
		module = "unknown"
	}
	if _, ok := allowedCallbackActions[action]; !ok {
		action = "unknown"
	}
	if _, ok := allowedCallbackResults[result]; !ok {
		result = "unknown"
	}

	m.callbacks.WithLabelValues(module, action, result).Inc()
}

// DownloadsView records one rendered download screen. Only the fixed platform labels are
// accepted; anything else is ignored to keep metric cardinality bounded.
func (m *Metrics) DownloadsView(platform string) {
	if m == nil {
		return
	}
	if _, ok := allowedDownloadViews[platform]; !ok {
		return
	}
	m.downloadsViews.WithLabelValues(platform).Inc()
}

// SupportEvent records one support flow event with bounded action/result labels.
func (m *Metrics) SupportEvent(action, result string) {
	if m == nil {
		return
	}
	if _, ok := allowedSupportActions[action]; !ok {
		action = "unknown"
	}
	if _, ok := allowedSupportResults[result]; !ok {
		result = "unknown"
	}
	m.supportEvents.WithLabelValues(action, result).Inc()
}

// APIRequest records one internal API call status ("200", "401", "timeout", ...).
func (m *Metrics) APIRequest(endpoint, status string) {
	if m == nil {
		return
	}
	m.apiRequests.WithLabelValues(endpoint, status).Inc()
}

// APIDuration records one internal API call duration.
func (m *Metrics) APIDuration(endpoint string, duration time.Duration) {
	if m == nil {
		return
	}
	m.apiDuration.WithLabelValues(endpoint).Observe(duration.Seconds())
}

// Panic records a recovered handler panic.
func (m *Metrics) Panic() {
	if m == nil {
		return
	}
	m.panics.Inc()
}
