package handlers

import (
	"fmt"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestAdminFSMStoreTTLAndGauge(t *testing.T) {
	t.Parallel()

	now := time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	var lastCount atomic.Int32
	store := newAdminFSMStore(10*time.Minute, func(count int) {
		lastCount.Store(int32(count))
	})
	defer store.Close()

	store.Start(1, adminFSMState{Step: adminFSMBanReason, TargetUserID: 42}, now)
	if got := lastCount.Load(); got != 1 {
		t.Fatalf("gauge after start = %d, want 1", got)
	}

	if _, ok := store.Get(1, now.Add(9*time.Minute)); !ok {
		t.Fatal("session must still be alive before TTL")
	}

	// A mutation refreshes the TTL.
	state, mutated := store.Mutate(1, now.Add(9*time.Minute), func(state *adminFSMState) bool {
		state.Reason = "Cheating in ranked matches"
		state.Step = adminFSMBanFiles
		return true
	})
	if !mutated || state.Step != adminFSMBanFiles {
		t.Fatalf("mutate = %+v mutated=%v", state, mutated)
	}

	// 15 minutes after start is past the original TTL but only 6 minutes after mutation.
	if _, ok := store.Get(1, now.Add(15*time.Minute)); !ok {
		t.Fatal("TTL was not extended on mutation")
	}

	// Exactly at expiry the session is gone and the gauge receives 0.
	if _, ok := store.Get(1, now.Add(19*time.Minute)); ok {
		t.Fatal("expired session must not be returned")
	}
	if got := lastCount.Load(); got != 0 {
		t.Fatalf("gauge after expiry = %d, want 0", got)
	}
	if count := store.Count(now); count != 0 {
		t.Fatalf("Count = %d, want 0", count)
	}
}

func TestAdminFSMStoreMutateSerializesConcurrentAlbumFiles(t *testing.T) {
	t.Parallel()

	now := time.Date(2026, 12, 16, 12, 0, 0, 0, time.UTC)
	var lastCount atomic.Int32
	store := newAdminFSMStore(10*time.Minute, func(count int) {
		lastCount.Store(int32(count))
	})
	defer store.Close()

	store.Start(7, adminFSMState{Step: adminFSMBanFiles}, now)

	var wg sync.WaitGroup
	var accepted atomic.Int32
	for i := 0; i < 20; i++ {
		i := i
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, mutated := store.Mutate(7, now, func(state *adminFSMState) bool {
				if len(state.Files) >= adminMaxEvidenceFiles {
					return false
				}
				fileID := fmt.Sprintf("file-%d", i)
				for _, existing := range state.Files {
					if existing.FileID == fileID {
						return false
					}
				}
				state.Files = append(state.Files, adminEvidenceFile{
					FileID:   fileID,
					FileName: fileID + ".txt",
					Size:     1024,
				})
				return true
			})
			if mutated {
				accepted.Add(1)
			}
		}()
	}
	wg.Wait()

	if accepted.Load() != adminMaxEvidenceFiles {
		t.Fatalf("accepted = %d, want %d", accepted.Load(), adminMaxEvidenceFiles)
	}
	state, ok := store.Get(7, now)
	if !ok {
		t.Fatal("session missing")
	}
	if len(state.Files) != adminMaxEvidenceFiles {
		t.Fatalf("files = %d, want %d", len(state.Files), adminMaxEvidenceFiles)
	}
	seen := make(map[string]struct{}, len(state.Files))
	for _, file := range state.Files {
		if _, duplicate := seen[file.FileID]; duplicate {
			t.Fatalf("duplicate file id %s", file.FileID)
		}
		seen[file.FileID] = struct{}{}
	}
	if lastCount.Load() != 1 {
		t.Fatalf("gauge = %d, want 1", lastCount.Load())
	}
}

func TestAdminFSMStoreJanitorExpiresIdleSessions(t *testing.T) {
	t.Parallel()

	counts := make(chan int, 8)
	store := newAdminFSMStore(20*time.Millisecond, func(count int) {
		select {
		case counts <- count:
		default:
		}
	})
	store.startJanitor(5 * time.Millisecond)
	defer store.Close()

	store.Start(11, adminFSMState{Step: adminFSMReportNote, ReportID: 5}, time.Now())

	waitForCount := func(want int) {
		t.Helper()
		deadline := time.After(2 * time.Second)
		for {
			select {
			case count := <-counts:
				if count == want {
					return
				}
			case <-deadline:
				t.Fatalf("timed out waiting for gauge count %d", want)
			}
		}
	}
	waitForCount(1)
	waitForCount(0)

	if _, ok := store.Get(11, time.Now()); ok {
		t.Fatal("session must be cleaned by janitor")
	}
}
