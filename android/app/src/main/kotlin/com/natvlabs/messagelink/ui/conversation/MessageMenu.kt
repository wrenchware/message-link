package com.natvlabs.messagelink.ui.conversation

import androidx.activity.compose.BackHandler
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.spring
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import kotlinx.coroutines.launch
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.waitForUpOrCancellation
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.ui.input.pointer.PointerEventPass
import kotlinx.coroutines.withTimeoutOrNull
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.DropdownMenuGroup
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MenuDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.paneTitle
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.ui.theme.Grid
import com.natvlabs.messagelink.ui.theme.LocalDark
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * A message held for its menu: what the server says it offers ([reactions], and which of them are the person's own to take away), where it sat in the
 * thread (in the menu's own coordinates), the shape its lift casts a shadow in (null for emoji drawn without a bubble), and the message drawn again.
 */
class Lifted(
    val message: Message,
    reactions: List<String>,
    chosen: Set<String>,
    actions: List<MessageAction>,
    from: Rect,
    val shape: Shape?,
    val bubble: @Composable () -> Unit,
    /** The message's own place in the thread, measured again when the menu closes: it may have moved meanwhile. */
    val anchor: androidx.compose.ui.layout.LayoutCoordinates? = null,
    /** Whether the service takes any emoji too: the pill ends with smile+, which opens every emoji (EveryReactionSheet). */
    anyReaction: Boolean = false,
) {
    var from by androidx.compose.runtime.mutableStateOf(from)
    // What the server offers can arrive after the message has lifted (it lifts without waiting for a slow answer), and joins the menu then.
    var reactions by androidx.compose.runtime.mutableStateOf(reactions)
    var chosen by androidx.compose.runtime.mutableStateOf(chosen)
    var anyReaction by androidx.compose.runtime.mutableStateOf(anyReaction)
    var actions by androidx.compose.runtime.mutableStateOf(actions)
}

/** One of the menu's actions. */
class MessageAction(val icon: ImageVector, val label: String, val tag: String, val onClick: () -> Unit)

/**
 * Google Messages' long-press menu (2026): the thread blurs and dims behind (the screen does that to itself), the message lifts out of its place and
 * settles in the middle with a bounce, its reactions just above it and a floating menu of what it offers just below. [progress] runs from 0 (in its
 * place) to 1 (lifted), overshooting a little on the way; a tap outside or Back puts it down again.
 */
@Composable
fun MessageMenu(lifted: Lifted, progress: () -> Float, onReact: (String) -> Unit, onMore: () -> Unit, onDismiss: () -> Unit) {
    BackHandler(onBack = onDismiss)
    val scrim = MaterialTheme.colorScheme.scrim.copy(alpha = if (LocalDark.current) 0.4f else 0.2f)
    Box(Modifier.fillMaxSize().semantics { paneTitle = "Message options" }.testTag("message.menu")) {
        // The dim over the blurred thread, which takes the tap that closes the menu (and offers TalkBack the same).
        Box(
            Modifier
                .fillMaxSize()
                .graphicsLayer { alpha = progress().coerceIn(0f, 1f) }
                .background(scrim)
                .pointerInput(Unit) { detectTapGestures { onDismiss() } }
                .semantics { contentDescription = "Close"; onClick { onDismiss(); true } },
        )
        val safe = WindowInsets.safeDrawing
        Layout(
            content = {
                Reactions(lifted, onReact, onMore)
                // The message again, its words selectable with a second long press (Copy, Select all and the phone's own text actions).
                Box(Modifier.inert()) { SelectionContainer { lifted.bubble() } }
                Actions(lifted.actions)
            },
            modifier = Modifier.fillMaxSize(),
        ) { measurables, constraints ->
            val margin = Grid.margin.roundToPx()
            val gap = 12.dp.roundToPx()
            val loose = constraints.copy(minWidth = 0, minHeight = 0)
            val reactions = measurables[0].measure(loose.copy(maxWidth = max(0, constraints.maxWidth - margin * 2)))
            val bubble = measurables[1].measure(loose)
            val top = safe.getTop(this) + gap
            val bottom = constraints.maxHeight - safe.getBottom(this) - gap
            // A menu longer than the room (a phone on its side) scrolls within it.
            val menu = measurables[2].measure(loose.copy(maxWidth = max(0, constraints.maxWidth - margin * 2), maxHeight = max(0, bottom - top)))
            // Centred with what goes above and below it; a message taller than the room keeps its top in reach, and the menu floats over its lower part.
            val stack = reactions.height + gap + bubble.height + gap + menu.height
            val settled = (if (stack <= bottom - top) top + (bottom - top - stack) / 2 else top) + reactions.height + gap
            val from = lifted.from.takeIf { it != Rect.Zero }
            val outgoing = lifted.message.outgoing
            val x = from?.left?.roundToInt() ?: if (outgoing) constraints.maxWidth - margin - bubble.width else margin
            val y0 = from?.top?.roundToInt() ?: settled
            // Reactions and menu line up with the message's own side, kept on the screen.
            fun side(width: Int) = (if (outgoing) x + bubble.width - width else x).coerceIn(margin, max(margin, constraints.maxWidth - margin - width))
            layout(constraints.maxWidth, constraints.maxHeight) {
                val p = progress()
                val shown = p.coerceIn(0f, 1f)
                val y = (y0 + (settled - y0) * p).roundToInt()
                bubble.placeWithLayer(x, y) {
                    val lift = 1f + 0.03f * p
                    scaleX = lift; scaleY = lift
                    // No shadow round a message with reactions: its shape is the whole stack, and the shadow would box the empty space beside the pills.
                    lifted.shape?.takeIf { lifted.message.reactions.isEmpty() }?.let { shape = it; shadowElevation = 6.dp.toPx() * shown }
                }
                reactions.placeWithLayer(side(reactions.width), y - gap - reactions.height) {
                    alpha = shown
                    scaleX = 0.7f + 0.3f * shown; scaleY = scaleX
                    transformOrigin = TransformOrigin(if (outgoing) 1f else 0f, 1f)
                }
                menu.placeWithLayer(side(menu.width), min(y + bubble.height + gap, bottom - menu.height)) {
                    alpha = shown
                    scaleX = 0.7f + 0.3f * shown; scaleY = scaleX
                    transformOrigin = TransformOrigin(if (outgoing) 1f else 0f, 0f)
                }
            }
        }
    }
}

/**
 * The lifted copy is to look at, not to use: a tap on a link, a play button or a quote in it does nothing (the copy's controls are the real ones), while a
 * long press still reaches the text, to select part of it. A short tap's lift is taken before the copy's own controls see it.
 */
private fun Modifier.inert() = pointerInput(Unit) {
    awaitEachGesture {
        awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
        val up = withTimeoutOrNull(viewConfiguration.longPressTimeoutMillis) { waitForUpOrCancellation(PointerEventPass.Initial) }
        up?.consume()
    }
}

/**
 * The reactions the message offers, in a floating pill; the person's own are shown chosen, and choosing one again takes it away. A tap answers with a little
 * bounce, Material's expressive spring: the emoji jumps and the pill gives with it, while the menu waits a moment before it goes down.
 */
@Composable
private fun Reactions(lifted: Lifted, onReact: (String) -> Unit, onMore: () -> Unit) {
    if (lifted.reactions.isEmpty() && !lifted.anyReaction) { Box(Modifier); return }
    val motion = MaterialTheme.motionScheme
    val scope = rememberCoroutineScope()
    val give = remember { Animatable(1f) }
    Surface(
        shape = CircleShape,
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
        shadowElevation = 3.dp,
        modifier = Modifier.graphicsLayer { scaleX = give.value; scaleY = give.value }.testTag("message.reactions"),
    ) {
        Row(
            horizontalArrangement = Arrangement.spacedBy(2.dp),
            verticalAlignment = Alignment.CenterVertically,
            modifier = Modifier.horizontalScroll(rememberScrollState()).padding(4.dp),
        ) {
            lifted.reactions.forEach { emoji ->
                val mine = emoji in lifted.chosen
                val jump = remember { Animatable(1f) }
                Box(
                    contentAlignment = Alignment.Center,
                    modifier = Modifier
                        .size(48.dp)
                        .clip(CircleShape)
                        .background(if (mine) MaterialTheme.colorScheme.secondaryContainer else Color.Transparent)
                        .clickable(role = Role.Button, onClickLabel = if (mine) "Take away" else "React") {
                            scope.launch {
                                jump.animateTo(1.35f, spring(Spring.DampingRatioNoBouncy, Spring.StiffnessHigh))
                                jump.animateTo(1f, motion.fastSpatialSpec())
                            }
                            scope.launch {
                                give.animateTo(1.05f, spring(Spring.DampingRatioNoBouncy, Spring.StiffnessHigh))
                                give.animateTo(1f, motion.fastSpatialSpec())
                            }
                            onReact(emoji)
                        }
                        .semantics { selected = mine },
                ) { Text(emoji, fontSize = 28.sp, modifier = Modifier.graphicsLayer { scaleX = jump.value; scaleY = jump.value }) }
            }
            // Google Messages' smile+ at the pill's end: every emoji.
            if (lifted.anyReaction) Box(
                contentAlignment = Alignment.Center,
                modifier = Modifier
                    .size(48.dp)
                    .clip(CircleShape)
                    .clickable(role = Role.Button, onClickLabel = "Choose an emoji", onClick = onMore)
                    .testTag("message.moreReactions"),
            ) { Icon(Symbols.AddReaction, "More reactions", tint = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.size(28.dp)) }
        }
    }
}

/** What the message offers, as Material's expressive menu: a rounded group whose first and last rows follow its corners. */
@Composable
private fun Actions(actions: List<MessageAction>) {
    if (actions.isEmpty()) { Box(Modifier); return }
    DropdownMenuGroup(
        shapes = MenuDefaults.groupShape(0, 1),
        shadowElevation = 3.dp,
        modifier = Modifier.width(IntrinsicSize.Max).verticalScroll(rememberScrollState()).testTag("message.actions"),
    ) {
        actions.forEachIndexed { i, action ->
            DropdownMenuItem(
                onClick = action.onClick,
                text = { Text(action.label) },
                shape = MenuDefaults.itemShape(i, actions.size).shape,
                leadingIcon = { Icon(action.icon, null) },
                modifier = Modifier.testTag(action.tag),
            )
        }
    }
}
