package com.wrenchware.messages.ui.conversation

import com.wrenchware.messages.ui.theme.Symbols
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.MutableTransitionState
import androidx.compose.animation.expandIn
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.shrinkOut
import androidx.compose.runtime.SideEffect
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.FastOutSlowInEasing
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.defaultMinSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.layout.onPlaced
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.key
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.LinkAnnotation
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.TextLinkStyles
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.withLink
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.wrenchware.messages.contacts.SharedContact
import com.wrenchware.messages.model.Body
import com.wrenchware.messages.model.SharedLinks
import com.wrenchware.messages.model.CallKind
import com.wrenchware.messages.model.Message
import com.wrenchware.messages.ui.common.FILE_DELETED
import com.wrenchware.messages.ui.common.LocalMediaFiles
import com.wrenchware.messages.ui.common.LocalRecordings
import com.wrenchware.messages.ui.common.MovingPicture
import com.wrenchware.messages.ui.common.RemotePicture
import com.wrenchware.messages.ui.common.moves
import com.wrenchware.messages.ui.common.previewOf
import com.wrenchware.messages.ui.common.sizeWords
import kotlinx.coroutines.launch
import com.wrenchware.messages.ui.theme.BubbleColours
import com.wrenchware.messages.ui.theme.Grid
import com.wrenchware.messages.ui.theme.LocalDark
import com.wrenchware.messages.ui.voicemail.Playbacks
import com.wrenchware.messages.ui.voicemail.Transcript
import com.wrenchware.messages.ui.voicemail.VoicemailPlayer
import com.wrenchware.messages.ui.voicemail.Waveform
import com.wrenchware.messages.ui.voicemail.recordingOf
import com.wrenchware.messages.ui.voicemail.secondsOf

/**
 * Where a message sits in its run: its outer corners are round, the corners where it meets its neighbours tight, so a
 * run reads as one block. A message drawn as two pieces (a photo and its caption, a link's words and its card) uses
 * [upper] and [lower] for them.
 */
data class Corners(val outgoing: Boolean, val joinAbove: Boolean, val joinBelow: Boolean) {
    fun shape(top: Boolean = joinAbove, bottom: Boolean = joinBelow): Shape {
        val a = if (top) Grid.bubbleJoin else Grid.bubble
        val b = if (bottom) Grid.bubbleJoin else Grid.bubble
        return if (outgoing) RoundedCornerShape(topStart = Grid.bubble, topEnd = a, bottomEnd = b, bottomStart = Grid.bubble)
        else RoundedCornerShape(topStart = a, topEnd = Grid.bubble, bottomEnd = Grid.bubble, bottomStart = b)
    }
    val whole get() = shape()
    val upper get() = shape(bottom = true)
    val lower get() = shape(top = true)

    /** One corner of the block, [top] or bottom, on its [end] or start side: tight only on the run's own side where it meets a neighbour. */
    fun radius(top: Boolean, end: Boolean, joinTop: Boolean = joinAbove, joinBottom: Boolean = joinBelow): Dp =
        if ((if (top) joinTop else joinBottom) && end == outgoing) Grid.bubbleJoin else Grid.bubble
}

/** What playing a voicemail tells the inbox, so it stops showing as New. */
val LocalVoicemailPlayed = androidx.compose.runtime.staticCompositionLocalOf<(String) -> Unit> { {} }

/** One to three emoji alone are drawn large with no bubble, as the PC does. */
fun bigEmoji(text: String): Boolean {
    val trimmed = text.trim()
    if (trimmed.isEmpty() || trimmed.length > 16) return false
    var count = 0
    var i = 0
    while (i < trimmed.length) {
        val cp = trimmed.codePointAt(i)
        val type = Character.getType(cp)
        val symbol = type == Character.OTHER_SYMBOL.toInt()
        if (!symbol && cp != 0x200D && cp != 0xFE0F && type != Character.NON_SPACING_MARK.toInt() && cp !in 0x1F3FB..0x1F3FF) return false
        if (symbol) count++
        i += Character.charCount(cp)
    }
    return count in 1..3
}

