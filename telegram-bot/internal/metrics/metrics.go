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
	registry    *prometheus.Registry
	commands    *prometheus.CounterVec
	apiRequests *prometheus.CounterVec
	apiDuration *prometheus.HistogramVec
	panics      prometheus.Counter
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

	registry.MustRegister(m.commands, m.apiRequests, m.apiDuration, m.panics)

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
