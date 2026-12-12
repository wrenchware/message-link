package com.natvlabs.messagelink.ui.common

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.CallKind
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.InboxView
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Status
import java.time.Duration
import java.time.LocalDate
import java.time.LocalDateTime
import androidx.compose.runtime.getValue
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle
import kotlinx.coroutines.launch

// The PC's words, kept the same on both platforms: ChatItemViewModel.RelativeTime for list times, ChatPreviewText's
// "You: ", and the status words from MessageItemViewModel.

private val monthDay = DateTimeFormatter.ofPattern("MMM d")
private val monthDayYear = DateTimeFormatter.ofPattern("MMM d, yyyy")
private val clock = DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT)
private val weekday = DateTimeFormatter.ofPattern("EEEE")

/**
 * The minute it is now, moving on each minute while the app is drawn (MinuteClock): a row that says "5 min ago" or "Today" reads it, so it changes by
 * itself. Rows that come out the same are handed back as they were (the list doesn't redraw every row), so nothing else would.
 */
val LocalMinute = androidx.compose.runtime.compositionLocalOf { LocalDateTime.now().truncatedTo(java.time.temporal.ChronoUnit.MINUTES) }

@androidx.compose.runtime.Composable
fun MinuteClock(content: @androidx.compose.runtime.Composable () -> Unit) {
    val lifecycle = androidx.lifecycle.compose.LocalLifecycleOwner.current.lifecycle
    val now by androidx.compose.runtime.produceState(LocalDateTime.now().truncatedTo(java.time.temporal.ChronoUnit.MINUTES), lifecycle) {
        // Up to the minute as the app comes back in front, before its first frame: the tick's delay sleeps with the phone, and every time on the list would show
        // the minute it went to sleep until the overdue tick ran, then all change at once.
        launch {
            lifecycle.currentStateFlow.collect { state ->
                if (state.isAtLeast(androidx.lifecycle.Lifecycle.State.STARTED)) value = LocalDateTime.now().truncatedTo(java.time.temporal.ChronoUnit.MINUTES)
            }
        }
        while (true) {
            val at = LocalDateTime.now()
            kotlinx.coroutines.delay(60_000L - (at.second * 1000L + at.nano / 1_000_000L) + 50)
            val minute = LocalDateTime.now().truncatedTo(java.time.temporal.ChronoUnit.MINUTES)
            // Only watched: the diary hears when every time on the screen jumped at once, the app having been held still. Only
            // in front: the clock ticks on behind other apps, and a push that thaws the process runs the overdue tick where no one sees it.
            clockCaughtUp(value, minute, com.natvlabs.messagelink.AppFront.inFront)?.let { line ->
                launch(kotlinx.coroutines.Dispatchers.IO) { com.natvlabs.messagelink.push.PhoneDiary.write(line) }
            }
            value = minute
        }
    }
    androidx.compose.runtime.CompositionLocalProvider(LocalMinute provides now, content = content)
}

/**
 * The diary's line when a tick moved the minute on by more than one, [shown] being the minute the screens had and [now] the new one: `clock caught up
 * behind_min=<minutes never shown>`. Null for an ordinary tick, for a clock set back, and while the app is not in front ([inFront]): the screens then
 * move on unseen, and the jump that counts is the one from there to the tick after the return.
 */
internal fun clockCaughtUp(shown: LocalDateTime, now: LocalDateTime, inFront: Boolean): String? {
    if (!inFront) return null
    val skipped = java.time.temporal.ChronoUnit.MINUTES.between(shown, now) - 1
    return if (skipped > 0) "clock caught up behind_min=$skipped" else null
}

/**
 * A list's time, as short as Google Messages words its own, so "13 min ago" doesn't cut a name short: "Now", "13 min", "5 hr", the weekday within
 * the week, then the date. The PC says "13 min ago" (ChatItemViewModel.RelativeTime); its list is wide enough for it.
 */
fun relativeTime(time: LocalDateTime, now: LocalDateTime = LocalDateTime.now()): String {
    val age = Duration.between(time, now)
    return when {
        age.toMinutes() < 1 -> "Now"
        age.toHours() < 1 -> "${age.toMinutes()} min"
        age.toHours() < 24 -> "${age.toHours()} hr"
        time.toLocalDate().isAfter(now.toLocalDate().minusDays(7)) -> time.format(shortWeekday)
        time.year == now.year -> time.format(monthDay)
        else -> time.format(monthDayYear)
    }
}

private val shortWeekday = DateTimeFormatter.ofPattern("EEE")