@Composable
fun MessageContent(
    message: Message,
    corners: Corners,
    fill: Color,
    ink: Color,
    maxWidth: Dp,
    quoted: Message?,
    group: Boolean,
    highlight: Boolean,
    onLongPress: () -> Unit,
    onQuote: () -> Unit,
    /** A photo or clip, opened full screen. */
    onOpen: () -> Unit = {},
    /** False for the copy the long-press menu lifts: it takes no taps or presses of its own, so its words can be selected. */
    interactive: Boolean = true,
    /** A tap on the bubble itself (not a photo, a link or a button in it). */
    onTap: () -> Unit = {},
    /** A double tap on the bubble or the photo: it likes the message. On a photo, the tap that opens it then waits a beat. */
    onDoubleTap: (() -> Unit)? = null,
    /**
     * The message's reactions, drawn here under a photo's words so they sit on the words' own far corner; a photo's block is wider than its words, and
     * placed under the whole message they hung beside the words, touching nothing. Null: the caller draws them under the message.
     */
    captionReactions: (@Composable ColumnScope.() -> Unit)? = null,
) {
    val spot = remember { Animatable(0f) }
    val links = LocalUriHandler.current
    LaunchedEffect(highlight) {
        if (highlight) { spot.snapTo(0.18f); spot.animateTo(0f, tween(1200, easing = LinearEasing)) }
    }
    val spotColour = MaterialTheme.colorScheme.primary
    // A double tap is felt and seen at once, the bubble giving a little under it: the like itself waits for the server to say what the message takes,
    // and on a slow connection the tap would seem not to have landed.
    val pulse = remember { Animatable(1f) }
    val pulseScope = rememberCoroutineScope()
    val haptics = androidx.compose.ui.platform.LocalHapticFeedback.current
    val doubleTap = onDoubleTap?.let { like ->
        {
            haptics.performHapticFeedback(androidx.compose.ui.hapticfeedback.HapticFeedbackType.SegmentTick)
            pulseScope.launch {
                pulse.animateTo(LIKE_PRESS, androidx.compose.animation.core.spring(stiffness = androidx.compose.animation.core.Spring.StiffnessHigh))
                pulse.animateTo(1f, androidx.compose.animation.core.spring(androidx.compose.animation.core.Spring.DampingRatioMediumBouncy, androidx.compose.animation.core.Spring.StiffnessMedium))
            }
            like()
        }
    }
    val pulsing = Modifier.graphicsLayer { scaleX = pulse.value; scaleY = pulse.value }
    val press = if (interactive) Modifier.combinedClickable(onClick = onTap, onLongClick = onLongPress, onDoubleClick = doubleTap) else Modifier
    val tag = Modifier.testTag(if (message.outgoing) "bubble.out" else "bubble.in")

    @Composable
    fun Bubble(shape: Shape, content: @Composable () -> Unit) = Surface(
        color = Color.Transparent, contentColor = ink, shape = shape,
        modifier = Modifier.widthIn(max = maxWidth).then(pulsing).clip(shape).background(BubbleColours.paint(fill, message.outgoing, LocalDark.current)).then(press).then(tag),
    ) {
        // The flash is drawn over the words, read as it draws, so its frames do not compose the bubble again.
        Box(Modifier.drawWithContent { drawContent(); if (spot.value > 0f) drawRect(spotColour.copy(alpha = spot.value)) }) {
            content()
        }
    }

    // A question only its service can answer (Messenger's Marketplace Assistant, whose buttons only Messenger presses): a link to the conversation there,
    // underlined in the words' colour inside the bubble (Body.Text below), or under a picture or link card it came with.
    @Composable
    fun AnswerLink(colour: Color, modifier: Modifier) {
        val (title, url) = message.answer ?: return
        Text(
            title, style = MaterialTheme.typography.bodyMedium, color = colour, textDecoration = TextDecoration.Underline,
            modifier = modifier.then(if (interactive) Modifier.clickable { runCatching { links.openUri(url) } } else Modifier),
        )
    }

    @Composable
    fun Words(text: String) = Text(
        remember(text, ink) { linked(text, ink) }, style = MaterialTheme.typography.bodyLarge, color = ink,
        modifier = Modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV),
    )

    when (val body = message.body) {
        is Body.Text -> if (message.deleted) {
            // On either side, a bubble a step quieter than a received one and the words in gray italics, so it reads as the gap where a message was (the
            // PC's MessageBubble draws it alike). An outline looks grainy.
            val shape = corners.whole
            Box(Modifier.widthIn(max = maxWidth).clip(shape).background(MaterialTheme.colorScheme.surfaceContainer).then(press).then(tag)) {
                Text(body.text, style = MaterialTheme.typography.bodyLarge, fontStyle = FontStyle.Italic, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV))
            }
        } else if (bigEmoji(body.text) && quoted == null && message.replyTo == null) {
            Text(body.text, fontSize = 44.sp, lineHeight = 52.sp, modifier = press.then(tag))
        } else Bubble(corners.whole) {
            Column {
                // Its original not loaded, the quote says so, as the PC's does, and a tap looks for it in older pages.
                if (quoted != null || message.replyTo != null) Quote(quoted, ink, group, onQuote)
                // Hermes writes Markdown, drawn as such; a reply still coming in is revealed at an even pace (HermesWords.kt). The copy the long-press
                // menu lifts shows it whole.
                if (message.service == com.wrenchware.messages.model.Service.Hermes) HermesWords(message.id, body.text, ink, live = interactive && !message.outgoing)
                else Words(body.text)
                AnswerLink(ink, Modifier.padding(start = Grid.bubblePadH, end = Grid.bubblePadH, bottom = Grid.bubblePadV))
            }
        }
        is Body.Photo -> Column(verticalArrangement = Arrangement.spacedBy(Grid.runGap), horizontalAlignment = if (message.outgoing) Alignment.End else Alignment.Start) {
            val photoShape = if (body.caption != null) corners.upper else corners.whole
            val places = LocalPhotoPlaces.current
            val photoModifier =
                Modifier.width(minOf(maxWidth, Grid.photo)).aspectRatio(body.aspect.coerceAtLeast(0.8f)).clip(photoShape)
                    .then(if (interactive && places != null) Modifier.onPlaced { places[message.id] = it } else Modifier)
                    .then(tag)
            // The play badge's Surface intercepts taps aimed at the image behind it. Both belong to this one hit target.
            Box(
                modifier = pulsing.then(if (interactive) Modifier.combinedClickable(onClick = onOpen, onLongClick = onLongPress, onDoubleClick = doubleTap) else Modifier),
                contentAlignment = Alignment.Center,
            ) {
                // A GIF moves where it sits, as Google Messages plays one; a clip's still says it plays.
                body.picture?.let { if (it.moves) MovingPicture(it, photoModifier) else RemotePicture(it, photoModifier) } ?: PhotoArt(body.art, photoModifier)
                if (body.video && body.picture?.moves != true) Surface(shape = CircleShape, color = Color.Black.copy(alpha = 0.5f), modifier = Modifier.size(52.dp)) {
                    Box(contentAlignment = Alignment.Center) { Icon(Symbols.PlayArrow, "Video", tint = Color.White, modifier = Modifier.size(32.dp)) }
                }
            }
            body.caption?.let { caption ->
                if (captionReactions == null) Bubble(corners.lower) { Words(caption) }
                else Column(horizontalAlignment = if (message.outgoing) Alignment.End else Alignment.Start) {
                    Bubble(corners.lower) { Words(caption) }
                    captionReactions()
                }
            }
            AnswerLink(MaterialTheme.colorScheme.primary, Modifier.widthIn(max = maxWidth).padding(horizontal = Grid.bubblePadH))
        }
        is Body.Link -> Column(verticalArrangement = Arrangement.spacedBy(Grid.runGap), horizontalAlignment = if (message.outgoing) Alignment.End else Alignment.Start) {
            // A bare address is the card alone, as Google Messages draws one; words with it keep their bubble above the card.
            val bare = body.url != null && SharedLinks.onlyTheLink(body.text, body.url)
            if (!bare) Bubble(corners.upper) { Words(body.text) }
            // A link is opened by the app that owns it when one is installed (Android's app links), else the browser.
            LinkCard(
                body, if (bare) corners.whole else corners.lower, maxWidth,
                onOpen = if (!interactive) null else ({ body.url?.let { runCatching { links.openUri(webAddress(it)) } } }),
                onLongPress = onLongPress, modifier = if (bare) tag else Modifier,
            )
            AnswerLink(MaterialTheme.colorScheme.primary, Modifier.widthIn(max = maxWidth).padding(horizontal = Grid.bubblePadH))
        }
        is Body.Call -> CallCard(message.id, body, corners.whole, maxWidth, press.then(tag))
        is Body.VoiceNote -> Bubble(corners.whole) { VoiceNote(message.id, body, ink) }
        is Body.Code -> Bubble(corners.whole) { CodeMessage(body, ink) }
        is Body.File -> Column(verticalArrangement = Arrangement.spacedBy(Grid.runGap), horizontalAlignment = if (message.outgoing) Alignment.End else Alignment.Start) {
            val shape = if (body.text != null) corners.upper else corners.whole
            FileCard(body, fill, message.outgoing, ink, shape, maxWidth, if (interactive) onLongPress else null, tag)
            body.text?.let { words -> Bubble(corners.lower) { Words(words) } }
        }
    }
}

