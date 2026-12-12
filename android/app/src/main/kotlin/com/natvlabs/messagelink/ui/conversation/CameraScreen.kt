package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.Manifest
import android.annotation.SuppressLint
import android.content.pm.PackageManager
import android.media.MediaActionSound
import android.net.Uri
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.video.FileOutputOptions
import androidx.camera.video.Recording
import androidx.camera.video.VideoRecordEvent
import androidx.camera.view.CameraController
import androidx.camera.view.video.AudioConfig
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.MutableTransitionState
import androidx.compose.animation.core.Spring
import androidx.compose.animation.core.spring
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.Orientation
import androidx.compose.foundation.gestures.draggable
import androidx.compose.foundation.gestures.rememberDraggableState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.photopicker.compose.EmbeddedPhotoPickerState
import com.natvlabs.messagelink.ui.theme.AlwaysDark
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * The camera and the phone's photos on one screen, as Google Messages has them: the live camera across the top two thirds,
 * with close and the flash above it and the zoom steps, the shutter, switch camera and Photo or Video below; the recent
 * photos in a sheet underneath, which a swipe up gives the whole screen. What the shutter takes joins the composer and the
 * screen closes; photos tapped in the sheet join it as they are tapped, and Done (or Back, or close) goes back to the
 * conversation with them waiting by the field. Always dark, as a camera is.
 *
 * Without the camera allowed, its place offers to allow it; refused, the app's permission settings. Where the phone has no
 * embedded picker (before Android 14, or without its system update) the sheet offers the full picker instead.
 */
@SuppressLint("NewApi")
@Composable
fun CameraScreen(
    /** The largest clip the conversation takes (ComposerSession.clipLimit): Video is offered only with one and stops there, as a clip it refuses has no other copy. */
    clipLimit: Long?,
    access: CameraAccess,
    picker: EmbeddedPhotoPickerState?,
    picks: GalleryPicks?,
    pickerFailed: Boolean,
    /** A photo or clip the camera took, in the app's cache, to join the next send. */
    onShot: (Uri) -> Unit,
    onNotice: (String) -> Unit,
    onAllPhotos: () -> Unit,
    /** Raised by the picker's own Done (shown while the sheet has the screen). */
    done: Int,
    onDismiss: () -> Unit,
    openedAt: Long = android.os.SystemClock.uptimeMillis(),
) {
    val began = remember { openedAt }
    // Shown with its own motion: the screen fades up and the sheet rises; closed, they go the same way before the screen is let go.
    var closing by remember { mutableStateOf(false) }
    fun close() { closing = true }
    val opened = remember { intArrayOf(done) }
    val sheet = remember { Animatable(0f) }
    val scope = rememberCoroutineScope()
    LaunchedEffect(done) { if (done != opened[0]) close() }

    Dialog(
        // Dialog owns Back, before the activity's BackHandler. Raised, Back returns the camera first.
        onDismissRequest = { if (sheet.targetValue == 1f) scope.launch { sheet.animateTo(0f, SETTLE) } else close() },
        properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false),
    ) {
        val view = LocalView.current
        SideEffect {
            (view.parent as? DialogWindowProvider)?.window?.let { window ->
                // Light bars over the dark screen, whatever the app's own theme; no system dim or window animation, which the screen does itself.
                WindowCompat.getInsetsController(window, view).apply { isAppearanceLightStatusBars = false; isAppearanceLightNavigationBars = false }
                window.setDimAmount(0f)
                window.setWindowAnimations(0)
            }
        }
        AlwaysDark {
            CameraAndPhotos(
                closing, clipLimit, access, picker, picks, pickerFailed, onShot, onNotice, onAllPhotos, sheet, began, onClose = ::close, onClosed = onDismiss,
            )
        }
    }
}

