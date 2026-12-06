package com.wrenchware.messages.ui.inbox

import com.wrenchware.messages.ui.theme.Symbols
import androidx.compose.animation.AnimatedContent
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.togetherWith
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SwipeToDismissBox
import androidx.compose.material3.SwipeToDismissBoxValue
import androidx.compose.material3.Text
import androidx.compose.material3.rememberSwipeToDismissBoxState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.CustomAccessibilityAction
import androidx.compose.ui.semantics.customActions
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import kotlinx.coroutines.launch
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.wrenchware.messages.model.Chat
import com.wrenchware.messages.model.Label
import com.wrenchware.messages.ui.common.ChatAvatar
import com.wrenchware.messages.model.InboxView
import com.wrenchware.messages.live.RowSummary
import com.wrenchware.messages.ui.common.relativeTime
import com.wrenchware.messages.ui.theme.Grid
import com.wrenchware.messages.ui.theme.LabelColours
import com.wrenchware.messages.ui.theme.LocalDark

/**
 * A conversation row as Google Messages draws its home list: two lines beside a 52 dp photo at the margin, 80 dp tall, text at 84 dp. The
 * first line carries the PC's name, state icons, labels and time; the second the preview, "Draft: …" or "typing…" and, while unread, a
 * count. The time and the count both end on the right margin. Bold while unread, as on the PC.
 */
@Composable
fun ChatRow(
    chat: Chat, view: InboxView, selected: Boolean, onOpen: () -> Unit,
    /** Archives or brings the conversation back; false when its service did not take it, and the row comes back. */
    onArchive: suspend () -> Boolean,
    modifier: Modifier = Modifier, onActions: () -> Unit = {},
    /** How wide the time is at most ([timeSlot]), worked out once by the list. */
    timeSlot: androidx.compose.ui.unit.Dp,
) {
    val swipe = rememberSwipeToDismissBoxState()
    val scope = rememberCoroutineScope()
    // The swipe's place is kept with the list's saved state for the row, so a row archived and brought back (Undo, a new
    // message) would return still swiped away and archive itself again at once, and Undo would never hold. Only a swipe
    // made on this row while it is here archives; a row that comes back swiped is put back in place.
    val settledHere = remember { BooleanArray(1) }
    if (swipe.currentValue == SwipeToDismissBoxValue.Settled) settledHere[0] = true
    LaunchedEffect(Unit) { if (!settledHere[0]) swipe.snapTo(SwipeToDismissBoxValue.Settled) }
    // Archived or moved back by its swipe, a row the view still shows (Archived, search) comes back into place rather than staying swiped away; one the
    // view drops goes in the same frame. Keyed on the state the list shows, so a swipe still being answered does not snap back early.
    LaunchedEffect(chat.archived) { if (swipe.currentValue != SwipeToDismissBoxValue.Settled) swipe.snapTo(SwipeToDismissBoxValue.Settled) }
    val haptics = LocalHapticFeedback.current
    // A light tap as the swipe passes the point where letting go archives, as Google's own lists give.
    LaunchedEffect(swipe.targetValue) {
        if (swipe.targetValue != SwipeToDismissBoxValue.Settled) haptics.performHapticFeedback(HapticFeedbackType.GestureThresholdActivate)
    }
    SwipeToDismissBox(
        state = swipe,
        modifier = modifier,
        enableDismissFromStartToEnd = chat.canArchive,
        enableDismissFromEndToStart = chat.canArchive,
        backgroundContent = {
            // The archive mark sits where the avatar was, on whichever side the row leaves from.
            val fromStart = swipe.dismissDirection == SwipeToDismissBoxValue.StartToEnd
            Box(
                Modifier.fillMaxSize().background(MaterialTheme.colorScheme.secondaryContainer).padding(horizontal = Grid.margin + 8.dp),
                contentAlignment = if (fromStart) Alignment.CenterStart else Alignment.CenterEnd,
            ) {
                Icon(
                    if (chat.archived) Symbols.Unarchive else Symbols.Archive,
                    if (chat.archived) "Move back" else "Archive",
                    tint = MaterialTheme.colorScheme.onSecondaryContainer,
                )
            }
        },
        onDismiss = {
            scope.launch {
                if (!settledHere[0]) swipe.snapTo(SwipeToDismissBoxValue.Settled)
                else if (!onArchive()) swipe.reset()
            }
        },
    ) {
        val surface = MaterialTheme.colorScheme.surface
        val fill by animateColorAsState(if (selected) MaterialTheme.colorScheme.secondaryContainer else surface, label = "row")
        // A long press offers the conversation's own settings (ChatActionsSheet), as a right click does on the PC.
        // TalkBack reaches what a swipe and a long press do: archiving as an action, the long press by its name, and which row is open.
        val isSelected = selected
        val archiveWords = if (chat.archived) "Move back to Messages" else "Archive"
        Box(
            Modifier.background(surface)
                .semantics {
                    this.selected = isSelected
                    if (chat.canArchive) customActions = listOf(CustomAccessibilityAction(archiveWords) { scope.launch { onArchive() }; true })
                }
                .combinedClickable(onClick = onOpen, onLongClick = onActions, onLongClickLabel = "Conversation options"),
        ) {
            // Beside an open conversation the row is marked with a pill, inset half the margin.
            if (selected) Box(
                Modifier.matchParentSize().padding(horizontal = Grid.margin / 2).clip(CircleShape).background(fill),
            )
            RowContent(chat, view, ring = if (selected) fill else surface, timeSlot)
        }
    }
}

