package com.wrenchware.messages.baselineprofile

import android.graphics.Rect
import androidx.benchmark.macro.MacrobenchmarkScope
import androidx.test.uiautomator.By
import androidx.test.uiautomator.BySelector
import androidx.test.uiautomator.Direction
import androidx.test.uiautomator.UiObject2
import androidx.test.uiautomator.Until
import java.util.regex.Pattern

// What a person does in Message Link for Android, as UI Automator does it, for the profiles and the benchmarks alike. They run against the sample server's
// made-up people (Profiles.ps1 starts it with --scale and --history, and joins the emulator to it first): nothing here sends, and the only things written
// to the server are what opening and reading do (a conversation marked read, the composer's typing).

/** The phone build's package: phone, nonMinifiedPhone and benchmarkPhone keep the debug build's ".dev" (app/build.gradle.kts). */
const val PACKAGE = "com.wrenchware.messages.dev"

/** The conversation the sample server grows to --history messages. */
const val LONG_THREAD = "Long thread"

/** A sample conversation with a photo near its newest messages (tools/MessageLink.SampleServer/SampleWorld.cs). */
const val PHOTO_THREAD = "Maya Chen"

private const val WAIT = 15_000L
// UI Automator's waitForIdle waits out its whole 10 s after most steps here (the screens' accessibility events never fall
// quiet for long), so the journeys pause for fixed times instead: between flings, for a fling to come to rest, and for something opened to draw.
private const val FLING_MS = 700L
private const val SETTLE_MS = 1_500L
private const val SHOWN_MS = 500L
private val BUBBLE: Pattern = Pattern.compile("bubble\\.(in|out)")

/** From nothing running to the inbox drawn with its conversations, as a tap on the launcher icon. */
fun MacrobenchmarkScope.startToInbox() {
    killProcess()
    pressHome()
    startActivityAndWait()
    awaitInbox()
}

/** Waits for the list's rows; a phone not joined to the sample server says so rather than timing out on the join screen. */
fun MacrobenchmarkScope.awaitInbox() {
    if (!device.wait(Until.hasObject(By.res("row.name")), WAIT)) {
        check(!device.hasObject(By.textContains("Connect to your Message Link Server"))) {
            "$PACKAGE is not joined to a server: run baselineprofile\\Profiles.ps1, which joins the emulator to the sample server first."
        }
        error("The inbox showed no conversations within ${WAIT / 1000} s.")
    }
}

/** Flings down the conversation list and back up, as a person looking for an older conversation. */
fun MacrobenchmarkScope.scrollInbox(flings: Int = 4) {
    val list = find(By.res("list.container")).visibleBounds
    // Down the middle, clear of the new-conversation button at the bottom and of the system's gesture areas.
    val x = device.displayWidth / 3
    val top = list.top + list.height() / 8
    val bottom = list.bottom - list.height() / 4
    repeat(flings) { device.swipe(x, bottom, x, top, 6); Thread.sleep(FLING_MS) }
    repeat(flings) { device.swipe(x, top, x, bottom, 6); Thread.sleep(FLING_MS) }
    Thread.sleep(SETTLE_MS)
}

/** Opens the conversation called [title] from the inbox, scrolling down to it when it is further on. */
fun MacrobenchmarkScope.openConversation(title: String) {
    val selector = By.res("row.name").text(title)
    var row = device.findObject(selector)
    var tries = 0
    while (row == null && tries++ < 12) {
        find(By.res("list.container")).scroll(Direction.DOWN, 0.6f)
        row = device.findObject(selector)
    }
    checkNotNull(row) { "No conversation called \"$title\" in the inbox." }.click()
    check(device.wait(Until.hasObject(By.res("compose.field")), WAIT)) { "\"$title\" did not open." }
    check(device.wait(Until.hasObject(By.res(BUBBLE)), WAIT)) { "\"$title\" showed no messages." }
}

/** Back from a conversation to the inbox. */
fun MacrobenchmarkScope.backToInbox() {
    find(By.res("bar.back")).click()
    check(device.wait(Until.hasObject(By.res("list.container")), WAIT)) { "Back did not return to the inbox." }
}

/** Flings up through the open conversation's history (older messages load as it goes) and back down to the newest. */
fun MacrobenchmarkScope.scrollConversation(flings: Int = 4) {
    val (top, bottom) = threadSpan()
    val x = device.displayWidth / 2
    // The thread is laid out newest at the bottom, so a finger moving down reveals older messages. Quick swipes, each a fling.
    repeat(flings) { device.swipe(x, top, x, bottom, 6); Thread.sleep(FLING_MS) }
    repeat(flings) { device.swipe(x, bottom, x, top, 6); Thread.sleep(FLING_MS) }
    // Let the last fling come to rest before anything is pressed.
    Thread.sleep(SETTLE_MS)
}