@SuppressLint("NewApi", "MissingPermission")
@Composable
private fun CameraAndPhotos(
    closing: Boolean,
    clipLimit: Long?,
    access: CameraAccess,
    picker: EmbeddedPhotoPickerState?,
    picks: GalleryPicks?,
    pickerFailed: Boolean,
    onShot: (Uri) -> Unit,
    onNotice: (String) -> Unit,
    onAllPhotos: () -> Unit,
    sheet: Animatable<Float, androidx.compose.animation.core.AnimationVector1D>,
    openedAt: Long,
    onClose: () -> Unit,
    onClosed: () -> Unit,
) {
    val density = LocalDensity.current
    val scope = rememberCoroutineScope()
    // How far the sheet has the screen: 0 under the camera, 1 over it. Followed by the finger, and settled by a spring as it lifts.
    var dragged by remember { mutableFloatStateOf(0f) }
    val expanded = sheet.targetValue == 1f
    // The camera runs only while it is on the screen.
    val cameraSeen = !closing && sheet.value < 0.98f && access.granted

    val fade = remember { Animatable(0f) }
    val closed by rememberUpdatedState(onClosed)
    LaunchedEffect(closing) {
        if (!closing) fade.animateTo(1f, spring(stiffness = Spring.StiffnessMediumLow))
        else { fade.animateTo(0f, spring(stiffness = Spring.StiffnessMedium)); closed() }
    }

    // The camera fades; the sheet slides, since the picker in it is drawn by Android in a surface of its own, which no fade
    // reaches (faded, its photos would hang over the conversation for a frame as the rest went).
    // A window of its own: its test tags are named to UI Automator here too, as the app's root names them.
    val shown = remember { booleanArrayOf(false) }
    BoxWithConstraints(Modifier.fillMaxSize().drawWithContent {
        drawContent()
        if (!shown[0] && fade.value > 0.01f) {
            shown[0] = true
            android.util.Log.i("MessageLink", "camera shown ms=${android.os.SystemClock.uptimeMillis() - openedAt}")
        }
    }.semantics { testTagsAsResourceId = true }.testTag("camera.full")) {
        Box(Modifier.fillMaxSize().graphicsLayer { alpha = fade.value }.background(Color.Black))
        val full = constraints.maxHeight.toFloat()
        val top = WindowInsets.statusBars.getTop(density).toFloat()
        // The camera's height, the status bar's included: two thirds of the screen, as Google Messages'.
        val cameraHeight = (full * CAMERA_SHARE)
        val gap = with(density) { 8.dp.toPx() }
        val restingTop = cameraHeight + gap
        val raisedTop = top + gap
        val sheetTop = restingTop + (raisedTop - restingTop) * sheet.value
        // Rising into place from below the screen as it opens, and dropping out of it as it closes.
        val entering = (1f - fade.value) * (full - sheetTop)

        Box(
            Modifier.fillMaxWidth().height(with(density) { cameraHeight.toDp() }).graphicsLayer { alpha = fade.value }
                .clip(RoundedCornerShape(bottomStart = Grid.container, bottomEnd = Grid.container)),
        ) {
            when {
                access.granted -> LiveCameraArea(clipLimit, cameraSeen, onShot, onNotice, onClose)
                else -> NoCamera(access, onClose)
            }
        }

        // The photos' sheet: its handle swipes it over the camera and back.
        val drag = Modifier.draggable(
            rememberDraggableState { delta ->
                dragged += delta
                scope.launch { sheet.snapTo((sheet.value - delta / (restingTop - raisedTop)).coerceIn(0f, 1f)) }
            },
            Orientation.Vertical,
            onDragStarted = { dragged = 0f },
            onDragStopped = { velocity ->
                val up = dragged < -SWIPE_PX || velocity < -SWIPE_VELOCITY
                val down = dragged > SWIPE_PX || velocity > SWIPE_VELOCITY
                val target = when { up -> 1f; down -> 0f; else -> if (sheet.value > 0.5f) 1f else 0f }
                scope.launch { sheet.animateTo(target, SETTLE) }
            },
        )
        Surface(
            color = MaterialTheme.colorScheme.surfaceContainer,
            shape = RoundedCornerShape(topStart = Grid.container, topEnd = Grid.container),
            modifier = Modifier.fillMaxWidth().height(with(density) { (full - sheetTop).toDp() })
                .offset { IntOffset(0, (sheetTop + entering).roundToInt()) }.testTag("gallery.sheet"),
        ) {
            Column {
                Box(
                    contentAlignment = Alignment.Center,
                    modifier = Modifier.fillMaxWidth().height(28.dp).then(drag)
                        .clickable(onClickLabel = if (expanded) "Show the camera" else "Show more photos") {
                            scope.launch { sheet.animateTo(if (expanded) 0f else 1f, SETTLE) }
                        }.testTag("gallery.handle"),
                ) {
                    Box(Modifier.size(width = 32.dp, height = 4.dp).clip(CircleShape).background(MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.4f)))
                }
                val inset = Grid.container - Grid.radius
                if (picker != null && picks != null && !pickerFailed) {
                    // The picker's own surface sits above the window, so nothing can be drawn over it: Done takes a place of its own below it.
                    Recent(picker, picks, expanded, Modifier.weight(1f).fillMaxWidth().padding(horizontal = inset))
                    val count = picks.wanted.size
                    AnimatedVisibility(count > 0 && !expanded, enter = expandVertically() + fadeIn(), exit = shrinkVertically() + fadeOut()) {
                        DoneBar(count, onClose)
                    }
                } else Box(
                    Modifier.weight(1f).fillMaxWidth().padding(horizontal = Grid.margin).windowInsetsPadding(WindowInsets.navigationBars),
                    contentAlignment = Alignment.Center,
                ) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp)) {
                        Text(
                            if (pickerFailed) "Recent photos couldn't be shown here." else "Recent photos show here on Android 14 and later, with the latest system update.",
                            style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center,
                        )
                        FilledTonalButton(onClick = { onAllPhotos(); onClose() }, modifier = Modifier.testTag("gallery.choose")) { Text("Choose photos and videos") }
                    }
                }
            }
        }
    }
}