fun clockTime(time: LocalDateTime): String = time.format(clock)

/**
 * The menu's Unmute, saying when a timed mute ([until]) ends by itself as the PC's ConversationPreferences.Offers does: "Unmute (muted until 3:00 PM)",
 * with the weekday first when it ends on another day, and "Unmute" for a mute until turned off. Held to the unmute cases of
 * conversation-preferences-cases.json, which the PC's words are held to too.
 */
fun unmuteWords(until: java.time.Instant?, now: LocalDateTime = LocalDateTime.now()): String {
    val end = until?.let { LocalDateTime.ofInstant(it, java.time.ZoneId.systemDefault()) } ?: return "Unmute"
    return "Unmute (muted until " + (if (end.toLocalDate() == now.toLocalDate()) "" else end.format(shortWeekday) + " ") + clockTime(end) + ")"
}

/**
 * The banner over the message box for the server's records of sends made elsewhere (the PC's ComposerViewModel.InterruptedSendTitleOf and TextOf, its
 * server cases): a refusal went nowhere, so it never reads as a doubt; one the server fired from Send later says "scheduled".
 */
object SendNoteWords {
    fun title(notes: List<com.natvlabs.messagelink.model.SendNote>): String =
        if (notes.isNotEmpty() && notes.all { it.refused }) (if (notes.size == 1) "Message not sent" else "Messages not sent") else "Message may not have sent"

    fun text(notes: List<com.natvlabs.messagelink.model.SendNote>, now: LocalDateTime = LocalDateTime.now()): String {
        if (notes.isEmpty()) return ""
        val kind = if (notes.all { it.scheduled }) "scheduled message" else "message"
        val sent = { sentWhen(LocalDateTime.ofInstant(notes[0].at, java.time.ZoneId.systemDefault()), now) }
        return if (notes.all { it.refused }) {
            if (notes.size == 1) "A $kind sent ${sent()} was turned down by its service, so nothing was sent. You can send it again."
            else "${notes.size} ${kind}s were turned down by their service, so nothing was sent. You can send them again."
        } else {
            if (notes.size == 1) "A $kind sent ${sent()} may not have gone through. Check the conversation before sending it again."
            else "${notes.size} ${kind}s may not have gone through. Check the conversation before sending them again."
        }
    }

    // A record is kept until dismissed, so a bare time can point at the wrong day (the PC's SentWhen).
    fun sentWhen(at: LocalDateTime, now: LocalDateTime = LocalDateTime.now()): String = when (at.toLocalDate()) {
        now.toLocalDate() -> "at " + clockTime(at)
        now.toLocalDate().minusDays(1) -> "yesterday at " + clockTime(at)
        else -> "on " + at.format(DateTimeFormatter.ofPattern("EEE, MMM d")) + " at " + clockTime(at)
    }
}

/** When a message kept for later goes, as the PC says it: "8:00 PM" today, "tomorrow 8:00 AM", otherwise its day ("Tue 29 Sep 8:00 AM"). */
fun whenWords(at: LocalDateTime, now: LocalDateTime = LocalDateTime.now()): String {
    val days = java.time.temporal.ChronoUnit.DAYS.between(now.toLocalDate(), at.toLocalDate())
    return when (days) {
        0L -> clockTime(at)
        1L -> "tomorrow " + clockTime(at)
        -1L -> "yesterday " + clockTime(at)
        else -> at.format(DateTimeFormatter.ofPattern("EEE d MMM")) + " " + clockTime(at)
    }
}

/** The words beside a kept message's clock (ScheduledSendRows.Describe). */
fun scheduledWords(message: Message): String = scheduledWords(message.scheduled, whenWords(message.scheduledFor ?: return ""))

/** As the PC words each status, [at] its time already worded; AndroidSharedRowsChecks holds the two to the same words. */
fun scheduledWords(status: com.natvlabs.messagelink.model.Scheduled, at: String): String = when (status) {
    com.natvlabs.messagelink.model.Scheduled.Waiting -> "Scheduled for $at"
    com.natvlabs.messagelink.model.Scheduled.Scheduling -> "Scheduling…"
    com.natvlabs.messagelink.model.Scheduled.Sending -> "Sending…"
    com.natvlabs.messagelink.model.Scheduled.Unconfirmed -> "Not sent. The server never confirmed it was scheduled for $at"
    com.natvlabs.messagelink.model.Scheduled.NotSentClosed -> "Not sent. Your Message Link Server wasn't running at $at"
    com.natvlabs.messagelink.model.Scheduled.NotSentOffline -> "Not sent. The service wasn't connected at $at"
    com.natvlabs.messagelink.model.Scheduled.NotSentRefused -> "Not sent. The service couldn't take it at $at"
    com.natvlabs.messagelink.model.Scheduled.NotSentLate -> "Not sent. Message Link Server couldn't send it at $at"
    com.natvlabs.messagelink.model.Scheduled.NotSentAccount -> "Not sent. A different account is signed in now"
    com.natvlabs.messagelink.model.Scheduled.NotSentRestored -> "Not sent. Held after a restore. It was scheduled for $at"
    com.natvlabs.messagelink.model.Scheduled.NotSent -> "Not sent"
}

