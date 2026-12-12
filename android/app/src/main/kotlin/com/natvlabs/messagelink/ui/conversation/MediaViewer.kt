package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.os.Environment
import android.provider.MediaStore
import androidx.activity.BackEventCompat
import androidx.activity.compose.PredictiveBackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.Crossfade
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.ui.graphics.BlurEffect
import androidx.compose.ui.graphics.TileMode
import androidx.compose.ui.layout.layout
import com.natvlabs.messagelink.ui.common.RemotePicture
import com.natvlabs.messagelink.ui.common.moves
import kotlin.math.roundToInt
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.Image
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.background
import androidx.compose.animation.core.FiniteAnimationSpec
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.VectorConverter
import androidx.compose.animation.core.animate
import androidx.compose.animation.core.exponentialDecay
import androidx.compose.animation.core.spring
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculateCentroid
import androidx.compose.foundation.gestures.calculateCentroidSize
import androidx.compose.foundation.gestures.calculatePan
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.navigationBarsIgnoringVisibility
import androidx.compose.foundation.layout.statusBarsIgnoringVisibility
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.runtime.Stable
import androidx.compose.ui.input.pointer.positionChange
import androidx.compose.ui.input.pointer.positionChanged
import androidx.compose.ui.input.pointer.util.VelocityTracker
import androidx.compose.ui.input.pointer.util.addPointerInputChange
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlin.math.sign
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.clickable
import androidx.compose.ui.draw.clip
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.customActions
import androidx.compose.ui.semantics.CustomAccessibilityAction
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.unit.sp
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.ui.common.Menu
import com.natvlabs.messagelink.ui.common.MenuAction
import androidx.compose.material3.LoadingIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.isSpecified
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.core.content.FileProvider
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.ui.common.LocalPictures
import com.natvlabs.messagelink.ui.common.Tip
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.dayName
import com.natvlabs.messagelink.ui.common.scheduledWords
import com.natvlabs.messagelink.ui.common.DecodedPictures
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.math.abs

/**
 * The photos and clips the viewer pages through, in the thread's order: those sent, then those of messages kept to send later, which the thread
 * draws below them. A kept one is not a message on its service yet: it takes no reaction, delete, star or details.
 */
internal class ViewerPhotos(val all: List<Message>, private val rows: Map<String, Message>) {
    /** The message kept to send later that [message] goes with; null for one sent. */
    fun keptIn(message: Message): Message? = rows[message.id]
    fun kept(message: Message) = message.id in rows

    /**
     * Where to go on to once an earlier page has come while [id] was the first photo: the sent photo just before it, or -1 for none yet. Only an earlier
     * page's photo counts: a message kept for sooner, scheduled meanwhile, also comes before a kept one.
     */
    fun earlierThan(id: String): Int {
        val at = all.indexOfFirst { it.id == id }
        return if (at <= 0) -1 else all.subList(0, at).indexOfLast { !kept(it) }
    }
}

internal fun viewerPhotos(chat: Chat): ViewerPhotos {
    val sent = chat.messages.filter { it.scheduledFor == null && it.body is Body.Photo }
    val kept = chat.messages.filter { it.scheduledFor != null }.flatMap { row -> row.scheduledFiles.filter { it.body is Body.Photo }.map { it to row } }
    return ViewerPhotos(sent + kept.map { it.first }, kept.associate { (photo, row) -> photo.id to row })
}

