package com.natvlabs.messagelink.protocol

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** A refusal is read as the PC reads it (ProtocolClient.Outcome): only an answer that plainly says not done lets a change be made again. */
class WireTest {
    @Test
    fun readsWhichRefusalsLeaveAChangeOpen() {
        assertTrue(ProtocolError(ErrorCodes.OutcomeUnknown).uncertain)
        assertTrue(ProtocolError(ErrorCodes.Internal).uncertain)
        assertTrue(ProtocolError("unavailable", outcomeUnknown = true).uncertain)
        // A code from a newer server says nothing certain.
        assertTrue(ProtocolError("not_on_this_host").uncertain)
        assertTrue(ProtocolError("").uncertain)
        assertFalse(ProtocolError("unavailable").uncertain)
        assertFalse(ProtocolError("send_failed").uncertain)
        assertFalse(ProtocolError("rate_limited").uncertain)
        assertFalse(ProtocolError(ErrorCodes.FirstMessageRequired).uncertain)
        // Done is done, whatever came with it.
        assertFalse(ProtocolError(ErrorCodes.Internal, done = true).uncertain)
    }
}