/** How many photos are picked, and Done, under the sheet's photos while it is below the camera (raised, the picker shows its own). */
@Composable
private fun DoneBar(count: Int, onDone: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().windowInsetsPadding(WindowInsets.navigationBars).padding(horizontal = Grid.margin, vertical = 8.dp).testTag("gallery.donebar"),
    ) {
        Text(if (count == 1) "1 selected" else "$count selected", style = MaterialTheme.typography.titleMedium, modifier = Modifier.weight(1f))
        Button(onClick = onDone, modifier = Modifier.testTag("gallery.done")) { Text("Done") }
    }
}

/** Where the camera goes when it is not allowed: a way to allow it, or once refused, the app's permission settings. */
@Composable
private fun NoCamera(access: CameraAccess, onClose: () -> Unit) {
    Box(Modifier.fillMaxSize().background(MaterialTheme.colorScheme.surfaceContainerLow)) {
        Row(Modifier.fillMaxWidth().windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Top + WindowInsetsSides.Horizontal)).padding(8.dp)) {
            OverButton(Symbols.Close, "Close", onClose, Modifier.testTag("camera.close"))
        }
        Column(
            horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp),
            modifier = Modifier.align(Alignment.Center).padding(Grid.margin),
        ) {
            Icon(Symbols.PhotoCamera, null, Modifier.size(40.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
            if (access.refused) {
                Text("Allow camera in Settings to take photos here", style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center)
                FilledTonalButton(onClick = access::openSettings, modifier = Modifier.testTag("gallery.settings")) { Text("Open Settings") }
            } else {
                Text("Take photos right here", style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center)
                FilledTonalButton(onClick = { access.ask() }, modifier = Modifier.testTag("gallery.allow")) { Text("Allow camera") }
            }
        }
    }
}

/**
 * The live camera with its controls, as the phone's camera app puts them: close and the flash (the light while filming) at the top; the zoom steps, the
 * shutter with switch camera beside it, and Photo or Video at the bottom. A photo or a finished clip goes to the composer and the screen closes. Leaving
 * the app while filming throws the clip away rather than send part of it.
 */
