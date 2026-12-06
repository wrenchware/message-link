package main

import (
	"testing"

	"go.mau.fi/mautrix-meta/pkg/messagix/table"
)

// A send, text or media, goes in one request with a mark-read task, so a failure row that names no send may be that
// task's. Only a row naming the send refuses it; anything else leaves a send with no id unknown (a text send's only
// case, since a text with an id is accepted), because the app offers Retry on a refusal, which would send a message
// Facebook took a second time.
func TestSendRefusalNeedsARowNamingTheSend(t *testing.T) {
	unnamedTask := &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{}}}
	unnamedMark := &table.LSTable{LSMarkOptimisticMessageFailed: []*table.LSMarkOptimisticMessageFailed{{}}}
	named := &table.LSTable{LSMarkOptimisticMessageFailed: []*table.LSMarkOptimisticMessageFailed{{OTID: "42"}}}
	namedTask := &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{OTID: "42"}}}
	other := &table.LSTable{LSHandleFailedTask: []*table.LSHandleFailedTask{{OTID: "7"}}}
	for _, tc := range []struct {
		name  string
		tbl   *table.LSTable
		known bool
		want  string
	}{
		{"unnamed task row, confirmed", unnamedTask, true, ""},
		{"unnamed task row, no id", unnamedTask, false, ""},
		{"unnamed mark row, no id", unnamedMark, false, ""},
		{"named mark row, no id", named, false, "rejected"},
		{"named task row, no id", namedTask, false, "rejected"},
		{"named row, confirmed", named, true, "unknown"},
		{"another send's row, confirmed", other, true, ""},
		{"another send's row, no id", other, false, ""},
		{"no rows", &table.LSTable{}, true, ""},
	} {
		if got := sendRefusal(tc.tbl, "42", tc.known); got != tc.want {
			t.Errorf("%s: sendRefusal = %q, want %q", tc.name, got, tc.want)
		}
	}
}
