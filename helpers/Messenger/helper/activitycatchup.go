package main

import (
	"context"
	"strconv"
	"sync"
	"time"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// Facebook's open write experiment keeps the new messages of some ordinary conversations out of the web mailbox: the
// socket gets only a sequence bump, and messagix answers it by reading the mailbox again and passing on the rows of
// the conversations whose last activity moved (upstream mautrix/meta#764). Those rows carry no message. The bridge
// follows them with a forward backfill; here a conversation whose row says it moved past the newest message held has
// its newest page read, and what that read brings past the held newest is announced as arrivals, not history, so it
// notifies like a pushed message would.

// Facebook puts a conversation's activity a few milliseconds past its last message even when nothing changed.
const activityCatchUpSlack = time.Second

// Between two reads of one conversation. messagix itself reads the mailbox again at most every 30 seconds.
const activityCatchUpGap = 30 * time.Second

// Bounds one read, as for the sent-row read.
const activityCatchUpWait = 8 * time.Second

// How long after its read a conversation's rows still count as that read's: the page lands over the socket a moment
// after the reply.
const activityCatchUpLanding = 10 * time.Second

type activityCatchUp struct {
	mu    sync.Mutex
	chats map[int64]*activityChat
}

type activityChat struct {
	running, again bool
	last           time.Time
	// The newest message held when the read was asked for, and until when rows past it are the read's arrivals.
	mark      int64
	liveUntil time.Time
}

// After a live table is applied: each conversation it says moved past what is held gets its newest page read.
// Nothing before the connection is live: the opening sync is the startup catch-up's (catchup.go).
func (a *adapter) noteActivity(tbl *table.LSTable) {
	if !a.socketLive.Load() || len(tbl.LSDeleteThenInsertThread)+len(tbl.LSUpdateOrInsertThread) == 0 {
		return
	}
	activity := map[int64]int64{}
	for _, row := range tbl.LSDeleteThenInsertThread {
		activity[row.ThreadKey] = max(activity[row.ThreadKey], row.LastActivityTimestampMs)
	}
	for _, row := range tbl.LSUpdateOrInsertThread {
		activity[row.ThreadKey] = max(activity[row.ThreadKey], row.LastActivityTimestampMs)
	}
	for raw, at := range activity {
		key := a.chats.threadFor(raw)
		if !a.pageRefreshable(key) {
			continue
		}
		newest, id := a.chats.newestHeld(key)
		// One with nothing held has no message to anchor at; its first history read brings it.
		if id == "" || at <= newest+activityCatchUpSlack.Milliseconds() {
			continue
		}
		logf("activity catchup chat=%s behind_ms=%d", tag(key), at-newest)
		a.activity.schedule(a, key)
	}
}

func (c *activityCatchUp) schedule(a *adapter, key int64) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.chats == nil {
		c.chats = map[int64]*activityChat{}
	}
	chat := c.chats[key]
	if chat == nil {
		chat = &activityChat{}
		c.chats[key] = chat
	}
	if chat.running {
		chat.again = true
		return
	}
	chat.running = true
	wait := time.Duration(0)
	if !chat.last.IsZero() {
		wait = max(0, activityCatchUpGap-time.Since(chat.last))
	}
	go c.run(a, key, wait)
}

// Reads the newest page, then again once the gap has passed if more bumps came meanwhile.
func (c *activityCatchUp) run(a *adapter, key int64, wait time.Duration) {
	defer func() { _ = recover() }()
	for {
		if !sleepFor(a.lifetime, wait) {
			return
		}
		newest, id := a.chats.newestHeld(key)
		c.mu.Lock()
		chat := c.chats[key]
		chat.mark, chat.liveUntil = newest, time.Now().Add(activityCatchUpWait+activityCatchUpLanding)
		c.mu.Unlock()
		a.readNewest(key, id)
		c.mu.Lock()
		chat.last = time.Now()
		chat.liveUntil = chat.last.Add(activityCatchUpLanding)
		again := chat.again
		chat.again = false
		if !again {
			chat.running = false
		}
		c.mu.Unlock()
		if !again {
			return
		}
		wait = activityCatchUpGap
	}
}

// One read of the conversation's newest page, anchored past the present at the newest message held (see sentrow.go).
func (a *adapter) readNewest(key int64, id string) {
	ctx, cancel := context.WithTimeout(a.lifetime, activityCatchUpWait)
	defer cancel()
	revision := a.chats.revision(key)
	tbl, err := a.fetchFrom(ctx, key, pageAnchor{at: time.Now().Add(sentRowAhead).UnixMilli(), id: id})
	if err != nil {
		logf("activity catchup chat=%s read failed", tag(key))
		return
	}
	a.observeHistoryTable(tbl)
	arrivals := a.chats.arrivalRows(tbl)
	touched := a.applyTable(ctx, tbl)
	a.activity.promote(arrivals, touched)
	if !touched.empty() {
		a.out.write(response{Event: "changed", Result: touched})
	}
	// The page can arrive over the socket a moment after the reply, as for any history ask.
	answered := a.waitForAnswer(ctx, key, revision)
	logf("activity catchup chat=%s read rows=%d answered=%v", tag(key), len(tbl.LSUpsertMessage)+len(tbl.LSInsertMessage), answered)
}

// Messages new to the store that a running or just-finished read brought past the conversation's held newest are
// arrivals: Facebook sent them as fetched rows only because the push never came.
func (c *activityCatchUp) promote(arrivals []arrivalRow, touched *changes) {
	if touched == nil || len(touched.History) == 0 {
		return
	}
	now := time.Now()
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, row := range arrivals {
		chat := c.chats[row.chat]
		if chat == nil || !row.fresh || row.id == "" || now.After(chat.liveUntil) || row.sentMs <= chat.mark {
			continue
		}
		name := strconv.FormatInt(row.chat, 10)
		ids := touched.History[name]
		for i, id := range ids {
			if id == row.id {
				ids = append(ids[:i], ids[i+1:]...)
				break
			}
		}
		if len(ids) == 0 {
			delete(touched.History, name)
		} else {
			touched.History[name] = ids
		}
	}
}

func sleepFor(ctx context.Context, wait time.Duration) bool {
	if wait <= 0 {
		return ctx.Err() == nil
	}
	timer := time.NewTimer(wait)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-timer.C:
		return true
	}
}

// The conversation a thread key belongs to: an encrypted conversation's ordinary key maps to it.
func (s *store) threadFor(raw int64) int64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	if mapped, ok := s.hybrid[raw]; ok {
		return mapped
	}
	return raw
}

// The newest message held for a conversation that is still there, and its id.
func (s *store) newestHeld(key int64) (int64, string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	var at int64
	var id string
	for current, message := range s.messages[key] {
		if !message.unsent && message.timestamp > at {
			at, id = message.timestamp, current
		}
	}
	return at, id
}
