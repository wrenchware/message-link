package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

type lockedBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *lockedBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *lockedBuffer) Events() []response {
	b.mu.Lock()
	raw := b.buf.String()
	b.mu.Unlock()
	var out []response
	for _, line := range strings.Split(strings.TrimSpace(raw), "\n") {
		if line == "" {
			continue
		}
		var evt response
		if err := json.Unmarshal([]byte(line), &evt); err == nil {
			out = append(out, evt)
		}
	}
	return out
}

func waitForCondition(t *testing.T, what string, check func() bool) {
	t.Helper()
	deadline := time.Now().Add(2 * time.Second)
	for time.Now().Before(deadline) {
		if check() {
			return
		}
		time.Sleep(5 * time.Millisecond)
	}
	t.Fatalf("timed out waiting for %s", what)
}

func TestMediaReadDoesNotBlockOnGetFullSizeImageAndPublishesResponse(t *testing.T) {
	part := "action-1"
	previewMsg := &gmproto.Message{
		MessageID: "msg-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
				MimeType:  "image/jpeg",
				MediaData: []byte("inline-stage2a"),
			}},
		}},
	}
	fullMsg := &gmproto.Message{
		MessageID: "msg-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
				MimeType: "image/jpeg",
				MediaID:  "full-media-id",
				Size:     11,
			}},
		}},
	}

	var wire lockedBuffer
	started := make(chan fullSizeTarget, 1)
	release := make(chan struct{})
	var mediaFetches atomic.Int32
	a := &adapter{
		client: &libgm.Client{AuthData: libgm.NewAuthData()},
		out:    &output{encoder: json.NewEncoder(&wire)},
		fetchFullSize: func(ctx context.Context, messageID, actionID string) (*gmproto.Message, error) {
			started <- fullSizeTarget{messageID, actionID}
			<-release
			return fullMsg, nil
		},
		fetchMedia: func(ctx context.Context, mediaID string, key []byte) (io.ReadCloser, error) {
			mediaFetches.Add(1)
			return io.NopCloser(strings.NewReader("full-pixels")), nil
		},
	}

	v := a.viewMessage(previewMsg)
	params, _ := json.Marshal(map[string]any{"id": v.Media[0].ID, "offset": 0})
	began := time.Now()
	res, code := a.mediaRead(context.Background(), request{Params: params})
	if code != "" || res.(map[string]any)["pending"] == true || string(res.(map[string]any)["data"].([]byte)) != "inline-stage2a" {
		t.Fatalf("inline preview was not answered immediately: %v %q", res, code)
	}
	if time.Since(began) > 250*time.Millisecond {
		t.Fatalf("mediaRead blocked on GetFullSizeImage: %v", time.Since(began))
	}

	select {
	case got := <-started:
		if got.messageID != "msg-1" || got.actionID != "action-1" {
			t.Fatalf("unexpected GetFullSizeImage target: %+v", got)
		}
	case <-time.After(time.Second):
		t.Fatal("GetFullSizeImage was not launched asynchronously")
	}

	close(release)
	waitForCondition(t, "messageUpdate and fullsize diagnostic from GetFullSizeImage", func() bool {
		events := wire.Events()
		var sawDiag, sawUpdate bool
		for _, evt := range events {
			if evt.Event == "fullsize" {
				raw, _ := json.Marshal(evt.Result)
				var line fullSizeEvent
				_ = json.Unmarshal(raw, &line)
				if line.Outcome == "direct" && line.MS >= 0 && line.Status == 0 {
					sawDiag = true
				}
			}
			if evt.Event == "messageUpdate" {
				raw, _ := json.Marshal(evt.Result)
				var vm viewMessage
				_ = json.Unmarshal(raw, &vm)
				if vm.ID == "msg-1" && len(vm.Media) == 1 && vm.Media[0].FullSize {
					sawUpdate = true
				}
			}
		}
		return sawDiag && sawUpdate
	})

	// Full-size bytes returned directly should also be prefetched and readable with one fetch total.
	fullID := mediaDescriptor(fullMsg, fullMsg.MessageInfo[0], 0).ID
	waitForCondition(t, "full-size media prefetch job", func() bool {
		return mediaFetches.Load() == 1
	})
	fullParams, _ := json.Marshal(map[string]any{"id": fullID, "offset": 0})
	fullRes, fullCode := a.mediaRead(context.Background(), request{Params: fullParams})
	if fullCode != "" || string(fullRes.(map[string]any)["data"].([]byte)) != "full-pixels" {
		t.Fatalf("prefetched full-size image read failed: %v %q", fullRes, fullCode)
	}
	if mediaFetches.Load() != 1 {
		t.Fatalf("expected 1 DownloadMedia call, got %d", mediaFetches.Load())
	}
}

