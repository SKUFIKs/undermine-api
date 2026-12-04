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