/**
 * Every photo and clip of the conversation, full screen, from the one tapped: swipe between them, pinch or double tap to zoom (at the point tapped), drag
 * the photo away (it follows the finger, and the conversation shows through as it goes) to put it away, tap to hide the chrome and the system's bars. A
 * clip plays here; Save puts the original in the phone's Pictures (or Movies) under Message Link, and Share hands it to another app.
 */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun MediaViewer(
    store: InboxStore, chat: Chat, startId: String, onClose: () -> Unit,
    /** Where a photo is on the screen (the thread's, or a tile in the Details sheet, a window of its own); null when it is not to be seen. */
    placeOf: (String) -> androidx.compose.ui.geometry.Rect? = { null },
    /** The photo on show, as it changes: the thread keeps its place empty. */
    onShowing: (String) -> Unit = {},
    /** Reactions, Delete and View details, through the thread; null offers none of them. */
    actions: ViewerActions? = null,
) {
    val photos = remember(chat.messages) { viewerPhotos(chat) }
    val items = photos.all
    if (items.isEmpty()) { onClose(); return }
    // Its whole photographs are let go of as it closes; the conversation's copies stay for the conversation.
    DisposableEffect(Unit) { onDispose { DecodedPictures.releaseWhole() } }
    val first = remember { FirstRead() }
    val snackbars = remember { SnackbarHostState() }
    Dialog(onDismissRequest = onClose, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        // The viewer's own window: no dim of the dialog's, so what shows behind as the backdrop fades is the conversation itself; and the system's bars,
        // which go with the chrome.
        val view = LocalView.current
        val window = remember(view) { (view.parent as? DialogWindowProvider)?.window }
        LaunchedEffect(window) { window?.setDimAmount(0f) }
        // The viewer grows out of the photo tapped and goes back into the one on show, where it is on the screen, as Google
        // Messages' viewer does. [opened] runs from the photo in the thread (0) to the viewer (1).
        var openId by rememberSaveable(startId) { mutableStateOf(startId) }
        // Restoring an open viewer must not replay the entrance from the originally tapped (possibly different) photo.
        var entered by rememberSaveable(startId) { mutableStateOf(false) }
        val opened = remember { Animatable(if (entered) 1f else 0f) }
        var from by remember { mutableStateOf(placeOf(openId)) }
        // Where the viewer's own window is on the screen, to draw [from] in.
        var origin by remember { mutableStateOf(Offset.Zero) }
        var closing by remember { mutableStateOf(false) }
        LaunchedEffect(Unit) { entered = true; opened.animateTo(1f, spring(Spring.DampingRatioNoBouncy, 380f)) }
        val pager = rememberPagerState(items.indexOfFirst { it.id == openId }.coerceAtLeast(0)) { items.size }
        // The photo open is followed by its id, not its place: older history coming in puts photos before it, and one deleted elsewhere takes its place
        // away. The pager is moved back to it; with it gone, the viewer closes.
        LaunchedEffect(items, pager) {
            val at = items.indexOfFirst { it.id == openId }
            if (at < 0) { onClose(); return@LaunchedEffect }
            if (at != pager.currentPage) pager.scrollToPage(at)
            snapshotFlow { pager.currentPage }.collect { page -> items.getOrNull(page)?.let { openId = it.id } }
        }
        var chrome by rememberSaveable(startId) { mutableStateOf(true) }
        // The chrome goes after a while untouched, as the PC's viewer's does (3 s), unless a menu or a message is up; TalkBack's own timeout (Android's
        // recommended one) keeps it for as long as the person needs.
        var touched by remember { mutableIntStateOf(0) }
        var menuOpen by remember { mutableStateOf(false) }
        val accessibility = androidx.compose.ui.platform.LocalAccessibilityManager.current
        val idleMs = remember(accessibility) { accessibility?.calculateRecommendedTimeoutMillis(IdleMs, containsIcons = true, containsControls = true) ?: IdleMs }
        val snackbarUp = snackbars.currentSnackbarData != null
        LaunchedEffect(chrome, touched, menuOpen, snackbarUp) {
            if (chrome && !menuOpen && !snackbarUp && idleMs < Long.MAX_VALUE) { delay(idleMs); chrome = false }
        }
        // With the chrome away the photo goes edge to edge on black: the card's margins, corners and blurred backdrop come
        // back with the chrome.
        val going by animateFloatAsState(if (chrome) 0f else 1f, MaterialTheme.motionScheme.defaultSpatialSpec(), label = "full")
        // The spring overshoots, and a margin or a corner below nothing cannot be drawn.
        val full = going.coerceIn(0f, 1f)
        // As a card the photo fits between the bar and the reactions, as Google Messages' does; drawn the screen's full
        // height, a tall one would run under both. Full, it has the whole screen.
        val density = LocalDensity.current
        val chromeTop = with(density) { WindowInsets.statusBarsIgnoringVisibility.getTop(this).toDp() } + ChromeTop
        val chromeBottom = with(density) { WindowInsets.navigationBarsIgnoringVisibility.getBottom(this).toDp() } + ChromeBottom
        // A single tap hides the bar, the toolbar and the system's bars together, as Google Messages' viewer does; a swipe from the edge brings the system's
        // back for a moment.
        LaunchedEffect(window, chrome) {
            val controller = WindowCompat.getInsetsController(window ?: return@LaunchedEffect, view)
            controller.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            if (chrome) controller.show(WindowInsetsCompat.Type.systemBars()) else controller.hide(WindowInsetsCompat.Type.systemBars())
        }
        // The photo on show zoomed in: its drags pan it, and the pager holds still (rather than moving and snapping back) until it is zoomed out.
        var zoomed by remember { mutableStateOf(false) }
        // A drag to put the viewer away: the photo follows the finger, shrinking a little, while the backdrop fades.
        val drag = remember { AwayDrag() }
        val scope = rememberCoroutineScope()
        val springBack = MaterialTheme.motionScheme.defaultSpatialSpec<Float>()
        // Past the first photo read, earlier pages of the conversation, as the PC's viewer reads them, and only on a swipe there (nothing is read ahead by
        // itself): page after page until one brings a photo, at most [EarlierPages] a swipe, and the viewer then goes on to it.
        val latest by rememberUpdatedState(chat)
        var earlier by remember { mutableStateOf(false) }
        fun pastFirst() {
            if (earlier || closing) return
            if (!latest.olderAvailable) { scope.launch { snackbars.showSnackbar(NoEarlier) }; return }
            earlier = true
            val from = openId
            scope.launch {
                try {
                    repeat(EarlierPages) {
                        val before = latest.messages.size
                        store.loadOlder(latest.id)
                        // A page that did not come (the read failed) ends it, rather than asking again and again.
                        val came = withTimeoutOrNull(EarlierWaitMs) { snapshotFlow { latest.messages.size != before || !latest.olderAvailable }.first { it } }
                        if (came == null) { snackbars.showSnackbar("Earlier photos couldn't be loaded. Try again."); return@launch }
                        val now = viewerPhotos(latest)
                        val at = now.all.indexOfFirst { it.id == from }
                        if (at < 0) return@launch
                        val to = now.earlierThan(from)
                        if (to >= 0) {
                            // Once the pager has the new photos and is back on this one (the effect above); moved on meanwhile, it stays where it was taken.
                            snapshotFlow { pager.pageCount > at }.first { it }
                            if (withTimeoutOrNull(EarlierWaitMs) { snapshotFlow { pager.currentPage == at || openId != from }.first { it } } == null || openId != from) return@launch
                            pager.animateScrollToPage(to)
                            return@launch
                        }
                        if (!latest.olderAvailable) { snackbars.showSnackbar(NoEarlier); return@launch }
                    }
                } finally {
                    earlier = false
                }
            }
        }
        val rtl = androidx.compose.ui.platform.LocalLayoutDirection.current == androidx.compose.ui.unit.LayoutDirection.Rtl
        // A zoomed photo pushed on past its side (Zoomable's onEdge, -1 leftwards on the screen): the photo beside it, or earlier ones past the first.
        val onEdge = { toward: Int ->
            val to = pager.currentPage + if (rtl) toward else -toward
            if (to < 0) pastFirst() else if (to < items.size) scope.launch { pager.animateScrollToPage(to) }
            Unit
        }
        // Back follows the gesture (the dialog's own back dispatcher, which hands on its progress): the photo shrinks, rounds its corners and leans away
        // from the edge it is swiped from, moving with the finger, while the black thins; letting go closes the viewer, and a gesture given up puts it back.
        val back = remember { Animatable(0f) }
        val backDy = remember { Animatable(0f) }
        var backEdge by remember { mutableIntStateOf(BackEventCompat.EDGE_LEFT) }
        // Where a back gesture had taken the photo when it was let go: it goes from there into the thread on the closing's
        // one timeline. Sprung back to rest on a timeline of its own while the closing shrinks it, the photo would grow a
        // little before it shrank.
        var settle by remember { mutableStateOf<Offset?>(null) }
        val backNow = { settle?.let { it.x * opened.value } ?: back.value }
        val backDyNow = { settle?.let { it.y * opened.value } ?: backDy.value }
        // Back into the photo on show where it sits in the thread (or, scrolled away, shrinking where it is as it fades),
        // then gone at once: the dialog's own fade on top would fade it out a second time.
        fun close() {
            if (closing) return
            closing = true
            from = items.getOrNull(pager.currentPage)?.let { placeOf(it.id) }
            settle = Offset(back.value, backDy.value)
            scope.launch {
                opened.animateTo(0f, spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMediumLow))
                window?.setWindowAnimations(0)
                onClose()
            }
        }
        PredictiveBackHandler { events ->
            var startY = Float.NaN
            try {
                events.collect { event ->
                    if (startY.isNaN()) startY = event.touchY
                    backEdge = event.swipeEdge
                    backDy.snapTo(event.touchY - startY)
                    back.snapTo(event.progress)
                }
                close()
            } catch (cancelled: CancellationException) {
                scope.launch { launch { backDy.animateTo(0f) }; back.animateTo(0f) }
                throw cancelled
            }
        }
        // The photo on show in the thread is put away while the viewer is open, so the one closing lands in its place rather than over a copy of it.
        LaunchedEffect(openId) { onShowing(openId) }
        val shown = items.getOrNull(pager.currentPage) ?: items.last()
        Box(Modifier.fillMaxSize().onSizeChanged { drag.height = it.height.toFloat() }.onGloballyPositioned { origin = it.localToScreen(Offset.Zero) }.touches { touched++ }
            .pastFirst(rtl, enabled = { pager.currentPage == 0 && !zoomed && !drag.active && !closing && (items.firstOrNull()?.body as? Body.Photo)?.video != true }) { pastFirst() }.testTag("viewer")) {
            // The photo on show, blurred and darkened, behind everything, black over it as the photo goes full; it thins as the photo is dragged away or a
            // back gesture goes.
            Box(Modifier.fillMaxSize().graphicsLayer {
                alpha = (1f - drag.progress) * (1f - backNow() / 2) * opened.value.coerceIn(0f, 1f)
            }) {
                Backdrop(shown.body as Body.Photo, Modifier.fillMaxSize())
                Box(Modifier.fillMaxSize().graphicsLayer { alpha = full }.background(Color.Black))
            }
            Box(Modifier.fillMaxSize().graphicsLayer {
                openFrom(from?.translate(-origin), opened.value, (shown.body as Body.Photo).aspect, PeekPadding.toPx() * (1f - full), Grid.bubble.toPx(),
                    chromeTop.toPx() * (1f - full), chromeBottom.toPx() * (1f - full))
            }) {
            // Google Messages' viewer (2025): the photo does not fill the screen, and slivers of the one before and the one after show at the sides.
            HorizontalPager(
                // The neighbours already show as slivers, so nothing past them is laid out (each page reads its whole photo).
                pager, beyondViewportPageCount = 0, key = { items[it].id },
                contentPadding = PaddingValues(
                    start = PeekPadding * (1f - full), end = PeekPadding * (1f - full), top = chromeTop * (1f - full), bottom = chromeBottom * (1f - full),
                ),
                pageSpacing = PeekGap,
                userScrollEnabled = !zoomed && !drag.active,
                modifier = Modifier.fillMaxSize().graphicsLayer {
                    val p = backNow()
                    if (p > 0f) {
                        scaleX = 1f - 0.15f * p
                        scaleY = 1f - 0.15f * p
                        translationX = (if (backEdge == BackEventCompat.EDGE_RIGHT) -1f else 1f) * p * 32.dp.toPx()
                        translationY = backDyNow() * 0.3f
                        shape = RoundedCornerShape(28.dp * p)
                        clip = true
                    }
                },
            ) { page ->
                val message = items[page]
                val body = message.body as Body.Photo
                val active = pager.currentPage == page
                // Read through these by the drag, which keeps the lambdas it was first given: a page keyed by its photo
                // moves when older photos come in before it, and a stale index lets the wrong page be dragged away, or none.
                val pageNow by rememberUpdatedState(page)
                val closeNow by rememberUpdatedState(onClose)
                Box(
                    Modifier
                        .fillMaxSize()
                        // Outside the layer that moves, so the finger is measured against the screen rather than against the photo it is moving.
                        // Read when a finger comes down, so from the pager and the zoom as they are then.
                        .awayDrag(drag, enabled = { pager.currentPage == pageNow && !zoomed }, scope = scope, springBack = springBack, onAway = { closeNow() })
                        .graphicsLayer {
                            if (active) {
                                translationX = drag.offset.x
                                translationY = drag.offset.y
                                val s = 1f - 0.2f * drag.progress
                                scaleX = s; scaleY = s
                            } else alpha = opened.value.coerceIn(0f, 1f)
                        },
                    contentAlignment = Alignment.Center,
                ) {
                    // How far this page is from the one on show (-1 the next, 1 the one before): the photos either side lean in to the edge nearest it,
                    // so a narrow one still shows its sliver.
                    val lean = { ((pager.currentPage - page) + pager.currentPageOffsetFraction).coerceIn(-1f, 1f) }
                    // Zooming in puts the chrome away, as a tap would.
                    val onZoomed = { z: Boolean -> zoomed = z; if (z) chrome = false }
                    val card = { 1f - full }
                    if (body.video && body.picture != null) Clip(store, body, active = active, lean = lean, card = card, first = first, controls = chrome, onTap = { chrome = !chrome }, onZoomed = onZoomed, onEdge = onEdge)
                    else Zoomable(body, lean = lean, card = card, active = active, first = first, onTap = { chrome = !chrome }, onZoomed = onZoomed, onEdge = onEdge)
                }
            }
            }
            val body = shown.body as Body.Photo
            // A photo kept to send later has nothing on its service yet to react to, delete, star or look into.
            val acting = actions?.takeIf { !photos.kept(shown) }
            // What the photo on show offers, as the thread's long press asks it: the server's answer, nothing while it is asked or when it cannot say.
            // Clear another photo's permissions, but keep this photo's controls steady while a reaction or receipt refreshes its answer.
            var options by remember(shown.id) { mutableStateOf<MessageActionOptions?>(null) }
            LaunchedEffect(shown) { options = acting?.options?.invoke(shown)?.await() }
            val offered = offeredReactions(options)
            val chosen = options?.removeReactions.orEmpty().toSet()
            // Google Messages' viewer: Save and Delete on the bar, and the rest under More. Only what the server holds can be saved, shared or forwarded
            // (a painted stand-in is not); a delete is the thread's own, asked once more.
            val onSave = body.picture?.let { { scope.launch { snackbars.showSnackbar(save(store, shown, body)) }; Unit } }
            val deleteForMe = options?.canDeleteForMe == true
            val deleteForEveryone = options?.canDeleteForEveryone == true
            val onDelete = acting?.takeIf { deleteForMe || deleteForEveryone }?.let { a -> { a.delete(shown, !deleteForMe) } }
            val more = buildList {
                if (body.picture != null) {
                    add(MessageAction(Symbols.Forward, "Forward", "viewer.forward") {
                        scope.launch { forward(store, body, onForwarding = onClose)?.let { snackbars.showSnackbar(it) } }
                    })
                    add(MessageAction(Symbols.Share, "Share", "viewer.share") { scope.launch { share(store, body)?.let { snackbars.showSnackbar(it) } } })
                    if (!body.video) add(MessageAction(Symbols.ContentCopy, "Copy image", "viewer.copy") { scope.launch { copyImage(store, body)?.let { snackbars.showSnackbar(it) } } })
                }
                if (!photos.kept(shown)) starAction(store, chat.id, shown) { it() }?.let(::add)
                if (acting != null && deleteForMe && deleteForEveryone) add(MessageAction(Symbols.Delete, "Delete for everyone", "viewer.deleteAll") { acting.delete(shown, true) })
                acting?.let { a -> add(MessageAction(Symbols.Info, "View details", "viewer.info") { a.info(shown) }) }
            }
            // The chrome steps back as a back gesture goes, and fades quickly as the photo is dragged away.
            val fading = Modifier.graphicsLayer { alpha = (1f - backNow()) * (1f - drag.progress * 3f).coerceAtLeast(0f) * opened.value.coerceIn(0f, 1f) }
            AnimatedVisibility(chrome, fading.align(Alignment.TopCenter), enter = fadeIn(), exit = fadeOut()) {
                Top(shown, chat, photos.keptIn(shown), position = if (items.size > 1) "${pager.currentPage + 1} / ${items.size}" else null, onClose = { close() }, onSave = onSave,
                    onDelete = onDelete, more = more, menuOpen = menuOpen, onMenu = { menuOpen = it })
            }
            // The reactions the message takes, along the bottom as Google Messages has them; the person's own are shown chosen, and a tap takes one away.
            AnimatedVisibility(
                chrome && acting != null && offered.isNotEmpty(), fading.align(Alignment.BottomCenter),
                enter = slideInVertically(MaterialTheme.motionScheme.defaultSpatialSpec()) { it } + fadeIn(MaterialTheme.motionScheme.defaultEffectsSpec()),
                exit = slideOutVertically(MaterialTheme.motionScheme.fastSpatialSpec()) { it } + fadeOut(MaterialTheme.motionScheme.fastEffectsSpec()),
            ) {
                ReactionBar(offered, chosen) { emoji -> acting?.react(shown, emoji) }
            }
            // Earlier photos being read, at the side they come from.
            if (earlier) LoadingIndicator(color = Color.White, modifier = Modifier.align(Alignment.CenterStart).padding(start = 8.dp).testTag("viewer.earlier"))
            SnackbarHost(snackbars, Modifier.align(Alignment.BottomCenter).navigationBarsPadding().padding(bottom = 88.dp))
        }
    }
}

