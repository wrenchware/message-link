package com.natvlabs.messagelink.push

import org.junit.Assert.assertEquals
import org.junit.Test

class ActionLinesTest {
    // What the diary says of Reply and Mark as read from the notification or the car, the outcome, the time and where from, nothing of the conversation.
    @Test fun saysOutcomeTimeAndWhereFrom() {
        assertEquals("action reply outcome=sent ms=840 via=notification", ActionLines.reply("sent", 840, ActionLines.NOTIFICATION))
        assertEquals("action reply outcome=maybe ms=9000 via=car", ActionLines.reply("maybe", 9000, ActionLines.CAR))
        assertEquals("action read ok=yes ms=310 via=notification", ActionLines.read(true, 310, ActionLines.NOTIFICATION))
        assertEquals("action read ok=no ms=9001 via=car", ActionLines.read(false, 9001, ActionLines.CAR))
        // What clearing the mark as unread did once the read was taken: the rows written, and why it stopped short.
        assertEquals("action read ok=yes ms=310 via=car cleared=2", ActionLines.read(true, 310, ActionLines.CAR, com.natvlabs.messagelink.live.ReadClears.Outcome(2)))
        assertEquals("action read ok=yes ms=8800 via=notification cleared=1 stopped=busy",
            ActionLines.read(true, 8800, ActionLines.NOTIFICATION, com.natvlabs.messagelink.live.ReadClears.Outcome(1, "busy")))
    }

    // A notification's action while Android Auto runs is told apart from the phone's own and from the car app's list.
    @Test fun saysWhetherANotificationsActionCameWhileInTheCar() {
        assertEquals(ActionLines.CAR_NOTIFICATION, ActionLines.notificationVia(inCar = true))
        assertEquals(ActionLines.NOTIFICATION, ActionLines.notificationVia(inCar = false))
        assertEquals("action reply outcome=sent ms=1200 via=car_notification", ActionLines.reply("sent", 1200, ActionLines.notificationVia(inCar = true)))
        assertEquals("action read ok=yes ms=280 via=notification", ActionLines.read(true, 280, ActionLines.notificationVia(inCar = false)))
    }
}
