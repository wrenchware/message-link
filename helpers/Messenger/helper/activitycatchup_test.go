package main

import (
	"context"
	"encoding/json"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A conversation held up to a message at 1000, on a live socket, with what the helper announces captured.
func activityAdapter(t *testing.T, kind table.ThreadType) (*adapter, *historyRecoveryBuffer) {
	t.Helper()
	a := recentTestAdapter(t)
	events := &historyRecoveryBuffer{}
	a.out.encoder = json.NewEncoder(events)
	a.chats.setSelf(5)
	a.chats.apply(&table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 4, ThreadType: kind, LastActivityTimestampMs: 1000}},
		LSUpsertMessage:          []*table.LSUpsertMessage{{ThreadKey: 4, MessageId: "mid:old", SenderId: 6, Text: "earlier", TimestampMs: 1000}},
	})
	a.socketLive.Store(true)
	return a, events
}

// What messagix passes on after re-reading the mailbox: the conversation's row alone, with no message in it.
func movedRow(activity int64) *table.LSTable {
	return &table.LSTable{
		LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{{ThreadKey: 4, ThreadType: table.GROUP_THREAD, LastActivityTimestampMs: activity}},
	}
}

func newestPage(key int64) *table.LSTable {
	return &table.LSTable{LSUpsertMessage: []*table.LSUpsertMessage{
		{ThreadKey: key, MessageId: "mid:old", SenderId: 6, Text: "earlier", TimestampMs: 1000},
		{ThreadKey: key, MessageId: "mid:new", SenderId: 6, Text: "later", TimestampMs: 5000},
	}}
}

func waitFor(t *testing.T, what string, done func() bool) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for !done() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

// The changed events written so far, each as its messages and history ids for conversation 4.
func changedFor4(t *testing.T, events *historyRecoveryBuffer) (messages, history []string) {
	t.Helper()
	events.mu.Lock()
	text := events.String()
	events.mu.Unlock()
	for _, line := range strings.Split(strings.TrimSpace(text), "\n") {
		var evt struct {
			Event  string  `json:"event"`
			Result changes `json:"result"`
		}
		if json.Unmarshal([]byte(line), &evt) != nil || evt.Event != "changed" {
			continue
		}
		messages = append(messages, evt.Result.Messages["4"]...)
		history = append(history, evt.Result.History["4"]...)
	}
	return messages, history
}

// The reel sent from Facebook's own app: the socket said only that the conversation moved. Its newest page is read,
// anchored past the present at the newest message held, and what the page brings is announced as an arrival.
func TestMovedConversationReadsItsNewestPageAndAnnouncesWhatItBrings(t *testing.T) {
	a, events := activityAdapter(t, table.GROUP_THREAD)
	var calls atomic.Int32
	var seen atomic.Pointer[pageAnchor]
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		seen.Store(&anchor)
		return newestPage(key), nil
	}
	a.handle(context.Background(), movedRow(5000))
	waitFor(t, "the newest page", func() bool { _, ok := a.chats.messageByID(4, "mid:new"); return ok })
	if calls.Load() != 1 {
		t.Fatalf("one read expected, got %d", calls.Load())
	}
	if anchor := seen.Load(); anchor.id != "mid:old" || anchor.at <= time.Now().UnixMilli() {
		t.Fatalf("the read must be anchored past now at the newest held message: %+v", *anchor)
	}
	waitFor(t, "the announcement", func() bool { messages, _ := changedFor4(t, events); return contains(messages, "mid:new") })
	if _, history := changedFor4(t, events); contains(history, "mid:new") {
		t.Fatal("a message the read brought past what was held was announced as history, so it would never notify")
	}
}

// Facebook puts a conversation's activity a few milliseconds past its last message even when nothing changed, an
// encrypted conversation's messages never come from this read, and the connection's opening sync is the startup
// catch-up's to handle: none of these reads anything.
func TestActivityCatchUpReadsOnlyWhenTheConversationMovedOnALiveSocket(t *testing.T) {
	cases := map[string]func(a *adapter) *table.LSTable{
		"within the slack": func(a *adapter) *table.LSTable { return movedRow(1000 + 5) },
		"encrypted": func(a *adapter) *table.LSTable {
			return &table.LSTable{LSDeleteThenInsertThread: []*table.LSDeleteThenInsertThread{
				{ThreadKey: 4, ThreadType: table.ENCRYPTED_OVER_WA_ONE_TO_ONE, LastActivityTimestampMs: 5000}}}
		},
		"opening sync": func(a *adapter) *table.LSTable { a.socketLive.Store(false); return movedRow(5000) },
	}
	for name, row := range cases {
		t.Run(name, func(t *testing.T) {
			a, _ := activityAdapter(t, table.GROUP_THREAD)
			if name == "encrypted" {
				a, _ = activityAdapter(t, table.ENCRYPTED_OVER_WA_ONE_TO_ONE)
			}
			var calls atomic.Int32
			a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
				calls.Add(1)
				return newestPage(key), nil
			}
			a.handle(context.Background(), row(a))
			time.Sleep(200 * time.Millisecond)
			if calls.Load() != 0 {
				t.Fatalf("expected no read, got %d", calls.Load())
			}
		})
	}
}

// Bumps that come while a read runs, or soon after it, wait for the gap: a busy group costs one read per gap, never
// one per message.
func TestActivityCatchUpIsOneReadAtATimePerConversation(t *testing.T) {
	a, _ := activityAdapter(t, table.GROUP_THREAD)
	var calls atomic.Int32
	release := make(chan struct{})
	a.fetch = func(ctx context.Context, key int64, anchor pageAnchor) (*table.LSTable, error) {
		calls.Add(1)
		<-release
		return newestPage(key), nil
	}
	a.handle(context.Background(), movedRow(5000))
	waitFor(t, "the first read", func() bool { return calls.Load() == 1 })
	a.handle(context.Background(), movedRow(6000))
	a.handle(context.Background(), movedRow(7000))
	close(release)
	waitFor(t, "the first read's rows", func() bool { _, ok := a.chats.messageByID(4, "mid:new"); return ok })
	time.Sleep(200 * time.Millisecond)
	if calls.Load() != 1 {
		t.Fatalf("bumps inside the gap must wait for it, got %d reads", calls.Load())
	}
}

func contains(ids []string, id string) bool {
	for _, current := range ids {
		if current == id {
			return true
		}
	}
	return false
}