func TestGetFullSizeImageDiagnosticsForEmptyErrorAndNilOut(t *testing.T) {
	part := "action-2"
	cases := []struct {
		name        string
		msg         *gmproto.Message
		err         error
		wantOutcome string
		wantCode    int
	}{
		{
			name:        "empty response",
			msg:         &gmproto.Message{MessageID: "msg-empty"},
			wantOutcome: "empty",
		},
		{
			name:        "http error",
			err:         errors.New("HTTP 503: unavailable"),
			wantOutcome: "failed",
			wantCode:    503,
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var wire lockedBuffer
			a := &adapter{
				out: &output{encoder: json.NewEncoder(&wire)},
				fetchFullSize: func(ctx context.Context, messageID, actionID string) (*gmproto.Message, error) {
					return tc.msg, tc.err
				},
			}
			a.requestFullSize(fullSizeTarget{messageID: "m1", actionID: part}, false)
			waitForCondition(t, "fullsize event", func() bool { return len(wire.Events()) > 0 })
			events := wire.Events()
			if len(events) != 1 || events[0].Event != "fullsize" {
				t.Fatalf("expected only one fullsize event, got %+v", events)
			}
			raw, _ := json.Marshal(events[0].Result)
			var line fullSizeEvent
			_ = json.Unmarshal(raw, &line)
			if line.Outcome != tc.wantOutcome || line.Status != tc.wantCode || line.MS < 0 {
				t.Fatalf("got %+v, want outcome=%q status=%d ms>=0", line, tc.wantOutcome, tc.wantCode)
			}
		})
	}

	// Nil out must not panic even when GetFullSizeImage returns a full-size message.
	done := make(chan struct{})
	a := &adapter{
		fetchFullSize: func(ctx context.Context, messageID, actionID string) (*gmproto.Message, error) {
			defer close(done)
			return &gmproto.Message{
				MessageID: "m-nil", ConversationID: "c1",
				MessageInfo: []*gmproto.MessageInfo{{
					Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MediaID: "full-nil", MimeType: "image/jpeg"}},
				}},
			}, nil
		},
	}
	a.requestFullSize(fullSizeTarget{messageID: "m-nil", actionID: part}, true)
	select {
	case <-done:
	case <-time.After(time.Second):
		t.Fatal("nil-out requestFullSize did not complete")
	}
}

