package libgm

// Added to the pinned libgm (see third_party/mautrix-gmessages/NATIVE_MESSAGES_PATCH.md).

import (
	"errors"
	"net/http"
	"strconv"
	"strings"
	"time"

	"go.mau.fi/mautrix-gmessages/pkg/libgm/events"
)

// How long the long poll waits after its errorCount-th failure in a row, and whether that failure is retried quietly
// (not reported as ListenTemporaryError). Upstream tries the first failure again after 2 seconds; a 429 is Google
// asking for fewer requests, so it skips that try and waits at least as long as before the 2-second try existed, or as
// long as Retry-After asks when that is longer.
func longPollRetryIn(errorCount int, err error) (seconds int, quiet bool) {
	asked, limited := rateLimitedFor(err, time.Now())
	if errorCount == 1 && !limited {
		return 2, true
	}
	seconds = (errorCount + 1) * 5
	if limited && asked > seconds {
		seconds = asked
	}
	return seconds, false
}

// Whether err carries a 429, and the whole seconds its Retry-After asks for (0 when absent or unreadable).
func rateLimitedFor(err error, now time.Time) (int, bool) {
	var httpErr events.HTTPError
	if !errors.As(err, &httpErr) || httpErr.Resp == nil || httpErr.Resp.StatusCode != http.StatusTooManyRequests {
		return 0, false
	}
	value := strings.TrimSpace(httpErr.Resp.Header.Get("Retry-After"))
	if value == "" {
		return 0, true
	}
	if seconds, parseErr := strconv.Atoi(value); parseErr == nil {
		return max(seconds, 0), true
	}
	if at, parseErr := http.ParseTime(value); parseErr == nil {
		return max(int((at.Sub(now)+time.Second-1)/time.Second), 0), true
	}
	return 0, true
}
