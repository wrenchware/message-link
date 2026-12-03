package com.wrenchware.messages.push

import com.wrenchware.messages.protocol.Opening
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The diary as Settings shares it (DiaryExport): the app's own fixed-format lines go, and anything else, whoever wrote it, stays on the phone. */
class DiaryExportTest {
    private val at = "11-17 07:42:05.318 "

    @Test fun theAppsOwnLinesGo() {
        val lines = listOf(
            "live subscribed resync=false",
            "live event kind=messages.new seq=4182",
            "live history older failed type=ConnectionLost",
            "live history older retried",
            "live read held back reason=stale members=2",
            "live read early taken back count=1 stayed_ms=-1",
            "live push missing app reported outcome=taken",
            "live merge unarchived on arrival",
            "live upload type=image/jpeg bytes=482113",
            "live failed type=",
            "session probe slow ms=2500 kept=mutation",
            "session probe unanswered ms=2500",
            "link stalled",
            "link answered",
            "tailnet nudged after_failures=2",
            "catch-up advanced=no reason=owner",
            "catch-up after action outcome=refreshed chats=3",
            "catch-up after action outcome=failed type=TimeoutCancellationException",
            "push catch-up outcome=timeout ms=165002",
            "action reply queued",
            "action reply resumed state=may_have_left",
            ActionLines.reply("maybe", 61234, ActionLines.CAR_NOTIFICATION),
            ActionLines.read(true, 310, ActionLines.NOTIFICATION),
            Opening.line("connected", "attempt=2 took_ms=7012 tailnet_ms=812 running_ms=3 find_ms=402 door_ms=1 socket_ms=5310 hello_ms=890"),
            "contacts outcome=failed type=SecurityException via=push",
            "process started",
        )
        for (line in lines) assertTrue(line, DiaryExport.keeps(at + line))
    }

    @Test fun anythingElseStays() {
        val lines = listOf(
            "Hey are you coming tonight?",
            "live search query=dinner plans",
            "live opened chat=Jim Smith",
            "live contact name=O'Brien",
            "live event kind=messages.new seq=4182 note=call me",
            "LIVE event kind=x",
            "live chat id=a,b",
            "live upload type=application/vnd.openxmlformats-officedocument.wordprocessingml.document-and-more",
            "one two three four five six seven",
            "=x",
        )
        for (line in lines) assertFalse(line, DiaryExport.keeps(at + line))
        assertFalse("no time", DiaryExport.keeps("live subscribed resync=false"))
        assertFalse("a line with no kind", DiaryExport.keeps(at + "resync=false"))
    }

    @Test fun phoneShapedValuesAreBlanked() {
        assertEquals(at + "push number=-", DiaryExport.clean(at + "push number=5555550123"))
        assertEquals(at + "push from=- kind=message", DiaryExport.clean(at + "push from=+15555550123 kind=message"))
        assertEquals(at + "catch-up began seq=- waited_ms=812", DiaryExport.clean(at + "catch-up began seq=1794962604523 waited_ms=812"))
        assertEquals(at + "live subscribed resync=false", DiaryExport.clean(at + "live subscribed resync=false"))
    }

    @Test fun theDroppedAreCounted() {
        val out = DiaryExport.filter(listOf(at + "live subscribed resync=true", at + "Running late, see you at 8", "", at + "link stalled"))
        assertEquals(listOf(at + "live subscribed resync=true", at + "link stalled", "diary export kept=2 dropped=2"), out)
    }
}
