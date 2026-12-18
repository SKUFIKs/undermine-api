package handlers

import (
	"context"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/SKUFIKs/undermine-api/telegram-bot/internal/api"
)

func TestApplicationFSMStore_TTLSubmittingAndConcurrency(t *testing.T) {
	t.Parallel()

	now := time.Date(2026, 12, 18, 10, 0, 0, 0, time.UTC)
	store := newApplicationFSMStore(time.Minute, nil)
	store.Start(1, applicationFSMState{
		CampaignID: 7,
		Questions:  []api.TelegramApplicationQuestion{{ID: 1, QuestionType: "text"}},
		Answers:    make([]applicationAnswerState, 1),
	}, now)

	state, ok := store.Get(1, now)
	if !ok || state.CampaignID != 7 {
		t.Fatalf("Get = %+v ok=%v", state, ok)
	}
	if _, ok := store.Get(1, now.Add(2*time.Minute)); ok {
		t.Fatal("expired session must not be returned")
	}
	if store.Count(now.Add(2*time.Minute)) != 0 {
		t.Fatal("expired session was not cleaned")
	}

	store.Start(2, applicationFSMState{
		CampaignID: 7,
		Questions:  []api.TelegramApplicationQuestion{{ID: 1, QuestionType: "text"}},
		Answers:    make([]applicationAnswerState, 1),
	}, now)
	_, mutated := store.Mutate(2, now, func(state *applicationFSMState) bool {
		state.Submitting = true
		return true
	})
	if !mutated {
		t.Fatal("failed to mark submitting")
	}
	// In-flight submit sessions are not dropped by TTL cleanup.
	if store.Count(now.Add(5*time.Minute)) != 1 {
		t.Fatal("submitting session was expired by cleanup")
	}
	store.Clear(2, now)

	store.Start(3, applicationFSMState{Answers: make([]applicationAnswerState, 1)}, now)
	var winners atomic.Int32
	var wg sync.WaitGroup
	for i := 0; i < 64; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, ok := store.Mutate(3, now, func(state *applicationFSMState) bool {
				if state.Submitting {
					return false
				}
				state.Submitting = true
				return true
			})
			if ok {
				winners.Add(1)
			}
		}()
	}
	wg.Wait()
	if winners.Load() != 1 {
		t.Fatalf("submitting winners = %d, want 1", winners.Load())
	}
}

func TestApplicationFSMGaugeAndMutualExclusion(t *testing.T) {
	t.Parallel()

	handler, apiClient, _, observer := newSupportTestHandler()
	now := time.Now()
	handler.now = func() time.Time { return now }

	handler.applicationFSM.Start(123, applicationFSMState{
		CampaignID: 7,
		Answers:    make([]applicationAnswerState, 0),
	}, now)
	if observer.fsmActive != 1 {
		t.Fatalf("application FSM gauge = %d, want 1", observer.fsmActive)
	}
	handler.adminFSM.Start(123, adminFSMState{Step: adminFSMBanReason}, now)
	if observer.fsmActive != 2 {
		t.Fatalf("combined FSM gauge = %d, want 2", observer.fsmActive)
	}
	handler.clearApplicationFSMForUser(123)
	if observer.fsmActive != 1 {
		t.Fatalf("FSM gauge after app clear = %d, want 1", observer.fsmActive)
	}
	handler.clearAdminFSMForUser(123)
	if observer.fsmActive != 0 {
		t.Fatalf("FSM gauge after admin clear = %d, want 0", observer.fsmActive)
	}

	// Starting support clears an active application FSM and admin FSM.
	handler.applicationFSM.Start(123, applicationFSMState{Answers: make([]applicationAnswerState, 0)}, now)
	handler.adminFSM.Start(123, adminFSMState{Step: adminFSMBanReason}, now)
	apiClient.supportStatus = &api.SupportStatus{SupportEnabled: true}
	handler.Support(context.Background(), nil, updateWithText("/support"))
	if _, ok := handler.applicationFSM.Get(123, now); ok {
		t.Fatal("support flow must clear application FSM")
	}
	if _, ok := handler.adminFSM.Get(123, now); ok {
		t.Fatal("support flow must clear admin FSM")
	}
	if _, ok := handler.supportState.getState(123, now); !ok {
		t.Fatal("support FSM was not started")
	}

	// Starting an application clears support FSM.
	campaign := testApplicationCampaign()
	apiClient.campaignDetails = map[int64]*api.TelegramApplicationCampaignResponse{
		campaign.ID: campaign,
	}
	handler.HandleApplicationCallback(context.Background(), 123, "start", "7")
	if _, ok := handler.supportState.getState(123, now); ok {
		t.Fatal("application start must clear support FSM")
	}
	if _, ok := handler.applicationFSM.Get(123, now); !ok {
		t.Fatal("application FSM was not started")
	}

	// Starting an admin FSM clears application and support FSM.
	apiClient.adminMe = &api.AdminMe{Role: "admin", Username: "admin"}
	handler.HandleAdminReportsCallback(context.Background(), 123, "note", "42")
	if _, ok := handler.applicationFSM.Get(123, now); ok {
		t.Fatal("admin FSM must clear application FSM")
	}
	if _, ok := handler.supportState.getState(123, now); ok {
		t.Fatal("admin FSM must clear support FSM")
	}
	if _, ok := handler.adminFSM.Get(123, now); !ok {
		t.Fatal("admin FSM was not started")
	}

	// /cancel in private chat clears every active FSM.
	handler.applicationFSM.Start(123, applicationFSMState{Answers: make([]applicationAnswerState, 0)}, now)
	handler.supportState.setState(123, supportFSMCreate, 0, time.Minute, now)
	handler.Cancel(context.Background(), nil, updateWithText("/cancel"))
	if _, ok := handler.applicationFSM.Get(123, now); ok {
		t.Fatal("/cancel must clear application FSM")
	}
	if _, ok := handler.supportState.getState(123, now); ok {
		t.Fatal("/cancel must clear support FSM")
	}
	if _, ok := handler.adminFSM.Get(123, now); ok {
		t.Fatal("/cancel must clear admin FSM")
	}
}
