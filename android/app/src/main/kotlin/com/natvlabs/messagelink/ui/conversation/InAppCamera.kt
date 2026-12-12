package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.ui.theme.Symbols
import android.Manifest
import android.annotation.SuppressLint
import android.content.Context
import android.content.pm.PackageManager
import android.media.MediaActionSound
import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageCapture
import androidx.camera.core.ImageCaptureException
import androidx.camera.video.FallbackStrategy
import androidx.camera.video.FileOutputOptions
import androidx.camera.video.Quality
import androidx.camera.video.QualitySelector
import androidx.camera.video.Recording
import androidx.camera.video.VideoRecordEvent
import androidx.camera.view.CameraController
import androidx.camera.view.LifecycleCameraController
import androidx.camera.view.PreviewView
import androidx.camera.view.video.AudioConfig
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.animateDpAsState
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.interaction.collectIsPressedAsState
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.scale
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import androidx.compose.ui.window.DialogWindowProvider
import androidx.core.content.ContextCompat
import androidx.core.view.WindowCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.compose.LifecycleEventEffect
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.common.util.concurrent.ListenableFuture
import com.natvlabs.messagelink.ui.theme.Grid
import kotlinx.coroutines.delay
import kotlinx.coroutines.suspendCancellableCoroutine
import java.io.File
import kotlin.coroutines.resume

/**
 * Whether the app may use the camera: asked for once, the first time the camera and photos screen opens (CameraScreen), as Google Messages
 * does. Refused, the screen offers the app's permission settings, and stops asking; allowed later in the phone's Settings, it is
 * seen when the app comes back.
 */
@Stable
class CameraAccess internal constructor(private val context: Context) {
    private val prefs = context.getSharedPreferences(FILE, Context.MODE_PRIVATE)
    var granted by mutableStateOf(allowed())
        private set
    var refused by mutableStateOf(!granted && prefs.getBoolean(REFUSED, false))
        private set
    /** Whether the question has been put once already; the panel asks by itself only the first time. */
    val asked: Boolean get() = prefs.getBoolean(ASKED, false)
    internal var launch: ((String) -> Unit)? = null
    private var then: (() -> Unit)? = null
    private var otherwise: (() -> Unit)? = null

    /** Puts the question; [then] once allowed, [otherwise] if refused. */
    fun ask(then: (() -> Unit)? = null, otherwise: (() -> Unit)? = null) {
        this.then = then
        this.otherwise = otherwise
        prefs.edit().putBoolean(ASKED, true).apply()
        if (runCatching { launch?.invoke(Manifest.permission.CAMERA) }.isFailure) answered(false)
    }

    internal fun answered(allowed: Boolean) {
        granted = allowed
        refused = !allowed
        prefs.edit().putBoolean(REFUSED, !allowed).apply()
        val next = if (allowed) then else otherwise
        then = null; otherwise = null
        next?.invoke()
    }

    internal fun refresh() {
        granted = allowed()
        if (granted && refused) { refused = false; prefs.edit().putBoolean(REFUSED, false).apply() }
    }

    /** This app declares CAMERA, so Android refuses the system capture intent too while that permission is refused. Settings is the way back. */
    fun openSettings() {
        context.startActivity(android.content.Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
            Uri.parse("package:" + context.packageName)).addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK))
    }

    private fun allowed() = context.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED

    private companion object {
        const val FILE = "camera"
        const val ASKED = "asked"
        const val REFUSED = "refused"
    }
}

@Composable
fun rememberCameraAccess(): CameraAccess {
    val context = LocalContext.current
    val access = remember { CameraAccess(context.applicationContext) }
    val launcher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { access.answered(it) }
    SideEffect { access.launch = { permission -> launcher.launch(permission) } }
    // Allowed (or taken away) in the phone's Settings while the app was away.
    LifecycleEventEffect(Lifecycle.Event.ON_RESUME) { access.refresh() }
    return access
}

/**
 * One camera on the screen, through CameraX's controller: what it shows, its lens and flash, a photo being saved. It runs only while [rememberLiveCamera]
 * is told it is seen, and stops with the activity besides (it is bound to the screen's lifecycle), so no camera runs where nobody sees it.
 */