/** The quoted message inside a reply's bubble, tinted from the bubble's own ink; tapping it goes to the message. Null: it is not loaded. */
@Composable
private fun Quote(quoted: Message?, ink: Color, group: Boolean, onQuote: () -> Unit) {
    Column(
        Modifier
            .padding(start = 6.dp, end = 6.dp, top = 6.dp)
            .clip(RoundedCornerShape(Grid.bubble - 6.dp, Grid.bubble - 6.dp, Grid.bubbleJoin, Grid.bubbleJoin))
            .background(ink.copy(alpha = 0.1f))
            .clickable(onClick = onQuote)
            .padding(horizontal = Grid.bubblePadH - 6.dp, vertical = 8.dp),
    ) {
        if (quoted == null) {
            Text(QUOTE_NOT_HERE, style = MaterialTheme.typography.bodyMedium, fontStyle = FontStyle.Italic, color = ink.copy(alpha = 0.8f))
            return@Column
        }
        Text(
            if (quoted.outgoing) "You" else quoted.sender?.name ?: "",
            style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.Bold, color = ink.copy(alpha = 0.8f),
        )
        Text(
            previewOf(quoted.copy(outgoing = false, sender = null), group),
            style = MaterialTheme.typography.bodyMedium, maxLines = 2, overflow = TextOverflow.Ellipsis,
            color = ink.copy(alpha = 0.8f),
        )
    }
}

