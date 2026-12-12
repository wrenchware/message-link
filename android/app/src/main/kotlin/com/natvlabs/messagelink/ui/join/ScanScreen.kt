package com.natvlabs.messagelink.ui.join

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.util.Size
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.resolutionselector.ResolutionSelector
import androidx.camera.core.resolutionselector.ResolutionStrategy
import androidx.camera.view.CameraController
import androidx.camera.view.LifecycleCameraController
import androidx.camera.view.PreviewView
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.google.zxing.BarcodeFormat
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.MultiFormatReader
import com.google.zxing.NotFoundException
import com.google.zxing.PlanarYUVLuminanceSource
import com.google.zxing.common.HybridBinarizer
import com.natvlabs.messagelink.InboxStore
import com.natvlabs.messagelink.protocol.JoinLink
import com.natvlabs.messagelink.ui.theme.Symbols
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

private object ScanWords {
    const val Point = "Point the camera at the code your server shows under Add a phone, on its page or in Message Link on your PC."
    const val NotOurs = "That isn't a Message Link Server's code."
    const val NoCamera = "Message Link needs the camera to read your server's code."
    const val AllowCamera = "Allow the camera"
    const val OpenSettings = "Open settings"
    const val Close = "Close"
}

/**
 * The camera reading a server's "Add a phone" code: CameraX's frames into ZXing's decoder, with no Google Play services. A code that is a server's
 * goes to the join screen (InboxStore.takeJoinCode); anything else says so for a moment and the camera keeps looking. Nothing is kept or logged of what it
 * reads but the kind of answer (the store's diary line).
 */
@Composable
fun ScanScreen(store: InboxStore, onBack: () -> Unit) {
    val context = LocalContext.current
    BackHandler(onBack = onBack)
    var allowed by remember { mutableStateOf(ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) }
    // Asked once when the screen opens; refused for good, Android asks no more, and the button opens the app's settings instead.
    var refused by remember { mutableIntStateOf(0) }
    val ask = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted -> allowed = granted; if (!granted) refused++ }
    LaunchedEffect(Unit) { if (!allowed) ask.launch(Manifest.permission.CAMERA) }
    // Light bars over the camera whatever the app's theme, as the conversation's camera has them; the theme's own come back on leaving.
    val view = androidx.compose.ui.platform.LocalView.current
    androidx.compose.runtime.SideEffect {
        (view.context as? android.app.Activity)?.window?.let { window ->
            androidx.core.view.WindowCompat.getInsetsController(window, view).apply { isAppearanceLightStatusBars = false; isAppearanceLightNavigationBars = false }
        }
    }
    val dark = com.natvlabs.messagelink.ui.theme.LocalDark.current
    DisposableEffect(Unit) {
        onDispose {
            (view.context as? android.app.Activity)?.window?.let { window ->
                androidx.core.view.WindowCompat.getInsetsController(window, view).apply { isAppearanceLightStatusBars = !dark; isAppearanceLightNavigationBars = !dark }
            }
        }
    }

    Box(Modifier.fillMaxSize().background(Color.Black).testTag("scan")) {
        if (allowed) Viewfinder(store)
        else Column(
            Modifier.align(Alignment.Center).padding(32.dp),
            horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            Icon(Symbols.PhotoCamera, null, Modifier.size(40.dp), tint = Color.White)
            Text(ScanWords.NoCamera, color = Color.White, style = MaterialTheme.typography.bodyLarge, textAlign = TextAlign.Center)
            Button(onClick = {
                if (refused < 2) ask.launch(Manifest.permission.CAMERA)
                else runCatching {
                    context.startActivity(Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", context.packageName, null)))
                }
            }) { Text(if (refused < 2) ScanWords.AllowCamera else ScanWords.OpenSettings) }
        }
        // A shade under the status bar and Close: the camera's picture can be bright, and both are drawn in white.
        Box(Modifier.fillMaxWidth().height(120.dp).background(Brush.verticalGradient(listOf(Color.Black.copy(alpha = 0.55f), Color.Transparent))))
        // Close over the camera, in the system bars' safe place.
        Row(Modifier.windowInsetsPadding(WindowInsets.safeDrawing).padding(8.dp)) {
            IconButton(onClick = onBack, colors = IconButtonDefaults.iconButtonColors(contentColor = Color.White), modifier = Modifier.testTag("scan.close")) {
                Icon(Symbols.Close, ScanWords.Close)
            }
        }
    }
}

