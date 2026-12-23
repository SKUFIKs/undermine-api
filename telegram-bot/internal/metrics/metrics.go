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
	registry                     *prometheus.Registry
	commands                     *prometheus.CounterVec
	callbacks                    *prometheus.CounterVec
	downloadsViews               *prometheus.CounterVec
	supportEvents                *prometheus.CounterVec
	applicationEvents            *prometheus.CounterVec
	notifications                *prometheus.CounterVec
	notificationLag              prometheus.Histogram
	adminActions                 *prometheus.CounterVec
	fsmActive                    prometheus.Gauge
	notificationsWorkerEnabled   prometheus.Gauge
	notificationsWorkerHeartbeat prometheus.Gauge
	apiRequests                  *prometheus.CounterVec
	apiDuration                  *prometheus.HistogramVec
	panics                       prometheus.Counter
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
		applicationEvents: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_applications_events_total",
				Help: "Recruitment application flow events grouped by action and result.",
			},
			[]string{"action", "result"},
		),
		notifications: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_notifications_total",
				Help: "Telegram notification delivery attempts grouped by event type and result.",
			},
			[]string{"event_type", "result"},
		),
		notificationLag: prometheus.NewHistogram(
			prometheus.HistogramOpts{
				Name:    "undermine_tg_bot_notification_lag_seconds",
				Help:    "Lag from notification creation until the send attempt.",
				Buckets: []float64{0.5, 1, 3, 5, 10, 30, 60, 300, 900, 3600},
			},
		),
		adminActions: prometheus.NewCounterVec(
			prometheus.CounterOpts{
				Name: "undermine_tg_bot_admin_actions_total",
				Help: "Telegram admin actions grouped by action and result.",
			},
			[]string{"action", "result"},
		),
		fsmActive: prometheus.NewGauge(
			prometheus.GaugeOpts{
				Name: "undermine_tg_bot_fsm_active",
				Help: "Number of active in-memory admin and application FSM sessions.",
			},
		),
		notificationsWorkerEnabled: prometheus.NewGauge(
			prometheus.GaugeOpts{
				Name: "undermine_tg_bot_notifications_worker_enabled",
				Help: "1 when the Telegram notifications pull worker is enabled, 0 otherwise.",
			},
		),
		notificationsWorkerHeartbeat: prometheus.NewGauge(
			prometheus.GaugeOpts{
				Name: "undermine_tg_bot_notifications_worker_last_heartbeat_timestamp_seconds",
				Help: "Unix timestamp of the last completed Telegram notifications pull worker iteration.",
			},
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
		m.applicationEvents,
		m.notifications,
		m.notificationLag,
		m.adminActions,
		m.fsmActive,
		m.notificationsWorkerEnabled,
		m.notificationsWorkerHeartbeat,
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

// Command records a handled command with bounded labels. Unknown commands and results map
// to "unknown" so user-controlled text can never grow Prometheus cardinality.
func (m *Metrics) Command(command, result string) {
	if m == nil {
		return
	}
	if _, ok := allowedCommandLabels[command]; !ok {
		command = "unknown"
	}
	if _, ok := allowedCommandResults[result]; !ok {
		result = "unknown"
	}
	m.commands.WithLabelValues(command, result).Inc()
}

var (
	allowedCommandLabels = map[string]struct{}{
		"start": {}, "download": {}, "servers": {}, "support": {}, "profile": {},
		"settings": {}, "unlink": {}, "admin": {}, "user": {}, "reports": {},
		"chat": {}, "maintenance": {}, "cancel": {}, "help": {}, "apply": {}, "survey": {},
		"unknown": {},
	}
	allowedCommandResults = map[string]struct{}{
		"success": {}, "user_error": {}, "api_error": {}, "rate_limited": {},
		"cooldown": {}, "unknown": {},
	}
	allowedCallbackModules = map[string]struct{}{
		"dl": {}, "adm": {}, "sup": {}, "profile": {}, "servers": {},
		"notify": {}, "unlink": {}, "app": {}, "unknown": {},
	}
	allowedCallbackActions = map[string]struct{}{
		"open": {}, "windows": {}, "macos": {}, "macos_arm64": {}, "macos_x64": {},
		"linux": {}, "manual": {}, "view": {}, "ask_on": {}, "ask_off": {},
		"set_on": {}, "set_off": {}, "start": {}, "append": {}, "cancel": {},
		"reply": {}, "close": {}, "refresh": {}, "stub": {}, "ask": {},
		"confirm": {}, "toggle": {}, "menu": {}, "rep": {}, "usr": {}, "ban": {},
		"fsm": {}, "chat": {}, "mnt": {}, "list": {}, "ans": {}, "tog": {}, "rat": {},
		"done": {}, "back": {}, "skip": {}, "submit": {}, "restart": {},
		"wd_ask": {}, "wd_ok": {}, "cb": {}, "unknown": {},
	}
	allowedCallbackResults = map[string]struct{}{
		"success": {}, "user_error": {}, "api_error": {}, "rate_limited": {},
		"cooldown": {}, "unknown": {},
	}
	allowedDownloadViews = map[string]struct{}{
		"menu": {}, "closed": {}, "windows": {}, "macos_arm64": {},
		"macos_x64": {}, "linux": {}, "manual": {}, "clean_build": {},
	}
	allowedSupportActions = map[string]struct{}{
		"create": {}, "append": {}, "admin_reply": {}, "close": {}, "unknown": {},
	}
	allowedSupportResults = map[string]struct{}{
		"success": {}, "user_blocked": {}, "cooldown": {}, "api_error": {}, "unknown": {},
	}
	allowedNotificationEvents = map[string]struct{}{
		"auth.login_new_ip": {}, "auth.password_changed": {}, "account.banned": {},
		"account.unbanned": {}, "server.down": {}, "server.up": {}, "server.low_tps": {},
		"build.completed": {}, "build.failed": {}, "report.created": {},
		"report.status_changed": {}, "report.reply": {},
		"application.submitted": {}, "application.approved": {}, "application.rejected": {},
		"application.campaign_announced": {},
		"announcement.group":             {}, "announcement.direct": {},
		"unknown": {},
	}
	allowedApplicationActions = map[string]struct{}{
		"list": {}, "open": {}, "start": {}, "answer": {}, "toggle": {}, "skip": {},
		"back": {}, "restart": {}, "submit": {}, "withdraw_ask": {},
		"withdraw_confirm": {}, "cancel": {}, "unknown": {},
	}
	allowedApplicationResults = map[string]struct{}{
		"success": {}, "user_error": {}, "api_error": {}, "validation_error": {},
		"cooldown": {}, "already_active": {}, "already_approved": {},
		"campaign_full": {}, "campaign_closed": {}, "unknown": {},
		"already_completed": {},
	}
	allowedNotificationResults = map[string]struct{}{
		"sent": {}, "retry": {}, "blocked": {}, "failed": {}, "unknown": {},
	}
	allowedAdminActions = map[string]struct{}{
		"ban": {}, "unban": {}, "report_status": {}, "report_note": {}, "report_reply": {},
		"maintenance": {}, "chat_view": {}, "user_search": {}, "unknown": {},
	}
	allowedAdminResults = map[string]struct{}{
		"success": {}, "denied": {}, "user_error": {}, "api_error": {}, "unknown": {},
	}
	allowedAPIEndpoints = map[string]struct{}{
		"issue_code": {}, "get_user": {}, "get_bot_config": {}, "sync_chat": {}, "get_downloads": {}, "get_admin_downloads": {},
		"get_open_campaigns": {}, "get_application_availability": {}, "get_campaign_details": {},
		"submit_application": {}, "withdraw_application": {},
		"toggle_downloads": {}, "support_status": {}, "support_create_ticket": {},
		"support_set_group_message": {}, "support_append_user_message": {},
		"support_get_ticket": {}, "support_admin_reply": {}, "support_close_ticket": {},
		"support_mark_delivery": {}, "get_servers": {}, "get_command_access": {}, "unlink_user": {},
		"lease_notifications": {}, "ack_notifications": {}, "get_notification_prefs": {},
		"update_notification_prefs": {}, "get_admin_me": {}, "get_admin_reports": {},
		"get_admin_report": {}, "update_admin_report": {}, "search_admin_users": {},
		"get_admin_user": {}, "ban_admin_user": {}, "unban_admin_user": {},
		"get_admin_chat": {}, "get_admin_maintenance": {}, "set_admin_maintenance": {},
		"unknown": {},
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

// ApplicationEvent records one application flow event with bounded action/result labels.
func (m *Metrics) ApplicationEvent(action, result string) {
	if m == nil {
		return
	}
	if _, ok := allowedApplicationActions[action]; !ok {
		action = "unknown"
	}
	if _, ok := allowedApplicationResults[result]; !ok {
		result = "unknown"
	}
	m.applicationEvents.WithLabelValues(action, result).Inc()
}

// Notification records one notification delivery attempt with bounded labels.
func (m *Metrics) Notification(eventType, result string) {
	if m == nil {
		return
	}
	if _, ok := allowedNotificationEvents[eventType]; !ok {
		eventType = "unknown"
	}
	if _, ok := allowedNotificationResults[result]; !ok {
		result = "unknown"
	}
	m.notifications.WithLabelValues(eventType, result).Inc()
}

// NotificationLag records seconds between notification creation and the send attempt.
func (m *Metrics) NotificationLag(seconds float64) {
	if m == nil {
		return
	}
	if seconds < 0 {
		seconds = 0
	}
	m.notificationLag.Observe(seconds)
}

// AdminAction records one admin action with bounded action/result labels.
func (m *Metrics) AdminAction(action, result string) {
	if m == nil {
		return
	}
	if _, ok := allowedAdminActions[action]; !ok {
		action = "unknown"
	}
	if _, ok := allowedAdminResults[result]; !ok {
		result = "unknown"
	}
	m.adminActions.WithLabelValues(action, result).Inc()
}

// SetFSMActive updates the number of open in-memory admin FSM sessions.
func (m *Metrics) SetFSMActive(count int) {
	if m == nil {
		return
	}
	if count < 0 {
		count = 0
	}
	m.fsmActive.Set(float64(count))
}

// SetNotificationsWorkerEnabled records whether the notification pull worker is enabled.
func (m *Metrics) SetNotificationsWorkerEnabled(enabled bool) {
	if m == nil {
		return
	}
	if enabled {
		m.notificationsWorkerEnabled.Set(1)
		return
	}
	m.notificationsWorkerEnabled.Set(0)
}

// SetNotificationsWorkerHeartbeat records the Unix timestamp of the last completed worker loop.
func (m *Metrics) SetNotificationsWorkerHeartbeat(timestamp int64) {
	if m == nil {
		return
	}
	if timestamp < 0 {
		timestamp = 0
	}
	m.notificationsWorkerHeartbeat.Set(float64(timestamp))
}

// APIRequest records one internal API call status ("200", "401", "timeout", ...).
func (m *Metrics) APIRequest(endpoint, status string) {
	if m == nil {
		return
	}
	if _, ok := allowedAPIEndpoints[endpoint]; !ok {
		endpoint = "unknown"
	}
	m.apiRequests.WithLabelValues(endpoint, status).Inc()
}

// APIDuration records one internal API call duration.
func (m *Metrics) APIDuration(endpoint string, duration time.Duration) {
	if m == nil {
		return
	}
	if _, ok := allowedAPIEndpoints[endpoint]; !ok {
		endpoint = "unknown"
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
