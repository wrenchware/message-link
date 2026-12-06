package main

import (
	"context"
	"errors"
	"fmt"
	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/events"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"net/http"
	"slices"
	"testing"
)

func TestReadErrorPrivacy(t *testing.T) {
	for _, status := range []int{401, 403, 429, 503} {
		err := fmt.Errorf("private outer detail: %w", events.HTTPError{Resp: &http.Response{StatusCode: status}, Body: []byte("private response")})
		want := "remote_unavailable"
		if status == 401 {
			want = "authentication_required"
		} else if status == 403 {
			want = "access_denied"
		} else if status == 429 {
			want = "rate_limited"
		}
		if got := readErrorCode(err); got != want {
			t.Fatalf("status %d: %s", status, got)
		}
	}
	if readErrorCode(context.DeadlineExceeded) != "phone_unavailable" {
		t.Fatal("timeout classification")
	}
	if readErrorCode(errors.New("private upstream message")) != "history_failed" {
		t.Fatal("private detail exposed")
	}
}

// A read of one conversation names why it failed in a word from conversationReadReasons, where it used to say only
// history_failed. Words the app would act on (a sign-in to renew, a rate limit, a malformed answer) are renamed, so the
// app still treats every one as it treated history_failed. The one exception is the phone's own empty answer, which is
// unknown_chat: the server forgets a conversation that keeps getting it, so no error, timeout or mismatch may say it.
func TestConversationReadFailureNamesTheReason(t *testing.T) {
	const chatID = "1234567"
	refused := func(status int) error {
		return fmt.Errorf("private outer detail %s: %w", chatID, events.HTTPError{Resp: &http.Response{StatusCode: status}, Body: []byte("private response")})
	}
	cases := []struct {
		name string
		c    *gmproto.Conversation
		err  error
		want string
	}{
		{"answered", &gmproto.Conversation{ConversationID: chatID}, nil, ""},
		{"empty answer", nil, nil, "unknown_chat"},
		{"another conversation", &gmproto.Conversation{ConversationID: "7654321"}, nil, "chat_id_mismatch"},
		{"401", nil, refused(401), "history_http_401"},
		{"403", nil, refused(403), "history_http_403"},
		{"429", nil, refused(429), "history_http_429"},
		{"503", nil, refused(503), "remote_unavailable"},
		{"wrong type", nil, fmt.Errorf("unexpected response type %T for %s", chatID, chatID), "history_unexpected_type"},
		{"phone silent", nil, fmt.Errorf("%w in 1m", libgm.ErrPhoneNotResponding), "phone_unavailable"},
		{"closed", nil, libgm.ErrConnectionClosed, "connection_closed"},
		{"cancelled", nil, fmt.Errorf("%w: %w", libgm.ErrNoServerResponse, context.Canceled), "request_cancelled"},
		{"no answer", nil, fmt.Errorf("%w: %w", libgm.ErrNoServerResponse, errors.New("private "+chatID)), "no_server_response"},
		{"other", nil, errors.New("private upstream message " + chatID), "history_failed"},
	}
	for _, c := range cases {
		got := conversationReadFailure(chatID, c.c, c.err)
		if got != c.want {
			t.Errorf("%s: %q, want %q", c.name, got, c.want)
		}
		if got == "unknown_chat" && (c.err != nil || c.c != nil) {
			t.Errorf("%s: only the phone's empty answer is a refusal", c.name)
		}
		if got != "" && got != "unknown_chat" && !slices.Contains(conversationReadReasons, got) {
			t.Errorf("%s: %q is not in the fixed vocabulary", c.name, got)
		}
		if c.err != nil && historyReadFailure(c.err) != got {
			t.Errorf("%s: a message page names it %q", c.name, historyReadFailure(c.err))
		}
	}
	// The words the app maps to something other than unavailable never come from a conversation read.
	for _, acted := range []string{"authentication_required", "pairing_required", "pairing_lost", "rate_limited", "access_denied", "unexpected_response", "unknown_chat"} {
		if slices.Contains(conversationReadReasons, acted) {
			t.Errorf("%s would change what the app does", acted)
		}
	}
}
