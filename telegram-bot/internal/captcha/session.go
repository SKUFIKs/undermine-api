package captcha

import (
	"context"
	"errors"
	"time"
)

const (
	SessionStatusPending = "pending"
	SessionStatusPassed  = "passed"
	SessionStatusFailed  = "failed"
	SessionStatusExpired = "expired"
)

var ErrSessionNotFound = errors.New("captcha session not found")

// Session is one captcha attempt bound to a chat join request.
type Session struct {
	ID         string
	ChatID     int64
	UserID     int64
	UserChatID int64
	MessageID  int
	CorrectIdx int
	Attempts   int
	Status     string
	ExpiresAt  time.Time
	CreatedAt  time.Time
	ClassID    string
}

// SessionRepository persists captcha sessions. CreatePending returns an existing
// active pending session for the same (chat_id, user_id) pair instead of creating a duplicate.
type SessionRepository interface {
	CreatePending(ctx context.Context, session Session, now time.Time) (Session, bool, error)
	Get(ctx context.Context, id string) (*Session, error)
	UpdateChallenge(ctx context.Context, id, classID string, correctIdx, attempts int) error
	UpdateMessageID(ctx context.Context, id string, messageID int) error
	MarkStatus(ctx context.Context, id, status string) (bool, error)
	DuePending(ctx context.Context, now time.Time, limit int) ([]Session, error)
	Close() error
}
