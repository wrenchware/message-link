package com.natvlabs.messagelink.ui.common

import org.junit.Assert.assertEquals
import org.junit.Test

/** The size steps pictures are decoded at: at or above the space, at most half again larger, never past the viewer's largest. */
class PicturesTest {
    @Test
    fun stepsAreAtOrAboveTheSpace() {
        val steps = listOf(64, 96, 128, 192, 256, 384, 512, 768, 1024, 1536, 2048, 3072, 4096)
        assertEquals(steps, steps.map { bucketOf(it) })
        assertEquals(64, bucketOf(1))
        // A grid's tile on an emulator (334 px), a photo bubble (675 px), a list avatar (146 px).
        assertEquals(384, bucketOf(334))
        assertEquals(768, bucketOf(675))
        assertEquals(192, bucketOf(146))
        assertEquals(512, bucketOf(385))
        assertEquals(4096, bucketOf(9000))
        for (px in 1..4096) {
            val step = bucketOf(px)
            assert(step >= px && (px <= 64 || step <= px * 3 / 2 + 1)) { "space $px step $step" }
        }
    }
}
