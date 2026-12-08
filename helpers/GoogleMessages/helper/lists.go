package main

import (
	"context"
	"errors"

	"go.mau.fi/mautrix-gmessages/pkg/libgm"
	"go.mau.fi/mautrix-gmessages/pkg/libgm/gmproto"
)

// A list the phone answers with only an account change is asked for again, up to accountChangesLost times: a stray
// answer still gets its list, and a phone that answers every request so is found to have lost the pairing within one
// read. The connect's check is this one read, and each reconnect starts a new helper, so a count across reads alone
// would never reach the third answer there.
func (a *adapter) listConversations(ctx context.Context, count int, folder gmproto.ListConversationsRequest_Folder) (*gmproto.ListConversationsResponse, error) {
	a.lists.Lock()
	defer a.lists.Unlock()
	req := &gmproto.ListConversationsRequest{Count: int64(count), Folder: folder}
	for asked := 1; ; asked++ {
		resp, err := a.client.ListConversations(ctx, req)
		a.noteAnswer(err)
		if errors.Is(err, libgm.ErrResponseWasAccountChange) && asked < accountChangesLost && a.refused() == "" {
			continue
		}
		for _, c := range resp.GetConversations() {
			a.conversations.note(c)
		}
		return resp, err
	}
}