/**
 * What the viewer offers for the photo on show, through the thread's own: what the server says the message takes ([options], the long press's question),
 * a reaction, a delete (asked once more; true: for everyone) and its details.
 */
class ViewerActions(
    val options: (Message) -> kotlinx.coroutines.Deferred<MessageActionOptions?>,
    val react: (Message, String) -> Unit,
    val delete: (Message, Boolean) -> Unit,
    val info: (Message) -> Unit,
)

/** Google Messages' viewer bar: Close, who sent it and when, then Save, Delete and More. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun Top(
    message: Message, chat: Chat,
    /** The message kept to send later that [message] goes with, or null. */
    keptIn: Message?,
    position: String?, onClose: () -> Unit, onSave: (() -> Unit)?, onDelete: (() -> Unit)?, more: List<MessageAction>,
    menuOpen: Boolean, onMenu: (Boolean) -> Unit,
) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .fillMaxWidth()
            .background(Brush.verticalGradient(listOf(Color.Black.copy(alpha = 0.6f), Color.Transparent)))
            // Where the status bar is even while it is hidden, so the bar does not jump as both come back.
            .windowInsetsPadding(WindowInsets.statusBarsIgnoringVisibility)
            .padding(horizontal = 4.dp, vertical = 4.dp),
    ) {
        IconButton(onClick = onClose, Modifier.testTag("viewer.close")) { Icon(Symbols.Close, "Close", tint = Color.White) }
        Column(Modifier.weight(1f).padding(start = 4.dp)) {
            Text(
                if (message.outgoing) "You" else message.sender?.name ?: chat.title,
                style = MaterialTheme.typography.titleMedium, color = Color.White, maxLines = 1, overflow = TextOverflow.Ellipsis,
            )
            // One kept to send later says so, as its row in the thread does, rather than its time as if it had gone.
            Text(keptIn?.let(::scheduledWords) ?: "${dayName(message.time.toLocalDate())} · ${clockTime(message.time)}", style = MaterialTheme.typography.bodySmall, color = Color.White.copy(alpha = 0.8f))
        }
        // Where this one is among the conversation's photos, as the PC's viewer counts them.
        position?.let { Text(it, style = MaterialTheme.typography.labelLarge, color = Color.White.copy(alpha = 0.8f), modifier = Modifier.padding(horizontal = 8.dp).testTag("viewer.position")) }
        onSave?.let { save -> Tip("Save", above = false) { IconButton(onClick = save, Modifier.testTag("viewer.save")) { Icon(Symbols.Download, "Save", tint = Color.White) } } }
        onDelete?.let { delete -> Tip("Delete", above = false) { IconButton(onClick = delete, Modifier.testTag("viewer.delete")) { Icon(Symbols.Delete, "Delete", tint = Color.White) } } }
        if (more.isNotEmpty()) Box {
            Tip("More options", above = false) {
                IconButton(onClick = { onMenu(true) }, Modifier.testTag("viewer.more")) { Icon(Symbols.MoreVert, "More options", tint = Color.White) }
            }
            Menu(expanded = menuOpen, onDismiss = { onMenu(false) }) {
                more.forEachIndexed { i, action ->
                    MenuAction(action.label, i, more.size, onClick = { onMenu(false); action.onClick() }, leading = { Icon(action.icon, null) })
                }
            }
        }
    }
}