@SuppressLint("MissingPermission")
@Composable
private fun LiveCameraArea(clipLimit: Long?, seen: Boolean, onShot: (Uri) -> Unit, onNotice: (String) -> Unit, onClose: () -> Unit) {
    val context = LocalContext.current
    val owner = LocalLifecycleOwner.current
    val camera = rememberLiveCamera(CameraController.IMAGE_CAPTURE or CameraController.VIDEO_CAPTURE, seen)
    val sound = rememberShutterSound()
    val haptics = LocalHapticFeedback.current
    val shot by rememberUpdatedState(onShot)
    val notice by rememberUpdatedState(onNotice)
    val closing by rememberUpdatedState(onClose)
    val takesVideo = clipLimit != null
    val limit by rememberUpdatedState(clipLimit ?: MAX_CLIP_BYTES)
    var video by remember { mutableStateOf(false) }
    var torch by remember { mutableStateOf(false) }
    var recording by remember { mutableStateOf<Recording?>(null) }
    // The answer can come, or change, while the screen is open; a recording under way finishes as it began, and Video goes once it has ended.
    LaunchedEffect(takesVideo, recording == null) {
        if (takesVideo || recording != null || !video) return@LaunchedEffect
        video = false
        if (torch) { torch = false; camera.controller.enableTorch(false) }
    }
    var recorded by remember { mutableLongStateOf(0L) }
    // The zoom the lens offers and where it is, for the zoom steps.
    var zoom by remember { mutableStateOf<androidx.camera.core.ZoomState?>(null) }
    DisposableEffect(camera, owner) {
        val live = camera.controller.zoomState
        live.observe(owner) { zoom = it }
        onDispose { live.removeObservers(owner) }
    }
    // Set when the clip being recorded is to be thrown away (closed, or the app left), read as it is finished.
    val discard = remember { booleanArrayOf(false) }
    fun stopAndDiscard() { recording?.let { discard[0] = true; it.stop() } }
    DisposableEffect(Unit) { onDispose { recording?.let { discard[0] = true; it.close() } } }
    LifecycleEventEffect(Lifecycle.Event.ON_STOP) { stopAndDiscard() }
    LaunchedEffect(seen) { if (!seen) stopAndDiscard() }

    fun record() {
        val file = CameraShots.file(context, "mp4")
        val audio = context.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        discard[0] = false
        recorded = 0
        val output = FileOutputOptions.Builder(file).setFileSizeLimit(limit).build()
        recording = runCatching {
            camera.controller.startRecording(output, AudioConfig.create(audio), ContextCompat.getMainExecutor(context)) { event ->
                when (event) {
                    is VideoRecordEvent.Start -> runCatching { sound.play(MediaActionSound.START_VIDEO_RECORDING) }
                    is VideoRecordEvent.Status -> recorded = event.recordingStats.recordedDurationNanos / 1_000_000_000L
                    is VideoRecordEvent.Finalize -> {
                        recording = null
                        runCatching { sound.play(MediaActionSound.STOP_VIDEO_RECORDING) }
                        val kept = event.error in setOf(
                            VideoRecordEvent.Finalize.ERROR_NONE, VideoRecordEvent.Finalize.ERROR_FILE_SIZE_LIMIT_REACHED,
                            VideoRecordEvent.Finalize.ERROR_DURATION_LIMIT_REACHED, VideoRecordEvent.Finalize.ERROR_SOURCE_INACTIVE,
                        )
                        when {
                            discard[0] -> file.delete()
                            kept && file.length() > 0 -> {
                                if (event.error == VideoRecordEvent.Finalize.ERROR_FILE_SIZE_LIMIT_REACHED) notice("The clip stopped at the most that can be sent from here.")
                                shot(CameraShots.uriOf(context, file))
                                closing()
                            }
                            else -> {
                                file.delete()
                                notice(if (event.error == VideoRecordEvent.Finalize.ERROR_NO_VALID_DATA) "That clip was too short." else "The clip couldn't be recorded.")
                            }
                        }
                    }
                }
            }
        }.getOrElse { file.delete(); notice("The clip couldn't be recorded."); null }
    }
    // The clip's sound: asked for the first time a clip is started (as the mic button asks), and filmed either way, silent if refused.
    val microphone = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { record() }

    Box(Modifier.fillMaxSize().background(Color.Black)) {
        CameraPreview(camera, Color.Black, Modifier.fillMaxSize())
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween,
            modifier = Modifier.fillMaxWidth().windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Top + WindowInsetsSides.Horizontal)).padding(8.dp),
        ) {
            OverButton(Symbols.Close, "Close camera", { stopAndDiscard(); onClose() }, Modifier.testTag("camera.close"))
            if (recording != null) Surface(color = RECORDING_RED, contentColor = Color.White, shape = CircleShape) {
                Text("%d:%02d".format(recorded / 60, recorded % 60), style = MaterialTheme.typography.labelLarge,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp).testTag("camera.timer"))
            }
            when {
                !camera.hasFlash -> Spacer(Modifier.size(Grid.control))
                video -> OverButton(if (torch) Symbols.FlashOn else Symbols.FlashOff, if (torch) "Light on" else "Light off", {
                    torch = !torch; camera.controller.enableTorch(torch)
                }, Modifier.testTag("camera.flash"))
                else -> OverButton(flashIcon(camera.flash), flashWords(camera.flash), camera::nextFlash, Modifier.testTag("camera.flash"))
            }
        }
        Column(
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(16.dp),
            modifier = Modifier.align(Alignment.BottomCenter).fillMaxWidth().padding(bottom = 20.dp),
        ) {
            zoom?.let { state -> ZoomSteps(state, onZoom = { camera.controller.setZoomRatio(it) }) }
            Row(horizontalArrangement = Arrangement.SpaceEvenly, verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth()) {
                Spacer(Modifier.size(Grid.control))
                Shutter(
                    size = 76.dp, video = video, recording = recording != null, enabled = camera.streaming && !camera.busy,
                    onClick = {
                        haptics.performHapticFeedback(HapticFeedbackType.Confirm)
                        when {
                            !video -> camera.takePhoto(context, sound, onShot = { shot(it); closing() }, onFailed = { notice("The photo couldn't be taken.") })
                            recording != null -> recording?.stop()
                            context.checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED -> record()
                            else -> microphone.launch(Manifest.permission.RECORD_AUDIO)
                        }
                    },
                    modifier = Modifier.testTag("camera.shutter"),
                )
                if (camera.canSwitch && recording == null) OverButton(Symbols.Cameraswitch, "Switch camera", camera::switchLens, Modifier.size(52.dp).testTag("camera.switch"))
                else Spacer(Modifier.size(Grid.control))
            }
            if (recording == null && takesVideo) Modes(video, onVideo = { next ->
                if (next != video) {
                    video = next
                    if (torch) { torch = false; camera.controller.enableTorch(false) }
                }
            })
            else Spacer(Modifier.height(40.dp))
        }
    }
}

