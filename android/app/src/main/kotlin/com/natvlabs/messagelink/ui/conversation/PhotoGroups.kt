package com.natvlabs.messagelink.ui.conversation

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.layout.LayoutCoordinates
import androidx.compose.ui.layout.onPlaced
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.ui.common.RemotePicture
import com.natvlabs.messagelink.ui.common.moves
import com.natvlabs.messagelink.ui.theme.Grid
import java.time.Duration
import kotlin.math.roundToInt

/** How far apart the photos of one group may be sent and still be one group: Google Messages' "sent together". */
private val Together = Duration.ofSeconds(60)

/** At most this many tiles: the last carries "+N" for the photos behind it. */
const val MaxTiles = 4

/** The gap between the tiles of a group, and the corners where tiles meet (the tight corner of a run, as joined bubbles have). */
internal val TileGap = 2.dp
private val TileCorner = Grid.bubbleJoin

/**
 * A photo that can share a group: a still (a clip plays on its own), not answering a message, nothing about it asking for attention. Never one of
 * Google Messages', as on the PC (PhotoGroups.cs): Google draws each photo on its own, so a block was never what the other person saw.
 */
internal fun groupable(m: Message): Boolean {
    val photo = m.body as? Body.Photo ?: return false
    if (m.service == com.natvlabs.messagelink.model.Service.GoogleMessages) return false
    // A GIF moves on its own, at its own shape: a collage tile is a cropped still, so GIFs sent one after another would not play.
    if (photo.picture?.moves == true) return false
    // A refused album stays one collage, with one Not sent and one Retry under it, rather than a row of actions under each photo.
    return !photo.video && !m.note && m.replyTo == null && m.scheduledFor == null && (m.status?.asksAttention() != true || m.notSent?.album == true)
}

private fun together(a: Message, b: Message) =
    // A refused album's tiles go together, and only with each other.
    a.notSent?.sendId == b.notSent?.sendId &&
    a.outgoing == b.outgoing && a.sender?.id == b.sender?.id && a.service == b.service &&
        a.time.toLocalDate() == b.time.toLocalDate() && Duration.between(a.time, b.time).abs() <= Together

/**
 * The messages in runs to draw as one: photos sent together (consecutive photos from one sender through one service, each within a minute of the one
 * before) make one run, everything else a run of its own. A group keeps at most one caption, which it draws below its photos.
 */
internal fun photoRuns(messages: List<Message>): List<List<Message>> {
    val runs = mutableListOf<MutableList<Message>>()
    for (m in messages) {
        val run = runs.lastOrNull()
        val joins = run != null && groupable(m) && groupable(run.last()) && together(run.last(), m) &&
            (captionOf(m) == null || run.none { captionOf(it) != null })
        if (joins) run.add(m) else runs += mutableListOf(m)
    }
    return runs
}

private fun captionOf(m: Message) = (m.body as? Body.Photo)?.caption?.takeIf { it.isNotBlank() }

/** One tile of a group, in pixels from the group's top start corner, and which of the group's outer edges it lies on (those corners are the bubble's). */
internal data class Tile(val x: Int, val y: Int, val width: Int, val height: Int, val top: Boolean, val bottom: Boolean, val start: Boolean, val end: Boolean)

/**
 * Google Messages' grid for photos sent together, [width] wide: two side by side, three as one large beside two small, four as two by two (and more the
 * same, the last tile carrying "+N"). Tiles are [gap] apart; every size is whole pixels, so the gaps stay even.
 */
internal fun tileLayout(count: Int, width: Int, gap: Int): List<Tile> {
    val half = (width - gap) / 2
    val other = width - gap - half
    return when (count.coerceAtMost(MaxTiles)) {
        0, 1 -> listOf(Tile(0, 0, width, width * 3 / 4, top = true, bottom = true, start = true, end = true))
        2 -> {
            val height = (width * 0.62f).roundToInt()
            listOf(
                Tile(0, 0, half, height, top = true, bottom = true, start = true, end = false),
                Tile(half + gap, 0, other, height, top = true, bottom = true, start = false, end = true),
            )
        }
        3 -> {
            val height = (width * 0.75f).roundToInt()
            val large = ((width - gap) * 0.6f).roundToInt()
            val small = width - gap - large
            val upper = (height - gap) / 2
            listOf(
                Tile(0, 0, large, height, top = true, bottom = true, start = true, end = false),
                Tile(large + gap, 0, small, upper, top = true, bottom = false, start = false, end = true),
                Tile(large + gap, upper + gap, small, height - gap - upper, top = false, bottom = true, start = false, end = true),
            )
        }
        else -> listOf(
            Tile(0, 0, half, half, top = true, bottom = false, start = true, end = false),
            Tile(half + gap, 0, other, half, top = true, bottom = false, start = false, end = true),
            Tile(0, half + gap, half, other, top = false, bottom = true, start = true, end = false),
            Tile(half + gap, half + gap, other, other, top = false, bottom = true, start = false, end = true),
        )
    }
}