/** The reactions along the bottom, on the viewer's own dark: the person's own ringed, each answering a tap with a little jump. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun ReactionBar(offered: List<String>, chosen: Set<String>, onReact: (String) -> Unit) {
    val haptics = androidx.compose.ui.platform.LocalHapticFeedback.current
    val scope = rememberCoroutineScope()
    val motion = MaterialTheme.motionScheme
    Row(
        horizontalArrangement = Arrangement.spacedBy(4.dp),
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier
            .windowInsetsPadding(WindowInsets.navigationBarsIgnoringVisibility)
            .padding(bottom = 16.dp)
            .testTag("viewer.reactions"),
    ) {
        offered.forEach { emoji ->
            val mine = emoji in chosen
            val jump = remember { Animatable(1f) }
            Box(
                contentAlignment = Alignment.Center,
                modifier = Modifier
                    .size(52.dp)
                    .clip(androidx.compose.foundation.shape.CircleShape)
                    .background(if (mine) Color.White.copy(alpha = 0.22f) else Color.Transparent)
                    .clickable(role = Role.Button, onClickLabel = if (mine) "Take away" else "React") {
                        haptics.performHapticFeedback(androidx.compose.ui.hapticfeedback.HapticFeedbackType.SegmentTick)
                        scope.launch {
                            jump.animateTo(1.35f, spring(Spring.DampingRatioNoBouncy, Spring.StiffnessHigh))
                            jump.animateTo(1f, motion.fastSpatialSpec())
                        }
                        onReact(emoji)
                    }
                    .semantics { selected = mine },
            ) { Text(emoji, fontSize = 30.sp, modifier = Modifier.graphicsLayer { scaleX = jump.value; scaleY = jump.value }) }
        }
    }
}

/**
 * The drag that puts the viewer away: how far the photo has followed the finger, and whether a drag (or its flight away, or its spring back) is under way.
 * [progress] runs to 1 over a third of the screen's height; the backdrop fades and the photo shrinks by it.
 */