/**
 * The lens's zoom steps, as the phone's camera app shows them: the wide lens where there is one (below 1×), 1× and 2×, the one in use lit. A pinch on
 * the picture zooms in between, and the lit step then says where it is.
 */
@Composable
private fun ZoomSteps(state: androidx.camera.core.ZoomState, onZoom: (Float) -> Unit) {
    val steps = buildList {
        if (state.minZoomRatio < 0.95f) add(state.minZoomRatio)
        add(1f)
        if (state.maxZoomRatio >= 2f) add(2f)
    }
    if (steps.size < 2) return
    val now = state.zoomRatio
    val nearest = steps.minBy { abs(it - now) }
    Surface(color = Color.Black.copy(alpha = 0.4f), contentColor = Color.White, shape = CircleShape) {
        Row(Modifier.padding(4.dp), horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            steps.forEach { step ->
                val lit = step == nearest
                val fill by animateColorAsState(if (lit) Color.White.copy(alpha = 0.85f) else Color.Transparent, label = "zoom step")
                // The lit step says where the zoom is, as a pinch leaves it between steps.
                val words = "%.1f".format(if (lit) now else step)
                Text(
                    words, style = MaterialTheme.typography.labelLarge, color = if (lit) Color.Black else Color.White, textAlign = TextAlign.Center,
                    modifier = Modifier.size(40.dp).clip(CircleShape).background(fill).clickable(role = Role.Button, onClickLabel = "Zoom $words×") { onZoom(step) }
                        .padding(top = 10.dp).testTag("camera.zoom.$step"),
                )
            }
        }
    }
}

/** The share of the screen the camera takes, the status bar's included, below the photos' sheet. */
private const val CAMERA_SHARE = 0.64f
private val RECORDING_RED = Color(0xFFD93025)
private val SETTLE = spring<Float>(dampingRatio = 1f, stiffness = Spring.StiffnessMediumLow)
/** How far, or how fast (px a second), a swipe on the sheet goes to give it the screen or take it back. */
private const val SWIPE_PX = 48f
private const val SWIPE_VELOCITY = 900f