func TestPublishMessagePrefetchesLivePhotosAndSkipsReplaysDeletedAndNonImages(t *testing.T) {
	part := "action-live"
	var wire lockedBuffer
	var fullSizeCalls atomic.Int32
	var fetchedIDs sync.Map
	var mediaCalls atomic.Int32
	blockFullSize := make(chan struct{})
	defer close(blockFullSize)

	a := &adapter{
		client: &libgm.Client{AuthData: libgm.NewAuthData()},
		out:    &output{encoder: json.NewEncoder(&wire)},
		fetchFullSize: func(ctx context.Context, messageID, actionID string) (*gmproto.Message, error) {
			fullSizeCalls.Add(1)
			<-blockFullSize
			return nil, nil
		},
		fetchMedia: func(ctx context.Context, mediaID string, key []byte) (io.ReadCloser, error) {
			mediaCalls.Add(1)
			fetchedIDs.Store(mediaID, true)
			return io.NopCloser(strings.NewReader("bytes:" + mediaID)), nil
		},
	}

	// Stage 2B live arrival: ThumbnailMediaID -> starts GetFullSizeImage AND prefetches thumbnail under ref.ID.
	stage2B := &gmproto.Message{
		MessageID: "live-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
				MimeType:         "image/jpeg",
				ThumbnailMediaID: "thumb-2b",
				Size:             1024,
			}},
		}},
	}
	began := time.Now()
	a.publishMessage(&libgm.WrappedMessage{Message: stage2B, IsOld: false})
	if time.Since(began) > 100*time.Millisecond {
		t.Fatalf("publishMessage blocked: %v", time.Since(began))
	}
	waitForCondition(t, "stage 2B full-size request and thumbnail prefetch", func() bool {
		_, ok := fetchedIDs.Load("thumb-2b")
		return fullSizeCalls.Load() == 1 && ok
	})
	ref2B := mediaDescriptor(stage2B, stage2B.MessageInfo[0], 0).ID
	a.downloads.Lock()
	_, hasRefKey := a.mediaJobs[ref2B]
	_, hasThumbSuffix := a.mediaJobs[ref2B+"-thumbnail"]
	a.downloads.Unlock()
	if !hasRefKey || hasThumbSuffix {
		t.Fatalf("stage 2B job must be keyed by ref.ID (%v), not ref.ID-thumbnail (%v)", hasRefKey, hasThumbSuffix)
	}
	params2B, _ := json.Marshal(map[string]any{"id": ref2B, "offset": 0})
	res2B, code2B := a.mediaRead(context.Background(), request{Params: params2B})
	if code2B != "" || string(res2B.(map[string]any)["data"].([]byte)) != "bytes:thumb-2b" {
		t.Fatalf("mediaRead did not hit prefetched stage 2B job: %v %q", res2B, code2B)
	}
	if mediaCalls.Load() != 1 {
		t.Fatalf("stage 2B mediaRead duplicated fetch: %d", mediaCalls.Load())
	}

	// Stage 3 live arrival: MediaID -> prefetches full-size under ref.ID and mediaRead hits it directly.
	stage3 := &gmproto.Message{
		MessageID: "live-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
				MimeType:         "image/jpeg",
				MediaID:          "full-3",
				ThumbnailMediaID: "thumb-2b",
				Size:             2048,
			}},
		}},
	}
	a.publishMessage(&libgm.WrappedMessage{Message: stage3, IsOld: false})
	waitForCondition(t, "stage 3 full-size prefetch", func() bool {
		_, ok := fetchedIDs.Load("full-3")
		return ok
	})
	ref3 := mediaDescriptor(stage3, stage3.MessageInfo[0], 0).ID
	params3, _ := json.Marshal(map[string]any{"id": ref3, "offset": 0})
	res3, code3 := a.mediaRead(context.Background(), request{Params: params3})
	if code3 != "" || string(res3.(map[string]any)["data"].([]byte)) != "bytes:full-3" {
		t.Fatalf("mediaRead did not hit prefetched stage 3 job: %v %q", res3, code3)
	}
	if mediaCalls.Load() != 2 {
		t.Fatalf("stage 3 mediaRead duplicated fetch: %d", mediaCalls.Load())
	}

	// Replays (IsOld), outgoing echoes, deleted, tombstone, video, and oversized images must NOT trigger prefetch or GetFullSizeImage.
	beforeFull := fullSizeCalls.Load()
	beforeMedia := mediaCalls.Load()
	skipped := []*libgm.WrappedMessage{
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "out-thumb-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_OUTGOING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
						MimeType: "image/jpeg", ThumbnailMediaID: "out-thumb", Size: 100,
					}},
				}},
			},
		},
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "out-full-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_OUTGOING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
						MimeType: "image/jpeg", MediaID: "out-media", Size: 100,
					}},
				}},
			},
		},
		{
			IsOld: true,
			Message: &gmproto.Message{
				MessageID: "old-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
						MimeType: "image/jpeg", MediaID: "old-media", ThumbnailMediaID: "old-thumb", Size: 100,
					}},
				}},
			},
		},
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "del-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_DELETED},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: "del-media", Size: 100}},
				}},
			},
		},
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "tomb-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_TOMBSTONE_ONE_ON_ONE_SMS_CREATED},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: "tomb-media", Size: 100}},
				}},
			},
		},
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "vid-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "video/mp4", MediaID: "vid-media", Size: 100}},
				}},
			},
		},
		{
			IsOld: false,
			Message: &gmproto.Message{
				MessageID: "huge-1", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: "huge-media", Size: downloadLimit + 1}},
				}},
			},
		},
	}
	for _, msg := range skipped {
		a.publishMessage(msg)
	}
	time.Sleep(40 * time.Millisecond)
	if fullSizeCalls.Load() != beforeFull || mediaCalls.Load() != beforeMedia {
		t.Fatalf("skipped messages triggered prefetch: fullSize %d->%d, media %d->%d", beforeFull, fullSizeCalls.Load(), beforeMedia, mediaCalls.Load())
	}

	// Nil client without hooks must never panic on live arrival.
	var nilWire bytes.Buffer
	nilAdapter := &adapter{out: &output{encoder: json.NewEncoder(&nilWire)}}
	nilAdapter.publishMessage(&libgm.WrappedMessage{Message: stage3, IsOld: false})
}