/** How wide the row's time is at most, short of a year-old date: the usual times measured in the bold an unread row gives them. */
@Composable
internal fun timeSlot(): androidx.compose.ui.unit.Dp {
    val measurer = androidx.compose.ui.text.rememberTextMeasurer()
    val style = MaterialTheme.typography.labelMedium.copy(fontWeight = FontWeight.Bold)
    val density = androidx.compose.ui.platform.LocalDensity.current
    return remember(style, density) {
        val widest = listOf("59 min", "23 hr", "Wed", "Now", "Sep 30").maxOf { measurer.measure(it, style).size.width }
        with(density) { widest.toDp() }
    }
}

@Composable
private fun RowContent(chat: Chat, view: InboxView, ring: androidx.compose.ui.graphics.Color, slot: androidx.compose.ui.unit.Dp) {
    val unread = chat.unread > 0
    // What the second line says and the time beside it.
    val line = remember(chat, view) { RowSummary.of(chat, view) }
    val type = MaterialTheme.typography
    val colours = MaterialTheme.colorScheme
    val motion = MaterialTheme.motionScheme
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().height(Grid.listRow).padding(horizontal = Grid.margin),
    ) {
        ChatAvatar(chat, Grid.listAvatar, ring, Modifier.testTag("row.avatar"))
        Spacer(Modifier.width(Grid.listTextStart - Grid.margin - Grid.listAvatar))
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.Center) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                Text(
                    chat.title,
                    style = type.titleMedium,
                    fontWeight = if (unread) FontWeight.Bold else FontWeight.Medium,
                    color = colours.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f).testTag("row.name"),
                )
                val tint = colours.onSurfaceVariant
                if (chat.pinned) Icon(Symbols.PushPin, "Pinned", Modifier.size(16.dp), tint)
                if (chat.muted) Icon(Symbols.NotificationsOff, "Muted", Modifier.size(16.dp), tint)
                if (chat.snoozed) Icon(Symbols.Snooze, "Remind me later", Modifier.size(16.dp), tint)
                // A second label is counted inside the first's pill, so it stays one piece and the pills line up.
                chat.labels.firstOrNull()?.let { LabelPill(it, more = chat.labels.size - 1) }
                val stamp by animateColorAsState(if (unread) colours.primary else colours.onSurfaceVariant, motion.defaultEffectsSpec(), label = "time ink")
                // A new time ("2 hr" to "Now") crossfades with the preview below it. It sits at the end of a place as wide as the widest of
                // the usual times, so the labels and marks before it line up down the list; only a year-old date is wider.
                AnimatedContent(
                    // A conversation with nothing in it yet (New chat's) says Now.
                    targetState = relativeTime(line.time ?: java.time.LocalDateTime.now(), com.wrenchware.messages.ui.common.LocalMinute.current),
                    transitionSpec = { fadeIn(motion.defaultEffectsSpec()) togetherWith fadeOut(motion.fastEffectsSpec()) },
                    contentAlignment = Alignment.CenterEnd,
                    label = "time",
                ) { time ->
                    Text(
                        time,
                        style = type.labelMedium,
                        color = stamp,
                        fontWeight = if (unread) FontWeight.Bold else FontWeight.Normal,
                        maxLines = 1,
                        textAlign = TextAlign.End,
                        modifier = Modifier.widthIn(min = slot).testTag("row.time"),
                    )
                }
            }
            Spacer(Modifier.height(2.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                val accent = colours.primary
                val preview = when (line.kind) {
                    RowSummary.Kind.Typing -> PreviewLine("typing", buildAnnotatedString { withStyle(SpanStyle(color = accent)) { append(line.words) } })
                    RowSummary.Kind.Draft -> PreviewLine("draft", buildAnnotatedString {
                        withStyle(SpanStyle(color = accent, fontWeight = FontWeight.Medium)) { append("Draft: ") }
                        append(line.words)
                    })
                    // Keyed by its words, not the message's id: a row not opened shows the service's snippet under an id
                    // of its own, and opening the conversation, or the phone letting it go again, swaps in the same words
                    // under another id, which would rise in afresh each time. Not by the view either: a row that stays
                    // through a change of view would rise in afresh with the words it already shows; a view that words it
                    // otherwise (Scheduled) changes the words anyway.
                    RowSummary.Kind.Message -> PreviewLine("message ${line.words}", buildAnnotatedString { append(line.words) })
                }
                // Each change of what the line says, or of its newest message or time, goes in the phone's diary as kinds
                // and lengths only, never the words. The message the line's time comes from, by its id and its own time:
                // the row says "Now" for a conversation with none (New chat's, or one holding only messages kept for later),
                // so each minute's redraw would write a line saying it had moved a minute and reset since_ms. The view is
                // held beside the words (Shown), though a change of it alone writes nothing.
                val newest = line.newest
                val shown = when (line.kind) {
                    RowSummary.Kind.Typing -> RowLines.Shown("typing", null, "", newest?.id, newest?.time)
                    RowSummary.Kind.Draft -> RowLines.Shown("draft", null, "", newest?.id, newest?.time)
                    RowSummary.Kind.Message -> RowLines.Shown("message", view, line.words, newest?.id, newest?.time)
                }
                val shownBefore = remember { arrayOfNulls<RowLines.Shown>(1) }
                val composedAt = remember { android.os.SystemClock.uptimeMillis() }
                // When the line last changed (when the row was drawn, before any), so "typing…", a stand-in and the message giving way to one another
                // within a moment stand out as a pair.
                val changedAt = remember { longArrayOf(composedAt) }
                LaunchedEffect(shown) {
                    val before = shownBefore[0]
                    shownBefore[0] = shown
                    if (before == null) return@LaunchedEffect
                    val now = android.os.SystemClock.uptimeMillis()
                    val line = RowLines.describe(before, shown, RowLines.service(chat), now - composedAt, now - changedAt[0]) ?: return@LaunchedEffect
                    changedAt[0] = now
                    kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { com.wrenchware.messages.push.PhoneDiary.write(line) }
                }
                // Likewise the unread count, and the bold it gives, changing after the row was drawn: a count or bold that comes and goes as the list
                // catches up shows as two lines. The first draw says nothing.
                val unreadBefore = remember { arrayOfNulls<Int>(1) }
                LaunchedEffect(chat.unread) {
                    val before = unreadBefore[0]
                    unreadBefore[0] = chat.unread
                    if (before != null) RowLines.describeUnread(before, chat.unread, RowLines.service(chat), android.os.SystemClock.uptimeMillis() - composedAt)
                        ?.let { line -> kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) { com.wrenchware.messages.push.PhoneDiary.write(line) } }
                }
                val ink by animateColorAsState(if (unread) colours.onSurface else colours.onSurfaceVariant, motion.defaultEffectsSpec(), label = "preview ink")
                // What the line says comes up into it as the old words fade, rather than swapping in one frame as the list
                // catches up: a new message, "typing…", a draft. Keyed by what it is, so a draft's keystrokes only change the
                // words.
                AnimatedContent(
                    targetState = preview,
                    contentKey = { it.key },
                    // No size animation: the line always fills what the badge leaves it, and one grown from the old width
                    // while a badge comes in would be wider than its place and stand off to the left. Clipped instead, so the
                    // words rise from inside the line.
                    transitionSpec = {
                        (fadeIn(motion.defaultEffectsSpec()) + slideInVertically(motion.defaultSpatialSpec()) { it / 2 }) togetherWith
                            fadeOut(motion.fastEffectsSpec()) using null
                    },
                    contentAlignment = Alignment.CenterStart,
                    label = "preview",
                    modifier = Modifier.weight(1f).clipToBounds(),
                ) { line ->
                    Text(
                        line.words,
                        style = type.bodyMedium,
                        color = ink,
                        fontWeight = if (unread) FontWeight.Medium else FontWeight.Normal,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.fillMaxWidth().testTag("row.preview"),
                    )
                }
                // The count scales in and out, as Material's badges do; the last count stays while it leaves.
                val count = remember { intArrayOf(chat.unread) }
                if (unread) count[0] = chat.unread
                AnimatedVisibility(
                    visible = unread,
                    enter = fadeIn(motion.defaultEffectsSpec()) + scaleIn(motion.defaultSpatialSpec()),
                    exit = fadeOut(motion.fastEffectsSpec()) + scaleOut(motion.fastSpatialSpec()),
                ) {
                    Text(
                        count[0].toString(),
                        style = type.labelSmall,
                        fontWeight = FontWeight.Bold,
                        color = colours.onPrimary,
                        textAlign = TextAlign.Center,
                        modifier = Modifier
                            .padding(start = 8.dp)
                            .heightIn(min = 18.dp)
                            .widthIn(min = 18.dp)
                            .clip(CircleShape)
                            .background(colours.primary)
                            .padding(horizontal = 5.dp, vertical = 1.dp)
                            .testTag("row.badge"),
                    )
                }
            }
        }
    }
}

