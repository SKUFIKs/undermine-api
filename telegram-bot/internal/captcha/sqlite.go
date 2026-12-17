package captcha

import (
	"context"
	"database/sql"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sync"
	"time"

	_ "modernc.org/sqlite"
)

const sqliteSchema = `
CREATE TABLE IF NOT EXISTS captcha_sessions (
	id TEXT PRIMARY KEY,
	chat_id INTEGER NOT NULL,
	user_id INTEGER NOT NULL,
	user_chat_id INTEGER NOT NULL,
	message_id INTEGER NOT NULL DEFAULT 0,
	correct_idx INTEGER NOT NULL,
	attempts INTEGER NOT NULL DEFAULT 0,
	status TEXT NOT NULL,
	expires_at INTEGER NOT NULL,
	created_at INTEGER NOT NULL,
	class_id TEXT NOT NULL DEFAULT ''
);
CREATE UNIQUE INDEX IF NOT EXISTS idx_captcha_sessions_pending_pair
	ON captcha_sessions(chat_id, user_id) WHERE status = 'pending';
CREATE INDEX IF NOT EXISTS idx_captcha_sessions_pending_expires
	ON captcha_sessions(status, expires_at);
`

// SQLiteSessionRepository stores captcha state in an embedded SQLite database so
// pending challenges survive bot restarts without exposing the API PostgreSQL credentials.
type SQLiteSessionRepository struct {
	db *sql.DB
	mu sync.Mutex
}

// NewSQLiteSessionRepository opens (or creates) the captcha session database.
func NewSQLiteSessionRepository(path string) (*SQLiteSessionRepository, error) {
	if path == "" {
		return nil, errors.New("captcha sqlite path is empty")
	}
	parent := filepath.Dir(path)
	if parent != "" && parent != "." {
		if err := os.MkdirAll(parent, 0o755); err != nil {
			return nil, fmt.Errorf("create captcha database directory: %w", err)
		}
	}
	db, err := sql.Open("sqlite", path)
	if err != nil {
		return nil, fmt.Errorf("open captcha sqlite database: %w", err)
	}
	db.SetMaxOpenConns(1)
	db.SetMaxIdleConns(1)
	if _, err := db.Exec(`PRAGMA busy_timeout = 5000`); err != nil {
		_ = db.Close()
		return nil, fmt.Errorf("configure captcha sqlite busy timeout: %w", err)
	}
	if _, err := db.Exec(`PRAGMA journal_mode = WAL`); err != nil {
		_ = db.Close()
		return nil, fmt.Errorf("configure captcha sqlite journal: %w", err)
	}
	if _, err := db.Exec(sqliteSchema); err != nil {
		_ = db.Close()
		return nil, fmt.Errorf("initialize captcha sqlite schema: %w", err)
	}
	return &SQLiteSessionRepository{db: db}, nil
}