func TestFailedPrefetchDoesNotPoisonSubsequentMediaRead(t *testing.T) {
	var attempts atomic.Int32
	a := &adapter{
		client: &libgm.Client{AuthData: libgm.NewAuthData()},
		fetchMedia: func(ctx context.Context, mediaID string, key []byte) (io.ReadCloser, error) {
			if attempts.Add(1) == 1 {
				return nil, errors.New("transient 404")
			}
			return io.NopCloser(strings.NewReader("recovered-bytes")), nil
		},
	}
	msg := &gmproto.Message{
		MessageID: "flaky-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{
				MimeType: "image/jpeg", MediaID: "flaky-media", Size: 15,
			}},
		}},
	}
	a.publishMessage(&libgm.WrappedMessage{Message: msg, IsOld: false})
	ref := mediaDescriptor(msg, msg.MessageInfo[0], 0).ID
	waitForCondition(t, "failed prefetch cleanup", func() bool {
		a.downloads.Lock()
		_, present := a.mediaJobs[ref]
		a.downloads.Unlock()
		return attempts.Load() == 1 && !present
	})
	params, _ := json.Marshal(map[string]any{"id": ref, "offset": 0})
	res, code := a.mediaRead(context.Background(), request{Params: params})
	if code != "" || string(res.(map[string]any)["data"].([]byte)) != "recovered-bytes" {
		t.Fatalf("failed prefetch poisoned mediaRead: %v %q", res, code)
	}
}

func TestLateFullSizeReplyPreservesMoveAndDeletionAndCarriesLiveOrigin(t *testing.T) {
	part := "action-merge"
	var wire lockedBuffer
	releaseMove := make(chan struct{})
	releaseDel := make(chan struct{})
	a := &adapter{
		client: &libgm.Client{AuthData: libgm.NewAuthData()},
		out:    &output{encoder: json.NewEncoder(&wire)},
		fetchFullSize: func(ctx context.Context, messageID, actionID string) (*gmproto.Message, error) {
			if messageID == "m-moved" {
				<-releaseMove
				return &gmproto.Message{
					MessageID: "m-moved", ConversationID: "chat-old",
					MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
					MessageInfo: []*gmproto.MessageInfo{{
						ActionMessageID: &part,
						Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: "full-moved", Size: 10}},
					}},
				}, nil
			}
			<-releaseDel
			return &gmproto.Message{
				MessageID: "m-deleted", ConversationID: "chat-1",
				MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
				MessageInfo: []*gmproto.MessageInfo{{
					ActionMessageID: &part,
					Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: "full-deleted", Size: 10}},
				}},
			}, nil
		},
		fetchMedia: func(ctx context.Context, mediaID string, key []byte) (io.ReadCloser, error) {
			return io.NopCloser(strings.NewReader("full-bytes")), nil
		},
	}

	// Live preview arrives in chat-old, then a live update moves it to chat-group before GetFullSizeImage answers.
	a.publishMessage(&libgm.WrappedMessage{IsOld: false, Message: &gmproto.Message{
		MessageID: "m-moved", ConversationID: "chat-old",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaData: []byte("tiny")}},
		}},
	}})
	a.publishMessage(&libgm.WrappedMessage{IsOld: false, Message: &gmproto.Message{
		MessageID: "m-moved", ConversationID: "chat-group",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaData: []byte("tiny")}},
		}},
	}})
	close(releaseMove)

	waitForCondition(t, "merged full-size live message preserving chat-group", func() bool {
		for _, evt := range wire.Events() {
			if evt.Event != "message" {
				continue
			}
			raw, _ := json.Marshal(evt.Result)
			var vm viewMessage
			_ = json.Unmarshal(raw, &vm)
			if vm.ID == "m-moved" && len(vm.Media) == 1 && vm.Media[0].FullSize {
				if vm.ChatID != "chat-group" {
					t.Errorf("late full-size reply overwrote moved chat: got %q, want chat-group", vm.ChatID)
				}
				return true
			}
		}
		return false
	})

	// Live preview arrives, then the message is deleted before GetFullSizeImage answers: must NOT resurrect it.
	a.publishMessage(&libgm.WrappedMessage{IsOld: false, Message: &gmproto.Message{
		MessageID: "m-deleted", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			ActionMessageID: &part,
			Data:            &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaData: []byte("tiny")}},
		}},
	}})
	a.publishMessage(&libgm.WrappedMessage{IsOld: false, Message: &gmproto.Message{
		MessageID: "m-deleted", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_DELETED},
	}})
	close(releaseDel)
	waitForCondition(t, "fullsize diagnostic for deleted message", func() bool {
		count := 0
		for _, evt := range wire.Events() {
			if evt.Event == "fullsize" {
				count++
			}
		}
		return count >= 2
	})
	for _, evt := range wire.Events() {
		if evt.Event != "message" && evt.Event != "messageUpdate" {
			continue
		}
		raw, _ := json.Marshal(evt.Result)
		var vm viewMessage
		_ = json.Unmarshal(raw, &vm)
		if vm.ID == "m-deleted" && len(vm.Media) == 1 && vm.Media[0].FullSize {
			t.Fatalf("late full-size reply resurrected a deleted message: %+v", vm)
		}
	}
}