@Stable
internal class LiveCamera(context: Context, useCases: Int) {
    val controller = LifecycleCameraController(context).apply {
        setEnabledUseCases(useCases)
        imageCaptureMode = ImageCapture.CAPTURE_MODE_MINIMIZE_LATENCY
        imageCaptureFlashMode = ImageCapture.FLASH_MODE_OFF
        // A clip is sent, not kept: HD (or the nearest the camera has) keeps a minute of it well inside what the services take.
        if (useCases and CameraController.VIDEO_CAPTURE != 0) {
            videoCaptureQualitySelector = QualitySelector.from(Quality.HD, FallbackStrategy.lowerQualityOrHigherThan(Quality.HD))
        }
    }
    var front by mutableStateOf(false)
    var canSwitch by mutableStateOf(false)
    var hasFlash by mutableStateOf(false)
    var flash by mutableStateOf(ImageCapture.FLASH_MODE_OFF)
    var streaming by mutableStateOf(false)
    var busy by mutableStateOf(false)
    /** Counts the photos taken, for the viewfinder's blink. */
    var shots by mutableStateOf(0)

    fun switchLens() {
        front = !front
        controller.cameraSelector = if (front) CameraSelector.DEFAULT_FRONT_CAMERA else CameraSelector.DEFAULT_BACK_CAMERA
    }

    fun nextFlash() {
        flash = when (flash) {
            ImageCapture.FLASH_MODE_OFF -> ImageCapture.FLASH_MODE_AUTO
            ImageCapture.FLASH_MODE_AUTO -> ImageCapture.FLASH_MODE_ON
            else -> ImageCapture.FLASH_MODE_OFF
        }
        controller.imageCaptureFlashMode = flash
    }

    /** Takes a photo into the app's cache (CameraShots) and hands its uri on; nothing leaves the phone until Send. */
    fun takePhoto(context: Context, sound: MediaActionSound?, onShot: (Uri) -> Unit, onFailed: () -> Unit) {
        if (busy || !streaming) return
        busy = true
        val file = CameraShots.file(context, "jpg")
        val saved = object : ImageCapture.OnImageSavedCallback {
            override fun onImageSaved(output: ImageCapture.OutputFileResults) { busy = false; onShot(CameraShots.uriOf(context, file)) }
            override fun onError(exception: ImageCaptureException) { busy = false; file.delete(); onFailed() }
        }
        val taken = runCatching {
            controller.takePicture(ImageCapture.OutputFileOptions.Builder(file).build(), ContextCompat.getMainExecutor(context), saved)
        }
        if (taken.isFailure) { busy = false; file.delete(); onFailed(); return }
        shots++
        runCatching { sound?.play(MediaActionSound.SHUTTER_CLICK) }
    }
}

@Composable
internal fun rememberLiveCamera(useCases: Int, seen: Boolean): LiveCamera {
    val context = LocalContext.current
    val owner = LocalLifecycleOwner.current
    val camera = remember { LiveCamera(context, useCases) }
    // Bound only while seen; let go the moment it is not (the screen closing, or the photos' sheet over it).
    DisposableEffect(seen, owner) {
        if (seen) camera.controller.bindToLifecycle(owner)
        onDispose { camera.controller.unbind(); camera.streaming = false }
    }
    LaunchedEffect(seen, camera.front) {
        if (!seen) return@LaunchedEffect
        camera.controller.initializationFuture.awaitDone(context)
        camera.canSwitch = runCatching {
            camera.controller.hasCamera(CameraSelector.DEFAULT_FRONT_CAMERA) && camera.controller.hasCamera(CameraSelector.DEFAULT_BACK_CAMERA)
        }.getOrDefault(false)
        // The lens's own description arrives once it is open.
        repeat(40) {
            val info = camera.controller.cameraInfo
            if (info != null) { camera.hasFlash = info.hasFlashUnit(); return@LaunchedEffect }
            delay(50)
        }
    }
    return camera
}

private suspend fun ListenableFuture<*>.awaitDone(context: Context) {
    if (isDone) return
    suspendCancellableCoroutine { done -> addListener({ if (done.isActive) done.resume(Unit) }, ContextCompat.getMainExecutor(context)) }
}

@Composable
internal fun rememberShutterSound(): MediaActionSound {
    val sound = remember { MediaActionSound().apply { load(MediaActionSound.SHUTTER_CLICK) } }
    DisposableEffect(sound) { onDispose { sound.release() } }
    return sound
}

/**
 * What the camera sees. Drawn in a TextureView (PreviewView's compatible mode), not a SurfaceView of its own, so it takes the screen's rounded corners
 * and fades with it. Until the first frame arrives it is [cover], so it never flashes black.
 */
