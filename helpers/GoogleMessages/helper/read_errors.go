package main

import (
	"context"
	"errors"
	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/events"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
	"net"
	"strings"
)

// Never return upstream URLs, response bodies, identifiers or credential details.
func readErrorCode(err error) string {
	var httpErr events.HTTPError
	if errors.As(err, &httpErr) && httpErr.Resp != nil {
		switch httpErr.Resp.StatusCode {
		case 401:
			return "authentication_required"
		case 403:
			return "access_denied"
		case 429:
			return "rate_limited"
		default:
			return "remote_unavailable"
		}
	}
	if errors.Is(err, context.DeadlineExceeded) || errors.Is(err, libgm.ErrPhoneNotResponding) {
		return "phone_unavailable"
	}
	if errors.Is(err, libgm.ErrConnectionClosed) {
		return "connection_closed"
	}
	var network net.Error
	if errors.As(err, &network) {
		return "network_unavailable"
	}
	if err != nil && strings.HasPrefix(err.Error(), "unexpected response type") {
		return "unexpected_response"
	}
	return "history_failed"
}

// The words a read of one conversation fails with (conversationReadFailure, historyReadFailure). Each is a fixed word
// that never carries upstream text. None is one the app acts on (authentication_required, rate_limited, access_denied,
// unexpected_response, unknown_chat): the app treats every one as it treats history_failed and only logs the word, so
// naming a reason changes no retry and nothing a person sees. HelperErrorCodes on the app side admits the same words.
var conversationReadReasons = []string{
	"chat_not_returned", "chat_id_mismatch", "history_http_401", "history_http_403", "history_http_429",
	"history_unexpected_type", "remote_unavailable", "phone_unavailable", "connection_closed", "network_unavailable",
	"request_cancelled", "no_server_response", "history_failed",
}

// Why a lookup of one conversation gave no usable conversation, or "" when it did. A lookup the phone answered with no
// conversation (chat_not_returned) is told apart from one that failed, which is what decides whether Google still has
// the conversation.
func conversationReadFailure(chatID string, c *gmproto.Conversation, err error) string {
	switch {
	case err != nil:
		return historyReadFailure(err)
	case c == nil:
		return "chat_not_returned"
	case c.GetConversationID() != chatID:
		return "chat_id_mismatch"
	}
	return ""
}

// Why a read of one conversation's messages or details failed: readErrorCode's kind, renamed where the app would act on
// readErrorCode's word, and the request's own ending where readErrorCode has none.
func historyReadFailure(err error) string {
	switch code := readErrorCode(err); code {
	case "authentication_required":
		return "history_http_401"
	case "access_denied":
		return "history_http_403"
	case "rate_limited":
		return "history_http_429"
	case "unexpected_response":
		return "history_unexpected_type"
	case "history_failed":
		if errors.Is(err, context.Canceled) {
			return "request_cancelled"
		}
		if errors.Is(err, libgm.ErrNoServerResponse) {
			return "no_server_response"
		}
		return code
	default:
		return code
	}
}