/** What a row's second line says, and what it is about ([key]): a change of [key] is a new line, one of [words] alone the same line changing. */
private data class PreviewLine(val key: String, val words: androidx.compose.ui.text.AnnotatedString)

/** How a row's line changed, for the diary: kinds and lengths, never the words, names or ids. */
internal object RowLines {
    /**
     * What a row shows: what its line is ([line]: "typing", "draft" or "message"), the view a message's line is drawn for and its [words] (null and
     * empty for typing and a draft, whose key holds neither, so a draft's keystrokes say nothing), its newest sent or received message and that
     * message's own time, null when it has none. The first three are equal exactly when the line's animation key ("typing", "draft" or "$view $words")
     * is.
     *
     * The view and the words are held apart because a label's view reads "OfLabel(label=Label(name=…, colour=…))": the
     * key cut at its first space would measure the rest of the label's name and its colour as the line's words. Neither the
     * view nor the words is ever written: the line says only whether the view changed and how long the words are, so no
     * label's name reaches the diary.
     */
    data class Shown(val line: String, val view: InboxView?, val words: String, val messageId: String?, val time: java.time.LocalDateTime?)

    /**
     * One fixed-format line, or null when nothing changed; [onScreenMs] is how long the row had been drawn (it is drawn anew on coming back to the list),
     * [sinceMs] how long since its line last changed, or since it was drawn when it had not. Lengths and the shared start are of the words alone.
     */
    fun describe(before: Shown, after: Shown, service: String, onScreenMs: Long, sinceMs: Long): String? {
        // The view alone changes nothing on the line, which is keyed by its words: it is compared for the words it gives.
        if (before == after.copy(view = before.view)) return null
        val a = before.words
        val b = after.words
        val words = when {
            before.line == after.line && a == b -> "same"
            before.line == "typing" || after.line == "typing" -> "typing"
            before.line == "draft" || after.line == "draft" -> "draft"
            else -> relation(a, b)
        }
        val shared = a.commonPrefixWith(b).length
        // A row with no sent or received message has no time of its own: "none" when one side has none, as on gaining its first.
        val from = before.time
        val to = after.time
        val time = when {
            from == to -> "same"
            from == null || to == null -> "none"
            else -> "moved_s=${java.time.Duration.between(from, to).seconds}"
        }
        return "row line changed service=$service words=$words len=${a.length}>${b.length} shared=$shared " +
            "stand_in=${standIn(before.messageId)}>${standIn(after.messageId)} message=${if (before.messageId == after.messageId) "same" else "other"} " +
            "time=$time on_screen_ms=$onScreenMs since_ms=$sinceMs"
    }