@Stable
private class AwayDrag {
    var offset by mutableStateOf(Offset.Zero)
    var active by mutableStateOf(false)
    /** Flying off: the viewer is closing, and nothing takes the photo back. */
    var leaving = false
    var height = 1f
    var settling: Job? = null
    val progress get() = (abs(offset.y) / (height / 3f)).coerceIn(0f, 1f)
}

/** How far, or how fast, a drag goes before letting go puts the viewer away rather than springing the photo back. */
private val AwayDistance = 120.dp
private val AwayVelocity = 900.dp

/**
 * Google Messages' drag to put the viewer away: once a single finger has moved more up or down than sideways (sideways is the pager's), the photo follows it
 * anywhere. Let go past [AwayDistance], or flung faster than [AwayVelocity] the way it is going, it flies on off the screen and the viewer closes; otherwise
 * it springs back. A photo zoomed in ([enabled] false), a pinch, or a move the photo has taken for itself, is left alone.
 */
private fun Modifier.awayDrag(
    drag: AwayDrag, enabled: () -> Boolean, scope: CoroutineScope, springBack: FiniteAnimationSpec<Float>, onAway: () -> Unit,
) = pointerInput(drag) {
    val far = AwayDistance.toPx()
    val fast = AwayVelocity.toPx()
    awaitEachGesture {
        val down = awaitFirstDown(requireUnconsumed = false)
        if (!enabled() || drag.leaving) return@awaitEachGesture
        val tracker = VelocityTracker()
        tracker.addPointerInputChange(down)
        var moved = Offset.Zero
        var dragging = false
        while (true) {
            val event = awaitPointerEvent()
            val change = event.changes.firstOrNull { it.id == down.id } ?: break
            if (!change.pressed) break
            if (!dragging) {
                if (event.changes.count { it.pressed } > 1 || change.isConsumed || !enabled()) break
                moved += change.positionChange()
                val slop = viewConfiguration.touchSlop
                if (abs(moved.y) > slop && abs(moved.y) > abs(moved.x)) {
                    // Caught again while springing back: from where it is now.
                    drag.settling?.cancel()
                    dragging = true
                    drag.active = true
                } else if (abs(moved.x) > slop) break
            }
            tracker.addPointerInputChange(change)
            if (dragging) {
                drag.offset += change.positionChange()
                change.consume()
            }
        }
        if (!dragging) return@awaitEachGesture
        val velocity = tracker.calculateVelocity()
        val from = drag.offset
        val away = abs(from.y) > far || (abs(velocity.y) > fast && sign(velocity.y) == sign(from.y))
        drag.settling = scope.launch {
            if (away) {
                // On the way it was going, at the speed it was let go, until it is off the screen.
                drag.leaving = true
                val target = sign(from.y.takeIf { it != 0f } ?: velocity.y) * drag.height
                animate(from.y, target, initialVelocity = velocity.y, animationSpec = spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMedium)) { y, _ ->
                    drag.offset = Offset(from.x, y)
                }
                onAway()
            } else {
                animate(1f, 0f, animationSpec = springBack) { f, _ -> drag.offset = from * f }
                drag.active = false
            }
        }
    }
}

/** How far past its side's edge a zoomed photo is pushed before the one beside it comes (of the page's width), and how much of the push it gives. */
private const val EdgeShare = 0.18f
private const val EdgeGive = 0.35f

/** Earlier pages read for one swipe past the first photo, each waited for at most [EarlierWaitMs]. */
private const val EarlierPages = 10
private const val EarlierWaitMs = 15_000L
private const val NoEarlier = "No earlier photos are available."

/** How far a finger goes past the first photo, towards earlier ones, before they are read. */
private val PastFirstDistance = 48.dp

/** Calls [onPast] once a single finger, with [enabled] when it came down, has gone [PastFirstDistance] towards the photos before (right; left right to left). */
private fun Modifier.pastFirst(rtl: Boolean, enabled: () -> Boolean, onPast: () -> Unit) = pointerInput(rtl) {
    val initial = androidx.compose.ui.input.pointer.PointerEventPass.Initial
    awaitEachGesture {
        val down = awaitFirstDown(requireUnconsumed = false, pass = initial)
        if (!enabled()) return@awaitEachGesture
        val toward = if (rtl) -1f else 1f
        var moved = Offset.Zero
        while (true) {
            val event = awaitPointerEvent(initial)
            val change = event.changes.firstOrNull { it.id == down.id } ?: break
            if (!change.pressed || event.changes.count { it.pressed } > 1) break
            moved += change.position - change.previousPosition
            if (abs(moved.y) > viewConfiguration.touchSlop && abs(moved.y) > abs(moved.x)) break
            if (moved.x * toward > PastFirstDistance.toPx()) { onPast(); break }
        }
    }
}

/** How long the viewer's chrome stays untouched before it goes, as the PC's viewer's does. */
private const val IdleMs = 3_000L

/** Calls [onTouch] for every pointer event in this, before anything inside takes it, consuming nothing. */
private fun Modifier.touches(onTouch: () -> Unit) = pointerInput(Unit) {
    awaitPointerEventScope { while (true) { awaitPointerEvent(androidx.compose.ui.input.pointer.PointerEventPass.Initial); onTouch() } }
}

/** How far a double tap zooms, and how far a pinch may. */
private const val DoubleTapZoom = 2.5f
private const val MaxZoom = 5f

/** The page's size and the fitted photo's, measured as they are laid out, for keeping a zoomed photo over its page. */
private class Sizes {
    var page = IntSize.Zero
    var photo = IntSize.Zero
}