/** A tile's own shape: the run's corners where it lies on the group's edge, tight ones where it meets another tile. [captioned]: words follow below. */
private fun tileShape(corners: Corners, tile: Tile, captioned: Boolean): Shape {
    fun corner(top: Boolean, end: Boolean, onEdge: Boolean) =
        if (onEdge) corners.radius(top, end, joinBottom = corners.joinBelow || captioned) else TileCorner
    return RoundedCornerShape(
        topStart = corner(top = true, end = false, onEdge = tile.top && tile.start),
        topEnd = corner(top = true, end = true, onEdge = tile.top && tile.end),
        bottomEnd = corner(top = false, end = true, onEdge = tile.bottom && tile.end),
        bottomStart = corner(top = false, end = false, onEdge = tile.bottom && tile.start),
    )
}

/**
 * Where each part of a group sits (its photos, and its caption) by message, and where the row itself sits, so a swipe that started on one photo replies to
 * that photo. Read only when a swipe ends, so these are plain fields rather than state.
 */
@Stable
class TileSpots {
    var row: LayoutCoordinates? = null
    val photos = HashMap<String, LayoutCoordinates>()
    val captions = HashMap<String, LayoutCoordinates>()

    /** The message whose photo or caption holds [point], in the row's own coordinates; null outside every part. */
    fun at(point: Offset, among: List<Message>): String? {
        val frame = row?.takeIf { it.isAttached } ?: return null
        fun holds(part: LayoutCoordinates?) = part?.takeIf { it.isAttached }?.let { frame.localBoundingBoxOf(it, clipBounds = false).contains(point) } == true
        return among.firstOrNull { holds(photos[it.id]) || holds(captions[it.id]) }?.id
    }
}

/**
 * Photos sent together, as Google Messages draws them: one rounded block of tiles (see [tileLayout]), each still its own message. A tap opens the viewer at
 * that photo, a double tap likes it, a long press lifts that photo alone into the message menu, its reactions sit on its own tile, and a swipe replies to it ([spots]). The receipt
 * is the row's, below the block. While messages are being picked ([picked] not null), each picked photo carries a check on its corner.
 */
@Composable
internal fun PhotoGroup(
    messages: List<Message>,
    corners: Corners,
    maxWidth: Dp,
    fill: Color,
    ink: Color,
    group: Boolean,
    /** The messages picked in selection mode; null when not picking. */
    picked: Set<String>?,
    /** The message the long-press menu holds up, if it is one of these: that part's place stays empty while its copy is in the menu. */
    lifted: String?,
    /** The message a quote's tap went to, flashed. */
    spotlight: String?,
    /** Reactions animate only once the conversation is the server's own (ReactionChips). */
    live: Boolean,
    spots: TileSpots?,
    onOpen: (String) -> Unit,
    onTap: () -> Unit,
    onLongPress: (Message, LayoutCoordinates?, Shape?, @Composable () -> Unit) -> Unit,
    modifier: Modifier = Modifier,
    /** A double tap on a photo, or on the words sent with them (the captioned photo's): it likes that photo. */
    onLike: (Message) -> Unit = {},
) {
    val outgoing = messages.first().outgoing
    val captioned = messages.firstOrNull { captionOf(it) != null }
    val shown = messages.take(MaxTiles)
    // The photos past the last tile: counted on it, their reactions shown with its own.
    val behind = messages.drop(MaxTiles)
    val width = minOf(maxWidth, Grid.photo)
    val density = LocalDensity.current
    // Each part's place, for lifting it into the menu from where it is; which part of the captioned message was pressed, so only that part steps out.
    val placed = remember { HashMap<String, LayoutCoordinates>() }
    val places = LocalPhotoPlaces.current
    val captionAt = remember { arrayOfNulls<LayoutCoordinates>(1) }
    val captionPressed = remember { BooleanArray(1) }
    // Worked out once for the group's size and width, and used again by the layout below rather than worked out for each measure.
    val widthPx = with(density) { width.roundToPx() }
    val gapPx = with(density) { TileGap.roundToPx() }
    val grid = remember(shown.size, widthPx, gapPx) { tileLayout(shown.size, widthPx, gapPx) }
    val shapes = remember(grid, corners, captioned != null) { grid.map { tileShape(corners, it, captioned != null) } }
    Column(
        verticalArrangement = Arrangement.spacedBy(Grid.runGap),
        horizontalAlignment = if (outgoing) Alignment.End else Alignment.Start,
        modifier = modifier.testTag("photo.group"),
    ) {
        Box {
            Layout(
                content = {
                    shown.forEachIndexed { i, m ->
                        key(m.id) {
                            val tile = grid[i]
                            val shape = shapes[i]
                            val more = if (i == MaxTiles - 1) behind.size else 0
                            val extra = if (i == MaxTiles - 1) behind.flatMap { it.reactions } else emptyList()
                            val hidden = lifted == m.id && !(m.id == captioned?.id && captionPressed[0])
                            fun lift() {
                                captionPressed[0] = false
                                val size = with(density) { (placed[m.id]?.size?.let { it.width.toDp() to it.height.toDp() }) ?: (tile.width.toDp() to tile.height.toDp()) }
                                onLongPress(m, placed[m.id], shape) {
                                    PhotoTile(m, shape, more, extra, live = false, held = false, highlight = false, Modifier.size(size.first, size.second))
                                }
                            }
                            PhotoTile(
                                m, shape, more, extra, live = live, held = hidden, highlight = spotlight == m.id, picked = picked?.contains(m.id) == true,
                reactionsOn = if (i == MaxTiles - 1) listOf(m) + behind else listOf(m),
                                modifier = Modifier
                                    .onPlaced { placed[m.id] = it; spots?.photos?.set(m.id, it); places?.set(m.id, it) }
                                    .graphicsLayer { alpha = if (hidden) 0f else 1f }
                                    .combinedClickable(onClick = { onOpen(m.id) }, onLongClick = ::lift, onDoubleClick = { onLike(m) })
                                    .semantics { contentDescription = if (more > 0) "Photo ${i + 1} of ${messages.size}, and $more more" else "Photo ${i + 1} of ${messages.size}" }
                                    .testTag(if (outgoing) "bubble.out" else "bubble.in"),
                            )
                        }
                    }
                },
                modifier = Modifier.width(width),
            ) { measurables, constraints ->
                val tiles = if (measurables.size == grid.size && constraints.maxWidth == widthPx) grid
                    else tileLayout(measurables.size, constraints.maxWidth, TileGap.roundToPx())
                val placeables = measurables.mapIndexed { i, it -> it.measure(Constraints.fixed(tiles[i].width, tiles[i].height)) }
                layout(constraints.maxWidth, tiles.maxOf { it.y + it.height }) {
                    placeables.forEachIndexed { i, it -> it.placeRelative(tiles[i].x, tiles[i].y) }
                }
            }
        }
        // The words sent with the photos, below them, as their own bubble: a long press or a swipe there is the captioned photo's.
        captioned?.let { m ->
            val words = Corners(outgoing, joinAbove = true, joinBelow = corners.joinBelow)
            val text = m.copy(body = Body.Text(captionOf(m)!!), reactions = emptyList())
            @Composable
            fun Caption(press: Boolean) {
                MessageContent(
                    text, words, fill, ink, maxWidth, quoted = null, group = group, highlight = press && spotlight == m.id,
                    onLongPress = {
                        captionPressed[0] = true
                        onLongPress(m, captionAt[0], if (bigEmoji(captionOf(m)!!)) null else words.whole) { Caption(press = false) }
                    },
                    onQuote = {}, interactive = press, onTap = onTap, onDoubleTap = { onLike(m) },
                )
            }
            Box(
                Modifier
                    .onPlaced { captionAt[0] = it; spots?.captions?.set(m.id, it) }
                    .graphicsLayer { alpha = if (lifted == m.id && captionPressed[0]) 0f else 1f },
            ) { Caption(press = true) }
        }
    }
}

