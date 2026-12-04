package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"strings"
	"sync"
	"testing"

	"go.mau.fi/mautrix-meta/pkg/instameow"
	"go.mau.fi/mautrix-meta/pkg/messagix/cookies"
)

// Instagram answers the inbox page without naming who is signed in, then sends the conversation list request to its
// account check. Nothing leaves the process.
type viewerlessInstagram struct {
	mu            sync.Mutex
	pages, checks int
}

func (v *viewerlessInstagram) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.Body != nil {
		_ = r.Body.Close()
	}
	v.mu.Lock()
	defer v.mu.Unlock()
	answer := &http.Response{StatusCode: http.StatusOK, Header: http.Header{}, Body: io.NopCloser(strings.NewReader("")), Request: r}
	if r.Method == http.MethodGet {
		v.pages++
		answer.Body = io.NopCloser(strings.NewReader("<html><head></head><body></body></html>"))
		return answer, nil
	}
	v.checks++
	answer.StatusCode = http.StatusFound
	answer.Header.Set("Location", "https://www.instagram.com/challenge/?next=/direct/inbox/")
	return answer, nil
}

// The page alone cannot tell a passing hiccup from an account check: the conversation list asked for next can. So a
// page without the account still goes on to that request, and an account check it meets is the answer, which the app
// holds until the person acts rather than trying the session again.
func TestViewerlessInboxStillFindsTheAccountCheck(t *testing.T) {
	instagram := &viewerlessInstagram{}
	var buffer bytes.Buffer
	a := &readOnlyAdapter{out: &output{encoder: json.NewEncoder(&buffer)}}
	a.factory = func(jar *cookies.Cookies, handler instameow.EventHandler, reopened func()) readClient {
		client := newAppClient(jar, handler, reopened).(*instameow.Client)
		client.GetHTTP().SetTransportOverride(instagram)
		return client
	}
	_, code := a.call(context.Background(), request{Method: "login", Params: loginParams()})
	if code != "challenge_required" {
		t.Fatalf("login answered %q, want challenge_required", code)
	}
	if instagram.pages != 1 || instagram.checks != 1 {
		t.Fatalf("pages=%d checks=%d, want one of each", instagram.pages, instagram.checks)
	}
}
