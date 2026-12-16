package handlers

import (
	"sync"
	"time"
)

const unlinkSourceTTL = 15 * time.Minute

type unlinkSourceEntry struct {
	fromProfile bool
	expiresAt   time.Time
}

type uxStateStore struct {
	mu            sync.Mutex
	lastRefresh   map[int64]time.Time
	unlinkSources map[int64]unlinkSourceEntry
	lastCleanup   time.Time
}

func newUXStateStore() *uxStateStore {
	return &uxStateStore{
		lastRefresh:   make(map[int64]time.Time),
		unlinkSources: make(map[int64]unlinkSourceEntry),
	}
}

func (s *uxStateStore) allowServersRefresh(userID int64, now time.Time, cooldown time.Duration) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now, cooldown)

	if cooldown <= 0 {
		s.lastRefresh[userID] = now
		return true
	}
	if last, ok := s.lastRefresh[userID]; ok && now.Sub(last) < cooldown {
		return false
	}
	s.lastRefresh[userID] = now
	return true
}

func (s *uxStateStore) setUnlinkSource(userID int64, fromProfile bool, now time.Time) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now, 0)
	s.unlinkSources[userID] = unlinkSourceEntry{fromProfile: fromProfile, expiresAt: now.Add(unlinkSourceTTL)}
}

func (s *uxStateStore) getUnlinkSource(userID int64, now time.Time) (fromProfile bool, found bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.cleanupLocked(now, 0)
	entry, ok := s.unlinkSources[userID]
	if !ok || !now.Before(entry.expiresAt) {
		delete(s.unlinkSources, userID)
		return false, false
	}
	return entry.fromProfile, true
}

func (s *uxStateStore) clearUnlinkSource(userID int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	delete(s.unlinkSources, userID)
}

func (s *uxStateStore) cleanupLocked(now time.Time, cooldown time.Duration) {
	if !s.lastCleanup.IsZero() && now.Sub(s.lastCleanup) < time.Minute {
		return
	}
	s.lastCleanup = now

	refreshCutoff := now.Add(-10 * time.Minute)
	if cooldown*2 > 10*time.Minute {
		refreshCutoff = now.Add(-2 * cooldown)
	}
	for id, last := range s.lastRefresh {
		if last.Before(refreshCutoff) {
			delete(s.lastRefresh, id)
		}
	}
	for id, entry := range s.unlinkSources {
		if !now.Before(entry.expiresAt) {
			delete(s.unlinkSources, id)
		}
	}
}