// The photograph at the phone's full size (the server's whole picture, not the conversation's copy), zoomed up to 5x around the fingers, or to 2.5x at the
// point double tapped. While it is not zoomed, a swipe goes to the next one and a drag puts the viewer away (awayDrag); zoomed, one finger pans it, flung it
// glides, and it never leaves its page bare at an edge. Only the photo on show ([active]) zooms; the viewer is told when it does ([onZoomed]). It is drawn as
// a rounded card of its own shape, fitted to the page and leaning [lean] of the way towards the page's edge (see the pager); its corners go square as
// [card] goes from 1 to 0, the photo going full.
@Composable
private fun Zoomable(
    body: Body.Photo, lean: () -> Float, card: () -> Float, active: Boolean, first: FirstRead, onTap: () -> Unit, onZoomed: (Boolean) -> Unit,
    onEdge: (Int) -> Unit,
) {
    var scale by remember { mutableFloatStateOf(1f) }
    // How far one finger has pushed a zoomed photo on past its left or right edge: it gives a little of it, and let go past [EdgeShare] of the page, the
    // photo beside it comes ([onEdge], -1 for a push leftwards), as a swipe would were it not zoomed.
    var edge by remember { mutableFloatStateOf(0f) }
    val edgeNow by rememberUpdatedState(onEdge)
    var offset by remember { mutableStateOf(Offset.Zero) }
    val sizes = remember { Sizes() }
    val scope = rememberCoroutineScope()
    val settling = remember { arrayOfNulls<Job>(1) }
    val showing by rememberUpdatedState(active)
    val tapped by rememberUpdatedState(onTap)
    val zoomedNow by rememberUpdatedState(onZoomed)
    // Kept over the page: a zoomed photo goes no further than its edges, and one smaller than the page stays in its middle.
    fun bounded(o: Offset, s: Float): Offset {
        val maxX = maxOf(0f, (sizes.photo.width * s - sizes.page.width) / 2f)
        val maxY = maxOf(0f, (sizes.photo.height * s - sizes.page.height) / 2f)
        return Offset(o.x.coerceIn(-maxX, maxX), o.y.coerceIn(-maxY, maxY))
    }
    // To [target] at [focus] (in the page): the point under the finger stays under it all the way (scale and offset move together, in step).
    fun zoomTo(target: Float, focus: Offset) {
        settling[0]?.cancel()
        val s0 = scale
        val o0 = offset
        val p = focus - Offset(sizes.page.width / 2f, sizes.page.height / 2f)
        val o1 = if (target <= 1f) Offset.Zero else bounded(p - (p - o0) * (target / s0), target)
        settling[0] = scope.launch {
            animate(0f, 1f, animationSpec = spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMediumLow)) { f, _ ->
                scale = s0 + (target - s0) * f
                offset = o0 + (o1 - o0) * f
            }
        }
    }
    // Not on show any more: back to the whole photo.
    LaunchedEffect(active) {
        if (!active) { settling[0]?.cancel(); scale = 1f; offset = Offset.Zero; edge = 0f }
        else snapshotFlow { scale > 1.01f }.distinctUntilChanged().collect { zoomedNow(it) }
    }
    DisposableEffect(Unit) { onDispose { if (showing) zoomedNow(false) } }
    val load = LocalPictures.current
    val picture = body.picture
    // The conversation's copy, already decoded, shows at once; the whole picture replaces it when it has been read: first for the photo on show, and for
    // the one beside it as soon as a swipe towards it begins. The slivers either side draw the conversation's copy, which is read (when it is not decoded
    // already) only once the photo on show has its whole picture. One seen before in this viewer is drawn whole at once.
    val conversation = picture?.let { DecodedPictures.best(it) }
    var whole by remember(picture?.key) { mutableStateOf(picture?.let { DecodedPictures.covering(it, inline = false, want = null) }) }
    var copy by remember(picture?.key) { mutableStateOf<ImageBitmap?>(null) }
    LaunchedEffect(picture?.key) {
        if (picture == null || load == null) { if (showing) first.reading = false; return@LaunchedEffect }
        try {
            if (whole != null) return@LaunchedEffect
            snapshotFlow { showing || abs(lean()) < Approaching }.first { it }
            whole = DecodedPictures.prepare(picture, inline = false, load)
            // The whole picture could not be read: the conversation's copy, read now if it is not decoded already.
            if (whole == null && DecodedPictures.best(picture) == null) copy = DecodedPictures.prepare(picture, inline = true, load)
        } finally {
            if (showing) first.reading = false
        }
    }
    LaunchedEffect(picture?.key) {
        if (picture == null || load == null || DecodedPictures.best(picture) != null) return@LaunchedEffect
        snapshotFlow { !first.reading }.first { it }
        if (whole == null) copy = DecodedPictures.prepare(picture, inline = true, load)
    }
    val image = whole ?: copy ?: conversation
    Box(
        Modifier
            .fillMaxSize()
            .onSizeChanged { sizes.page = it }
            .then(if (active) Modifier.semantics {
                contentDescription = "Photo"
                stateDescription = if (scale > 1.01f) "Zoomed in" else "Full photo"
                onClick(label = "Show or hide controls") { tapped(); true }
                customActions = listOf(CustomAccessibilityAction(if (scale > 1.01f) "Zoom out" else "Zoom in") {
                    zoomTo(if (scale > 1.01f) 1f else DoubleTapZoom, Offset(sizes.page.width / 2f, sizes.page.height / 2f))
                    true
                })
            } else Modifier)
            // Zoomed, the photo stays within its own page: past it, it would draw over the slivers of the photos beside it.
            .then(if (remember { androidx.compose.runtime.derivedStateOf { scale > 1f } }.value) Modifier.clipToBounds() else Modifier)
            // A tap shows or hides the chrome (on any page, the slivers too); a double tap zooms the photo on show in at that point, or back out.
            .pointerInput(Unit) {
                detectTapGestures(
                    onTap = { tapped() },
                    onDoubleTap = { at -> if (showing) zoomTo(if (scale > 1.01f) 1f else DoubleTapZoom, at) },
                )
            }
            // A pinch zooms around the fingers, and a zoomed photo pans under one; one finger on a photo not zoomed is left to the pager and the drag away.
            .pointerInput(Unit) {
                awaitEachGesture {
                    awaitFirstDown(requireUnconsumed = false)
                    var transforming = false
                    var zoomed = 1f
                    var panned = Offset.Zero
                    val tracker = VelocityTracker()
                    do {
                        val event = awaitPointerEvent()
                        if (!showing) break
                        val zoom = event.calculateZoom()
                        val pan = event.calculatePan()
                        if (!transforming) {
                            zoomed *= zoom
                            panned += pan
                            val slop = viewConfiguration.touchSlop
                            val pinching = event.changes.count { it.pressed } > 1 && abs(1f - zoomed) * event.calculateCentroidSize(useCurrent = false) > slop
                            transforming = pinching || (scale > 1.01f && panned.getDistance() > slop)
                            if (transforming) settling[0]?.cancel()
                        }
                        // The last finger's lift (and an event of no finger down before it) has no centre to move about: nothing moves on it.
                        val centroid = event.calculateCentroid(useCurrent = false)
                        if (transforming && centroid.isSpecified) {
                            val next = (scale * zoom).coerceIn(1f, MaxZoom)
                            val p = centroid - Offset(sizes.page.width / 2f, sizes.page.height / 2f)
                            // The point under the fingers stays under them as it scales, and moves with them.
                            var wanted = if (next <= 1f) Offset.Zero else p + pan - (p - offset) * (next / scale)
                            val single = event.changes.count { it.pressed } == 1 && next > 1.01f
                            // Brought back from past the edge: what was pushed past it goes first, the photo holding still.
                            if (single && edge != 0f) {
                                val left = edge + pan.x
                                if (sign(left) == sign(edge)) { edge = left; wanted = Offset(offset.x, wanted.y) } else { edge = 0f; wanted = Offset(offset.x + left, wanted.y) }
                            }
                            val kept = if (next <= 1f) Offset.Zero else bounded(wanted, next)
                            if (single) edge += wanted.x - kept.x else edge = 0f
                            offset = kept
                            scale = next
                            event.changes.forEach { if (it.positionChanged()) it.consume() }
                            event.changes.firstOrNull { it.pressed }?.let { tracker.addPointerInputChange(it) }
                        }
                    } while (event.changes.any { it.pressed })
                    val pushed = edge
                    if (transforming && abs(pushed) > sizes.page.width * EdgeShare) {
                        edge = 0f
                        edgeNow(if (pushed < 0f) -1 else 1)
                    } else if (pushed != 0f) {
                        settling[0] = scope.launch { animate(pushed, 0f, animationSpec = spring(Spring.DampingRatioNoBouncy, Spring.StiffnessMedium)) { v, _ -> edge = v } }
                    } else if (transforming && scale > 1.01f) {
                        // Let go while moving, a zoomed photo glides on and stops at its edges.
                        val v = tracker.calculateVelocity()
                        settling[0] = scope.launch {
                            val glide = Animatable(offset, Offset.VectorConverter)
                            val maxX = maxOf(0f, (sizes.photo.width * scale - sizes.page.width) / 2f)
                            val maxY = maxOf(0f, (sizes.photo.height * scale - sizes.page.height) / 2f)
                            glide.updateBounds(Offset(-maxX, -maxY), Offset(maxX, maxY))
                            glide.animateDecay(Offset(v.x, v.y), exponentialDecay(frictionMultiplier = 1.5f)) { offset = value }
                        }
                    }
                }
            },
        contentAlignment = Alignment.Center,
    ) {
        val drawn = image
        // The picture's own shape once it is decoded (turned as its camera said), the message's until then.
        val aspect = drawn?.let { it.width.toFloat() / it.height } ?: body.aspect
        if (drawn == null && picture != null) LoadingIndicator(color = Color.White)
        else Box(
            Modifier
                .leaning(lean)
                // The picture's real shape, however tall or wide (a long screenshot, a panorama): drawn whole, never cut to fit a range.
                .aspectRatio(aspect.takeIf { it.isFinite() && it > 0f } ?: 1f)
                .onSizeChanged { sizes.photo = it }
                .graphicsLayer {
                    scaleX = scale; scaleY = scale; translationX = offset.x + edge * EdgeGive; translationY = offset.y
                    // The corners stay the same size on screen as it zooms.
                    shape = RoundedCornerShape(ViewerCorner * card() / scale)
                    clip = true
                },
        ) {
            // A GIF moves here as it does in the thread (MovingPicture, its still until the first frame), the photo on show only.
            if (active && picture?.moves == true) com.natvlabs.messagelink.ui.common.MovingPicture(picture, Modifier.fillMaxSize())
            else if (drawn != null) Image(drawn, null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
            else PhotoArt(body.art, Modifier.fillMaxSize())
        }
    }
}