@Composable
private fun CodeMessage(body: Body.Code, ink: Color) {
    val context = LocalContext.current
    Column(Modifier.padding(horizontal = Grid.bubblePadH, vertical = Grid.bubblePadV)) {
        Text(body.text, style = MaterialTheme.typography.bodyLarge, color = ink)
        Spacer(Modifier.height(8.dp))
        Row(
            verticalAlignment = Alignment.CenterVertically,
            modifier = Modifier
                .clip(CircleShape)
                .border(BorderStroke(1.dp, ink.copy(alpha = 0.4f)), CircleShape)
                .clickable {
                    val clipboard = context.getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
                    clipboard.setPrimaryClip(ClipData.newPlainText("Code", body.code))
                }
                .padding(start = 12.dp, end = 16.dp, top = 6.dp, bottom = 6.dp),
        ) {
            Icon(Symbols.ContentCopy, null, Modifier.size(18.dp), ink)
            Spacer(Modifier.width(8.dp))
            Text("Copy code", style = MaterialTheme.typography.labelLarge, color = ink)
        }
    }
}

/** The PC's call cards in bubble form: missed in red, voicemail in blue, answered in green, the voicemail's words below. */
@Composable
private fun CallCard(id: String, body: Body.Call, shape: Shape, maxWidth: Dp, modifier: Modifier) {
    val (accent, icon, title) = when (body.kind) {
        CallKind.Missed -> Triple(Color(0xFFE5484D), Symbols.CallMissed, "Missed call")
        CallKind.Voicemail -> Triple(Color(0xFF2F80ED), Symbols.Voicemail, "Voicemail")
        CallKind.Answered -> Triple(Color(0xFF2F9E44), Symbols.Call, "Call")
    }
    Surface(color = MaterialTheme.colorScheme.surfaceContainerHigh, shape = shape, modifier = modifier.widthIn(max = maxWidth).clip(shape)) {
        // A voicemail carries the same player and transcript as the Voicemail screen, sharing its playback; its words
        // line up with the text of the bubbles around it.
        val voicemail = body.kind == CallKind.Voicemail
        val heard = LocalVoicemailPlayed.current
        Column(Modifier.padding(12.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(end = 4.dp)) {
                Box(Modifier.size(40.dp).clip(CircleShape).background(accent.copy(alpha = 0.16f)), Alignment.Center) {
                    Icon(icon, null, tint = accent, modifier = Modifier.size(20.dp))
                }
                Spacer(Modifier.width(12.dp))
                Column(Modifier.weight(1f, fill = false)) {
                    Text(title, style = MaterialTheme.typography.titleSmall)
                    // A voicemail's length shows once, beside its waveform; an answered call's under its title.
                    if (body.kind == CallKind.Answered) Text(body.detail, style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
            val recordings = LocalRecordings.current
            val p = if (voicemail) Playbacks.of(id, secondsOf(body.detail), recordingOf(body.media, recordings)) else null
            if (p != null) LaunchedEffect(id) { Playbacks.prepare(p, body.media?.key) }
            body.transcript?.let {
                val inset = Modifier.padding(start = Grid.bubblePadH - 12.dp, end = Grid.bubblePadH - 12.dp, top = 10.dp)
                if (p != null) Transcript(it, p, MaterialTheme.typography.bodyMedium, MaterialTheme.colorScheme.onSurface, inset)
                else Text(it, style = MaterialTheme.typography.bodyMedium, modifier = inset)
            }
            if (p != null) VoicemailPlayer(p, onPlay = { heard(id) }, button = 40.dp, modifier = Modifier.padding(top = 12.dp).width(maxWidth - 24.dp))
        }
    }
}

// A voice message: Play (Pause while it plays), its waveform filling in the bubble's ink as it goes (tap or drag to move), and the time left.
@Composable
private fun VoiceNote(id: String, body: Body.VoiceNote, ink: Color) {
    val p = Playbacks.of(id, body.seconds, recordingOf(body.media, LocalRecordings.current))
    LaunchedEffect(id) { Playbacks.prepare(p, body.media?.key) }
    val seconds = p.length
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = 6.dp, end = Grid.bubblePadH, top = 6.dp, bottom = 6.dp)) {
        Surface(shape = CircleShape, color = ink.copy(alpha = 0.16f), onClick = { Playbacks.toggle(p) }, modifier = Modifier.size(36.dp).testTag("voice.play")) {
            Box(contentAlignment = Alignment.Center) {
                if (p.loading) CircularProgressIndicator(color = ink, strokeWidth = 2.dp, modifier = Modifier.size(18.dp))
                else Icon(if (p.playing) Symbols.Pause else Symbols.PlayArrow, if (p.playing) "Pause" else "Play", tint = ink)
            }
        }
        Waveform(id, p.progress, ink, ink.copy(alpha = 0.35f), { Playbacks.seek(p, it) }, Modifier.padding(horizontal = 10.dp).width(112.dp).height(24.dp),
            levels = p.levels, flat = p.source != null)
        val left = if (p.started) ((1f - p.progress) * seconds).toInt() else seconds
        // Not known until the recording is read: its place is kept, and no 0:00 shows in the meantime.
        Text("%d:%02d".format(left / 60, left % 60), style = MaterialTheme.typography.labelMedium.copy(fontFeatureSettings = "tnum"), color = ink,
            modifier = Modifier.alpha(if (seconds > 0) 1f else 0f))
    }
}

/** Painted stand-ins for photos with no picture to read (previews and tests). [art] 0 is a server's photo with no picture to read: a quiet tile. */
@Composable
fun PhotoArt(art: Int, modifier: Modifier = Modifier) {
    // The server's messages carry art 0: falling through to the painted desk would show it for every photo the server gave no picture for.
    if (art == 0) { Box(modifier.background(MaterialTheme.colorScheme.surfaceContainerHighest)); return }
    Canvas(modifier) {
        val w = size.width
        val h = size.height
        when (art) {
            1 -> { // a garden at evening
                drawRect(Brush.verticalGradient(listOf(Color(0xFFFFD8A8), Color(0xFFFF9E7A))))
                drawCircle(Color(0xFFFFF1C9), h * 0.12f, Offset(w * 0.72f, h * 0.3f))
                drawPath(hill(w, h, 0.62f, 0.5f), Color(0xFF6E9F57))
                drawPath(hill(w, h, 0.74f, 0.3f), Color(0xFF3F7440))
                listOf(0.12f to Color(0xFFE5484D), 0.28f to Color(0xFFFFB13B), 0.47f to Color(0xFFE5484D),
                    0.63f to Color(0xFFFFE066), 0.85f to Color(0xFFFF7A59)).forEachIndexed { i, (x, c) ->
                    drawCircle(c, h * 0.045f, Offset(w * x, h * (0.84f + (i % 2) * 0.06f)))
                }
            }
            2 -> { // a warm room with lanterns
                drawRect(Brush.verticalGradient(listOf(Color(0xFF2A1A2E), Color(0xFF5B2D46))))
                listOf(0.18f, 0.42f, 0.66f, 0.88f).forEachIndexed { i, x ->
                    val y = h * (0.28f + (i % 2) * 0.12f)
                    drawCircle(Brush.radialGradient(listOf(Color(0x99FFC46B), Color.Transparent), Offset(w * x, y), h * 0.3f),
                        h * 0.3f, Offset(w * x, y))
                    drawCircle(Color(0xFFFFD58A), h * 0.06f, Offset(w * x, y))
                }
                drawRect(Color(0xFF1A1018), Offset(0f, h * 0.78f), Size(w, h * 0.22f))
            }
            3 -> { // shoes on a bright floor
                drawRect(Brush.linearGradient(listOf(Color(0xFFDDEBF5), Color(0xFFB9D3E6))))
                drawRoundRect(Color(0xFFE85D4A), Offset(w * 0.16f, h * 0.48f), Size(w * 0.34f, h * 0.2f), CornerRadius(h * 0.1f))
                drawRoundRect(Color(0xFFE85D4A), Offset(w * 0.52f, h * 0.56f), Size(w * 0.34f, h * 0.2f), CornerRadius(h * 0.1f))
                drawRect(Color(0xFF2E3440), Offset(w * 0.16f, h * 0.64f), Size(w * 0.34f, h * 0.04f))
                drawRect(Color(0xFF2E3440), Offset(w * 0.52f, h * 0.72f), Size(w * 0.34f, h * 0.04f))
            }
            else -> { // a desk by a window
                drawRect(Color(0xFFEDE6DA))
                drawRect(Color(0xFFCFE3F0), Offset(w * 0.08f, h * 0.08f), Size(w * 0.36f, h * 0.5f))
                drawRect(Color(0xFF8C6E54), Offset(0f, h * 0.72f), Size(w, h * 0.06f))
                drawRoundRect(Color(0xFF2E3440), Offset(w * 0.5f, h * 0.28f), Size(w * 0.36f, h * 0.36f), CornerRadius(8f))
                drawCircle(Color(0xFF5B8C5A), h * 0.12f, Offset(w * 0.24f, h * 0.62f))
            }
        }
    }
}

private fun hill(w: Float, h: Float, top: Float, peak: Float) = Path().apply {
    moveTo(0f, h * (top + 0.08f))
    quadraticTo(w * peak, h * (top - 0.14f), w, h * (top + 0.04f))
    lineTo(w, h); lineTo(0f, h); close()
}

/**
 * Reactions on the bubble's lower edge, each in its own round badge, a pill with its count when several people chose it, as Google Messages draws them
 * and as the PC does. Only a change
 * moves: one added (by you or anybody) springs in on Material's expressive spring and makes room as it does, one taken away shrinks out, and a count going
 * up bumps it. What was there when the row was drawn just sits, so opening a conversation or scrolling a message into view animates nothing, and neither does
 * the server's page replacing the copy kept on the phone ([live] stays false until the conversation is the server's own). While [held] (the message is up
 * in the long-press menu and its place here is empty) a change waits, and plays as the message lands back. One this person just made here ([OwnReactions])
 * bursts as it lands, six sparks flying out, as on the PC.
 */
@Composable
fun ReactionChips(messageId: String, reactions: List<String>, modifier: Modifier = Modifier, live: Boolean = true, held: Boolean = false, onTap: (() -> Unit)? = null) {
    val counts = reactions.groupingBy { it }.eachCount()
    val motion = MaterialTheme.motionScheme
    val badge = BubbleColours.reactionBadge
    // Every reaction shown since the row was drawn, in the order they came, with its last count: one taken away stays here while it shrinks out.
    val order = remember(messageId) { ArrayList(counts.keys) }
    val last = remember(messageId) { HashMap(counts) }
    // A change animates only when the conversation was already the server's own before it: not the page that replaces the cached copy.
    val wasLive = remember(messageId) { booleanArrayOf(live) }
    val animate = live && wasLive[0]
    // What the row had when first drawn: shown as it is, not sprung in, or a conversation held up to date would spring every reaction on each opening.
    val firstDrawn = remember(messageId) { counts.keys.toSet() }
    val shown = (if (animate) order else order.filter { it in counts }) + counts.keys.filter { it !in order }
    SideEffect {
        wasLive[0] = live
        if (!animate) order.retainAll(counts.keys)
        counts.keys.forEach { if (it !in order) order.add(it) }
        last.putAll(counts)
    }
    // A tap anywhere on them, not on one: the sheet it opens lists them all, as Google Messages' does.
    Row(if (onTap != null && reactions.isNotEmpty()) modifier.clickable(onClickLabel = "See who reacted", onClick = onTap) else modifier) {
        shown.forEach { emoji -> key(emoji) {
            val present = emoji in counts
            // New since the row was drawn: it starts out of sight and springs in. Already there, it is simply shown.
            val visible = remember { MutableTransitionState(!animate || emoji in firstDrawn) }
            SideEffect { if (!held) visible.targetState = present }
            AnimatedVisibility(
                visibleState = visible,
                // Unclipped, so a burst shows while it grows.
                enter = scaleIn(motion.fastSpatialSpec(), initialScale = 0f) + expandIn(motion.fastSpatialSpec(), expandFrom = Alignment.Center, clip = false) +
                    fadeIn(motion.fastEffectsSpec()),
                exit = scaleOut(motion.defaultEffectsSpec(), targetScale = 0f) + shrinkOut(motion.defaultEffectsSpec(), shrinkTowards = Alignment.Center, clip = false) +
                    fadeOut(motion.defaultEffectsSpec()),
            ) {
                val count = counts[emoji] ?: last[emoji] ?: 1
                val bump = remember { Animatable(1f) }
                val burst = remember { Animatable(1f) }
                // Nothing yet for one arriving now, so its arrival counts as a change; one drawn with the row starts at its count.
                // The content is recreated after a badge exits. Even an emoji present at the first draw is a new arrival when added again.
                val seen = remember { intArrayOf(if (animate && !visible.currentState) 0 else count) }
                LaunchedEffect(count, held) {
                    if (held) return@LaunchedEffect
                    if (count > seen[0] && animate) {
                        if (OwnReactions.take(messageId, emoji)) launch { burst.snapTo(0f); burst.animateTo(1f, tween(BURST_MILLIS, easing = FastOutSlowInEasing)) }
                        if (seen[0] > 0) {
                            bump.animateTo(1.2f, motion.fastSpatialSpec())
                            bump.animateTo(1f, motion.fastSpatialSpec())
                        }
                    }
                    seen[0] = count
                }
                // A filled circle the size of Google Messages' (26 dp), its emoji's glyph 14 dp across as Google's is, centred in it with
                // 6 dp all round. A count widens it to a pill, in the thread's quiet ink, keeping about 6 dp at
                // either end (Noto's emoji has 1 dp of its own each side). 2 dp of air each side. The sparks draw over it and are not clipped to it.
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.Center,
                    modifier = Modifier
                        .padding(horizontal = 2.dp)
                        .graphicsLayer { scaleX = bump.value; scaleY = bump.value }
                        .sparks { burst.value }
                        .background(badge, CircleShape)
                        .defaultMinSize(minWidth = BadgeSize, minHeight = BadgeSize)
                        .padding(start = if (count > 1) 5.dp else 0.dp, end = if (count > 1) 6.dp else 0.dp)
                        .testTag("reaction"),
                ) {
                    Text(emoji, fontSize = 19.sp, lineHeight = 24.sp)
                    if (count > 1) Text("$count", style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        } }
    }
}

/**
 * Reactions this person just made from this phone, by message and emoji: what tells ReactionChips their arrival from anybody else's, to burst it. Kept
 * [OWN_REACTION_MILLIS], well past the server's answer, and taken once, so a mark left by a reaction taken back never bursts someone else's later.
 */
internal object OwnReactions {
    private val made = HashMap<String, Long>()
    fun mark(messageId: String, emoji: String) = synchronized(made) { made["$messageId $emoji"] = android.os.SystemClock.uptimeMillis() }
    fun take(messageId: String, emoji: String): Boolean = synchronized(made) {
        val at = made.remove("$messageId $emoji") ?: return false
        android.os.SystemClock.uptimeMillis() - at < OWN_REACTION_MILLIS
    }
}

private const val OWN_REACTION_MILLIS = 10_000L
/** A reply's quote whose original is not loaded, in the PC's words. */
const val QUOTE_NOT_HERE = "Earlier message isn’t loaded"

/** How far a bubble gives under a double tap's like. */
private const val LIKE_PRESS = 0.94f
private const val BURST_MILLIS = 500
private val BadgeSize = 26.dp
private val SparkTravel = 16.dp
private val SparkSize = 4.dp
private val Sparks = listOf(Color(0xFFFFD54F), Color(0xFFFF8A65), Color(0xFF81D4FA), Color(0xFFCE93D8), Color(0xFFA5D6A7), Color(0xFFFFF59D))

/** Six sparks flying out of the middle, fading as they go, while [progress] runs from 0 to 1 (at 1, none). Read as it draws. */
private fun Modifier.sparks(progress: () -> Float) = drawWithContent {
    drawContent()
    val p = progress()
    if (p >= 1f) return@drawWithContent
    val travel = SparkTravel.toPx() * p
    Sparks.forEachIndexed { i, colour ->
        val angle = i * 2.0 * Math.PI / Sparks.size
        drawCircle(colour.copy(alpha = 1f - p), SparkSize.toPx() / 2, center + Offset((kotlin.math.cos(angle) * travel).toFloat(), (kotlin.math.sin(angle) * travel).toFloat()))
    }
}

/**
 * Three dots in a wave, as Google Messages' typing bubble moves them: each rises and falls on an eased curve, a little behind the one before, and
 * brightens as it rises, so the bubble never stands still. One clock for all three, read only as the dots draw, so a frame composes nothing.
 */
@Composable
fun TypingDots(colour: Color, modifier: Modifier = Modifier) {
    val transition = rememberInfiniteTransition(label = "typing")
    // Linear on purpose: the easing is the wave's own shape below, so the three stay evenly apart through the whole cycle.
    val phase = transition.animateFloat(0f, 1f, infiniteRepeatable(tween(TYPING_CYCLE_MILLIS, easing = LinearEasing), RepeatMode.Restart), label = "wave")
    Surface(color = MaterialTheme.colorScheme.surfaceContainerHigh, shape = RoundedCornerShape(Grid.bubble), modifier = modifier) {
        // The dots alone, for Hermes too: the tool it is using is the server's detail for mlink, never words in the app.
        Canvas(Modifier.padding(horizontal = Grid.bubblePadH, vertical = 16.dp).size(width = TypingDot * 3 + TypingGap * 2, height = TypingDot)) {
            val r = TypingDot.toPx() / 2
            val step = (TypingDot + TypingGap).toPx()
            val rise = TypingRise.toPx()
            for (i in 0..2) {
                val lift = typingLift(phase.value - i * TYPING_STAGGER)
                drawCircle(colour.copy(alpha = colour.alpha * (0.4f + 0.6f * lift)), r, Offset(r + i * step, r - rise * lift))
            }
        }
    }
}

/**
 * Where a dot is in its rise at [t] of the cycle: up and back down on a cosine over the first [TYPING_ACTIVE] of it (eased out of rest and into it,
 * with no corner at the top), then a short rest before the next wave.
 */
private fun typingLift(t: Float): Float {
    val at = ((t % 1f) + 1f) % 1f
    if (at >= TYPING_ACTIVE) return 0f
    return (1f - kotlin.math.cos(2f * Math.PI.toFloat() * at / TYPING_ACTIVE)) / 2f
}

private const val TYPING_CYCLE_MILLIS = 1300
private const val TYPING_ACTIVE = 0.62f
private const val TYPING_STAGGER = 0.13f
private val TypingDot = 8.dp
private val TypingGap = 5.dp
private val TypingRise = 5.dp

/** Links in a message's words, underlined in its ink and opened on a tap (the rest of the bubble keeps its long press). */
private fun linked(text: String, ink: Color): AnnotatedString {
    val links = SharedLinks.inText(text)
    if (links.isEmpty()) return AnnotatedString(text)
    return buildAnnotatedString {
        var at = 0
        for (link in links) {
            append(text, at, link.start)
            withLink(LinkAnnotation.Url(link.target, TextLinkStyles(SpanStyle(color = ink, textDecoration = TextDecoration.Underline)))) {
                append(text, link.start, link.end)
            }
            at = link.end
        }
        append(text, at, text.length)
    }
}

/** An address as written ("example.com/x") made one a browser opens. */
fun webAddress(address: String): String =
    if (address.startsWith("http://", ignoreCase = true) || address.startsWith("https://", ignoreCase = true)) address else "https://$address"

/**
 * A file that is not a picture, a clip or a recording: its kind of icon, name and size. A tap reads it from the server the first time (as the service hands
 * it over) and opens it in whichever app on the phone takes its type, through the app's own FileProvider.
 */
@Composable
private fun FileCard(body: Body.File, fill: Color, outgoing: Boolean, ink: Color, shape: Shape, maxWidth: Dp, onLongPress: (() -> Unit)?, tag: Modifier) {
    val files = LocalMediaFiles.current
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var opening by remember { mutableStateOf(false) }
    var note by remember { mutableStateOf<String?>(null) }
    // A contact card shows as one, by name; a tap opens it in the phone's Contacts, which shows it and offers to save it. The name is the card's own, read
    // from the file as the PC's card reads it, and the file's name until then (SharedContact.shownName).
    val card = !body.deleted && SharedContact.isCard(body.name, body.media?.attachment?.mimeType)
    val cardName by androidx.compose.runtime.produceState(body.media?.key?.takeIf { card }?.let(SharedContact.Names::known), card, body.media?.key, files) {
        val media = body.media
        if (!card || value != null || media == null || files == null || (media.attachment.size ?: 0) > SharedContact.READ_LIMIT) return@produceState
        val name = runCatching {
            files(media)?.let { file ->
                kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
                    if (file.length() in 1..SharedContact.READ_LIMIT) SharedContact.nameIn(file.readText(Charsets.UTF_8)) else null
                }
            }
        }.getOrNull()
        if (name != null) { SharedContact.Names.keep(media.key, name); value = name }
    }
    Surface(
        color = Color.Transparent, contentColor = ink, shape = shape,
        modifier = Modifier.widthIn(max = minOf(maxWidth, Grid.photo)).clip(shape).background(BubbleColours.paint(fill, outgoing, LocalDark.current)).then(tag).then(if (onLongPress == null) Modifier else Modifier.combinedClickable(
            onClick = {
                val media = body.media
                if (opening || media == null || files == null) return@combinedClickable
                opening = true; note = null
                scope.launch {
                    val file = files(media)
                    opening = false
                    if (file == null) { note = "Couldn't get this file. Try again when Message Link Server is connected."; return@launch }
                    val uri = androidx.core.content.FileProvider.getUriForFile(context, context.packageName + ".files", file)
                    // A card known only by its ending is offered to the Contacts app by the type it takes; any other file sent with a type that says
                    // nothing (application/octet-stream) by the type its ending names, so the app that takes a zip or a PDF is the one offered.
                    val type = if (card && !SharedContact.isCard(null, media.attachment.mimeType)) "text/x-vcard"
                        else com.wrenchware.messages.live.MediaFiles.viewTypeOf(media, file)
                    val view = android.content.Intent(android.content.Intent.ACTION_VIEW)
                        .setDataAndType(uri, type ?: "application/octet-stream")
                        .addFlags(android.content.Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    try {
                        context.startActivity(android.content.Intent.createChooser(view, null).addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
                    } catch (e: android.content.ActivityNotFoundException) {
                        note = "No app on this phone opens this kind of file."
                    }
                }
            },
            onLongClick = onLongPress,
        )),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = 12.dp, end = Grid.bubblePadH, top = 10.dp, bottom = 10.dp)) {
            Surface(shape = CircleShape, color = ink.copy(alpha = 0.14f), modifier = Modifier.size(40.dp)) {
                Box(contentAlignment = Alignment.Center) {
                    if (opening) CircularProgressIndicator(color = ink, strokeWidth = 2.dp, modifier = Modifier.size(20.dp))
                    else Icon(if (card) Symbols.Person else Symbols.InsertDriveFile, null, tint = if (body.deleted) ink.copy(alpha = 0.4f) else ink)
                }
            }
            Spacer(Modifier.width(12.dp))
            Column(Modifier.weight(1f, fill = false)) {
                // A name that is only the service's identifier says what sort of file it is ("ZIP file"), as on the PC.
                val shown = body.media?.attachment?.let { com.wrenchware.messages.live.MediaFiles.shownOf(it.name, it.mimeType) }
                    ?: com.wrenchware.messages.live.MediaFiles.shownOf(body.name, null)
                val placeholder = com.wrenchware.messages.live.ReceivedNames.isPlaceholder(body.media?.attachment?.name ?: body.name)
                Text(if (card) cardName ?: if (placeholder) "Contact" else SharedContact.shownName(body.name) else shown, style = MaterialTheme.typography.bodyLarge, color = ink, maxLines = 2, overflow = TextOverflow.Ellipsis)
                Text(if (body.deleted) FILE_DELETED else note ?: if (card) "Contact" else body.size?.let { sizeWords(it) } ?: "File", style = MaterialTheme.typography.labelMedium, color = ink.copy(alpha = 0.75f))
            }
        }
    }
}
