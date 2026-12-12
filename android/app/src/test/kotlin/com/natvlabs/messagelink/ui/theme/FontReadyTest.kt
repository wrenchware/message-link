package com.natvlabs.messagelink.ui.theme

import org.junit.Assert.assertEquals
import org.junit.Test

class FontReadyTest {
    // When Google Sans came, against the opening's clock, in the shape of the "open step=" lines it is set beside.
    @Test fun saysTimeAndWhatItCountsFrom() {
        assertEquals("font ready ms=412 from=start", FontReady.line(412, "start"))
        assertEquals("font ready ms=35 from=front", FontReady.line(35, "front"))
    }
}