func TestInlineMediaBypassesDownloadSlotsAndPrefetchLeavesForegroundHeadroom(t *testing.T) {
	release := make(chan struct{})
	defer close(release)
	var started atomic.Int32
	a := &adapter{
		client: &libgm.Client{AuthData: libgm.NewAuthData()},
		fetchMedia: func(ctx context.Context, mediaID string, key []byte) (io.ReadCloser, error) {
			started.Add(1)
			<-release
			return io.NopCloser(strings.NewReader("slow-bytes")), nil
		},
	}

	// Start 3 speculative prefetches: only 2 may run so foreground slots remain free.
	for _, id := range []string{"pf-1", "pf-2", "pf-3"} {
		a.publishMessage(&libgm.WrappedMessage{IsOld: false, Message: &gmproto.Message{
			MessageID: id, ConversationID: "chat-1",
			MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
			MessageInfo: []*gmproto.MessageInfo{{
				Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaID: id, Size: 1024}},
			}},
		}})
	}
	waitForCondition(t, "two speculative prefetches started", func() bool { return started.Load() == 2 })
	time.Sleep(30 * time.Millisecond)
	if started.Load() != 2 {
		t.Fatalf("expected speculative prefetch cap of 2, got %d", started.Load())
	}

	// Two foreground reads can still start immediately alongside the 2 prefetches.
	for _, id := range []string{"fg-1", "fg-2"} {
		a.downloads.Lock()
		job := a.mediaJob(id, false, 1024, func() ([]byte, error) {
			started.Add(1)
			<-release
			return []byte("fg"), nil
		})
		a.downloads.Unlock()
		if job == nil {
			t.Fatalf("foreground download %s was blocked behind speculative prefetches", id)
		}
	}
	waitForCondition(t, "all 4 slots saturated", func() bool { return started.Load() == 4 })

	// Even with all 4 network slots saturated, an inline MediaData preview returns immediately without pending.
	inlineMsg := &gmproto.Message{
		MessageID: "inline-1", ConversationID: "chat-1",
		MessageStatus: &gmproto.MessageStatus{Status: gmproto.MessageStatusType_INCOMING_COMPLETE},
		MessageInfo: []*gmproto.MessageInfo{{
			Data: &gmproto.MessageInfo_MediaContent{MediaContent: &gmproto.MediaContent{MimeType: "image/jpeg", MediaData: []byte("instant-preview")}},
		}},
	}
	v := a.viewMessage(inlineMsg)
	params, _ := json.Marshal(map[string]any{"id": v.Media[0].ID, "offset": 0})
	began := time.Now()
	res, code := a.mediaRead(context.Background(), request{Params: params})
	if code != "" || res.(map[string]any)["pending"] == true || string(res.(map[string]any)["data"].([]byte)) != "instant-preview" {
		t.Fatalf("inline preview was delayed or failed when slots were full: %v %q", res, code)
	}
	if time.Since(began) > 100*time.Millisecond {
		t.Fatalf("inline preview waited on download slots: %v", time.Since(began))
	}
}