    /** The row's unread count changing after it was drawn, and the bold a count above nought gives it, or null when it did not change. */
    fun describeUnread(before: Int, after: Int, service: String, onScreenMs: Long): String? =
        if (before == after) null
        else "row unread changed service=$service unread=$before>$after bold=${yesNo(before > 0)}>${yesNo(after > 0)} on_screen_ms=$onScreenMs"

    /** Which service a row's lines name: "merged" for a merged conversation, else its first service. */
    fun service(chat: Chat) = if (chat.merged) "merged" else chat.services.firstOrNull()?.name ?: "none"

    private fun yesNo(value: Boolean) = if (value) "yes" else "no"

    // How two lines of words differ: one cut short of the other, a "Name: " put before the same words, only spacing, or other words.
    fun relation(a: String, b: String): String {
        fun spaced(s: String) = s.replace(Regex("\\s+"), " ").trim()
        fun unnamed(s: String) = s.replace(Regex("^[^:\\s]{1,40}: "), "")
        return when {
            a.isEmpty() || b.isEmpty() -> "empty"
            spaced(a) == spaced(b) -> "spacing"
            unnamed(a) == unnamed(b) -> "name"
            spaced(unnamed(a)) == spaced(unnamed(b)) -> "name_spacing"
            a.startsWith(b.trimEnd('…', '.', ' ')) || b.startsWith(a.trimEnd('…', '.', ' ')) -> "cut"
            else -> "other"
        }
    }

    // The service's own summary line stands in under an id of its own until the conversation's messages are held
    // (StandIns), Instagram's included.
    private fun standIn(id: String?) = when {
        id == null -> "none"
        com.wrenchware.messages.live.StandIns.isStandIn(id) -> "yes"
        else -> "no"
    }
}

/** A label as a small pill in the PC's label colours, counting any [more] the conversation has ("Family +1"). */
@Composable
fun LabelPill(label: Label, more: Int = 0) {
    val (fill, ink) = LabelColours.of(label.colour, LocalDark.current)
    Text(
        if (more > 0) "${label.name} +$more" else label.name,
        color = ink,
        style = MaterialTheme.typography.labelSmall,
        fontWeight = FontWeight.Medium,
        maxLines = 1,
        // A step under the name's size: the name keeps the line's room.
        fontSize = 10.sp,
        modifier = Modifier.clip(CircleShape).background(fill).padding(horizontal = 6.dp, vertical = 1.dp),
    )
}
