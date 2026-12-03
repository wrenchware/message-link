package main

import (
	"context"
	"crypto/tls"
	"errors"
	"sync"
)

// pageHandshakesPerNode bounds the page handshakes one device may have under way at once. A handshake runs for up to pageHandshake before the server's
// own per-address limits see the connection, so without it one device that never says hello would hold every one of the page's maxPageConnections
// places. It is kept by node (identity.node), not by address: a device has an IPv4 and an IPv6 address on the tailnet.
const pageHandshakesPerNode = 4

var errHandshakesFull = errors.New("the device has its most page handshakes under way")

// handshakes counts each node's page handshakes under way. Its zero value is ready.
type handshakes struct {
	mu    sync.Mutex
	under map[int64]int
}

// shake runs one browser's TLS handshake within pageHandshake as one of its node's places. A node that already has pageHandshakesPerNode under way gets
// errHandshakesFull at once, before anything is read; the place is given back as soon as the handshake finishes or fails.
func (h *handshakes) shake(ctx context.Context, node int64, conn *tls.Conn) error {
	h.mu.Lock()
	if h.under[node] >= pageHandshakesPerNode {
		h.mu.Unlock()
		return errHandshakesFull
	}
	if h.under == nil {
		h.under = map[int64]int{}
	}
	h.under[node]++
	h.mu.Unlock()
	defer func() {
		h.mu.Lock()
		if h.under[node]--; h.under[node] == 0 {
			delete(h.under, node)
		}
		h.mu.Unlock()
	}()
	shaking, done := context.WithTimeout(ctx, pageHandshake)
	defer done()
	return conn.HandshakeContext(shaking)
}