/** Long-presses a message in the middle of the thread for its menu (reactions and actions), then closes it with back. */
fun MacrobenchmarkScope.openMessageMenu() {
    val (top, bottom) = threadSpan()
    val bubble = device.findObjects(By.res(BUBBLE)).firstOrNull { it.visibleCenter.y in top..bottom }
    val at = checkNotNull(bubble) { "No message in view to long-press." }.visibleCenter
    // A held finger, a second long (UiObject2.longClick's shorter press does not always open it).
    device.swipe(at.x, at.y, at.x, at.y, 200)
    check(device.wait(Until.hasObject(By.res("message.menu")), WAIT)) { "The message menu did not open." }
    Thread.sleep(SHOWN_MS)
    device.pressBack()
    check(device.wait(Until.gone(By.res("message.menu")), WAIT)) { "The message menu did not close." }
}

/** Opens the composer's camera and photos screen (the camera and the embedded photo picker) and closes it with back. */
fun MacrobenchmarkScope.openGallery() {
    find(By.res("compose.gallery")).click()
    check(device.wait(Until.hasObject(By.res("gallery.sheet")), WAIT)) { "The camera and photos screen did not open." }
    Thread.sleep(SHOWN_MS)
    device.pressBack()
    check(device.wait(Until.gone(By.res("gallery.sheet")), WAIT)) { "The camera and photos screen did not close." }
}

/** Types a few words into the composer key by key, then empties it again. Never sends: nothing here touches Send. */
fun MacrobenchmarkScope.typeInComposer() {
    find(By.res("compose.field")).click()
    Thread.sleep(SHOWN_MS)
    // One key event per character, as a hardware keyboard types; %s is input's space.
    device.executeShellCommand("input text Running%slate,%sbe%sthere%sin%sten")
    // The tag is on the composer's frame; the words are in the EditText inside it.
    val typed = By.res("compose.field").hasDescendant(By.clazz("android.widget.EditText").textContains("Running"))
    check(device.wait(Until.hasObject(typed), WAIT)) { "The composer did not take the typed words." }
    // Emptied as a person would, select all and delete, so no draft is left behind (UiObject2.clear on the frame leaves them).
    device.executeShellCommand("input keycombination KEYCODE_CTRL_LEFT KEYCODE_A")
    device.executeShellCommand("input keyevent KEYCODE_DEL")
    check(device.wait(Until.gone(typed), WAIT)) { "The composer kept the typed words." }
}

/** Opens a photo of the open conversation in the viewer, then closes it with back. */
fun MacrobenchmarkScope.openPhotoViewer() {
    // A message with no words in it, and photo-sized: Maya Chen's garden photo (its caption is a message of its own). The viewer is a dialog, a window
    // of its own whose test tags are not resource ids, so it is known by its toolbar's Save.
    fun photo() = device.findObjects(By.res(BUBBLE)).firstOrNull {
        it.visibleBounds.height() > device.displayHeight / 10 && it.findObject(By.clazz("android.widget.TextView")) == null
    }
    var found = photo()
    var tries = 0
    while (found == null && tries++ < 3) {
        val (top, bottom) = threadSpan()
        device.swipe(device.displayWidth / 2, top, device.displayWidth / 2, bottom, 40)
        Thread.sleep(SETTLE_MS)
        found = photo()
    }
    checkNotNull(found) { "No photo in view to open." }.click()
    check(device.wait(Until.hasObject(By.desc("Save")), WAIT)) { "The photo viewer did not open." }
    Thread.sleep(SHOWN_MS)
    device.pressBack()
    check(device.wait(Until.gone(By.desc("Save")), WAIT)) { "The photo viewer did not close." }
}

/** The part of the screen the thread shows: below the title bar, above the composer, a fifth in from each so a swipe starts on the thread. */
private fun MacrobenchmarkScope.threadSpan(): Pair<Int, Int> {
    val bar: Rect = find(By.res("bar.title")).visibleBounds
    val field: Rect = find(By.res("compose.field")).visibleBounds
    val height = field.top - bar.bottom
    return (bar.bottom + height / 5) to (field.top - height / 5)
}

private fun MacrobenchmarkScope.find(selector: BySelector): UiObject2 =
    checkNotNull(device.wait(Until.findObject(selector), WAIT)) { "Nothing on screen matched $selector." }