@Composable
private fun Viewfinder(store: InboxStore) {
    val context = LocalContext.current
    val owner = LocalLifecycleOwner.current
    val scope = rememberCoroutineScope()
    var foreign by remember { mutableStateOf(false) }
    val controller = remember {
        LifecycleCameraController(context).apply {
            setEnabledUseCases(CameraController.IMAGE_ANALYSIS)
            // A code read from a screen across a desk needs more than the analysis' 640 x 480 default.
            imageAnalysisResolutionSelector = ResolutionSelector.Builder()
                .setResolutionStrategy(ResolutionStrategy(Size(1280, 720), ResolutionStrategy.FALLBACK_RULE_CLOSEST_HIGHER_THEN_LOWER)).build()
            imageAnalysisBackpressureStrategy = ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST
        }
    }
    DisposableEffect(owner) {
        val worker = Executors.newSingleThreadExecutor()
        val taken = AtomicBoolean(false)
        var lastForeign: String? = null
        val reader = QrReader()
        controller.setImageAnalysisAnalyzer(worker) { image ->
            val text = image.use { if (taken.get()) null else reader.read(it) } ?: return@setImageAnalysisAnalyzer
            when (JoinLink.parse(text)) {
                JoinLink.Parsed.NotOurs -> if (text != lastForeign) {
                    lastForeign = text
                    scope.launch { foreign = true; delay(FOREIGN_MS); foreign = false; lastForeign = null }
                }
                // A server's code, or one this app cannot use: the join screen takes it from here, and says what it found.
                else -> if (taken.compareAndSet(false, true)) scope.launch { store.takeJoinCode(text, via = "scan") }
            }
        }
        controller.bindToLifecycle(owner)
        onDispose {
            controller.clearImageAnalysisAnalyzer()
            controller.unbind()
            worker.shutdown()
        }
    }
    Box(Modifier.fillMaxSize()) {
        AndroidView(
            factory = { PreviewView(it).apply { scaleType = PreviewView.ScaleType.FILL_CENTER; this.controller = controller } },
            modifier = Modifier.fillMaxSize(),
        )
        // Where to hold the code: a rounded square, as Google's own scanners draw one.
        Box(Modifier.align(Alignment.Center).size(260.dp).border(3.dp, Color.White, RoundedCornerShape(28.dp)))
        Column(
            Modifier.align(Alignment.BottomCenter).fillMaxWidth().windowInsetsPadding(WindowInsets.safeDrawing).padding(24.dp),
            horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            AnimatedVisibility(foreign, enter = fadeIn(), exit = fadeOut()) {
                Surface(color = MaterialTheme.colorScheme.errorContainer, shape = RoundedCornerShape(16.dp)) {
                    Text(ScanWords.NotOurs, color = MaterialTheme.colorScheme.onErrorContainer, style = MaterialTheme.typography.bodyMedium,
                        modifier = Modifier.padding(horizontal = 16.dp, vertical = 10.dp))
                }
            }
            Surface(color = MaterialTheme.colorScheme.surfaceContainerHigh, shape = RoundedCornerShape(16.dp)) {
                Text(ScanWords.Point, style = MaterialTheme.typography.bodyLarge, textAlign = TextAlign.Center,
                    modifier = Modifier.padding(horizontal = 20.dp, vertical = 16.dp))
            }
            Spacer(Modifier.size(8.dp))
        }
    }
}

/** ZXing's QR decoder over a camera frame's brightness plane, which is all a QR code needs. One per camera, on its analysis thread. */
private class QrReader {
    private val reader = MultiFormatReader().apply {
        setHints(mapOf(DecodeHintType.POSSIBLE_FORMATS to listOf(BarcodeFormat.QR_CODE), DecodeHintType.TRY_HARDER to true))
    }
    private var bytes = ByteArray(0)

    fun read(image: ImageProxy): String? {
        val plane = image.planes.firstOrNull() ?: return null
        val width = image.width
        val height = image.height
        if (bytes.size != width * height) bytes = ByteArray(width * height)
        val buffer = plane.buffer.duplicate().apply { rewind() }
        val stride = plane.rowStride
        // Rows wider than the picture (the stride) are copied a row at a time.
        if (stride == width && plane.pixelStride == 1) buffer.get(bytes, 0, minOf(bytes.size, buffer.remaining()))
        else for (row in 0 until height) {
            buffer.position(row * stride)
            buffer.get(bytes, row * width, minOf(width, buffer.remaining()))
        }
        val source = PlanarYUVLuminanceSource(bytes, width, height, 0, 0, width, height, false)
        return try {
            reader.decodeWithState(BinaryBitmap(HybridBinarizer(source))).text
        } catch (e: NotFoundException) {
            null
        } catch (e: Exception) {
            // A damaged code (checksum, format) reads as none: the next frame tries again.
            null
        } finally {
            reader.reset()
        }
    }
}

/** How long "That isn't a Message Link Server's code" stays. */
private const val FOREIGN_MS = 3_000L
