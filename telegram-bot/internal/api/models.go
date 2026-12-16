package api

import "time"

// IssueCodeRequest asks UnderMineApi to issue a one-time code for a deep-link challenge.
type IssueCodeRequest struct {
	LinkToken        string `json:"linkToken"`
	TelegramID       int64  `json:"telegramId"`
	TelegramUsername string `json:"telegramUsername,omitempty"`
}

// IssueCodeResponse is returned after the API validates the deep link and binds the Telegram ID.
type IssueCodeResponse struct {
	Code             string    `json:"code"`
	ExpiresAt        time.Time `json:"expiresAt"`
	ExpiresInSeconds int       `json:"expiresInSeconds"`
	Username         string    `json:"username"`
	RealName         string    `json:"realName"`
	Purpose          string    `json:"purpose"`
}

// UserProfile is the read-only player profile exposed by the internal bot API.
type UserProfile struct {
	UserID           int64          `json:"userId"`
	Username         string         `json:"username"`
	RealName         string         `json:"realName"`
	UUID             string         `json:"uuid"`
	Role             string         `json:"role"`
	IsBanned         bool           `json:"isBanned"`
	BanReason        *string        `json:"banReason"`
	BanExpiresAt     *time.Time     `json:"banExpiresAt"`
	TelegramLinkedAt *time.Time     `json:"telegramLinkedAt"`
	Statistics       UserStatistics `json:"statistics"`
}

// UserStatistics contains the player's aggregate game statistics.
type UserStatistics struct {
	PlayTime int64 `json:"playTime"`
	Murders  int   `json:"murders"`
	Deaths   int   `json:"deaths"`
}

// errorEnvelope mirrors the unified error contract of UnderMineApi.
type errorEnvelope struct {
	Status    int    `json:"status"`
	Error     string `json:"error"`
	Message   string `json:"message"`
	RequestID string `json:"request_id"`
}

// DownloadsResponse is the public client download catalog returned by the internal API.
type DownloadsResponse struct {
	Enabled         bool               `json:"enabled"`
	DisabledMessage string             `json:"disabledMessage"`
	Platforms       []DownloadPlatform `json:"platforms"`
}

// DownloadPlatform groups enabled artifacts for one operating system or the manual build.
type DownloadPlatform struct {
	Platform  string             `json:"platform"`
	Notes     string             `json:"notes"`
	Artifacts []DownloadArtifact `json:"artifacts"`
}

// DownloadArtifact is one downloadable file with its public HTTPS URL.
type DownloadArtifact struct {
	Variant     string  `json:"variant"`
	Title       string  `json:"title"`
	Version     string  `json:"version"`
	DownloadURL string  `json:"downloadUrl"`
	MirrorURL   *string `json:"mirrorUrl"`
	FileName    *string `json:"fileName"`
	SizeBytes   *int64  `json:"sizeBytes"`
	Sha256      *string `json:"sha256"`
}

// AdminDownloadsStatus is the compact status shown by the /admin screen.
type AdminDownloadsStatus struct {
	Enabled              bool   `json:"enabled"`
	DisabledMessage      string `json:"disabledMessage"`
	ActivePlatformsCount int    `json:"activePlatformsCount"`
}

// ToggleDownloadsRequest changes the global client download switch.
type ToggleDownloadsRequest struct {
	ActorTelegramID int64  `json:"actorTelegramId"`
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage,omitempty"`
}

// ToggleDownloadsResponse confirms the new global switch state.
type ToggleDownloadsResponse struct {
	Enabled         bool   `json:"enabled"`
	DisabledMessage string `json:"disabledMessage"`
}