func (r *SQLiteSessionRepository) CreatePending(
	ctx context.Context,
	session Session,
	now time.Time,
) (Session, bool, error) {
	if r == nil || r.db == nil {
		return Session{}, false, errors.New("captcha repository is not initialized")
	}

	r.mu.Lock()
	defer r.mu.Unlock()

	tx, err := r.db.BeginTx(ctx, nil)
	if err != nil {
		return Session{}, false, fmt.Errorf("begin captcha session transaction: %w", err)
	}
	defer func() { _ = tx.Rollback() }()

	nowUnix := now.Unix()
	if _, err := tx.ExecContext(ctx, `
UPDATE captcha_sessions
SET status = ?
WHERE chat_id = ? AND user_id = ? AND status = ? AND expires_at <= ?`,
		SessionStatusExpired, session.ChatID, session.UserID, SessionStatusPending, nowUnix,
	); err != nil {
		return Session{}, false, fmt.Errorf("expire stale captcha session: %w", err)
	}

	existing, err := scanSession(tx.QueryRowContext(ctx, `
SELECT id, chat_id, user_id, user_chat_id, message_id, correct_idx, attempts,
       status, expires_at, created_at, class_id
FROM captcha_sessions
WHERE chat_id = ? AND user_id = ? AND status = ?
LIMIT 1`,
		session.ChatID, session.UserID, SessionStatusPending,
	))
	if err == nil {
		if err := tx.Commit(); err != nil {
			return Session{}, false, fmt.Errorf("commit captcha session lookup: %w", err)
		}
		return existing, true, nil
	}
	if !errors.Is(err, ErrSessionNotFound) {
		return Session{}, false, fmt.Errorf("load pending captcha session: %w", err)
	}

	_, err = tx.ExecContext(ctx, `
INSERT INTO captcha_sessions (
	id, chat_id, user_id, user_chat_id, message_id, correct_idx, attempts,
	status, expires_at, created_at, class_id
) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
		session.ID,
		session.ChatID,
		session.UserID,
		session.UserChatID,
		session.MessageID,
		session.CorrectIdx,
		session.Attempts,
		session.Status,
		session.ExpiresAt.Unix(),
		session.CreatedAt.Unix(),
		session.ClassID,
	)
	if err != nil {
		return Session{}, false, fmt.Errorf("insert captcha session: %w", err)
	}
	if err := tx.Commit(); err != nil {
		return Session{}, false, fmt.Errorf("commit captcha session: %w", err)
	}

	session.ExpiresAt = time.Unix(session.ExpiresAt.Unix(), 0).UTC()
	session.CreatedAt = time.Unix(session.CreatedAt.Unix(), 0).UTC()
	return session, false, nil
}

func (r *SQLiteSessionRepository) Get(ctx context.Context, id string) (*Session, error) {
	if r == nil || r.db == nil {
		return nil, errors.New("captcha repository is not initialized")
	}
	session, err := scanSession(r.db.QueryRowContext(ctx, `
SELECT id, chat_id, user_id, user_chat_id, message_id, correct_idx, attempts,
       status, expires_at, created_at, class_id
FROM captcha_sessions
WHERE id = ?`, id))
	if err != nil {
		if errors.Is(err, ErrSessionNotFound) {
			return nil, ErrSessionNotFound
		}
		return nil, fmt.Errorf("load captcha session: %w", err)
	}
	return &session, nil
}

func (r *SQLiteSessionRepository) UpdateChallenge(
	ctx context.Context,
	id string,
	classID string,
	correctIdx int,
	attempts int,
) error {
	if r == nil || r.db == nil {
		return errors.New("captcha repository is not initialized")
	}
	r.mu.Lock()
	defer r.mu.Unlock()

	result, err := r.db.ExecContext(ctx, `
UPDATE captcha_sessions
SET class_id = ?, correct_idx = ?, attempts = ?
WHERE id = ? AND status = ?`,
		classID, correctIdx, attempts, id, SessionStatusPending)
	if err != nil {
		return fmt.Errorf("update captcha challenge: %w", err)
	}
	affected, err := result.RowsAffected()
	if err != nil {
		return fmt.Errorf("check captcha challenge update: %w", err)
	}
	if affected == 0 {
		return ErrSessionNotFound
	}
	return nil
}

func (r *SQLiteSessionRepository) UpdateMessageID(
	ctx context.Context,
	id string,
	messageID int,
) error {
	if r == nil || r.db == nil {
		return errors.New("captcha repository is not initialized")
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	if _, err := r.db.ExecContext(ctx, `
UPDATE captcha_sessions SET message_id = ? WHERE id = ?`, messageID, id); err != nil {
		return fmt.Errorf("update captcha message id: %w", err)
	}
	return nil
}

func (r *SQLiteSessionRepository) MarkStatus(
	ctx context.Context,
	id string,
	status string,
) (bool, error) {
	if r == nil || r.db == nil {
		return false, errors.New("captcha repository is not initialized")
	}
	r.mu.Lock()
	defer r.mu.Unlock()

	result, err := r.db.ExecContext(ctx, `
UPDATE captcha_sessions
SET status = ?
WHERE id = ? AND status = ?`,
		status, id, SessionStatusPending)
	if err != nil {
		return false, fmt.Errorf("update captcha session status: %w", err)
	}
	affected, err := result.RowsAffected()
	if err != nil {
		return false, fmt.Errorf("check captcha session update: %w", err)
	}
	return affected > 0, nil
}

func (r *SQLiteSessionRepository) DuePending(
	ctx context.Context,
	now time.Time,
	limit int,
) ([]Session, error) {
	if r == nil || r.db == nil {
		return nil, errors.New("captcha repository is not initialized")
	}
	if limit <= 0 {
		limit = 100
	}
	rows, err := r.db.QueryContext(ctx, `
SELECT id, chat_id, user_id, user_chat_id, message_id, correct_idx, attempts,
       status, expires_at, created_at, class_id
FROM captcha_sessions
WHERE status = ? AND expires_at <= ?
ORDER BY expires_at ASC
LIMIT ?`, SessionStatusPending, now.Unix(), limit)
	if err != nil {
		return nil, fmt.Errorf("query expired captcha sessions: %w", err)
	}
	defer rows.Close()

	sessions := make([]Session, 0, limit)
	for rows.Next() {
		var session Session
		var expiresUnix, createdUnix int64
		if err := rows.Scan(
			&session.ID,
			&session.ChatID,
			&session.UserID,
			&session.UserChatID,
			&session.MessageID,
			&session.CorrectIdx,
			&session.Attempts,
			&session.Status,
			&expiresUnix,
			&createdUnix,
			&session.ClassID,
		); err != nil {
			return nil, fmt.Errorf("scan expired captcha session: %w", err)
		}
		session.ExpiresAt = time.Unix(expiresUnix, 0).UTC()
		session.CreatedAt = time.Unix(createdUnix, 0).UTC()
		sessions = append(sessions, session)
	}
	if err := rows.Err(); err != nil {
		return nil, fmt.Errorf("iterate expired captcha sessions: %w", err)
	}
	return sessions, nil
}

func (r *SQLiteSessionRepository) Close() error {
	if r == nil || r.db == nil {
		return nil
	}
	return r.db.Close()
}

type rowScanner interface {
	Scan(dest ...interface{}) error
}

func scanSession(row rowScanner) (Session, error) {
	var session Session
	var expiresUnix, createdUnix int64
	err := row.Scan(
		&session.ID,
		&session.ChatID,
		&session.UserID,
		&session.UserChatID,
		&session.MessageID,
		&session.CorrectIdx,
		&session.Attempts,
		&session.Status,
		&expiresUnix,
		&createdUnix,
		&session.ClassID,
	)
	if errors.Is(err, sql.ErrNoRows) {
		return Session{}, ErrSessionNotFound
	}
	if err != nil {
		return Session{}, err
	}
	session.ExpiresAt = time.Unix(expiresUnix, 0).UTC()
	session.CreatedAt = time.Unix(createdUnix, 0).UTC()
	return session, nil
}