/** The day a run of messages starts on, for the divider between days. */
fun dayName(day: LocalDate, today: LocalDate = LocalDate.now()): String = when {
    day == today -> "Today"
    day == today.minusDays(1) -> "Yesterday"
    day.isAfter(today.minusDays(7)) -> day.format(weekday)
    day.year == today.year -> day.format(monthDay)
    else -> day.format(monthDayYear)
}

/** A message's own words, on one line where it is read at a glance: a row (RowSummary adds who wrote it), a quote, a car's screen. */
fun messageWords(message: Message): String = when (val body = message.body) {
        // A reply Hermes wrote is Markdown: read without its marks, as the PC's list reads it (MessageText.Readable).
        is Body.Text -> if (message.service == Service.Hermes && !message.outgoing && !message.line && !message.deleted)
            com.natvlabs.messagelink.ui.conversation.HermesMarkdown.plainText(body.text).replace('\n', ' ').ifBlank { body.text } else body.text
        is Body.Photo -> body.caption?.let { "Photo: $it" } ?: "Photo"
        is Body.Link -> body.text
        is Body.Call -> when (body.kind) {
            CallKind.Missed -> "Missed call"
            CallKind.Voicemail -> "Voicemail: ${body.transcript ?: body.detail}"
            CallKind.Answered -> "Call · ${body.detail}"
        }
        is Body.VoiceNote -> body.label
        is Body.Code -> body.text
        is Body.File -> body.text ?: if (body.deleted) FILE_DELETED else "File: ${body.name}"
    }

/**
 * What a row's message line says in the Voicemail and Scheduled views: the latest voicemail, or what is waiting to go and when. Null in any other view,
 * or with nothing of the kind, where the row says its newest message (RowSummary).
 */
fun Chat.viewWords(view: InboxView): String? = when (view) {
    InboxView.Voicemail -> messages.lastOrNull { (it.body as? Body.Call)?.kind == CallKind.Voicemail }
        ?.let { com.natvlabs.messagelink.live.RowSummary.words(it, group, memberNames) }
    InboxView.Scheduled -> messages.firstOrNull { it.scheduledFor != null }?.let { kept ->
        // One with no words says its first file ("Photo", "File: notes.txt").
        val shown = kept.scheduledFiles.firstOrNull()?.takeIf { (kept.body as? Body.Text)?.text.isNullOrBlank() } ?: kept
        // Read as a reply would be, so a Hermes prompt kept for later shows without its Markdown.
        "${scheduledWords(kept)}: ${messageWords(shown.copy(outgoing = false))}"
    }
    else -> null
}

fun statusWord(status: Status): String = when (status) {
    Status.Sending -> "Sending…"
    Status.Sent -> "Sent"
    Status.Delivered -> "Delivered"
    Status.Read -> "Read"
    Status.Failed -> "Not sent"
    Status.Unknown -> "May not have sent"
    Status.Unconfirmed -> "Not confirmed yet"
}

/**
 * The letter an avatar without a photo shows: the name's first letter, as the PC's AvatarText.Initials takes it. Empty for a name with none (a phone
 * number, someone not in the contacts), which shows the person glyph instead, as the PC's PersonPicture does.
 */
fun initialOf(name: String): String = name.trim().firstOrNull { it.isLetter() }?.uppercase() ?: ""

/** What a file deleted from the server's file store is called: the line under its name on its card, and a preview of its message (the PC's words). */
const val FILE_DELETED = "File deleted"

/** A file's size as a person reads it: "820 bytes", "14 KB", "2.3 MB". */
fun sizeWords(bytes: Long): String = when {
    bytes >= 1024 * 1024 -> "%.1f MB".format(bytes / (1024.0 * 1024.0))
    bytes >= 1024 -> "${bytes / 1024} KB"
    else -> "$bytes bytes"
}