@Composable
internal fun CameraPreview(camera: LiveCamera, cover: Color, modifier: Modifier = Modifier) {
    val owner = LocalLifecycleOwner.current
    Box(modifier) {
        AndroidView(
            factory = { context ->
                PreviewView(context).apply {
                    implementationMode = PreviewView.ImplementationMode.COMPATIBLE
                    scaleType = PreviewView.ScaleType.FILL_CENTER
                    controller = camera.controller
                    previewStreamState.observe(owner) { camera.streaming = it == PreviewView.StreamState.STREAMING }
                }
            },
            onRelease = { view -> view.previewStreamState.removeObservers(owner); view.controller = null },
            modifier = Modifier.fillMaxSize(),
        )
        AnimatedVisibility(!camera.streaming, enter = fadeIn(), exit = fadeOut(tween(220)), modifier = Modifier.fillMaxSize()) {
            Box(Modifier.fillMaxSize().background(cover))
        }
        // The blink of a photo taken.
        val blink = remember { Animatable(0f) }
        LaunchedEffect(camera.shots) { if (camera.shots > 0) { blink.snapTo(0.7f); blink.animateTo(0f, tween(260)) } }
        if (blink.value > 0f) Box(Modifier.fillMaxSize().alpha(blink.value).background(Color.White))
    }
}

/** Photo or Video, as the phone's camera app puts them, over the camera's picture. */
@Composable
internal fun Modes(video: Boolean, onVideo: (Boolean) -> Unit) {
    Surface(color = Color.Black.copy(alpha = 0.4f), contentColor = Color.White, shape = CircleShape) {
        Row(Modifier.padding(4.dp)) {
            listOf(false to "Photo", true to "Video").forEach { (isVideo, words) ->
                val chosen = isVideo == video
                val fill by animateColorAsState(if (chosen) Color.White else Color.Transparent, label = "mode")
                Text(
                    words,
                    style = MaterialTheme.typography.labelLarge,
                    color = if (chosen) Color.Black else Color.White,
                    modifier = Modifier.clip(CircleShape).background(fill).clickable(role = Role.Tab) { onVideo(isVideo) }
                        .padding(horizontal = 18.dp, vertical = 8.dp).testTag(if (isVideo) "camera.mode.video" else "camera.mode.photo"),
                )
            }
        }
    }
}

/** The shutter: a white ring round a white disc for a photo, a red one for a clip, which turns into a red square while it records. */
@Composable
internal fun Shutter(size: Dp, video: Boolean, recording: Boolean, enabled: Boolean, onClick: () -> Unit, modifier: Modifier = Modifier) {
    val interactions = remember { MutableInteractionSource() }
    val pressed by interactions.collectIsPressedAsState()
    val red = Color(0xFFD93025)
    val inner by animateColorAsState(if (video) red else Color.White, label = "shutter fill")
    val corner by animateDpAsState(if (recording) 8.dp else size / 2, label = "shutter corner")
    val disc by animateDpAsState(if (recording) size * 0.4f else size - 14.dp, label = "shutter size")
    Box(
        contentAlignment = Alignment.Center,
        modifier = modifier.size(size).semantics { contentDescription = if (recording) "Stop recording" else if (video) "Record a clip" else "Take a photo" }
            .clip(CircleShape).border(3.dp, Color.White, CircleShape)
            .clickable(interactionSource = interactions, indication = null, enabled = enabled, role = Role.Button, onClick = onClick),
    ) {
        Box(Modifier.size(disc).scale(if (pressed) 0.88f else 1f).alpha(if (enabled) 1f else 0.6f).clip(RoundedCornerShape(corner)).background(inner))
    }
}

/** A round button over the camera's picture, white on a shade so it reads over anything the camera sees. */
@Composable
internal fun OverButton(icon: ImageVector, words: String, onClick: () -> Unit, modifier: Modifier = Modifier) {
    IconButton(
        onClick = onClick,
        shapes = IconButtonDefaults.shapes(),
        colors = IconButtonDefaults.iconButtonColors(containerColor = Color.Black.copy(alpha = 0.35f), contentColor = Color.White),
        modifier = modifier.size(40.dp),
    ) { Icon(icon, words, Modifier.size(20.dp)) }
}

internal fun flashIcon(mode: Int) = when (mode) {
    ImageCapture.FLASH_MODE_AUTO -> Symbols.FlashAuto
    ImageCapture.FLASH_MODE_ON -> Symbols.FlashOn
    else -> Symbols.FlashOff
}

internal fun flashWords(mode: Int) = when (mode) {
    ImageCapture.FLASH_MODE_AUTO -> "Flash automatic"
    ImageCapture.FLASH_MODE_ON -> "Flash on"
    else -> "Flash off"
}

/** The most a clip filmed here may hold: it is read into memory to go with the send (Picked.kt holds a file to 100 MB). */
internal const val MAX_CLIP_BYTES = 95L * 1024 * 1024
