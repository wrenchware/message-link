package libgm

// Added to the pinned libgm (see third_party/mautrix-gmessages/NATIVE_MESSAGES_PATCH.md).

import (
	"errors"
	"fmt"
	"net/http"
	"testing"
	"time"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/events"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

func pollRefusal(status int, retryAfter string) events.HTTPError {
	resp := &http.Response{StatusCode: status, Header: http.Header{}}
	if retryAfter != "" {
		resp.Header.Set("Retry-After", retryAfter)
	}
	return events.HTTPError{Action: "polling", Resp: resp}
}

func TestLongPollWaitsOutRateLimits(t *testing.T) {
	refreshRefusal := pollRefusal(429, "")
	cases := []struct {
		name        string
		errorCount  int
		err         error
		wantSeconds int
		wantQuiet   bool
	}{
		{"first network failure is tried again quietly", 1, errors.New("synthetic"), 2, true},
		{"first 503 is tried again quietly", 1, pollRefusal(503, "120"), 2, true},
		{"second failure backs off", 2, errors.New("synthetic"), 15, false},
		{"first 429 skips the quick try", 1, pollRefusal(429, ""), 10, false},
		{"429 asking for less keeps the backoff", 1, pollRefusal(429, "3"), 10, false},
		{"429 asking for more is honored", 1, pollRefusal(429, "90"), 90, false},
		{"later 429 asking for more is honored", 3, pollRefusal(429, "90"), 90, false},
		{"429 with an unreadable Retry-After keeps the backoff", 1, pollRefusal(429, "soon"), 10, false},
		{"429 on the token refresh skips the quick try", 1,
			fmt.Errorf("failed to refresh auth token: %w", events.RequestError{HTTP: &refreshRefusal, Data: &gmproto.ErrorResponse{}}), 10, false},
	}
	for _, c := range cases {
		seconds, quiet := longPollRetryIn(c.errorCount, c.err)
		if seconds != c.wantSeconds || quiet != c.wantQuiet {
			t.Errorf("%s: got %d s quiet=%v, want %d s quiet=%v", c.name, seconds, quiet, c.wantSeconds, c.wantQuiet)
		}
	}
}

func TestRetryAfterReadsAnHTTPDate(t *testing.T) {
	now := time.Date(2026, 12, 4, 12, 0, 0, 0, time.UTC)
	seconds, limited := rateLimitedFor(pollRefusal(429, now.Add(45*time.Second).Format(http.TimeFormat)), now)
	if !limited || seconds != 45 {
		t.Fatalf("got %d s limited=%v, want 45 s limited=true", seconds, limited)
	}
	if seconds, limited = rateLimitedFor(pollRefusal(429, now.Add(-time.Minute).Format(http.TimeFormat)), now); !limited || seconds != 0 {
		t.Fatalf("a date in the past: got %d s limited=%v, want 0 s limited=true", seconds, limited)
	}
}
