package com.natvlabs.messagelink.ui.conversation

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.interaction.DragInteraction
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.ui.common.LocalMinute
import com.natvlabs.messagelink.ui.common.dayName
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import java.time.LocalDate

/**
 * The day being read, in a pill over the top of the thread while the person scrolls back through it, as the PC's DatePill: an overlay that moves no row.
 * Only for the person's own scrolling (a drag, and the fling after it): opening, jumping to the latest or to a quote never show it. It fades
 * [IdleMs] after the thread stops, and keeps out of the way of a day's own line at the top, which it would cover. The thread runs bottom up ([state]'s
 * reverse layout), so the row at the top is the last one shown.
 */
@Composable
internal fun DatePill(state: LazyListState, rows: List<ThreadRow>, modifier: Modifier = Modifier) {
    val latest by rememberUpdatedState(rows)
    var reading by remember(state) { mutableStateOf(false) }
    LaunchedEffect(state) {
        // A drag starts it; the fling after keeps it while the thread moves, and it goes a while after the thread is still with no finger on it.
        var finger = false
        launch {
            state.interactionSource.interactions.collect { interaction ->
                when (interaction) {
                    is DragInteraction.Start -> { finger = true; reading = true }
                    is DragInteraction.Stop, is DragInteraction.Cancel -> finger = false
                }
            }
        }
        snapshotFlow { state.isScrollInProgress }.collectLatest { moving -> if (!moving) { delay(IdleMs); if (!finger) reading = false } }
    }
    val clear = with(LocalDensity.current) { DividerClear.roundToPx() }
    val day by remember(state) {
        derivedStateOf {
            val info = state.layoutInfo
            val shown = info.visibleItemsInfo
            if (shown.isEmpty()) return@derivedStateOf null
            val rowsNow = latest
            // A day's own line at or near the top: it says the day itself.
            val top = info.viewportEndOffset
            if (shown.any { item -> (rowsNow.getOrNull(item.index) as? ThreadRow.When)?.newDay == true && top - (item.offset + item.size) < clear }) return@derivedStateOf null
            shown.asReversed().firstNotNullOfOrNull { item -> rowsNow.getOrNull(item.index)?.let(::dayOf) }
        }
    }
    val today = LocalMinute.current.toLocalDate()
    AnimatedVisibility(reading && day != null, modifier, enter = fadeIn(MaterialTheme.motionScheme.fastEffectsSpec()), exit = fadeOut(MaterialTheme.motionScheme.defaultEffectsSpec())) {
        val shown = remember { mutableStateOf<LocalDate?>(null) }
        day?.let { shown.value = it }
        Surface(shape = CircleShape, color = MaterialTheme.colorScheme.surfaceContainerHigh, shadowElevation = 2.dp, modifier = Modifier.padding(top = 8.dp).testTag("thread.datePill")) {
            Text(shown.value?.let { dayName(it, today) }.orEmpty(), style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(horizontal = 14.dp, vertical = 6.dp))
        }
    }
}

private fun dayOf(row: ThreadRow): LocalDate? = when (row) {
    is ThreadRow.When -> row.time.toLocalDate()
    is ThreadRow.Said -> row.messages.firstOrNull()?.time?.toLocalDate()
    else -> null
}

private const val IdleMs = 1_200L
/** How near the top a day's own line hides the pill (it sits there, or is about to). */
private val DividerClear = 56.dp