/** Places a photo narrower (or shorter) than its page [lean] of the way from the middle to the page's edge: -1 the left, 1 the right. */
private fun Modifier.leaning(lean: () -> Float) = layout { measurable, constraints ->
    val placeable = measurable.measure(constraints)
    layout(placeable.width, placeable.height) {
        placeable.place(((constraints.maxWidth - placeable.width) / 2f * lean()).roundToInt(), 0)
    }
}

/**
 * The photo on show, blurred and darkened behind the viewer, as Google Messages' viewer has it: from the conversation's copy, already decoded for the
 * bubble. It crossfades as the photos change.
 */
@Composable
private fun Backdrop(body: Body.Photo, modifier: Modifier) {
    Box(modifier.background(Color.Black)) {
        Crossfade(body, animationSpec = tween(400), label = "backdrop") { photo ->
            val blurred = Modifier.fillMaxSize().graphicsLayer {
                val radius = 48.dp.toPx()
                renderEffect = BlurEffect(radius, radius, TileMode.Clamp)
                clip = true
            }
            photo.picture?.let { RemotePicture(it, blurred, sized = false) } ?: PhotoArt(photo.art, blurred)
        }
        Box(Modifier.fillMaxSize().background(Color.Black.copy(alpha = 0.5f)))
    }
}

/** Where each photo of the open conversation sits, by its message, for the viewer to grow out of and go back into. */
val LocalPhotoPlaces = androidx.compose.runtime.staticCompositionLocalOf<MutableMap<String, androidx.compose.ui.layout.LayoutCoordinates>?> { null }

/**
 * The viewer between the photo in the thread ([from], in the window) at [p] 0 and its own place at 1: scaled and moved as one so that the photo on show (of
 * shape [aspect], fitted to its page inside [peek] at either side) covers the one in the thread, and cut to it, [corner] rounded, as the thread crops it.
 * Scaled to its width alone, it would miss a tile cropped to another shape than the photo's: the closing photo would
 * stop short of it and the tile then appear in its place. With nothing to grow from (the photo scrolled away) it grows a
 * little and fades in where it is.
 */
private fun androidx.compose.ui.graphics.GraphicsLayerScope.openFrom(
    from: androidx.compose.ui.geometry.Rect?, p: Float, aspect: Float, peek: Float, corner: Float, top: Float, bottom: Float,
) {
    if (p >= 1f) return
    if (from == null || size.width <= 0f || from.width <= 0f) {
        val s = 0.92f + 0.08f * p
        scaleX = s; scaleY = s
        alpha = p.coerceIn(0f, 1f)
        return
    }
    // The page is the screen inside the slivers at the sides and the chrome above and below ([top], [bottom]).
    val pageW = size.width - 2 * peek
    val pageH = size.height - top - bottom
    val ratio = aspect.takeIf { it.isFinite() && it > 0f } ?: 1f
    val w = if (ratio >= pageW / pageH) pageW else pageH * ratio
    val h = w / ratio
    val k = maxOf(from.width / w, from.height / h)
    val q = p.coerceIn(0f, 1f)
    transformOrigin = androidx.compose.ui.graphics.TransformOrigin(0f, 0f)
    val s = k + (1f - k) * q
    val tx = (from.center.x - size.width / 2f * k) * (1f - q)
    val ty = (from.center.y - (top + pageH / 2f) * k) * (1f - q)
    scaleX = s; scaleY = s; translationX = tx; translationY = ty
    // What shows, on the screen: the tile at 0, the whole viewer at 1; drawn in the layer's own, scaled, coordinates.
    val shown = androidx.compose.ui.geometry.lerp(from, androidx.compose.ui.geometry.Rect(0f, 0f, size.width, size.height), q)
    val local = androidx.compose.ui.geometry.Rect((shown.left - tx) / s, (shown.top - ty) / s, (shown.right - tx) / s, (shown.bottom - ty) / s)
    val radius = androidx.compose.ui.geometry.CornerRadius(corner * (1f - q) / s)
    shape = object : androidx.compose.ui.graphics.Shape {
        override fun createOutline(size: androidx.compose.ui.geometry.Size, layoutDirection: androidx.compose.ui.unit.LayoutDirection, density: androidx.compose.ui.unit.Density) =
            androidx.compose.ui.graphics.Outline.Rounded(androidx.compose.ui.geometry.RoundRect(local, radius))
    }
    clip = true
}

