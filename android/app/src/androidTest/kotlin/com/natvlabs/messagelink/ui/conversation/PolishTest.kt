package com.natvlabs.messagelink.ui.conversation

import android.view.accessibility.AccessibilityNodeInfo
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.runtime.mutableStateOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import com.natvlabs.messagelink.ui.theme.MessagesTheme
import androidx.lifecycle.ViewModelProvider
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.test.uiautomator.By
import androidx.test.uiautomator.UiDevice
import androidx.test.uiautomator.Until
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.MainActivity
import com.natvlabs.messagelink.Mode
import com.natvlabs.messagelink.sample.SampleWorld
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.protocol.MessageActionOptions
import kotlinx.coroutines.CompletableDeferred
import java.util.concurrent.atomic.AtomicReference
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File

/** Local sample data only. Refuse a joined installation before launching an activity. Run on an emulator only. */
@RunWith(AndroidJUnit4::class)
class PolishTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val device = UiDevice.getInstance(instrumentation)

    private fun eventually(check: () -> Boolean): Boolean {
        val until = android.os.SystemClock.uptimeMillis() + 5_000
        do {
            if (check()) return true
            android.os.SystemClock.sleep(50)
        } while (android.os.SystemClock.uptimeMillis() < until)
        return check()
    }

    private fun thumbSelected(): Boolean {
        var node = device.findObject(By.text("👍"))
        while (node != null) {
            // Compose exposes a selected button as checked to Android accessibility (selected is used for tabs).
            if (node.isSelected || node.isChecked) return true
            node = node.parent
        }
        return false
    }

    private fun sample(chatId: String = SampleWorld.google("becca"), check: (ActivityScenario<MainActivity>) -> Unit) {
        check(android.os.Build.FINGERPRINT.contains("generic") || android.os.Build.MODEL.contains("sdk")) { "Emulator only" }
        check(!File(instrumentation.targetContext.noBackupFilesDir, "server.json").exists()) { "Use an unjoined sample installation" }
        device.setOrientationNatural()
        try {
            ActivityScenario.launch(MainActivity::class.java).use { scenario ->
                val deadline = android.os.SystemClock.uptimeMillis() + 5_000
                var opened = false
                while (!opened && android.os.SystemClock.uptimeMillis() < deadline) {
                    scenario.onActivity { opened = ViewModelProvider(it)[InboxStore::class.java].mode != Mode.Opening }
                    if (!opened) android.os.SystemClock.sleep(50)
                }
                scenario.onActivity { activity ->
                    val store = ViewModelProvider(activity)[InboxStore::class.java]
                    assertTrue(store.mode == Mode.NotJoined || store.mode is Mode.Sample)
                    store.useSample()
                    store.requestOpen(chatId, "search")
                }
                assertNotNull(device.wait(Until.findObject(By.res("compose.field")), 10_000))
                check(scenario)
            }
        } finally { device.unfreezeRotation() }
    }

    // A conversation of [count] painted photos, handed to the viewer directly: nothing in it is read from a server.
    private fun photos(id: String, count: Int): Chat {
        val marco = Person("marco", "Marco", 3)
        val now = java.time.Instant.now()
        return Chat(id = id, title = marco.name, people = listOf(marco), members = listOf(Member(Service.Messenger)),
            messages = (1..count).map { i -> Message("$id-$i", false, marco, Service.Messenger, null, Body.Photo(i), now.minusSeconds((10L - i) * 60)) })
    }

    private fun openPhoto() {
        val photo = device.findObjects(By.res("bubble.in")).maxBy { it.visibleBounds.height() }
        photo.click()
        assertNotNull(device.wait(Until.findObject(By.desc("Close")), 5_000))
    }

    @Test fun viewerSurvivesRotationAndActivityRecreation() = sample(SampleWorld.messenger("crew")) { scenario ->
        for (step in 0 until 5) {
            if (device.hasObject(By.res("photo.group"))) break
            device.swipe(device.displayWidth / 2, device.displayHeight / 4, device.displayWidth / 2, device.displayHeight * 3 / 4, 30)
        }
        val group = device.wait(Until.findObject(By.res("photo.group")), 5_000)
        assertNotNull(group)
        group.findObjects(By.res("bubble.in")).first().click()
        assertNotNull(device.wait(Until.findObject(By.desc("Close")), 5_000))
        device.swipe(device.displayWidth * 4 / 5, device.displayHeight / 2, device.displayWidth / 5, device.displayHeight / 2, 30)
        device.waitForIdle()
        // Only the swiped-to sample photo has this reaction selected: recreation must not return to the originally opened photo.
        device.findObject(By.text("👍")).click()
        device.waitForIdle()
        assertTrue("The swiped-to sample photo must show the chosen reaction", eventually(::thumbSelected))
        device.setOrientationLeft()
        assertNotNull(device.wait(Until.findObject(By.desc("Close")), 5_000))
        scenario.recreate()
        assertNotNull("Recreation must keep the open photo", device.wait(Until.findObject(By.desc("Close")), 5_000))
        assertTrue("Recreation must keep the swiped-to photo", eventually(::thumbSelected))
        device.findObject(By.desc("Close")).click()
        assertNotNull(device.wait(Until.findObject(By.res("compose.field")), 5_000))
    }

    @Test fun reactionsSheetSurvivesActivityRecreation() = sample { scenario ->
        device.findObjects(By.res("reaction")).first().click()
        assertNotNull(device.wait(Until.findObject(By.text("Reactions")), 5_000))
        scenario.recreate()
        assertNotNull("Recreation must keep who reacted open", device.wait(Until.findObject(By.text("Reactions")), 5_000))
    }

    @Test fun photoOffersAccessibleControlsAndZoom() = sample {
        openPhoto()
        assertNotNull("The photo must be reachable without gesture input", device.wait(Until.findObject(By.desc("Photo")), 5_000))
        fun find(node: AccessibilityNodeInfo?): AccessibilityNodeInfo? {
            node ?: return null
            if (node.contentDescription?.toString() == "Photo") return node
            for (i in 0 until node.childCount) find(node.getChild(i))?.let { return it }
            return null
        }
        fun photo() = find(instrumentation.uiAutomation.rootInActiveWindow)!!
        assertTrue(photo().performAction(AccessibilityNodeInfo.ACTION_CLICK))
        assertTrue(device.wait(Until.gone(By.desc("Close")), 5_000))
        assertTrue(photo().performAction(AccessibilityNodeInfo.ACTION_CLICK))
        assertNotNull(device.wait(Until.findObject(By.desc("Close")), 5_000))
        val node = photo()
        assertTrue(node.performAction(node.actionList.first { it.label == "Zoom in" }.id))
        assertTrue(eventually { photo().stateDescription?.toString() == "Zoomed in" })
        val zoomed = photo()
        assertTrue(zoomed.performAction(zoomed.actionList.first { it.label == "Zoom out" }.id))
        assertTrue(eventually { photo().stateDescription?.toString() == "Full photo" })
    }

    @Test fun addingAnInitialReactionAgainPlaysItsBurst() {
        val reactions = mutableStateOf(listOf("👍"))
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MessagesTheme { ReactionChips("repeat", reactions.value, Modifier.semantics { testTagsAsResourceId = true }) }
            } }
            assertNotNull(device.wait(Until.findObject(By.res("reaction")), 5_000))
            instrumentation.runOnMainSync { reactions.value = emptyList() }
            assertTrue(device.wait(Until.gone(By.res("reaction")), 5_000))
            instrumentation.runOnMainSync { OwnReactions.mark("repeat", "👍"); reactions.value = listOf("👍") }
            assertNotNull(device.wait(Until.findObject(By.res("reaction")), 5_000))
            device.waitForIdle()
            assertFalse("Re-adding an original badge must consume its burst, just like a new badge", OwnReactions.take("repeat", "👍"))
        }
    }

    /** A thread waiting for its page stays empty, and shows that it is loading only once the page has taken over the Windows app's RevealLimit. */
    @Test fun aWaitingThreadShowsItIsLoadingOnlyAfterItsWait() {
        val waiting = mutableStateOf(false)
        ActivityScenario.launch(ComponentActivity::class.java).use { scenario ->
            scenario.onActivity { activity -> activity.setContent {
                MessagesTheme { androidx.compose.foundation.layout.Box(Modifier.semantics { testTagsAsResourceId = true }) { ThreadLoading("c", waiting.value, Modifier) } }
            } }
            device.waitForIdle()
            // The thread begins waiting once the screen is up, so the time counted is the wait's own.
            val began = android.os.SystemClock.uptimeMillis()
            instrumentation.runOnMainSync { waiting.value = true }
            assertFalse("not at once", device.wait(Until.hasObject(By.res(THREAD_LOADING_TAG)), LOADING_SIGN_MILLIS / 2))
            assertNotNull(device.wait(Until.findObject(By.res(THREAD_LOADING_TAG)), 5_000))
            assertTrue("not before its wait", android.os.SystemClock.uptimeMillis() - began >= LOADING_SIGN_MILLIS)
            instrumentation.runOnMainSync { waiting.value = false }
            assertTrue("gone once the page is here", device.wait(Until.gone(By.res(THREAD_LOADING_TAG)), 5_000))
        }
    }

    @Test fun pagingDoesNotReuseThePreviousPhotosActions() = sample { scenario ->
        val chat = photos("set", 2)
        val waiting = CompletableDeferred<MessageActionOptions?>()
        val shown = AtomicReference<String>()
        scenario.onActivity { activity ->
            val store = ViewModelProvider(activity)[InboxStore::class.java]
            activity.setContent {
                MessagesTheme {
                    MediaViewer(store, chat, chat.messages.first().id, onClose = {}, onShowing = { shown.set(it) }, actions = ViewerActions(
                        options = { message -> if (message.id == chat.messages.first().id) CompletableDeferred(MessageActionOptions(canDeleteForMe = true, addReactions = listOf("👍"))) else waiting },
                        react = { _, _ -> fail("A sample action must not be sent") }, delete = { _, _ -> fail("A sample action must not be sent") }, info = {},
                    ))
                }
            }
        }
        assertNotNull(device.wait(Until.findObject(By.desc("Delete")), 5_000))
        device.swipe(device.displayWidth * 4 / 5, device.displayHeight / 2, device.displayWidth / 5, device.displayHeight / 2, 30)
        device.waitForIdle()
        assertEquals(chat.messages[1].id, shown.get())
        assertTrue("Unknown actions belong to this photo, not the previous one", device.wait(Until.gone(By.desc("Delete")), 3_000))
        waiting.complete(MessageActionOptions())
    }

    @Test fun theViewerCountsItsPhotosAndPutsItsControlsAwayWhenLeftAlone() = sample { scenario ->
        val chat = photos("count", 3)
        scenario.onActivity { activity ->
            val store = ViewModelProvider(activity)[InboxStore::class.java]
            activity.setContent { MessagesTheme { MediaViewer(store, chat, chat.messages.last().id, onClose = {}) } }
        }
        assertNotNull(device.wait(Until.findObject(By.text("3 / 3")), 5_000))
        assertTrue("Left alone, the controls go", device.wait(Until.gone(By.desc("Close")), 6_000))
        device.click(device.displayWidth / 2, device.displayHeight / 2)
        assertNotNull("A tap brings them back", device.wait(Until.findObject(By.desc("Close")), 5_000))
    }

    @Test fun swipingPastTheFirstPhotoSaysWhenThereAreNoEarlierOnes() = sample { scenario ->
        val chat = photos("first", 2).copy(olderAvailable = false)
        scenario.onActivity { activity ->
            val store = ViewModelProvider(activity)[InboxStore::class.java]
            activity.setContent { MessagesTheme { MediaViewer(store, chat, chat.messages.first().id, onClose = {}) } }
        }
        assertNotNull(device.wait(Until.findObject(By.text("1 / 2")), 5_000))
        device.swipe(device.displayWidth / 5, device.displayHeight / 2, device.displayWidth * 4 / 5, device.displayHeight / 2, 30)
        assertNotNull(device.wait(Until.findObject(By.text("No earlier photos are available.")), 5_000))
        assertTrue("Still on the first photo", device.hasObject(By.text("1 / 2")))
    }

    @Test fun scrollingBackShowsTheDayAndTheWayBackToTheLatest() = sample(SampleWorld.messenger("tommy")) {
        repeat(3) { device.swipe(device.displayWidth / 2, device.displayHeight / 3, device.displayWidth / 2, device.displayHeight * 3 / 4, 20) }
        assertNotNull("Jump to latest shows", device.wait(Until.findObject(By.desc("Jump to latest message")), 5_000))
        device.swipe(device.displayWidth / 2, device.displayHeight / 3, device.displayWidth / 2, device.displayHeight * 2 / 3, 200)
        assertNotNull("The day being read shows while scrolling", device.wait(Until.findObject(By.res("thread.datePill")), 3_000))
        assertTrue("and fades once the thread is still", device.wait(Until.gone(By.res("thread.datePill")), 5_000))
    }

    @Test fun aPhotoFromDetailsOpensOverThem() = sample(SampleWorld.messenger("crew")) {
        device.wait(Until.findObject(By.res("thread.title")), 5_000)!!.click()
        // The sheet is a window of its own, whose tags are not resource ids: found by its heading, the first tile just under it.
        var heading = device.wait(Until.findObject(By.text("Photos and videos")), 5_000)
        for (step in 0 until 4) {
            if (heading != null && heading.visibleBounds.bottom < device.displayHeight * 2 / 3) break
            device.swipe(device.displayWidth / 2, device.displayHeight * 3 / 4, device.displayWidth / 2, device.displayHeight / 3, 30)
            heading = device.findObject(By.text("Photos and videos"))
        }
        assertNotNull(heading)
        // Settled first: a tap on a moving list only stops it.
        device.waitForIdle(); android.os.SystemClock.sleep(600)
        heading = device.findObject(By.text("Photos and videos"))
        device.click(heading!!.visibleBounds.left + 80, heading.visibleBounds.bottom + 120)
        assertNotNull(device.wait(Until.findObject(By.desc("Close")), 5_000))
        device.findObject(By.desc("Close")).click()
        assertTrue(device.wait(Until.gone(By.desc("Close")), 5_000))
        assertNotNull("Closing goes back to the details", device.wait(Until.findObject(By.text("Photos and videos")), 3_000))
    }

    @Test fun aReactionRefreshKeepsTheSamePhotosControlsVisible() = sample { scenario ->
        val original = photos("one", 1)
        val chat = mutableStateOf(original)
        val waiting = CompletableDeferred<MessageActionOptions?>()
        val asked = java.util.concurrent.CountDownLatch(1)
        scenario.onActivity { activity ->
            val store = ViewModelProvider(activity)[InboxStore::class.java]
            activity.setContent {
                MessagesTheme {
                    MediaViewer(store, chat.value, original.messages.first().id, onClose = {}, actions = ViewerActions(
                        options = { message ->
                            if (message.reactions.isEmpty()) CompletableDeferred(MessageActionOptions(canDeleteForMe = true, addReactions = listOf("👍")))
                            else { asked.countDown(); waiting }
                        }, react = { _, _ -> fail("No service action") }, delete = { _, _ -> fail("No service action") }, info = {},
                    ))
                }
            }
        }
        assertNotNull(device.wait(Until.findObject(By.desc("Delete")), 5_000))
        instrumentation.runOnMainSync { chat.value = original.copy(messages = original.messages.map { it.copy(reactions = listOf("👍")) }) }
        assertTrue(asked.await(5, java.util.concurrent.TimeUnit.SECONDS))
        device.waitForIdle()
        assertTrue("Same-photo updates must not blink Delete away while waiting", device.hasObject(By.desc("Delete")))
        assertTrue("Same-photo updates must not slide the reaction bar away", device.hasObject(By.text("👍")))
        waiting.complete(MessageActionOptions(canDeleteForMe = true, removeReactions = listOf("👍")))
        device.waitForIdle()
        assertTrue(eventually(::thumbSelected))
    }
}
