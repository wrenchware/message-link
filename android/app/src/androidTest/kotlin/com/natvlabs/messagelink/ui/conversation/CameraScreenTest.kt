package com.natvlabs.messagelink.ui.conversation

import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.mutableStateOf
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.uiautomator.By
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.util.concurrent.atomic.AtomicInteger

/** The emulator's camera only, in an isolated activity: no server, saved conversation or picked media. */
@RunWith(AndroidJUnit4::class)
class CameraScreenTest {
    /** A clip limit large enough that no test recording reaches it: Video is offered only with a limit. */
    private val clipLimitForTests = 100L * 1024 * 1024
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val device = UiDevice.getInstance(instrumentation)

    @Test fun aRefusedCameraOffersSettingsAndSeesALaterGrant() {
        instrumentation.uiAutomation.grantRuntimePermission(instrumentation.targetContext.packageName, android.Manifest.permission.CAMERA)
        var access: CameraAccess? = null
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity ->
                access = CameraAccess(activity).also { it.answered(false) }
                activity.setContent {
                    MaterialTheme { CameraScreen(null, access!!, null, null, false, onShot = {}, onNotice = {}, onAllPhotos = {}, done = 0, onDismiss = {}) }
                }
            }
            val settings = device.wait(Until.findObject(By.res("gallery.settings")), 10_000)
            assertNotNull(settings)
            settings.click()
            assertTrue(device.wait(Until.hasObject(By.pkg("com.android.settings")), 10_000))
            device.pressBack()
            scenario.onActivity { access!!.refresh() }
            assertNotNull(device.wait(Until.findObject(By.res("camera.shutter")), 15_000))
        }
    }

    @Test fun closedPickerDeselectionsBelongToTheirOriginalSession() {
        val picks = GalleryPicks()
        val uri = android.net.Uri.parse("content://sample/photos/1")
        val file = com.natvlabs.messagelink.model.OutgoingFile("sample.jpg", "image/jpeg", byteArrayOf(1))
        instrumentation.runOnMainSync {
            picks.read[uri] = file
            picks.keepOnly(emptyList())
            picks.generation++
            picks.read[uri] = file
            val old = picks.unpick.tryReceive().getOrThrow()
            assertNotEquals(picks.generation, old.generation)
            picks.clearChecks(listOf(uri))
            assertEquals(picks.generation, picks.unpick.tryReceive().getOrThrow().generation)
            assertEquals(setOf(uri), picks.wanted)
        }
    }

    private fun withCamera(video: Boolean = false, check: (ActivityScenario<ComponentActivity>, AtomicInteger, AtomicInteger) -> Unit) {
        instrumentation.uiAutomation.grantRuntimePermission(instrumentation.targetContext.packageName, android.Manifest.permission.CAMERA)
        instrumentation.uiAutomation.grantRuntimePermission(instrumentation.targetContext.packageName, android.Manifest.permission.RECORD_AUDIO)
        val shots = AtomicInteger()
        val closed = AtomicInteger()
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MaterialTheme {
                    val show = androidx.compose.runtime.remember { mutableStateOf(true) }
                    val access = rememberCameraAccess()
                    if (show.value) CameraScreen(if (video) clipLimitForTests else null, access, null, null, false,
                        onShot = { shots.incrementAndGet() }, onNotice = {}, onAllPhotos = {}, done = 0,
                        onDismiss = { closed.incrementAndGet(); show.value = false })
                }
            } }
            assertNotNull("the dialog exports its tags", device.wait(Until.findObject(By.res("camera.full")), 10_000))
            check(scenario, shots, closed)
        }
    }

    @Test fun backCollapsesTheSheetBeforeClosingTheDialog() = withCamera { _, _, closed ->
        device.findObject(By.res("gallery.handle")).click()
        device.waitForIdle()
        device.pressBack()
        device.waitForIdle()
        assertEquals("Back gives the camera its place first", 0, closed.get())
        assertNotNull(device.findObject(By.res("camera.full")))
        device.pressBack()
        assertTrue(device.wait(Until.gone(By.res("camera.full")), 5000))
        assertEquals(1, closed.get())
    }

    @Test fun expandingTheSheetDiscardsARecording() = withCamera(video = true) { _, shots, closed ->
        val shutter = device.wait(Until.findObject(By.res("camera.shutter").enabled(true)), 15_000)
        assertNotNull("the camera streams in the dialog", shutter)
        shutter.click()
        assertNotNull(device.wait(Until.findObject(By.res("camera.timer")), 5000))
        Thread.sleep(1100)
        device.findObject(By.res("gallery.handle")).click()
        assertTrue(device.wait(Until.gone(By.res("camera.timer")), 5000))
        device.waitForIdle()
        assertEquals(0, shots.get())
        assertEquals(0, closed.get())
    }

    @Test fun leavingTheActivityDiscardsARecording() = withCamera(video = true) { scenario, shots, _ ->
        val shutter = device.wait(Until.findObject(By.res("camera.shutter").enabled(true)), 15_000)
        assertNotNull(shutter)
        shutter.click()
        assertNotNull(device.wait(Until.findObject(By.res("camera.timer")), 5000))
        Thread.sleep(1100)
        scenario.moveToState(Lifecycle.State.CREATED)
        instrumentation.waitForIdleSync()
        Thread.sleep(500)
        assertEquals(0, shots.get())
    }
}