/** The pager's inset at each side, and the gap between photos: what is left of the one before and the one after is a sliver at the screen's edge. */
private val PeekPadding = 28.dp
private val PeekGap = 12.dp
/** What the card keeps clear below the status bar (the bar: its 48 dp buttons and their 4 dp margins, and a gap) and above the navigation bar (the
 *  reactions: 52 dp and their 16 dp margin, and a gap). */
private val ChromeTop = 64.dp
private val ChromeBottom = 76.dp
private val ViewerCorner = 24.dp

/** While the photo the viewer opened on is still reading its whole picture, the slivers beside it wait to read theirs: the one on show comes first. */
@Stable
private class FirstRead {
    var reading by mutableStateOf(true)
}

/** How far from its resting place a sliver has to come (as [lean] measures it) before its whole picture is read: a swipe towards it has begun. */
private const val Approaching = 0.95f

@Composable
private fun Clip(
    store: InboxStore, body: Body.Photo, active: Boolean, lean: () -> Float, card: () -> Float, first: FirstRead, controls: Boolean, onTap: () -> Unit,
    onZoomed: (Boolean) -> Unit, onEdge: (Int) -> Unit,
) {
    val picture = body.picture ?: return
    androidx.compose.runtime.key(picture.key) {
        // Playing, the clip keeps the still's place and card corners.
        val frame = Modifier.leaning(lean).graphicsLayer { shape = RoundedCornerShape(ViewerCorner * card()); clip = true }
        VideoClip(active, body.aspect, read = { store.mediaFile(picture, save = true) }, onTap = onTap, frame = frame, controls = controls) {
            Zoomable(body, lean, card, active, first, onTap, onZoomed, onEdge)
        }
    }
}

// The original, as the service hands it over, into the phone's own Pictures or Movies under Message Link. Android needs no permission for an app's own
// additions; the words say how it went.
private suspend fun save(store: InboxStore, message: Message, body: Body.Photo): String {
    val picture = body.picture ?: return "This can't be saved."
    val file = store.mediaFile(picture, save = true) ?: return "Couldn't save this. Try again when Message Link Server is connected."
    val context: Context = store.getApplication()
    val type = picture.attachment.mimeType ?: if (body.video) "video/mp4" else "image/jpeg"
    val video = type.startsWith("video/")
    return withContext(Dispatchers.IO) {
        runCatching {
            val resolver = context.contentResolver
            val collection = if (video) MediaStore.Video.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
            else MediaStore.Images.Media.getContentUri(MediaStore.VOLUME_EXTERNAL_PRIMARY)
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, picture.attachment.name
                    ?: ("Message Link " + message.time.format(java.time.format.DateTimeFormatter.ofPattern("yyyy-MM-dd HH.mm.ss")) + "." + file.extension))
                put(MediaStore.MediaColumns.MIME_TYPE, type)
                put(MediaStore.MediaColumns.RELATIVE_PATH, (if (video) Environment.DIRECTORY_MOVIES else Environment.DIRECTORY_PICTURES) + "/Message Link")
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val uri = resolver.insert(collection, values) ?: error("no row")
            resolver.openOutputStream(uri)!!.use { out -> file.inputStream().use { it.copyTo(out) } }
            resolver.update(uri, ContentValues().apply { put(MediaStore.MediaColumns.IS_PENDING, 0) }, null, null)
            if (video) "Saved to Movies" else "Saved to Pictures"
        }.getOrElse { "Couldn't save this on the phone." }
    }
}

// Into another conversation, as a share into Message Link arrives (its caption too): the viewer closes on the
// conversations to pick from. Null when it went, otherwise why not.
private suspend fun forward(store: InboxStore, body: Body.Photo, onForwarding: () -> Unit): String? {
    val picture = body.picture ?: return "This can't be forwarded."
    val file = store.mediaFile(picture, save = true) ?: return "Couldn't forward this. Try again when Message Link Server is connected."
    val context: Context = store.getApplication()
    onForwarding()
    store.receiveShare(body.caption.orEmpty(), listOf(FileProvider.getUriForFile(context, context.packageName + ".files", file)))
    return null
}

// Onto the clipboard as the picture itself (through the app's FileProvider, as Share hands it), for pasting into another app; null when it went, otherwise
// why not. Android 13 and later say that something was copied themselves.
private suspend fun copyImage(store: InboxStore, body: Body.Photo): String? {
    val picture = body.picture ?: return "This can't be copied."
    val file = store.mediaFile(picture, save = true) ?: return "Couldn't copy this. Try again when Message Link Server is connected."
    val context: Context = store.getApplication()
    val uri = FileProvider.getUriForFile(context, context.packageName + ".files", file)
    context.getSystemService(android.content.ClipboardManager::class.java).setPrimaryClip(android.content.ClipData.newUri(context.contentResolver, "Photo", uri))
    return if (android.os.Build.VERSION.SDK_INT < android.os.Build.VERSION_CODES.TIRAMISU) "Copied" else null
}

// Handed to another app through Android's share sheet, from the app's own cache (FileProvider); null when it went, otherwise why not.
private suspend fun share(store: InboxStore, body: Body.Photo): String? {
    val picture = body.picture ?: return "This can't be shared."
    val file = store.mediaFile(picture, save = true) ?: return "Couldn't share this. Try again when Message Link Server is connected."
    val context: Context = store.getApplication()
    val uri = FileProvider.getUriForFile(context, context.packageName + ".files", file)
    val send = Intent(Intent.ACTION_SEND).apply {
        type = picture.attachment.mimeType ?: if (body.video) "video/mp4" else "image/jpeg"
        putExtra(Intent.EXTRA_STREAM, uri)
        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
    }
    context.startActivity(Intent.createChooser(send, null).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
    return null
}