/** One photo of a group: its picture filling the tile, "+N" over the last when more are behind it, and its reactions on its lower corner. */
@Composable
private fun PhotoTile(
    message: Message, shape: Shape, more: Int, extraReactions: List<String>,
    live: Boolean, held: Boolean, highlight: Boolean, modifier: Modifier, picked: Boolean = false,
    /** The messages whose reactions it shows: its own, and the photos behind "+N". */
    reactionsOn: List<Message> = listOf(message),
) {
    val body = message.body as Body.Photo
    val spot = remember { Animatable(0f) }
    LaunchedEffect(highlight) {
        if (highlight) { spot.snapTo(0.18f); spot.animateTo(0f, tween(1200, easing = LinearEasing)) }
    }
    val spotColour = MaterialTheme.colorScheme.primary
    // Clipped first, so a press's ripple keeps to the tile's own corners.
    Box(Modifier.clip(shape).then(modifier)) {
        body.picture?.let { RemotePicture(it, Modifier.fillMaxSize()) } ?: PhotoArt(body.art, Modifier.fillMaxSize())
        // The flash over the photo (and its "+N"), read as it draws, so its frames do not compose the tile again.
        Box(
            Modifier.matchParentSize()
                .then(if (more > 0) Modifier.background(Color.Black.copy(alpha = 0.45f)) else Modifier)
                .drawWithContent { drawContent(); if (spot.value > 0f) drawRect(spotColour.copy(alpha = spot.value)) },
            contentAlignment = Alignment.Center,
        ) {
            if (more > 0) Text("+$more", style = MaterialTheme.typography.headlineMedium, color = Color.White)
        }
        // The far corner of their photo, the near one of yours, as on a bubble.
        ReactionChips(
            message.id, message.reactions + extraReactions, live = live, held = held,
            onTap = if (live) LocalReactionsTap.current?.let { tapped -> { tapped(reactionsOn) } } else null,
            modifier = Modifier.align(if (message.outgoing) Alignment.BottomStart else Alignment.BottomEnd).padding(6.dp),
        )
        if (picked) {
            Box(Modifier.matchParentSize().background(MaterialTheme.colorScheme.primary.copy(alpha = 0.24f)))
            PickMark(Modifier.align(Alignment.TopEnd).padding(6.dp))
        }
    }
}
