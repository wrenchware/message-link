package com.natvlabs.messagelink.ui.conversation

import android.os.SystemClock
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.layout.positionInWindow
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.ui.common.PersonAvatar
import kotlinx.coroutines.launch

/**
 * The faces of the people for whom this is the newest message they have read, small at the thread's right edge, as the PC draws them under a group's
 * messages (MessageBubble.ReadFaces). A face that moves to a newer message drops down from where it was rather than popping, as on the PC: the face on
 * the new message is a different composable from the one that left the old, so the move is pieced together from where each reader's face was last drawn.
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun ReadFaces(readers: List<Person>, chatId: String, messageId: String, modifier: Modifier = Modifier) {
    val names = readers.joinToString { it.name }
    FlowRow(
        modifier.clearAndSetSemantics { contentDescription = "Read by $names" },
        horizontalArrangement = Arrangement.spacedBy(2.dp, Alignment.End),
        verticalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        for (reader in readers) key(reader.id) { ReadFace(reader, "$chatId\n${reader.id}", messageId) }
    }
}

@Composable
private fun ReadFace(person: Person, spotKey: String, messageId: String) {
    val drop = remember { Animatable(0f) }
    val scope = rememberCoroutineScope()
    val first = remember { booleanArrayOf(true) }
    val travel = with(LocalDensity.current) { FaceTravel.toPx() }
    DisposableEffect(spotKey, messageId) {
        onDispose { spots[spotKey]?.takeIf { it.messageId == messageId }?.let { it.live = false; it.leftAt = SystemClock.uptimeMillis() } }
    }
    PersonAvatar(
        person, ReadFaceSize,
        // Measured outside the drop, so what is kept is where the face rests.
        Modifier.onGloballyPositioned { placed ->
            val y = placed.positionInWindow().y
            val spot = spots[spotKey]
            if (first[0]) {
                first[0] = false
                // Only a drop to a newer message, and only from a face that was on screen until now: one that left with its row long ago (scrolled away,
                // or another conversation) would streak across the thread.
                val offset = spot?.takeIf { it.messageId != messageId && (it.live || SystemClock.uptimeMillis() - it.leftAt < HANDOVER_MILLIS) }?.let { it.y - y }
                if (offset != null && offset < -1f && offset > -travel) scope.launch {
                    drop.snapTo(offset)
                    drop.animateTo(0f, tween(FACE_DROP_MILLIS, easing = FastOutSlowInEasing))
                }
                if (spots.size > 2000) spots.clear()
                spots[spotKey] = Spot(messageId, y)
            } else if (spot?.messageId == messageId) spot.y = y
        }.graphicsLayer { translationY = drop.value },
    )
}

private class Spot(val messageId: String, var y: Float, var live: Boolean = true, var leftAt: Long = 0L)

// Where each reader's face was last drawn, by conversation and reader: kept across the thread's rows, as the PC keeps them across its bubbles.
private val spots = HashMap<String, Spot>()

val ReadFaceSize = 16.dp
private val FaceTravel = 600.dp
private const val FACE_DROP_MILLIS = 420
// The old face leaves in the same frame the new one arrives; anything older did not move, it was scrolled away.
private const val HANDOVER_MILLIS = 250L
